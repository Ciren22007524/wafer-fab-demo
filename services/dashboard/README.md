# 一鍵啟動與儀表板

把整座模擬廠（9 個服務）用一個指令跑起來，在一個畫面上看完整的閉環：
機台加工 → EAP 事件 → FDC 管制圖／良率監控／R2R 判異 → MES hold → EAP 暫停機台 → 工程師在畫面上解除 → 繼續加工。
所有機台、批號、片號與數值都是展示資料。

## 啟動

需要 Python（`poetry install`）與 .NET 10 SDK。良率監控需要 `output/wafer_cnn.pt`
（見 [defect-inspection](../defect-inspection/README.md)），沒有時 launcher 會略過它，其餘照常。

```powershell
poetry run python scripts/fab.py --fresh
```

```text
啟動
  ✓ rabbitmq             amqp://127.0.0.1:5672
  ✓ equipment    1.8 s  http://127.0.0.1:8084/state
  ✓ eap          3.8 s  http://127.0.0.1:8085/health
  ✓ fdc          2.8 s
  ✓ yield        9.7 s
  ✓ r2r          2.9 s  http://127.0.0.1:8087/health
  ✓ mes          2.5 s  http://127.0.0.1:8086/health
  ✓ dispatch     2.4 s  http://127.0.0.1:8088/health
  ✓ dashboard    2.9 s  http://127.0.0.1:8501
全部就緒。紀錄在 output\fab\logs，Ctrl+C 停止。
```

| 參數 | 說明 |
| --- | --- |
| `--fresh` | 先刪掉 `output/fab`（上次的 MES 資料庫、事件紀錄、各服務的 log） |
| `--no-dashboard` | 不啟動儀表板（例如要跑 `services/*/demo.ps1`） |
| `--tick-ms` | 模擬機台每個動作的間隔，預設 300 |
| `--baseline` | FDC Phase I 的筆數，預設 8（展示用，正式應該 30 以上；太少會有誤報，見 [FDC README](../fdc/README.md)） |
| `--skip-build` | 不先 `dotnet build` |
| `--dispatch` | 啟動時就打開自動派工（預設關閉，可在儀表板打開） |
| `--pm-every`、`--pm-seconds` | 自動派工時每幾批 PM、PM 停機秒數，預設 6 批、30 秒 |

launcher 做的事：

- **依序、等就緒**：HTTP 服務看 health（EAP 還要已經和機台完成 HSMS 交握），FDC、良率監控與 R2R 看 RabbitMQ 的心跳。R2R 在 MES 之前啟動，MES 帶 `--r2r`。任何一個沒起來就印出它 log 的最後幾行、全部停掉。
- **開始前檢查連接埠**：5672、5000、8084、8085、8086、8087、8088、8501 被占用就不啟動（通常是上次的服務還在）。
- **停止**：Ctrl+C 依相反順序送 Ctrl+Break，讓服務正常結束（MES 關資料庫、FDC／良率監控發布 `OFFLINE`），
  5 秒沒結束才強制結束。
- **不留孤兒行程（Windows）**：launcher 把自己放進 job object（`KILL_ON_JOB_CLOSE`），之後啟動的服務都在同一個 job 裡，
  連 `dotnet run` 再開的程式也是。launcher 被強制結束或直接關掉視窗時，系統會一併結束所有服務。
- service token 用 README 裡的展示值；環境變數 `MES_SERVICE_TOKEN`、`EAP_SERVICE_TOKEN`、`R2R_SERVICE_TOKEN`、`DISPATCH_SERVICE_TOKEN` 有設就用環境變數。

各服務的輸出在 `output/fab/logs/{服務}.log`，FDC、良率監控、R2R 的事件另外記在 `output/fab/*-events.jsonl`，R2R 控制器狀態在 `output/fab/r2r-state.json`。

## 畫面

由上到下：

1. **服務狀態**：broker、模擬機台、EAP、FDC、良率監控、R2R、MES、派工是否在線。
2. **機台**：製程狀態（`EXECUTING`／`PAUSED`…）、批次、進度、load port、注入中的故障、每個 chamber 正在加工哪一片。
3. **FDC 管制圖**：每個 chamber 一張，每片一點。ALARM（超出 3σ）用紅色菱形、WARNING（趨勢規則）用黃色三角形，
   不只靠顏色；滑鼠移上去看片號、配方、數值、界限與觸發的規則。灰色線是 FDC 的中心線與 3σ 界限，每個配方一段。
4. **晶圓圖**：EAP 用 Stream 12 取回的最近 16 片，加上 CNN 的形狀與信心；觸發良率警報的晶圓標 ⚠。
5. **R2R**：每個 chamber 一張蝕刻深度圖：實際深度（有 R2R）與換算的「無 R2R」估計各一條線，超規的片用不同形狀標出，
   灰色線是目標與規格、虛線是控制器重設（PM 清潔）；下方是每片用的蝕刻時間，可展開最近幾次 track-in 的建議參數。
6. **派工**：自動派工開關、規則、PM 倒數；這台機台的排隊表（順位、優先順序、交期、CR、原因，hold 中的列在後面）與最近的派工。
7. **異常處置工作台**（MES）：依觸發時間排出待處置的 hold、批號、觸發站點及留置時間。選一筆可查觸發說明與批次履歷，
   填人員帳號及處置原因後可「留置待查」或「確認放行」。在「批次追溯」可查留置和放行紀錄。
8. **FDC／良率／R2R 警報**與機台事件（製程狀態、警報、配方與載具檢查）。

左邊的操作：

- **新批次**：建立批次 → 放上 FOUP → EAP 比對 FOUP 與批次 → track-in，進度逐步顯示。批號預設是下一個沒用過的號碼。
- **新批次**可以選優先順序與交期；打開自動派工時只建立批次，交給派工。
- **下一站**：列出做完一站、等下一站的批次，一個按鈕完成「取下 FOUP → 再放上 → track-in」。有 hold 或自動派工中時不能按。
- **派工**：打開自動派工、選規則、設定每幾批 PM；「一次投入」放 N 批（最後一批急件，交期依序縮短）。
- **故障注入**：`drift`、`measurement`（FDC 會抓到）、`focus-ring`（只有良率監控抓得到）、`etch-rate`（只有 R2R 抓得到）、`jam`、`clear`。
- **PM 清潔**：選 chamber，「清潔並重設 R2R」＝模擬機台 `POST /maintenance` 加 R2R `POST /threads/reset`。

### 資料從哪裡來

| 畫面 | 來源 |
| --- | --- |
| 機台、load port | 模擬機台 `GET /state`（展示用的控制介面） |
| 批次、hold、履歷 | MES API（Bearer token） |
| R2R 深度圖、蝕刻時間、建議 | 訂閱 RabbitMQ 的 R2R 事件（`R2R_UPDATE`、`R2R_RECOMMENDATION`、`R2R_RESET`…） |
| 管制圖、晶圓圖、警報、機台事件 | 訂閱 RabbitMQ `fab.events` 與 `fab.status`（exclusive queue、依 ID 去重） |
| 晶圓圖的形狀與信心 | 良率監控的分類紀錄 `output/fab/yield-events.jsonl`（`WAFER_CLASSIFIED` 只寫入 JSONL） |

儀表板只顯示、不判斷：管制界限取自 FDC 事件裡的 `limits`，形狀取自良率監控的分類結果，
不自己重算，畫面才不會和真正下判斷的服務不一致。代價是 FDC 只在判異時帶界限，所以第一次判異之前管制圖上沒有界限線。

## 實測

用 launcher 啟動後，全部在儀表板上操作：

| 操作 | 結果 |
| --- | --- |
| 新批次 LOT-1001 | 建立 → 放上 FOUP-1001 → 比對通過 → track-in 1100-MAIN-ETCH |
| 注入 `focus-ring`，第一站做完後按「下一站」 | 取下、再放上 FOUP-1001 → track-in 1200-OVER-ETCH |
| （自動） | PM2 第 02、04、06 片是 Edge-Ring（信心 0.97、0.86、0.93）→ `YIELD_PATTERN` hold #1 → 機台 `PAUSED`；壓力全程在界限內 |
| 注入 `clear`，填「focus ring replaced on PM2」解除 | 機台 `EXECUTING`，第二站做完 → `COMPLETED` |
| 新批次 LOT-1002，注入 `drift` | PM1 30.978 mTorr 超出 3σ（29.979–30.749）→ `FDC_OOC` hold #2 → `PAUSED`，管制圖上該點為紅色菱形 |
| 解除、按「下一站」 | 第二站開工 |

R2R 的實測（`etch-rate` 故障、碰到調整上限、PM 清潔後恢復）見 [R2R README](../r2r/README.md#實測)；自動派工的實測（急件插隊、依交期排序、定期 PM）見 [派工 README](../dispatch/README.md#實測)。

停止：Ctrl+Break 後 5.5 秒內 7 個服務依序結束，沒有殘留行程；
只強制結束 launcher（不含子行程）時，job object 也讓 7 個服務全部結束（加入 R2R 前量測；加入後 8 個服務同樣全部結束、連接埠全部釋放）。

## 測試

```powershell
poetry run pytest services/dashboard/tests
```

21 個測試：

- 即時資料：每個 chamber 的量測編號、事件去重、FDC 事件標記對應的點並補上同配方的界限、晶圓圖解碼與分類、良率警報標記、
  R2R 事件（超規標記、重設、建議）、派工事件、只留最近幾片、服務狀態、壞訊息、機台事件、JSONL 只讀完整的新行（含檔案重建）。
- 操作：新批次建立 → 放 FOUP → track-in、下一站先取下 FOUP、不能開工的情況（批次不是 WAITING、有 hold、機台忙）不會 track-in、
  逾時、未知故障不呼叫機台、PM 清潔先清 chamber 再重設 R2R、建立批次帶優先順序與交期、派工設定。

CI 會啟動整廠服務，使用儀表板相同的 HTTP 操作驗證「開工 → FDC hold → PAUSE → 留置待查 → 解除 hold → RESUME」。
另一個情境驗證主機台 PM 時，第二台能接續同批的下一站，且派工事件包含 APS 影子結果。

```sh
poetry run python scripts/smoke_fab.py
poetry run python scripts/smoke_fab.py --dual-tools --aps-shadow
```

第二條命令需要 APS 依賴。兩個情境都使用暫存 MES 資料庫和服務紀錄。

### 批次追溯

在「批次追溯」輸入批號後查詢，依時間順序合併 MES 履歷與派工 JSONL。時間軸可看到加工站點、
實際機台與配方、FDC／R2R 訊號、hold 與解除、改派時其他機台的 PM 狀態。CI 使用
`LOT-E2E-DUAL` 驗證「第一台主蝕刻 → 第一台進入 PM → 第二台過蝕刻」。若要在儀表板操作同一情境，
用 `poetry run python scripts/fab.py --dual-tools --dispatch --pm-every 1 --pm-seconds 30 --output-dir output/trace-demo`
啟動一個新的展示目錄，送出一批，待批次過站後查詢該批號。

MES 履歷保存在 SQLite。launcher 會將派工紀錄保存為 `dispatch-events.jsonl`，服務重啟後仍可查詢。
單獨啟動派工服務時，若省略 `--log`，查詢使用記憶體的最近 50 筆事件。舊版 MES 履歷沒有
結構化資料時，時間軸會由現有的開工與過站說明解析已記下的機台或配方。

### Q-time 站間倒數

launcher 加 `--q-time-seconds 120` 可讓批次在前一站完成後有 120 秒開始下一站。
派工表顯示剩餘時間、逾時和已放行狀態。剩餘 60 秒內會優先派工；逾時由 MES 建立 hold，
時窗與 hold／release 都會顯示在批次追溯。

```sh
poetry run python scripts/smoke_fab.py --dual-tools --aps-shadow --q-time
```

驗收會建立一批逾時 hold 的批次，驗證另一批快到限時能優先改派到第二台完成，再驗證工程師可放行逾時批次。


### 設備維修履歷

展開「設備維修履歷」即可按機台、腔體和 UTC 完成日期查詢工單、處置、零件和結果。
在「異常處置工作台」選取 FDC hold，可展開同腔體在異常前完成的最近五筆維修，以及這批次在同腔體的 FDC 警報和警告。
模擬設備可透過 [維修回報](../../contracts/eap-events.md#設備維修紀錄) 上傳，單機整廠驗收會送出兩個腔體的紀錄，
重送其中一筆，再觸發實際 FDC hold 驗證查詢。


### 設備驗證與復機

在「設備驗證與復機」選擇維修工單，填登錄人員，將設備登錄待驗證。
作業員填入驗證批號、測試 FOUP、片數及配方，再按「手動開工驗證批」。
加工完成後填量測值、上下限、單位及說明。結果失敗時可人工安排新一批。結果通過後，
由簽核人員填寫復機依據，設備即可恢復生產派工。展示版以 MES 服務 token 保護 API，工單留存填寫的人員 ID。

作業員也可勾選「自動派送並回填粒子量測」，填入每片最大粒子數上限。開啟自動派工後，
系統會在指定機台空閒時送入驗證批。模擬設備回傳各腔體最高的每片粒子數，系統採用工單指定的腔體，結果會連回工單和設備事件。


### 批次重工

在「批次重工」選擇已完成至少一站的生產批，指定退回站點、人員及重工原因。
原加工事件與重工紀錄可在「批次追溯」查詢。重工後可由自動派工接手，
或關閉自動派工後從左側的「下一站」手動開工。若批次有 hold，先在異常處置工作台確認並放行。
