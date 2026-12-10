# 良率事件契約（MQTT）

良率監控服務（`services/analytics/yield_service.py`）訂閱 EAP 的 `WAFER_MAP` 事件（[eap-events.md](eap-events.md)），
用 CNN 分類晶圓圖，同一個 chamber 連續出現同一種缺陷形狀時發布良率事件。下游（MES）只依這份契約訂閱。
所有機台、批號、片號與數值都是展示資料。

## Topic

| Topic | QoS | retained | 內容 |
| --- | --- | --- | --- |
| `fab/{area}/{equipmentId}/yield` | 1 | 否 | 良率事件，一則訊息一筆 JSON |
| `fab/yield/status` | 1 | 是 | `{"state":"ONLINE"｜"OFFLINE","service":"yield","at":"…"}`，異常斷線時由 Last Will 代發 `OFFLINE` |

`{area}`、`{equipmentId}` 和來源事件的 topic 相同，例如 `fab/etch/ETCH-DEMO-01/events` 的判斷結果發布到
`fab/etch/ETCH-DEMO-01/yield`。訂閱全廠的良率事件用 `fab/+/+/yield`。

> MES 不訂閱這個 topic：要 hold 或記履歷時服務另外送一筆[批次訊號](lot-signals.md)（RabbitMQ 搬遷階段 3）。
> 有 RabbitMQ 時事件也發到 `fab.events`（routing key `yield.{area}.{equipmentId}`）。

## 事件格式

```json
{
  "yieldEventId": "21b1edb5-…",
  "kind": "YIELD_ALARM",
  "severity": "ALARM",
  "detectedAt": "2026-12-05T15:15:52.428Z",
  "equipmentId": "ETCH-DEMO-01",
  "chamber": "PM2",
  "lotId": "LOT-0201",
  "waferId": "LOT-0201-22",
  "pattern": "Edge-Ring",
  "confidence": 0.945,
  "defectDies": 152,
  "window": { "size": 5, "seen": 5, "hits": 3, "minHits": 3, "wafers": ["LOT-0201-18", "LOT-0201-20", "LOT-0201-22"] },
  "action": "HOLD_LOT",
  "source": { "eventId": "361e3e34-…", "epoch": "20261205T151512459Z-671fa2f", "seq": 323 }
}
```

| 欄位 | 說明 |
| --- | --- |
| `yieldEventId` | 每筆唯一，下游以此去重 |
| `kind`、`severity` | 目前只有 `YIELD_ALARM`／`ALARM` |
| `equipmentId`、`chamber` | 判斷的單位：每個「機台 × chamber」各自記最近幾片 |
| `lotId`、`waferId`、`defectDies` | 觸發的那一片（window 裡最新的一片） |
| `pattern`、`confidence` | CNN 判斷的缺陷形狀（WM-811K 的 9 類之一，`none` 不會觸發）與信心 |
| `window` | 最近 `size` 片（目前收到 `seen` 片）裡有 `hits` 片是這個形狀，門檻 `minHits`；`wafers` 是這幾片的片號 |
| `action` | `HOLD_LOT`：要求 MES hold 這一批。有批號時每筆 ALARM 都帶；同一段異常不重複 hold 由 MES 判斷（見 [mes-api.md](mes-api.md)） |
| `source` | 觸發的 `WAFER_MAP` 事件，可回頭對照 |

## 判斷規則

- 每片晶圓圖用 defect-inspection 的 CNN 分類；信心低於 `--min-confidence`（預設 0.6）的當成 `none`。
- 每個「機台 × chamber」記最近 `--window`（預設 5）片；這一片的形狀不是 `none`，而且同形狀在 window 裡有
  `--min-hits`（預設 3）片以上，就發一筆 `YIELD_ALARM`。異常持續時之後每片同形狀都會再發。
- window 跨批次：chamber 的問題不會因為換批就消失。
- 服務重新啟動後 window 從頭開始（不持久化）。

## 收訊

- 訂閱 `fab/+/+/events`，固定 client id、`clean_session=False`：服務停機期間 broker 會保留 QoS 1 事件，重連後補收。
- 依 [eap-events.md](eap-events.md) 的建議丟掉重複的 `eventId` 與同一個 epoch 內倒退的 `seq`。
- 加 `--log` 時，每片的分類結果（`WAFER_CLASSIFIED`，不發布到 MQTT）與每筆 `YIELD_ALARM` 另外附加到 JSONL 檔。
