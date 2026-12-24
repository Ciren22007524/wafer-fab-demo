# R2R（run-to-run）控制

蝕刻機的 chamber 用久了，壁上沉積物讓蝕刻速率慢慢變慢；配方不變的話，蝕刻深度會一批比一批淺，最後掉出規格。
R2R 用每片的量測估計這個偏差，在下一批 track-in 時調整每個 chamber 的蝕刻時間，把深度拉回目標。
所有機台、批號、片號與數值都是展示資料，蝕刻模型與參數都是自訂的，不代表任何真實製程。

```text
機台 integrated metrology ──METROLOGY（深度、實際用的蝕刻時間）──▶ EAP ──RabbitMQ──▶ R2R：EWMA 更新偏差
MES track-in ──POST /recommendations──▶ R2R：PM1.EtchTimeS、PM2.EtchTimeS
MES ──▶ EAP ──S16F11 PRRECIPEMETHOD=2（配方參數）──▶ 機台用調整後的時間加工
深度超出規格 ──R2R_ALARM（HOLD_LOT）──▶ MES：R2R_OOS hold → EAP 暫停機台
```

介面與事件見 [contracts/r2r.md](../../contracts/r2r.md)。

## 各模組改了什麼

| 模組 | 內容 |
| --- | --- |
| 模擬機台 | 蝕刻深度模型（`EtchModel.cs`）：PM2 基準速率慢 1.5%、每片老化 0.04%、PM 清潔回到基準；`etch-rate` 故障讓 PM1 速率掉 7%。每片加工完回報 CEID 310（深度 nm、實際蝕刻時間）。S16F11 接受 PRRECIPEMETHOD=2 與 `{PM1,PM2}.EtchTimeS`，超出配方 `etchTimeS` ±10% 就拒絕 process job。控制介面多了 `POST /maintenance` |
| EAP | CEID 310 → `METROLOGY` 事件（`value`、`unit`、`etchTimeS`、`ppid`）；`POST /lots` 接受 `recipeParameters`，建立 process job 時帶給機台 |
| MES | `--r2r`：track-in 前向 R2R 要參數，連同配方登記給 EAP；履歷記 `R2R_SETTINGS`。R2R 沒回應時照常開工（`R2R_UNAVAILABLE`），R2R 停機不擋生產。`R2R_ALARM`、`R2R_WARNING` 由 R2R 另外送[批次訊號](../../contracts/lot-signals.md)，`HOLD_LOT` → `R2R_OOS` hold |
| R2R | `controller.py`（EWMA、建議、重設、狀態檔）、`r2r_service.py`（RabbitMQ、HTTP） |
| 儀表板 | 每個 chamber 一張深度圖（有 R2R、無 R2R 的估計、規格）、每片的蝕刻時間、track-in 的參數；`etch-rate` 故障、PM 清潔（清潔 chamber 並重設 R2R） |

## 執行

用 [scripts/fab.py](../../scripts/fab.py) 一起啟動（見 [dashboard README](../dashboard/README.md)）。單獨啟動：

```powershell
$env:R2R_SERVICE_TOKEN = "r2r-demo-token-at-least-32-characters"
poetry run python services/r2r/r2r_service.py --amqp amqp://r2r:r2r-demo-password@127.0.0.1:5672/%2Ffab --http 127.0.0.1:8087 --state output/r2r-state.json
```

MES 加 `--r2r` 啟用配方建議 RPC；`R2R_SERVICE_TOKEN` 供人工 HTTP API 使用。

## 控制器

模型：深度 = 增益 × 蝕刻時間 + 偏差。增益固定為標稱速率 10 nm/s，只用 EWMA 估偏差：

```text
每量到一片：偏差 ← 0.3 × (深度 − 10 × 蝕刻時間) + 0.7 × 偏差
下一批：蝕刻時間 = (500 − 偏差) / 10，限制在 46–54 秒
```

- **每片更新、每批調整**：蝕刻時間寫在 process job 裡，一批一個值（lot-to-lot）。批內老化還在繼續，
  所以控制後的深度會比目標略淺幾 nm，是這種做法本來就有的落後。
- **每個 chamber 各自一個控制器**：兩個 chamber 的速率與老化不同，用同一個時間一定有一邊偏。
- **調整範圍比機台窄**：R2R 46–54 秒（±8%），機台接受 ±10%。需要超出範圍時用邊界值，並發 `R2R_WARNING`：
  這時已經不是 R2R 能補的漂移，要檢查 chamber。
- **重設**：PM 清潔後速率跳回基準，控制器還記得舊的偏差，下一批會過蝕刻。儀表板的「清潔並重設 R2R」兩件事一起做。
- **同一批同一個 chamber 只 hold 一次**：後面幾片用的是同一個蝕刻時間，一定也超規；每片都 hold 的話，
  工程師解除之後下一片又停機（實測時就遇到了，所以改成只 hold 一次）。

## 實測

`scripts/fab.py --fresh` 啟動，每批 25 片、兩站（主蝕刻受 R2R 控制，過蝕刻不受控）。
主蝕刻每批平均深度（nm），「無 R2R」是用模型換算的估計值：

| 批 | PM1 蝕刻時間 | PM1 深度 | PM1 無 R2R | PM2 蝕刻時間 | PM2 深度 | PM2 無 R2R | 備註 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| LOT-1001 | 50.000 | 498.2 | 498.2 | 50.000 | 491.7 | 491.7 | 第一批用標稱值 |
| LOT-1002 | 50.437 | 497.9 | 493.5 | 50.912 | 495.3 | 486.2 | |
| LOT-1003 | 50.715 | 496.0 | 488.8 | 51.468 | 496.0 | 481.3 | |
| LOT-1004 | 51.254 | 495.9 | 483.4 | 51.755 | 493.7 | **476.1** | 沒有 R2R 的話 PM2 已經掉出規格 |
| LOT-1005 | 51.603 | **460.0** | 444.0 | 52.586 | 497.0 | 471.1 | 注入 `etch-rate` |
| LOT-1006 | 54.000 | 474.4 → 538.5–542.5 | | 53.086 | 496.2 | 465.3 | track-in 時 PM1 碰到上限 |
| LOT-1007 | 50.317 | 497.5 | 494.3 | 53.577 | 496.5 | 460.7 | PM1 清潔、R2R 重設後 |

過程：

1. LOT-1001～1004：沒有任何警報。PM2 慢、老化又一直累積，R2R 把 PM2 的時間從 50 拉到 51.755 秒；
   如果不調整，到 LOT-1004 已經是 476 nm，低於規格下限 480。
2. 注入 `etch-rate` 後開 LOT-1005：PM1 第一片 463.7 nm → `R2R_OOS` hold #1 → 機台 `PAUSED`。
   FDC 的壓力管制圖完全正常，這種故障只有量測看得出來。
3. 在儀表板解除 hold #1：同一批 PM1 後面的片仍然超規，只記 `R2R_ALARM`，沒有再停機。
4. LOT-1006 track-in：PM1 需要約 55.6 秒（老化約 4%，再加上故障掉的 7%），超過上限，R2R 給 54 秒並發 `R2R_WARNING`
   （MES 履歷：「recommended etch time at limit 46–54 s; controller cannot reach target, check the chamber」）。
   第一片 474.4 nm 仍然超規 → `R2R_OOS` hold #2。
5. 在儀表板清除故障、PM1「清潔並重設 R2R」、解除 hold #2：機台恢復時這批 PM1 仍用 54 秒，
   速率已經回到 10 nm/s，後面的片過蝕刻到 538–542 nm（只記履歷）。這是用整批同一個時間的代價，展示上保留下來。
6. LOT-1007：PM1 回到 50.317 秒、497.5 nm；PM2 沒有清潔，繼續補償到 53.577 秒（不調整的話是 460.7 nm）。

過程中修掉的問題：

- MES 的 `HttpClient` 用 `JsonContent` 送 chunked body、沒有 `Content-Length`，R2R 讀到空的 body 回 400，
  三次 track-in 都退回標稱值（降級正常運作）。MES 改送完整長度，R2R 也支援 chunked。單元測試用的是假的 R2R，所以抓不到。
- 每片超規都要求 hold，解除後下一片又停機 → 改成同一批同一個 chamber 只 hold 一次。

## 測試

```powershell
poetry run pytest services/r2r/tests
```

12 個測試：

- 控制器：第一批用標稱值、不受控的配方不給參數、慢的 chamber 收斂到目標、有雜訊與老化時贏過不調整、
  超規 hold（同批同 chamber 只一次）與下一批的補償、碰到上限時警告、重送與不合理的量測不更新、重設與重啟後還原、設定檢查。
- 服務：RabbitMQ 上收 METROLOGY、發 R2R 事件、HTTP 建議與重設、token 檢查、chunked body。

另外 EAP 3 個（process job 的參數檢查、METROLOGY 帶實際蝕刻時間、老化與清潔）、MES 4 個（track-in 帶參數、
R2R 停機照常開工、不受控的站點、R2R hold）、儀表板 3 個。
