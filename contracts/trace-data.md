# 感測訊號契約（SECS Trace 與 RabbitMQ）

EAP 以 `--trace` 啟動時收集機台的感測訊號，送到 RabbitMQ 的 `fab.trace`（topic），routing key `eap.{area}.{equipmentId}`。
FDC 從 queue `fdc.trace` 收；只有 `eap` 帳號能發布。FDC 停機時最多保留最近 2 萬則（約 150 片），超過就丟最舊的。

## 機台 ⇄ EAP

| 訊息 | 內容 |
| --- | --- |
| S1F11 → S1F12 | EAP 問有哪些感測訊號，得到 SVID（3001 起）與名稱 |
| S2F23 → S2F24 | `<L TRID DSPER TOTSMP REPGSZ <L SVID...>>`：每 0.2 秒取樣（`00000020`），25 點一組 |
| S6F1 → S6F2 | `<L TRID SMPLN STIME <L SV...>>`：每點依序是批號、片號、經過秒數、各感測值 |

模擬機台只在晶圓加工時取樣，週期以製程時間計算，和重播倍率無關。一則 S6F1 只含一片的資料。
HSMS 斷線期間的訊號不補送，FDC 會看到缺點。

## TRACE

```json
{
  "traceId": "6b0c…", "epoch": "20261224T034400123Z-1a2b3c4", "seq": 41, "kind": "TRACE",
  "equipmentId": "ETCH-DEMO-01", "lotId": "BOSCH-L03", "waferId": "BOSCH-L03-02",
  "receivedAt": "2026-12-24T03:44:57.357Z", "periodS": 0.2,
  "sensors": ["Pressure", "SourceRFLoadPower"],
  "t": [0.0, 0.2], "values": [[0.0012, 0.0], [0.0013, 0.0]]
}
```

`t` 是這片從紀錄開始經過的秒數；`values` 每個取樣點一列，欄位順序同 `sensors`。`seq` 在同一個 `epoch` 內遞增，和 `fab.events` 的序號分開。

## TRACE_END

晶圓加工完成（E90 `PROCESSED`）後送一則，一定排在這片所有 `TRACE` 之後：

```json
{ "traceId": "…", "epoch": "…", "seq": 172, "kind": "TRACE_END", "equipmentId": "ETCH-DEMO-01", "receivedAt": "…",
  "lotId": "BOSCH-L03", "waferId": "BOSCH-L03-02", "chamber": "PM1", "slot": 2, "ppid": "BOSCH-DSIE" }
```

## FDC 的判斷

每片一筆，發到 `fab.events`（格式同 [fdc-events.md](fdc-events.md)）：

| kind | 條件 | 給 MES |
| --- | --- | --- |
| `FDC_WAFER` | 所有特徵在 3σ 內 | 不送 |
| `FDC_WARNING` | 超過 3σ；或缺的取樣點超過 2%、找不到主蝕刻（`parameter` 是 `trace`） | 只記履歷 |
| `FDC_ALARM` | 超過 4σ，或主蝕刻前的點火次數和基準不同 | `HOLD_LOT` |

`samples` 記錄收到與缺少的點數，`parameters` 列出每個特徵的值與偏離的 σ。
