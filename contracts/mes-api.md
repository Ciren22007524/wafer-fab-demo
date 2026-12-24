# MES API 與整合契約

MES 管批次（一個 FOUP 一批）、路線、過站、hold／release 與履歷。
它和其他模組的關係：

| 方向 | 介面 | 內容 |
| --- | --- | --- |
| 操作員／上層系統 → MES | HTTP（本文件） | 建立批次、track-in、hold、release、查詢 |
| MES → EAP | EAP 指令 RPC（`POST /lots`、`/commands/start\|pause\|resume`） | 登記批次、開工、暫停、繼續 |
| EAP → MES | RabbitMQ `mes.eap-events`（[eap-events.md](eap-events.md)） | `PROCESS_STARTED` → track-in，`PROCESS_COMPLETED` → track-out |
| FDC、良率監控、R2R → MES | 批次訊號：RabbitMQ `mes.lot-signals`（[lot-signals.md](lot-signals.md)） | `HOLD_LOT` → 依原因碼 hold（`FDC_OOC`、`YIELD_PATTERN`、`R2R_OOS`），`RECORD` 只記履歷 |
| MES → R2R | R2R RPC `recommendation.get`（[r2r.md](r2r.md)） | track-in 前取每個 chamber 的配方參數（啟動時給 `--r2r` 才啟用） |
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
| GET | `/health` | `{service, amqp, amqpApplied, rpc, pendingOutbox, r2r}` | |
| GET | `/routes` | 路線與各站 | |
| POST | `/lots` | `{lotId, carrierId, waferCount 或 waferIds, product?, routeId?, priority?, dueAt?}`；新建 201，同內容重送 200 | 400 `invalid_lot`、`invalid_priority`、`invalid_due_at`、409 `lot_exists`、`carrier_in_use` |
| GET | `/lots?state=`、`/lots/{lotId}` | 批次、目前站別、`activeHolds`、`priority`、`dueAt`、`waitingSince` | 404 `unknown_lot` |
| POST | `/lots/{lotId}/priority` | `{priority?, dueAt?, changedBy?, comment?}`：改優先順序或交期，記履歷 `PRIORITY` | 400 `invalid_priority`、409 `lot_completed` |
| GET | `/lots/{lotId}/history` | 履歷（依時間） | |
| POST | `/lots/{lotId}/track-in` | 向 R2R 取參數（有設定時）、登記給 EAP（含 `recipeParameters`）並開工，成功才記 track-in | 409 `not_waiting`、`lot_on_hold`、`eap_rejected`（附 EAP 回覆）；502 EAP 連不上 |
| GET／POST | `/lots/{lotId}/holds` | 列出／新增 hold `{reasonCode, comment?, waferId?}` | 409 `lot_completed` |
| POST | `/lots/{lotId}/holds/{holdId}/release` | `{releasedBy, comment?}`；已解除的再送一次回原紀錄 | 400 `invalid_release`、404 `unknown_hold` |
| POST | `/lots/{lotId}/holds/{holdId}/retain` | `{reviewedBy, comment, requestId}`；留置待查，記入履歷，成功回 204 | 400 `invalid_hold_review`、404 `unknown_hold`、409 `hold_released`、`hold_review_conflict` |
| GET | `/maintenance/records` | 查詢設備維修履歷 | 400 `invalid_maintenance_query` |
| GET | `/outbox?status=` | 要送給 EAP 的指令與狀態（`PENDING`、`DONE`、`FAILED`） | |

## 設備維修履歷

MES 由 RabbitMQ 接收 EAP 發出的 `MAINTENANCE_RECORDED`，存入 SQLite。以 `equipmentId` 與 `recordId` 去重，
同 ID 異內容會記錄衝突並保留原紀錄。事件格式見 [EAP 事件](eap-events.md#設備維修紀錄)。

`GET /maintenance/records` 的參數皆選填。`equipmentId` 和 `chamber` 為精確篩選，
`from`、`to` 為完成日期（UTC，`YYYY-MM-DD`，包含端點），`before` 為完成時間上限（含端點）。
結果依完成時間由新到舊排序，以 `limit`（預設 50，最多 200）及 `offset`（預設 0）翻頁。
每筆回傳 `{equipmentId, report}`。批次履歷中的 FDC 訊號也會保留 `chamber` 與警報觸發時間 `sourceAt`，供異常工作台查詢同一腔體在警報前的維修。

## 設備驗證與復機

作業員以既有維修紀錄登錄設備待驗證。匯入舊維修紀錄可繼續用於查詢。待驗證設備從生產批的
`eligibleEquipmentIds` 移除，MES 在手動開工和派工開工前都會檢查。由作業員登錄驗證批。登錄時可指定粒子上限，讓已啟用的派工服務在指定機台空閒時自動開工。

| 方法 | 路徑 | 欄位與規則 |
| --- | --- | --- |
| GET | `/equipment/qualifications?activeOnly=true` | 查詢設備、維修工單、驗證批和簽核紀錄。省略篩選可查已復機紀錄。 |
| POST | `/equipment/qualifications` | `{equipmentId, recordId, operator}`。設備有生產批加工、開工預約或已有待驗證工單時回 409。 |
| POST | `/equipment/qualifications/{id}/lots` | `{lotId, carrierId, ppid, waferCount, operator, particleUpperLimit?}`。驗證批走一站，可選 `ET-DEMO-A` 或 `ET-DEMO-B`。 |
| POST | `/lots/{lotId}/track-in?equipmentId=...` | 驗證批限指定設備。未設定粒子上限的驗證批由人工 HTTP 入口開工。 |
| POST | `/equipment/qualifications/{id}/lots/{lotId}/result` | `{operator, parameter, value, lower, upper, unit, note}`。人工驗證批加工完成後可登錄一筆量測，以含端點上下限判定。 |
| POST | `/equipment/qualifications/{id}/release` | `{operator, note}`。最近一批須驗證通過且沒有未解除的 lot hold，才接受復機簽核。 |

設定 `particleUpperLimit` 的驗證批採設備量測。EAP 在 `PROCESS_COMPLETED` 回報各腔體的最高每片粒子數，
MES 在同一交易記錄批次完成與粒子結果，並保留來源事件 ID。維修腔體缺少量測值時判定失敗，可另安排驗證批。
結果通過後仍須人工簽核復機。


## 批次重工

`POST /lots/{lotId}/rework` 接收 `operation`、`operator`、`reason`、`requestId`（UUID）、
`expectedStepIndex` 和 `expectedReworkCount`。後兩個值從查詢批次的 `stepIndex` 和 `reworkCount` 取得。
工程師可將生產批退回原路線上已完成的站點。批次必須在等待或已完工、沒有開工預約，
且原 FOUP 未被其他生產中批次使用。重工同時保留有效 hold、增加重工次數、記錄人員與原因，
並排入新站點的機台登記。已過站的履歷仍可查詢。同一請求重送只產生一筆重工紀錄。

退回首站後，下一次過站會依設定建立新的 Q-time。退回後續站點時，從工程師確認重工起重新計時。
之前的 Q-time 放行只適用於原本那次進站，有效的舊 hold 仍須確認處置。

## 一致性規則

- **同一個交易**：批次狀態、hold、履歷、要送給 EAP 的指令（outbox）一起寫入 SQLite。
  例如 FDC hold 一個加工中的批次時，hold 與 PAUSE 指令同時成立或同時不成立，不會記了 hold 卻漏送 PAUSE。
- **outbox**：背景依序送給 EAP。同一個批次前一筆沒完成前不送下一筆（PAUSE 一定在 RESUME 之前）。
  - 成功，或機台回 HCACK 5（已經是這個狀態）：`DONE`。
  - EAP／機台暫時連不上（HTTP 502／503／504 或連線失敗）：退避重送，1 秒起每次加倍，最多 60 秒。
  - EAP 明確拒絕（例如批次已不在加工）：`FAILED`，記在履歷，不再重送。
- **去重**：EAP 事件以 `eventId`、批次訊號以 `signalId` 去重，記錄和狀態變更在同一個交易，
  重送或 MES 重啟後補收都不會重複過站或重複 hold。去重紀錄保留 7 天。
- **RabbitMQ**（`--amqp`）：`mes.eap-events`、`mes.lot-signals` 是 single active consumer 的 quorum queue；處理成功才 ack，
  資料庫錯誤等暫時性問題 nack 重送，第 5 次失敗進 `{queue}.dead`。
- **track-in 的兩個來源**：API 的 track-in 與 EAP 的 `PROCESS_STARTED` 誰先到都一樣。
  開工時批次已經有 hold（例如檢查與開工之間剛好被 hold）：馬上要求 PAUSE。
- **track-out**：`PROCESS_COMPLETED` 時前進到下一站，有 hold 也照記（加工已經做完）；下一站重新登記給 EAP（配方不同）。

## Hold 規則

- 批次訊號帶 `action: HOLD_LOT`：批次沒有同一個 `reasonCode` 的未解除 hold 時建立一筆（`refId` = `signalId`，也就是來源事件的 ID；
  source 是訊號的 `source`，例如 `FDC`）；已經有時只記履歷。同一段異常會連續好幾片 ALARM，這樣只 hold 一次；解除後再 ALARM 就是新的 hold。
  `RECORD` 只記履歷。哪些事件要送、送 `HOLD_LOT` 還是 `RECORD` 由各服務決定（[lot-signals.md](lot-signals.md#目前的來源)）。
- 不同原因各自判斷：FDC hold 還在時，良率監控的 hold 照樣建立，工程師要分別確認（壓力問題和晶圓圖上的問題不一定是同一件事）。
- 加工中的批次出現第一筆有效 hold 時要求 EAP PAUSE；最後一筆 hold 解除、且之前要求過 PAUSE 時要求 RESUME。
- 留置待查會把 hold 編號、處置人員及原因寫入 `HOLD_RETAINED` 履歷。批次、hold 和設備指令維持原狀。
  `reviewedBy` 是 1–64 字元的帳號（與批號格式相同），`comment` 是 1–1000 字元的原因。
  以同一批次的 `requestId`（UUID）重送相同處置會回 204；同 ID 換內容回 409。
- 工程師 hold（`POST /lots/{lotId}/holds`）、FDC hold、良率 hold 可以同時存在，要全部解除才會 RESUME。

## RabbitMQ RPC（派工）

用 `dispatch` 帳號，向 `fab.rpc` 發布，routing key 為 `mes.rpc`。RPC 格式見
[ADR 0001 §4.5](../docs/adr/0001-rabbitmq-message-bus.md#45--指令rpc)。

| Operation | args | result |
| --- | --- | --- |
| `lot.list` | `{state?}` | 同 `GET /lots` |
| `route.list` | `{}` | 同 `GET /routes` |
| `outbox.list` | `{status?}` | 同 `GET /outbox` |
| `lot.prepare` | `{lotId, equipmentId}` | `{equipmentId}`，在指定 EAP 登記 FOUP 與配方 |
| `lot.track-in` | `{lotId, equipmentId?}` | 同 `POST /lots/{lotId}/track-in` |

MES 的業務拒絕回錯誤碼及 `detail: {status, reason}`；EAP 拒絕時為 `eap_rejected`，
帶 `detail: {status, eap}`。

MES 用 `mes` 帳號呼叫 `eap.{equipmentId}.commands`：`lot.register` 攜帶 EAP
`POST /lots` 的內容，`process.start|pause|resume` 攜帶 `{lotId}`。
EAP 成功回 `{hcack, reason}`，失敗回錯誤碼及 `detail: {status, hcack, reason}`。
outbox 重送沿用 `mes-outbox-{id}`。


雙機台模式下，派工從 lot 的 `eligibleEquipmentIds` 選擇機台。MES 在開工前持久化選擇，若開工結果不明，
仍以同一台機台為重試目標。等候中的批次可透過 `lot.prepare` 對另一台符合資格的機台登記 FOUP。

批次 `GET /lots/{lotId}/history` 的履歷可含 `equipmentId` 與 `ppid`。成功開工與過站使用該站實際機台及配方，
分析訊號使用事件實際提供的機台。歷史資料中缺少這兩個欄位時回 `null`。

### Q-time 站間等待時限

MES 啟動時可用 `--q-time-seconds <秒數>` 啟用新批次過站後的等待上限（預設 0，停用新時窗）。
前一站 track-out 時寫入下站的 `qTimeDueAt`（UTC），批次的 `qTimeStatus` 在等待時提供
`OPEN`、`DUE_SOON`（剩餘不超過 60 秒）、`EXPIRED` 或 `RELEASED`（逾時已經人工放行）。
第一站與已有資料中未建立時窗的批次不會有 Q-time 截止。

MES 每秒巡檢，track-in 前也檢查。到限時對同一批次同一站建立一筆 `QTIME_EXPIRED` hold，回
`409 lot_on_hold`。已送出開工指令、但 MES 在截止後才收到確認時，照常記錄開工並要求 PAUSE。
解除 Q-time hold 會放行目前這一站的 Q-time，其他 hold 仍要各自解除。已寫入時窗和處置結果會跨 MES 重啟保留。
