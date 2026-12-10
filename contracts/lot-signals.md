# 批次訊號（送給 MES 的通用格式）

任何服務要 MES hold 一批或在履歷記一筆，都送同一個格式，MES 不解析各服務自己的事件欄位。
設計理由見 [ADR 0001](../docs/adr/0001-rabbitmq-message-bus.md) 第 4.4 節。所有批號、片號與數值都是展示資料。

## 怎麼送

| 情況 | 送到哪裡 | 寄件者 |
| --- | --- | --- |
| 有 RabbitMQ（一鍵啟動預設） | exchange `mes.requests`，routing key `lot-signal.{帳號}`（例如 `lot-signal.fdc`），進 queue `mes.lot-signals` | AMQP `user_id`（broker 驗證等於連線帳號） |
| 沒有 RabbitMQ（`--rabbitmq off`，過渡用，階段 5 移除） | MQTT `fab/mes/{帳號}/lot-signal`，QoS 1 | topic 第三段（**沒有驗證**） |

Python 服務用 `services/common/fabbus.py` 的 `lot_signal(...)` 組訊息、`send_lot_signal(...)` 送出（自動選上面兩種之一）。
RabbitMQ 的 topic 權限只讓每個帳號用自己的 routing key，所以 fdc 帳號送不出 `lot-signal.yield`。

## 格式

```jsonc
{
  "signalId": "1531886c-…",          // 唯一；MES 用它去重，也是 hold 的 refId。用來源事件的 ID（例如 fdcEventId）
  "source": "FDC",                   // 來源，記在 hold 與履歷上；必須和寄件者相同（不分大小寫）
  "kind": "FDC_ALARM",               // 履歷的動作名稱
  "action": "HOLD_LOT",              // HOLD_LOT：沒有同原因的未解除 hold 就建立；RECORD：只記履歷
  "reasonCode": "FDC_OOC",           // hold 原因碼，^[A-Z][A-Z0-9_]{2,31}$，必須在 MES 的來源對應表裡
  "lotId": "LOT-0001",
  "waferId": "LOT-0001-02",          // 可省略
  "equipmentId": "ETCH-DEMO-01",     // 可省略
  "chamber": "PM1",                  // 可省略
  "summary": "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)",  // 給人看的一行，最多 500 字，由送出的服務產生
  "sourceEventId": "1531886c-…",     // 可省略：fab.events 上對應的那一筆結果
  "at": "2026-12-10T08:00:00.000Z"
}
```

AMQP 的 `message_id` 是 `signalId`、`type` 是 `kind`。

## MES 的來源對應表

`services/mes/src/Mes.Api/lot-signal-sources.json`（可用 `--signal-sources` 換檔）：帳號 → 可以用的原因碼。

```json
{ "fdc": ["FDC_OOC"], "yield": ["YIELD_PATTERN"], "r2r": ["R2R_OOS"] }
```

加一個新來源：在 `infra/rabbitmq/build_definitions.py` 加帳號與 `lot-signal.{帳號}` 的寫入權限，在這個檔加一行，**MES 程式碼不用改**。

## MES 怎麼處理

| 情況 | 處理 |
| --- | --- |
| 格式錯誤、寄件者和 `source` 不符、原因碼不在對應表、找不到批次 | 記錄（`mes.bad_message`／`mes.signal_rejected`）後 ack，不重送 |
| 同一個 `signalId` 重送 | 略過（去重紀錄保留 7 天） |
| 資料庫錯誤等暫時性問題 | nack 重送；第 5 次失敗進 `mes.lot-signals.dead`，由人處理 |
| 正常 | 依 [mes-api.md](mes-api.md) 的 hold 規則建立 hold 或記履歷 |

## 目前的來源

| 來源 | 什麼時候送 | action | 原因碼 | 摘要範例 |
| --- | --- | --- | --- | --- |
| FDC（[fdc-events.md](fdc-events.md)） | 每筆有批號的 FDC 事件 | `FDC_ALARM` 帶 `HOLD_LOT`；其他 `RECORD` | `FDC_OOC` | `PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)` |
| 良率監控（[yield-events.md](yield-events.md)） | 每筆有批號的良率事件 | 帶 `HOLD_LOT` 的 `HOLD_LOT`；其他 `RECORD` | `YIELD_PATTERN` | `PM2 Edge-Ring 3/5 wafers (LOT-0001-02,LOT-0001-04,LOT-0001-06) confidence 0.91` |
| R2R（[r2r.md](r2r.md)） | `R2R_ALARM`、`R2R_WARNING`（`R2R_UPDATE` 等不送） | 帶 `HOLD_LOT` 的 `HOLD_LOT`；其他 `RECORD` | `R2R_OOS` | `PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50` |
