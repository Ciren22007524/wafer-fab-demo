# 派工契約（HTTP 與 RabbitMQ）

派工服務（`services/dispatch/dispatch_service.py`）讀 MES 的等待批次（[mes-api.md](mes-api.md) 的 `priority`、`dueAt`、`waitingSince`），
機台空出來時依規則挑一批：模擬機台的控制介面代替 AMHS 放上 FOUP，EAP 比對後呼叫 MES track-in。
每做 N 批排一次 PM（chamber 清潔、R2R 重設，見 [r2r.md](r2r.md)）。所有批號與數值都是展示資料。

## HTTP

預設綁 `127.0.0.1:8088`。除 `/health` 外都要 `Authorization: Bearer {DISPATCH_SERVICE_TOKEN}`（至少 32 字元）。

| 方法 | 路徑 | 內容 |
| --- | --- | --- |
| GET | `/health` | `{service, amqp, lastError, enabled, rule, pmEvery, pmSeconds, sincePm, inPm, pmRemainingSeconds, stepSeconds, dispatched, failed, pms}` |
| GET | `/config` | 目前設定（同上，不含計數） |
| POST | `/config` | `{enabled?, rule?, pmEvery?, pmSeconds?}`，只改有給的欄位；回傳新設定，發布 `CONFIG_CHANGED`。錯誤 400 `invalid_config` |
| GET | `/queue` | 設定加上 `queue`：這台機台的等待批次。MES 連不上回 502 `mes_unavailable` |
| GET | `/decisions` | 最近 50 筆派工事件（新的在前） |

`queue` 每筆：

```json
{ "rank": 1, "lotId": "LOT-1007", "operation": "1100-MAIN-ETCH", "priority": 3,
  "dueAt": "2026-12-06T03:36:17.000Z", "waitingSince": "2026-12-06T03:16:17.512Z",
  "criticalRatio": 46.69, "reason": "CR 46.69、已等 0.4 分" }
```

可以派的依規則排序（`rank` 從 1 起）；hold 中、派工失敗冷卻中的排在後面，`rank` 為 `null`，`reason` 是不能派的原因。

規則：`FIFO`（在這一站等最久的先做）、`PRIORITY`（優先順序 1 最先，同順序 FIFO）、
`CR`（預設：急件先，其餘依 critical ratio =（交期 − 現在）÷ 剩餘加工時間，越小越先；沒有交期的排最後）。

## RabbitMQ 事件

事件發布到 `fab.events`，routing key 為 `dispatch.{area}.{equipmentId}`；服務心跳發布到 `fab.status` 的 `dispatch`。

```json
{
  "dispatchEventId": "3b0e…",
  "kind": "DISPATCHED",
  "at": "2026-12-06T03:16:43.204Z",
  "equipmentId": "ETCH-DEMO-01",
  "rule": "CR",
  "reason": "CR 46.69、已等 0.4 分",
  "lotId": "LOT-1007", "operation": "1100-MAIN-ETCH", "priority": 3, "dueAt": "2026-12-06T03:36:17.000Z",
  "queue": [ { "rank": 1, "lotId": "LOT-1007", "…": "…" } ]
}
```

| kind | 何時 | 欄位 |
| --- | --- | --- |
| `DISPATCHED` | 批次已送上機台並 track-in | `lotId`、`operation`、`priority`、`dueAt`、`reason`（為什麼是它）、`queue`（當時排隊的前 5 名） |
| `DISPATCH_FAILED` | 放 FOUP、EAP 比對或 track-in 失敗；這批 60 秒內不再派 | 同上，`reason` 是錯誤 |
| `PM_STARTED` | 做滿 N 批、機台空出來 | `reason` |
| `PM_COMPLETED` | PM 時間到，恢復派工 | `reason` |
| `CONFIG_CHANGED` | `POST /config` | `reason`（新設定的說明） |

`dispatchEventId` 每筆唯一，訂閱端以此去重。派工事件只是紀錄：批次狀態以 MES 為準（track-in 由 MES 記履歷）。

## RabbitMQ 模式

派工用 `dispatch` 帳號，呼叫 [MES RPC](mes-api.md#rabbitmq-rpc派工) 的
`lot.list`、`route.list`、`outbox.list`、`lot.track-in`，以及 [R2R RPC](r2r.md#rabbitmq-rpc)
的 `thread.reset`。模擬機台的 FOUP 搬運與清潔仍用 HTTP。


雙機台模式：`/config`、`/queue`、`/health` 增加 `tools`，每筆含 `equipmentId`、`state` 及該台的 PM 設定與倒數。
`lot.prepare` 先在目標 EAP 登記批次，再搬入 FOUP。雙機台的 `lot.track-in` 帶 `equipmentId`；
批次的 `eligibleEquipmentIds` 由 MES 提供。單台無法連線時發布 `TOOL_UNAVAILABLE`，另一台可繼續判斷。

啟用 APS 影子且使用 CR 時，派工事件可帶 `apsShadow: {suggestedLotId, different, solveMs, status}`。
`lotId` 仍是 CR 實際選中的批次。若影子端無法計算，以 `status` 標示。

### 依批號查派工紀錄

`GET /decisions?lotId=LOT-1001` 回傳該批的決策，最新在前。啟用 `--log` 時讀取已落地的
完整 JSONL；沒有 JSONL 時查記憶體的最近事件。無紀錄回空陣列。

雙機台的派工事件可帶 `peerTools: [{equipmentId, inPm}]`，表示選批時其他機台是否仍在 PM。

### Q-time 排序

若 MES 提供站間截止時間，`/queue` 會回傳 `qTimeDueAt`、`qTimeStatus`、
`qTimeRemainingSeconds`。快到限的批次先依截止時間排序，同時間沿用目前派工規則。
逾時批次的 `rank` 為 `null`，MES 會建立 hold。工程師放行後，該批在同一站恢復一般排序。
