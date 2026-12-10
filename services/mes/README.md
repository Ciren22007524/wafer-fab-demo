# MES（C# / ASP.NET Core + SQLite）

批次（一個 FOUP 25 片）、路線、過站、hold／release 與履歷。
FDC 或良率監控判斷異常時要求 hold，MES 記下 hold 並叫 EAP 暫停機台，工程師解除後再繼續
（良率監控的閉環見 [analytics README](../analytics/README.md#3-即時良率監控fdc-看不到的-chamber-問題)）：

```text
機台 ──HSMS──▶ EAP ──events──▶ FDC ──批次訊號 (HOLD_LOT)──▶ MES
  ▲                                                          │
  └─────────── S2F41 PAUSE／RESUME ◀── EAP HTTP 指令 ◀── outbox ──┘
```

事件與批次訊號在有 RabbitMQ 時走 `fab.events`／`mes.lot-signals`（`--amqp`），沒有時走 MQTT；
批次訊號的格式與來源對應表（`src/Mes.Api/lot-signal-sources.json`）見 [contracts/lot-signals.md](../../contracts/lot-signals.md)。

API 與一致性規則見 [contracts/mes-api.md](../../contracts/mes-api.md)。所有批號、片號與數值都是展示資料。

## 設計

- **批次狀態和 hold 分開**：state 只有 `WAITING`、`RUNNING`、`COMPLETED`；hold 是另一張表，可以同時有好幾筆
  （FDC hold、工程師 hold），全部解除才算沒有 hold。有 hold 時不能 track-in。
- **一個交易寫完**：批次狀態、hold、履歷、要送給 EAP 的指令（outbox）在同一個 SQLite 交易裡寫入。
  hold 一個加工中的批次時，「hold」和「要送 PAUSE」一起成立；MES 在送出前當掉，重啟後 outbox 還在，照樣會送。
- **outbox 依序送、會重試**：同一批前一筆沒完成不送下一筆（PAUSE 一定在 RESUME 之前）；
  EAP 暫時連不上就退避重送（1 秒起，最多 60 秒）；EAP 明確拒絕就標 `FAILED` 並記在履歷。
- **冪等**：建立批次、hold、release、事件都可以重送。EAP／FDC 事件以 ID 去重，和狀態變更同一個交易。
- **過站跟著機台走**：track-in 由 MES 呼叫 EAP 開工、EAP 接受才記；track-out 由 EAP 的 `PROCESS_COMPLETED` 觸發。
  API 和事件誰先到都一樣；開工時已有 hold（檢查與開工之間剛好被 hold）就馬上要求 PAUSE。
- **要不要再 hold 由 MES 決定**：FDC 每筆 ALARM 都帶 `HOLD_LOT`；MES 在批次已有未解除的 FDC hold 時只記履歷，
  所以同一段異常只 hold 一次，而解除後再出現的異常會建立新的 hold（FDC 不知道 hold 何時被解除）。
  良率監控（`YIELD_PATTERN`）、R2R（`R2R_OOS`，蝕刻深度超規）用同樣的規則，和 FDC 的 hold 各自判斷。
- **派工欄位**：批次有優先順序（1 急件～5）、交期、開始在這一站等待的時間，給派工服務排序；`POST /lots/{lotId}/priority` 可以升成急件（記履歷）。見 [派工 README](../dispatch/README.md)。
- **R2R 參數**（啟動時給 `--r2r-url` 與 `R2R_SERVICE_TOKEN`）：track-in 前向 R2R 要每個 chamber 的蝕刻時間，
  連同批次登記給 EAP，履歷記 `R2R_SETTINGS`（建議值碰到上限時另有 `R2R_WARNING`）。R2R 連不上或逾時（5 秒）時照常開工、
  用配方的標稱值，履歷記 `R2R_UNAVAILABLE`：R2R 是改善良率的服務，停機不該擋生產。見 [R2R README](../r2r/README.md)。

## 執行

也可以用 `poetry run python scripts/fab.py --no-dashboard` 一次啟動全部服務（見 [dashboard README](../dashboard/README.md)）。

需要 .NET 10 SDK 與 Python（FDC、開發用 broker）。在專案根目錄開五個終端機：

```powershell
poetry run python services/fdc/dev_broker.py
```

```powershell
dotnet run --project services/eap/src/Equipment.Simulator -- --tick-ms 300
```

```powershell
$env:EAP_SERVICE_TOKEN = "demo-token-at-least-32-characters-long"; dotnet run --project services/eap/src/Eap.Host -- --mqtt localhost:1883
```

```powershell
poetry run python services/fdc/fdc_service.py --broker localhost:1883 --baseline 8
```

```powershell
$env:MES_SERVICE_TOKEN = "mes-demo-token-at-least-32-characters"; $env:EAP_SERVICE_TOKEN = "demo-token-at-least-32-characters-long"; dotnet run --project services/mes/src/Mes.Api -- --mqtt localhost:1883 --db output/mes-demo.db
```

然後跑展示腳本（建立批次 → 放上 FOUP → track-in → 注入壓力故障 → hold／PAUSE → 太早解除 → 再次 hold／PAUSE
→ 修好、解除 → 第二站 → 完成），最後印出履歷：

```powershell
$env:MES_SERVICE_TOKEN = "mes-demo-token-at-least-32-characters"; powershell -ExecutionPolicy Bypass -File services/mes/demo.ps1
```

## 實測

上面的流程實跑結果（節錄履歷）：

```text
CREATE / EAP_REGISTER / TRACK_IN / PROCESS_STARTED            1100-MAIN-ETCH
HOLD #1 FDC_OOC  PM2 45 mTorr BEYOND_3_SIGMA → PAUSE_REQUESTED → EAP_PAUSE      機台停在第 18 片
RELEASE #1（太早）→ RESUME_REQUESTED → EAP_RESUME
HOLD #2 FDC_OOC  PM1 45 mTorr → PAUSE_REQUESTED → EAP_PAUSE                     故障還在，下一片又停
RELEASE #2 → EAP_RESUME
HOLD #3 FDC_OOC  PM2 30.632 mTorr（界限 30.17–30.56）→ 判定誤報、RELEASE
TRACK_OUT → EAP_REGISTER（ET-DEMO-B）→ TRACK_IN 1200-OVER-ETCH
HOLD #4 FDC_OOC  PM2 30.632 mTorr（同一片在 ET-DEMO-B 的管制圖上）→ 判定誤報、RELEASE
… → TRACK_OUT  COMPLETED
```

outbox 10 筆（REGISTER ×2、PAUSE ×4、RESUME ×4）全部第一次就送成功。
接著在同一台模擬機台上跑第二批（`-LotId LOT-0002 -CarrierId FOUP-0002`）也一樣完成，兩批共 16 筆 outbox 都是第一次就成功。

hold #3 是 FDC 的誤報：值 30.632 在正常範圍（30.0–30.8）內，但 FDC 只用 8 筆算界限，σ 估成 0.066（實際約 0.115），
界限太窄。這正是 [FDC README](../fdc/README.md) 裡「基準太少誤報變多」的實例；展示腳本把落在規格內的 FDC hold
當成工程師判定的誤報解除。

實跑中也抓到並修正了一個 FDC 的問題：基準只有 5 筆時，3 筆剛好很接近，MAD 估得太小，
其餘正常點被當成異常排除，σ 被壓到下限，造成大量誤報。現在排除的點超過 20% 時改用全部點計算。

另外抓到模擬機台的一個問題：同一批第二次進機台（下一站）時 EAP 沿用同樣的 process job／control job ID，
模擬機台留著上一次已完成的 control job，用 ID 找到的是舊的那筆，新的永遠不會完成，下一批就開不了工
（MES 看到批次 RUNNING、沒有 hold，機台卻 IDLE）。E40／E94 允許 job 完成後重用 ID，
修正後建立同名 job 時先移除舊紀錄，並加了回歸測試（EAP 58 個測試）。

## 測試

```powershell
cd services/mes; dotnet test
```

47 個 xUnit 測試：

- 批次：建立、冪等、FOUP 衝突、路線前進、重啟後狀態仍在。
- 過站：API 與事件兩個來源、重複事件、未知批次、開工時已有 hold。
- hold：FDC hold 和 PAUSE 同交易、同一段異常只 hold 一次、解除後新的 ALARM 再 hold、多筆 hold 全部解除才 RESUME、已完成的批次、
  FDC 與良率 hold 各自去重。
- outbox：依序、退避重送、HCACK 5 視同成功、拒絕不重送、新增時立即送出。
- HTTP（真的 Kestrel）：token、建立、track-in 成功／EAP 拒絕／EAP 連不上、hold／release、錯誤 JSON。
- 派工欄位：優先順序與交期的驗證與冪等、等待起點在下一站重設、改優先順序記履歷、舊資料庫補欄位、API。
- R2R：track-in 帶參數並記履歷、R2R 停機照常開工、不受控的站點不帶參數、`HOLD_LOT` → `R2R_OOS` hold。
- MQTT（內嵌 broker）：主題路由（events、fdc、yield、r2r）、壞訊息略過、MES 停機期間的 hold 在重連後補收。
