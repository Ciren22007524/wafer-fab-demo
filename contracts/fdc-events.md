# FDC 事件契約（MQTT）

FDC 訂閱 EAP 的機台事件（[eap-events.md](eap-events.md)），用 SPC 管制圖判斷 chamber 量測值，
異常時發布 FDC 事件。下游（MES、良率分析）只依這份契約訂閱。所有機台、批號、片號與數值都是展示資料。

## Topic

| Topic | QoS | retained | 內容 |
| --- | --- | --- | --- |
| `fab/{area}/{equipmentId}/fdc` | 1 | 否 | FDC 事件，一則訊息一筆 JSON |
| `fab/fdc/status` | 1 | 是 | `{"state":"ONLINE"｜"OFFLINE","service":"fdc","at":"…"}`，異常斷線時由 Last Will 代發 `OFFLINE` |

`{area}`、`{equipmentId}` 和來源事件的 topic 相同，例如 `fab/etch/ETCH-DEMO-01/events` 的判斷結果發布到
`fab/etch/ETCH-DEMO-01/fdc`。訂閱全廠的 FDC 結果用 `fab/+/+/fdc`。

> MES 不訂閱這個 topic：要 hold 或記履歷時服務另外送一筆[批次訊號](lot-signals.md)（RabbitMQ 搬遷階段 3）。
> 有 RabbitMQ 時事件也發到 `fab.events`（routing key `fdc.{area}.{equipmentId}`）。

## 事件格式

```json
{
  "fdcEventId": "1531886c-…",
  "kind": "FDC_ALARM",
  "severity": "ALARM",
  "detectedAt": "2026-12-05T14:08:03.344Z",
  "equipmentId": "ETCH-DEMO-01",
  "chamber": "PM1",
  "ppid": "ET-DEMO-A",
  "lotId": "SIM-AUTO-0003",
  "waferId": "SIM-AUTO-0003-15",
  "slot": 15,
  "parameter": "chamberPressure",
  "value": 30.71,
  "unit": "mTorr",
  "rules": [
    { "rule": "BEYOND_3_SIGMA", "description": "1 點超出 3σ 管制界限" },
    { "rule": "FOUR_OF_FIVE_BEYOND_1_SIGMA", "description": "連續 5 點中有 4 點在同一側 1σ 外" }
  ],
  "limits": { "center": 30.4207, "sigma": 0.0925, "ucl": 30.6982, "lcl": 30.1432 },
  "action": "HOLD_LOT",
  "source": { "eventId": "b65d2708-…", "epoch": "20261205T140736390Z-a3270de", "seq": 867, "equipmentTime": "2026-12-05T14:08:03.34Z" }
}
```

沒有值的欄位不輸出（例如 `action`）。

| 欄位 | 說明 |
| --- | --- |
| `fdcEventId` | 每筆唯一，下游以此去重 |
| `kind`、`severity` | `FDC_ALARM`／`ALARM`：超出 3σ；`FDC_WARNING`／`WARNING`：其他判異規則，製程開始偏移 |
| `equipmentId`、`chamber`、`ppid`、`parameter` | 管制圖的鍵：每個「機台 × chamber × 配方 × 參數」一張圖。`ppid` 來自同一批的 `PROCESS_STARTED` |
| `lotId`、`waferId`、`slot`、`value`、`unit` | 觸發的那一片與量測值 |
| `rules` | 這一點觸發的所有規則（見下表） |
| `limits` | 判斷用的中心線、σ 與 3σ 管制界限 |
| `action` | `HOLD_LOT`：要求 MES hold 這一批。每筆 ALARM 都帶；同一段異常不重複 hold 由 MES 判斷（批次已有未解除的 FDC hold 時只記履歷，見 [mes-api.md](mes-api.md)） |
| `source` | 觸發的 EAP 事件，可回頭對照 |

## 判異規則（Western Electric）

| rule | 嚴重度 | 條件 |
| --- | --- | --- |
| `BEYOND_3_SIGMA` | ALARM | 1 點超出 3σ |
| `TWO_OF_THREE_BEYOND_2_SIGMA` | WARNING | 連續 3 點中有 2 點在同一側 2σ 外 |
| `FOUR_OF_FIVE_BEYOND_1_SIGMA` | WARNING | 連續 5 點中有 4 點在同一側 1σ 外 |
| `EIGHT_ON_ONE_SIDE` | WARNING | 連續 8 點在中心線同一側 |
| `SIX_TRENDING` | WARNING | 連續 6 點持續上升或下降 |

只回報「以這一點為結尾」的違規；偏移持續時，之後每一點都會再發一次。

## 管制界限

- 每張管制圖的前 N 筆量測（`--baseline`，預設 30）是 Phase I，只收集不判斷，之後界限固定。
- 先用中位數與 MAD 排除明顯的異常點，再用平均與標準差算界限，Phase I 混進少數異常點也不會把界限拉寬。
  要排除的點超過 20% 時不排除（點數少時 MAD 可能估得太小，把正常點也排掉）。
- FDC 重新啟動後管制圖從頭建立（界限不持久化）。

## 收訊

- 訂閱 `fab/+/+/events`，固定 client id、`clean_session=False`：FDC 停機期間 broker 會保留 QoS 1 事件，重連後補收。
- 依 [eap-events.md](eap-events.md) 的建議丟掉重複的 `eventId` 與同一個 epoch 內倒退的 `seq`。
