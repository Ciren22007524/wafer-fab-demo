# MES API 與整合契約

MES 管批次（一個 FOUP 一批）、路線、過站、hold／release 與履歷。
它和其他模組的關係：

| 方向 | 介面 | 內容 |
| --- | --- | --- |
| 操作員／上層系統 → MES | HTTP（本文件） | 建立批次、track-in、hold、release、查詢 |
| MES → EAP | EAP 的 HTTP 指令 API（`POST /lots`、`/commands/start\|pause\|resume`） | 登記批次、開工、暫停、繼續 |
| EAP → MES | MQTT `fab/+/+/events`（[eap-events.md](eap-events.md)） | `PROCESS_STARTED` → track-in，`PROCESS_COMPLETED` → track-out |
| FDC → MES | MQTT `fab/+/+/fdc`（[fdc-events.md](fdc-events.md)） | `HOLD_LOT` → `FDC_OOC` hold，其他只記履歷 |
| 良率監控 → MES | MQTT `fab/+/+/yield`（[yield-events.md](yield-events.md)） | `HOLD_LOT` → `YIELD_PATTERN` hold |
| MES → R2R | R2R 的 HTTP `POST /recommendations`（[r2r.md](r2r.md)） | track-in 前取每個 chamber 的配方參數（啟動時給 `--r2r-url` 才啟用） |
| R2R → MES | MQTT `fab/+/+/r2r`（[r2r.md](r2r.md)） | `HOLD_LOT` → `R2R_OOS` hold；`R2R_ALARM`、`R2R_WARNING` 記履歷 |
| 派工 → MES | HTTP `GET /lots`、`POST /lots/{lotId}/track-in`（[dispatch.md](dispatch.md)） | 依 `priority`、`dueAt`、`waitingSince` 決定下一批並 track-in |

所有批號、片號與數值都是展示資料。

## 批次狀態

| state | 意思 |
| --- | --- |
| `WAITING` | 在目前這一站等待加工 |
| `RUNNING` | 已 track-in，機台加工中（可能因 hold 被 PAUSE） |
| `COMPLETED` | 走完整條路線 |

hold 和 state 分開記錄：任何狀態都可以有 hold（`onHold`、`activeHolds`），有 hold 時不能 track-in。

派工用的欄位：`priority` 1（急件）～5，預設 3；`dueAt` 交期（ISO 8601，存成 UTC）；`waitingSince` 開始在目前這一站等待的時間（建立批次或上一站 track-out 時設定）。加入這些欄位之前建立的資料庫，啟動時自動補欄位（`waitingSince` 先用最後更新時間）。

展示路線 `ETCH-DEMO`：

| 站 | 機台 | 配方 |
| --- | --- | --- |
| `1100-MAIN-ETCH` | `ETCH-DEMO-01` | `ET-DEMO-A` |
| `1200-OVER-ETCH` | `ETCH-DEMO-01` | `ET-DEMO-B` |

## HTTP API

預設 `http://127.0.0.1:8086`。除了 `/health` 都要 `Authorization: Bearer <MES_SERVICE_TOKEN>`（至少 32 字元）。
錯誤回 `{"error": "<代碼>", "reason": "<說明>"}`。

| 方法 | 路徑 | 內容 | 主要錯誤 |
| --- | --- | --- | --- |
| GET | `/health` | `{service, mqtt, applied, pendingOutbox}` | |
| GET | `/routes` | 路線與各站 | |
| POST | `/lots` | `{lotId, carrierId, waferCount 或 waferIds, product?, routeId?, priority?, dueAt?}`；新建 201，同內容重送 200 | 400 `invalid_lot`、`invalid_priority`、`invalid_due_at`、409 `lot_exists`、`carrier_in_use` |
| GET | `/lots?state=`、`/lots/{lotId}` | 批次、目前站別、`activeHolds`、`priority`、`dueAt`、`waitingSince` | 404 `unknown_lot` |
| POST | `/lots/{lotId}/priority` | `{priority?, dueAt?, changedBy?, comment?}`：改優先順序或交期，記履歷 `PRIORITY` | 400 `invalid_priority`、409 `lot_completed` |
| GET | `/lots/{lotId}/history` | 履歷（依時間） | |
| POST | `/lots/{lotId}/track-in` | 向 R2R 取參數（有設定時）、登記給 EAP（含 `recipeParameters`）並開工，成功才記 track-in | 409 `not_waiting`、`lot_on_hold`、`eap_rejected`（附 EAP 回覆）；502 EAP 連不上 |
| GET／POST | `/lots/{lotId}/holds` | 列出／新增 hold `{reasonCode, comment?, waferId?}` | 409 `lot_completed` |
| POST | `/lots/{lotId}/holds/{holdId}/release` | `{releasedBy, comment?}`；已解除的再送一次回原紀錄 | 400 `invalid_release`、404 `unknown_hold` |
| GET | `/outbox?status=` | 要送給 EAP 的指令與狀態（`PENDING`、`DONE`、`FAILED`） | |

## 一致性規則

- **同一個交易**：批次狀態、hold、履歷、要送給 EAP 的指令（outbox）一起寫入 SQLite。
  例如 FDC hold 一個加工中的批次時，hold 與 PAUSE 指令同時成立或同時不成立，不會記了 hold 卻漏送 PAUSE。
- **outbox**：背景依序送給 EAP。同一個批次前一筆沒完成前不送下一筆（PAUSE 一定在 RESUME 之前）。
  - 成功，或機台回 HCACK 5（已經是這個狀態）：`DONE`。
  - EAP／機台暫時連不上（HTTP 502／503／504 或連線失敗）：退避重送，1 秒起每次加倍，最多 60 秒。
  - EAP 明確拒絕（例如批次已不在加工）：`FAILED`，記在履歷，不再重送。
- **去重**：EAP 事件以 `eventId`、FDC 事件以 `fdcEventId`、良率事件以 `yieldEventId` 去重，記錄和狀態變更在同一個交易，
  MQTT 重送或 MES 重啟後補收都不會重複過站或重複 hold。去重紀錄保留 7 天。
- **MQTT**：固定 client id、clean session = false、QoS 1；處理成功才回 PUBACK，失敗時主動斷線讓 broker 重送。
- **track-in 的兩個來源**：API 的 track-in 與 EAP 的 `PROCESS_STARTED` 誰先到都一樣。
  開工時批次已經有 hold（例如檢查與開工之間剛好被 hold）：馬上要求 PAUSE。
- **track-out**：`PROCESS_COMPLETED` 時前進到下一站，有 hold 也照記（加工已經做完）；下一站重新登記給 EAP（配方不同）。

## Hold 規則

- FDC 事件帶 `action: HOLD_LOT`：批次沒有未解除的 `FDC_OOC` hold 時建立一筆（`refId` = `fdcEventId`、source `FDC`）；
  已經有時只記履歷。同一段異常會連續好幾片 ALARM，這樣只 hold 一次；解除後再 ALARM 就是新的 hold。
- 良率事件帶 `action: HOLD_LOT`：同樣的規則，原因是 `YIELD_PATTERN`（`refId` = `yieldEventId`、source `YIELD`）。
  兩種原因各自判斷：FDC hold 還在時，良率監控的 hold 照樣建立，工程師要分別確認（壓力問題和晶圓圖上的問題不一定是同一件事）。
- R2R 事件帶 `action: HOLD_LOT`（深度超規，同一批同一個 chamber 只會要求一次）：同樣的規則，原因是 `R2R_OOS`
  （`refId` = `r2rEventId`、source `R2R`）。沒有 `action` 的 `R2R_ALARM`、`R2R_WARNING` 只記履歷。
- 加工中的批次出現第一筆有效 hold 時要求 EAP PAUSE；最後一筆 hold 解除、且之前要求過 PAUSE 時要求 RESUME。
- 工程師 hold（`POST /lots/{lotId}/holds`）、FDC hold、良率 hold 可以同時存在，要全部解除才會 RESUME。
