# EAP 事件契約（RabbitMQ）

EAP 把機台的 SECS 事件（S6F11）與警報（S5F1）轉成 JSON 發布到 RabbitMQ，另外發布 EAP 自己的檢查結果
（配方、載具）與用 Stream 12 取回的晶圓圖。下游（FDC、良率分析、MES）只依這份契約訂閱，不直接碰 SECS。
所有機台、批號、片號與數值都是展示資料。

## RabbitMQ

| Exchange | Routing key | 內容 |
| --- | --- | --- |
| `fab.events` | `eap.{area}.{equipmentId}` | 一則訊息一筆 JSON 事件 |
| `fab.status` | `eap.{equipmentId}` | `ONLINE` 心跳與正常結束時的 `OFFLINE` |

- EAP 正常結束時發布 `OFFLINE`，心跳逾時視為離線。HSMS 連線另以 `CONNECTION` 表示。
- Broker 暫時斷線時，EAP 在記憶體保留最多 10000 筆未確認事件，重連補送。機台也保留 HSMS 斷線期間的事件。

## 事件格式

```json
{
  "eventId": "7f3c…",
  "epoch": "20261204T051747650Z-cbe24e9",
  "seq": 24,
  "equipmentId": "ETCH-DEMO-01",
  "kind": "MEASUREMENT",
  "equipmentTime": "2026-12-04T05:12:08.36Z",
  "receivedAt": "2026-12-04T05:12:08.371Z",
  "lotId": "LOT-0001",
  "waferId": "LOT-0001-01",
  "slot": 1,
  "location": "PM1",
  "substrateLocationState": "AT_WORK",
  "substrateProcessingState": "PROCESSED",
  "value": 30.4,
  "unit": "mTorr",
  "secs": { "stream": 6, "function": 11, "ceid": 300 }
}
```

沒有值的欄位不輸出。列舉值一律是大寫底線（`VERIFICATION_OK`、`IN_PROCESS`…）。

### 共同欄位

| 欄位 | 說明 |
| --- | --- |
| `eventId` | 每筆事件唯一，下游以此去重 |
| `epoch`、`seq` | 見下方「序號」 |
| `equipmentId`、`kind` | 機台、事件種類（見下表） |
| `equipmentTime` | 機台時間，取自報告中的 GEM Clock（SVID 1006）；EAP 自己發布的事件沒有 |
| `receivedAt` | EAP 收到訊息（或產生事件）的時間 |
| `secs` | 來源 SECS 訊息；S6F11 另帶 CEID |

### 依主題的欄位

| 欄位 | 說明 |
| --- | --- |
| `lotId`、`waferId`、`slot` | 批號、片號、在 FOUP 裡的 slot（1–25） |
| `location` | 晶圓位置：`LP1`（load port 上的 FOUP）、`TM`（機械手臂）、`PM1`／`PM2`（chamber） |
| `value`、`unit` | MEASUREMENT：chamber 壓力量測值（mTorr）；METROLOGY：蝕刻深度（nm） |
| `etchTimeS` | METROLOGY：這片實際用的蝕刻時間（秒）；process job 帶了 R2R 參數就是調整後的值，否則是配方的標稱值 |
| `alid`、`alarmText` | 警報 ID 與名稱 |
| `processState`、`ppid` | 機台製程狀態（IDLE／READY／EXECUTING／PAUSED／ALARM）、配方 |
| `connected` | CONNECTION：機台 HSMS 是否在線 |
| `carrierId`、`portId` | E87：FOUP 編號、load port 編號 |
| `slotMap` | E87：25 格的 slot 狀態（`EMPTY`、`CORRECTLY_OCCUPIED`、`DOUBLE_SLOTTED`…） |
| `carrierIdStatus`、`slotMapStatus` | E87：`NOT_READ`、`WAITING_FOR_HOST`、`VERIFICATION_OK`、`VERIFICATION_FAILED` |
| `carrierAccessStatus` | E87：`NOT_ACCESSED`、`IN_ACCESS`、`CARRIER_COMPLETE`、`CARRIER_STOPPED` |
| `portTransferState` | E87：`READY_TO_LOAD`、`TRANSFER_BLOCKED`、`READY_TO_UNLOAD`、`OUT_OF_SERVICE` |
| `substrateLocationState` | E90：`AT_SOURCE`、`AT_WORK`、`AT_DESTINATION` |
| `substrateProcessingState` | E90：`NEEDS_PROCESSING`、`IN_PROCESS`、`PROCESSED`… |
| `prJobId`、`prJobState` | E40：process job 與狀態（`QUEUED`、`SETTING_UP`、`PROCESSING`、`PAUSED`、`PROCESS_COMPLETE`…） |
| `ctrlJobId`、`ctrlJobState` | E94：control job 與狀態（`QUEUED`、`SELECTED`、`EXECUTING`、`PAUSED`、`COMPLETED`） |
| `waferMap`、`defectDies` | Stream 12：晶圓圖（每列一個字串，`1` 良品、`X` 缺陷、`.` 晶圓外）、缺陷 die 數 |
| `maintenance` | 維修紀錄，見下方 `MAINTENANCE_RECORDED` |
| `ok`、`reason` | EAP 檢查（RMS_CHECK、CARRIER_CHECK）是否通過、未通過原因 |

### 事件種類

| kind | 來源 | 主要欄位 |
| --- | --- | --- |
| `WAFER_DEPARTED`／`WAFER_ARRIVED` | S6F11 CEID 101／100 | lotId、waferId、slot、location、E90 狀態 |
| `MEASUREMENT` | S6F11 CEID 300（一片在 chamber 加工完成） | lotId、waferId、slot、location、value、unit |
| `METROLOGY` | S6F11 CEID 310（integrated metrology 量完蝕刻深度，報告 31） | lotId、waferId、slot、location、ppid、value、unit、etchTimeS |
| `SUBSTRATE_PROCESSING` | S6F11 CEID 600（E90 開始加工／加工完成） | waferId、location、substrateProcessingState |
| `PROCESS_STARTED`／`PROCESS_COMPLETED` | S6F11 CEID 200／201 | lotId、ppid |
| `PROCESS_STATE` | S6F11 CEID 400 | processState |
| `CARRIER_ID_READ` | S6F11 CEID 500（load port 讀到 FOUP ID） | carrierId、portId、carrierIdStatus |
| `SLOT_MAP_READ` | S6F11 CEID 501（掃描完 slot map） | carrierId、slotMap、slotMapStatus |
| `CARRIER_STATE` | S6F11 CEID 502 | carrierId、E87 各狀態 |
| `PORT_STATE` | S6F11 CEID 503 | portId、portTransferState、carrierId |
| `PROCESS_JOB_STATE` | S6F11 CEID 700 | prJobId、prJobState、ctrlJobId、carrierId |
| `CONTROL_JOB_STATE` | S6F11 CEID 710 | ctrlJobId、ctrlJobState |
| `WAFER_MAP_READY` | S6F11 CEID 800（晶圓放回 FOUP，檢測結果可取） | lotId、waferId、slot |
| `MAINTENANCE_RECORDED` | 展示設備 S6F11 CEID 900（RPTID 90） | maintenance |
| `ALARM_SET`／`ALARM_CLEAR` | S5F1（ALCD bit 8） | alid、alarmText |
| `HEARTBEAT` | 每次 S1F1／S1F2 成功 | — |
| `CONNECTION` | EAP 完成交握／連線中斷 | connected，上線時另帶 lotId、ppid |
| `RMS_CHECK` | EAP：開工前配方檢查（S7F19＋S7F5，SHA-256 比對 golden） | lotId、ppid、ok、reason |
| `CARRIER_CHECK` | EAP：FOUP ID／slot map 和登記的批次比對，接著送 S3F17 | carrierId、lotId、ok、reason |
| `WAFER_MAP` | EAP：用 S12F3＋S12F15 取回的晶圓圖 | lotId、waferId、location（加工 chamber）、waferMap、defectDies |

量測**超限**不是機台警報：機台只回報量測值，由下游的 FDC 判斷（結果見 [fdc-events.md](fdc-events.md)）。

## 一批的事件順序

```text
PORT_STATE TRANSFER_BLOCKED            AMHS 放上 FOUP
CARRIER_ID_READ → CARRIER_CHECK ok     EAP 比對 FOUP ID，S3F17 ProceedWithCarrier
SLOT_MAP_READ   → CARRIER_CHECK ok     EAP 比對 slot map，S3F17 ProceedWithCarrier（帶 ContentMap：每格的批號、片號）
RMS_CHECK ok                           開工前配方檢查
PROCESS_JOB_STATE QUEUED               S16F11 建立 process job（有 recipeParameters 時 PRRECIPEMETHOD=2）
CONTROL_JOB_STATE QUEUED → SELECTED → EXECUTING，PROCESS_JOB_STATE SETTING_UP → PROCESSING
PROCESS_STARTED、CARRIER_STATE IN_ACCESS
  每片：WAFER_DEPARTED LP1 → WAFER_ARRIVED TM → … PM1 → SUBSTRATE_PROCESSING IN_PROCESS
        → MEASUREMENT → METROLOGY → SUBSTRATE_PROCESSING PROCESSED → … → WAFER_ARRIVED LP1 → WAFER_MAP_READY → WAFER_MAP
PROCESS_COMPLETED、PROCESS_JOB_STATE PROCESS_COMPLETE、CONTROL_JOB_STATE COMPLETED
CARRIER_STATE CARRIER_COMPLETE、PORT_STATE READY_TO_UNLOAD → 取走 FOUP → PORT_STATE READY_TO_LOAD
```

## 序號（epoch＋seq）

- EAP 每次啟動產生新的 `epoch`，`seq` 從 1 開始、在同一個 epoch 內單調遞增。
- 取號和發布在同一個鎖裡完成：心跳、事件收訊、指令在不同執行緒，訂閱端看到的 `seq` 不會倒退。
- 建議的下游處理：
  - 已處理過的 `eventId`：忽略（重送）。
  - 同一個 epoch 內 `seq` 小於等於上一筆：忽略。
  - `seq` 跳號：記錄，事件照常套用。
  - `epoch` 改變：EAP 重新啟動過，從新的 epoch 重新計算。
- 選擇 epoch 而非持久化 seq：EAP 不需要保存磁碟狀態，下游也能明確知道 EAP 重新啟動過。

## 晶圓圖檔案

EAP 加上 `--wafer-map-dir <資料夾>` 時，每片晶圓圖另存成 `{waferId}.json`，給 defect-inspection 的 CNN 分類：

```json
{
  "waferId": "LOT-0001-01", "lotId": "LOT-0001", "equipmentId": "ETCH-DEMO-01", "chamber": "PM1",
  "rows": 26, "columns": 26,
  "bins": ["....111111....", "…"],
  "waferMap": [[0, 0, 1, 1, 2, …], …],
  "defectDies": 7,
  "mapEncoding": "WM-811K: 0 off-wafer, 1 good die, 2 defect die",
  "receivedAt": "2026-12-04T05:12:09.120Z"
}
```

`waferMap` 和 WM-811K 的編碼相同（0 晶圓外、1 良品、2 缺陷），所以用 WM-811K 訓練的模型可以直接分類。


### 設備維修紀錄

展示設備以 CEID 900 傳送已完成的維修。RPTID 90 包含 GEM Clock（SVID 1006）和 DVID 2020，
維修資料是 SECS Binary 裡的 UTF-8 JSON。EAP 解碼為 `maintenance`，使用連線設定的 `equipmentId`。

```json
{
  "recordId": "M-20261210-01",
  "workOrderId": "WO-20261210-01",
  "chamber": "PM2",
  "startedAt": "2026-12-10T09:00:00+08:00",
  "completedAt": "2026-12-10T09:30:00+08:00",
  "action": "更換聚焦環",
  "partsReplaced": "聚焦環",
  "result": "壓力校驗通過"
}
```

`recordId`、`workOrderId`、`chamber` 使用 1–64 字元的識別碼，以英數字開頭，可含點、底線和連字號。
起訖時間須含時區，EAP 轉成 UTC。`action`、`result` 為必填，`partsReplaced` 選填，各最多 1,000 字元。
同一台設備重送時沿用 `recordId`。模擬設備的 `POST /maintenance/records` 接收這份 JSON，回 202 表示已接受傳送或暫存，
可用 [MES API](mes-api.md#設備維修履歷) 確認入庫。設備尚未啟用維修回報時回 503，可用原紀錄重試。


`PROCESS_COMPLETED.particleCountsByChamber` 是各腔體的最高每片模擬粒子數。
設備以 `DVID 2021`（由腔體 ASCII 和 U4 粒子數配對的清單）附在完成事件。
MES 只採用維修工單指定腔體的粒子數。
