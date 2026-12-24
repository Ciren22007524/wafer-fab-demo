# R2R 契約（HTTP 與 RabbitMQ）

R2R 服務（`services/r2r/r2r_service.py`）訂閱 EAP 的 `METROLOGY` 事件（[eap-events.md](eap-events.md)），
用 EWMA 估計每個「機台 × chamber × 配方」的偏差。MES track-in 前用 HTTP 問下一批的配方參數，
超出規格時發布帶 `HOLD_LOT` 的事件給 MES。所有機台、批號、片號與數值都是展示資料。

```text
機台 ──METROLOGY（深度、實際蝕刻時間）──▶ EAP ──RabbitMQ──▶ R2R（EWMA 更新）
MES track-in ──POST /recommendations──▶ R2R ──{PM1.EtchTimeS, PM2.EtchTimeS}──▶ MES
MES ──POST /lots（recipeParameters）──▶ EAP ──S16F11 PRRECIPEMETHOD=2──▶ 機台
R2R ──R2R_ALARM（HOLD_LOT）的批次訊號（lot-signals.md）──▶ MES：R2R_OOS hold → EAP PAUSE
```

## HTTP

預設綁 `127.0.0.1:8087`。除 `/health` 外都要 `Authorization: Bearer {R2R_SERVICE_TOKEN}`（至少 32 字元）。

### `POST /recommendations`

MES track-in 前呼叫。

```json
{ "lotId": "LOT-1002", "equipmentId": "ETCH-DEMO-01", "ppid": "ET-DEMO-A", "operation": "1100-MAIN-ETCH", "waferCount": 25 }
```

```json
{
  "recommendationId": "r2r-3f2c9a1b7d04",
  "lotId": "LOT-1002", "equipmentId": "ETCH-DEMO-01", "ppid": "ET-DEMO-A", "operation": "1100-MAIN-ETCH",
  "parameters": { "PM1.EtchTimeS": 50.437, "PM2.EtchTimeS": 50.912 },
  "threads": [
    { "chamber": "PM1", "etchTimeS": 50.437, "bias": -4.37, "n": 13, "saturated": false },
    { "chamber": "PM2", "etchTimeS": 50.912, "bias": -9.12, "n": 12, "saturated": false }
  ]
}
```

- 配方不受控（例如過蝕刻 `ET-DEMO-B`）或機台不認得時，`parameters` 為空物件，MES 不帶參數。
- `saturated`：理想值超出調整範圍，回傳的是邊界值；同時發布 `R2R_WARNING`。
- MES 的處理：R2R 沒回應（連不上、逾時 5 秒、非 2xx）時照常開工、用配方的標稱值，履歷記 `R2R_UNAVAILABLE`；
  有參數時履歷記 `R2R_SETTINGS`（`refId` = `recommendationId`）。見 [mes-api.md](mes-api.md)。

### `GET /threads`

每個控制器的狀態：`equipment_id`、`chamber`、`ppid`、`bias`、`count`、`last_value`、`last_input`、
`nextEtchTimeS`、`saturated`、`reset_at`、`config`（目標、規格、標稱值、增益、權重、調整範圍）。

### `POST /threads/reset`

```json
{ "equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "ppid": "ET-DEMO-A", "reason": "PM clean" }
```

`ppid` 省略時重設這個 chamber 的所有受控配方。偏差回到初始值（下一批用標稱蝕刻時間），回傳 `{"reset": ["ETCH-DEMO-01/PM1/ET-DEMO-A"]}`。
PM 清潔、換零件之後要呼叫，不然控制器會用舊的偏差補償已經不存在的問題。

### `GET /health`

`{"service":"r2r","amqp":true,"rpc":true,"metrology":100,"ignored":100,"rejected":0,"alarms":0,"recommendations":4}`

## RabbitMQ 事件

從 queue `r2r.eap-events` 收機台量測，R2R 結果發布到 `fab.events` 的 `r2r.{area}.{equipmentId}`。
心跳發布到 `fab.status` 的 `r2r`，需要 MES 處理的資料另外發布為[批次訊號](lot-signals.md)。

### 事件格式

```json
{
  "r2rEventId": "51268fc4-…",
  "kind": "R2R_ALARM",
  "severity": "ALARM",
  "detectedAt": "2026-12-06T00:40:17.058Z",
  "equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "ppid": "ET-DEMO-A",
  "lotId": "LOT-1005", "waferId": "LOT-1005-01", "slot": 1,
  "parameter": "etchDepth", "value": 463.7, "unit": "nm", "etchTimeS": 51.603,
  "spec": { "lsl": 480, "target": 500, "usl": 520 },
  "reason": "etch depth below spec",
  "nextEtchTimeS": 54.0, "saturated": true,
  "action": "HOLD_LOT",
  "source": { "eventId": "795213be-…", "epoch": "20261206T003439211Z-c5270c0", "seq": 3191 }
}
```

| kind | 何時 | 主要欄位 |
| --- | --- | --- |
| `R2R_UPDATE` | 每量到一片（受控配方） | `value`、`etchTimeS`、`bias`、`openLoopValue`、`nextEtchTimeS`、`saturated`、`n` |
| `R2R_ALARM` | 深度超出規格 | 同上加 `reason`；**同一批、同一個 chamber 的第一片**才帶 `action: HOLD_LOT` |
| `R2R_WARNING` | 建議值碰到調整範圍（track-in 時），或量測不合理（目標 ±50% 外，不更新控制器） | `reason`；不帶 `action` |
| `R2R_RECOMMENDATION` | 每次 `POST /recommendations`（受控配方） | `parameters`、`threads`；`r2rEventId` = `recommendationId` |
| `R2R_RESET` | 每次重設 | `reason`、`nextEtchTimeS` |

- `openLoopValue`：同一片如果用標稱蝕刻時間會是多深，`value − 增益 × (實際時間 − 標稱時間)`。用模型增益換算，是估計不是量測。
- 只 hold 一次的原因：同一批這一段用同一組蝕刻時間在跑，第一片超規，後面幾片幾乎一定也超規。
  每片都要求 hold 的話，工程師解除之後下一片又停機。後面的片仍發 `R2R_ALARM`（MES 記在履歷）。
- MES 只收 `R2R_ALARM` 與 `R2R_WARNING`：`HOLD_LOT` → `R2R_OOS` hold（批次已有未解除的 `R2R_OOS` 時只記履歷），其他只記履歷。

## 控制器

模型 `深度 = 增益 × 蝕刻時間 + 偏差`，只估偏差（EWMA，λ = 0.3，每片更新一次）。下一批的蝕刻時間 =（目標 − 偏差）/ 增益，
限制在調整範圍內。展示設定：

| 配方 | 目標 | 規格 | 標稱時間 | 增益 | 調整範圍 |
| --- | --- | --- | --- | --- | --- |
| `ET-DEMO-A`（主蝕刻） | 500 nm | 480–520 nm | 50 s | 10 nm/s | 46–54 s（±8%） |
| `ET-DEMO-B`（過蝕刻） | 不受控 | | | | |

調整範圍比機台接受的 ±10% 窄（機台在 S16F11 檢查，超出就拒絕 process job）。
控制器狀態存在 `--state` 檔（JSON），重新啟動後接著用。

## RabbitMQ RPC

`r2r.rpc` 只接受 `mes` 和 `dispatch`。向 `fab.rpc` 發布時 routing key 為 `r2r.rpc`。

- `recommendation.get` 與 `POST /recommendations` 共用 args 與結果。MES 最多等 5 秒，失敗時沿用配方標稱值。
- `thread.reset` 與 `POST /threads/reset` 共用 args 與結果。派工在 PM 清潔後呼叫。

### 逐片調整（R2R → EAP）

配方設定 `per_wafer` 時（`BOSCH-DSIE`），每量完一片就呼叫 `eap.{equipmentId}.commands` 的 `process.adjust-etch-time`，
只有 `r2r` 帳號可以呼叫：

```json
{ "lotId": "BOSCH-L03", "parameters": { "PM1.EtchTimeS": 604.8 } }
```

EAP 送 S2F41 `ADJUST_ETCH_TIME`（自訂指令），從還沒開始的下一片生效，範圍是配方的 ±10%。
沒有下一片時機台回 HCACK 2，R2R 不當成錯誤；其他失敗發 `R2R_WARNING`，下一片沿用目前的時間。每批從標稱時間重新開始。
