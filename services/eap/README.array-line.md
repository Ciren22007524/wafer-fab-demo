# EAP 與模擬機台（C# ／ HSMS ／ SECS-II）

本目錄是產線的機台通訊層：

- `Equipment.Simulator`：模擬曝光機 `ARRAY-DEMO-01`，HSMS **Passive**（預設 `0.0.0.0:5000`、DeviceId 0）。
- `Eap.Host`：EAP，HSMS **Active**，連線到機台、建立 GEM 通訊、要求 Online、讀取狀態變數、下載事件報告並維持心跳；
  把機台的 S6F11 事件與 S5F1 警報轉成 JSON 發布到 MQTT（格式見 [EAP 事件契約](../../contracts/eap-events.md)）。
- `Eap.Contracts`：兩端共用的 SVID／狀態常數與結構化 SML 日誌。

使用 .NET 10（LTS）、[secs4net](https://github.com/mkjeff/secs4net) 3.1.0（MIT）與 MQTTnet 5.2。所有機台名稱與數值都是展示資料。

分工：機台只做機台會做的事（片子移動、sensor、量測、自己的警報）；EAP 負責通訊與翻譯，不做 FDC 判斷；
量測是否超限由 monitor 的 FDC 規則決定。

## 執行

需求：.NET 10 SDK。兩個終端機分別執行：

```sh
cd services/eap
dotnet run --project src/Equipment.Simulator -- --port 5000
```

```sh
cd services/eap
dotnet run --project src/Eap.Host -- --host 127.0.0.1 --port 5000
```

EAP 日誌（一行一筆 JSON）會依序出現 S1F13／S1F14、S1F17／S1F18、S1F3／S1F4，之後每 2 秒一組 S1F1／S1F2。
停掉模擬機台，EAP 會記錄斷線並以 1、2、4… 秒（上限 30 秒）重試；機台重新啟動後自動重新交握。

可調整參數：`--heartbeat-seconds`、`--reconnect-max-seconds`；機台端 `--bind`。

### 事件與 MQTT

```sh
mosquitto -p 1883                                                            # 任一 MQTT broker
dotnet run --project src/Equipment.Simulator -- --port 5000 --auto-run       # 自動一批接一批流片
dotnet run --project src/Eap.Host -- --port 5000 --mqtt 127.0.0.1:1883
```

`--auto-run` 讓機台在 EAP 完成事件設定後自動開始展示批次；正式流程由 monitor 經 EAP 送 S2F41 START。
不指定 `--mqtt` 時，事件只寫進 EAP 日誌（`eap.event`）。monitor 端以
`EQUIPMENT_SOURCE=eap MQTT_BROKER=127.0.0.1:1883` 啟動即訂閱同一個 broker。

### 指令與 RMS

```sh
export EAP_SERVICE_TOKEN=$(python3 -c 'import secrets; print(secrets.token_urlsafe(36))')
dotnet run --project src/Eap.Host -- --port 5000 --mqtt 127.0.0.1:1883   # 指令 HTTP 在 127.0.0.1:8085
```

| EAP HTTP（Bearer `EAP_SERVICE_TOKEN`） | SECS | 說明 |
| --- | --- | --- |
| `POST /lots` {lotId, waferIds, ppid} | — | 只記錄批次，實際動作在 START 時送出 |
| `POST /commands/start` {lotId} | S7F19 → S7F5 → S2F41 START | 先做 RMS 檢查，通過才開工 |
| `POST /commands/pause`／`/commands/resume` | S2F41 PAUSE／RESUME | |
| `GET /health` | — | 不需 token |

回應：成功 200；機台拒絕 409 `{error:"equipment_rejected", hcack, reason}`；RMS 未通過 409 `{error:"rms_failed", reason}`；
未登記批次 404；機台未連線 503；token 錯誤 401。指令 HTTP 用 8085，避開 SSO 測試頁的 8083。

**RMS**：EAP 保存每個配方的 golden SHA-256（`Eap.Host/Commands.cs`）。START 前 S7F19 確認機台有該 PPID，
S7F5 下載內容計算 SHA-256 比對；不通過就不送 START，並發布 `RMS_CHECK`（ok=false）事件，monitor 產生 `RECIPE_MISMATCH` 並要求 hold。

**展示用故障注入**（真實機台與 EAP 都不會有此介面）：機台的 `POST 127.0.0.1:8084/faults {"type": …}`，
`jam`、`measurement`（S04 回報 38.0）、`disconnect`（斷開 HSMS 並 15 秒內不接受連線）、`recipe-tamper`、`clear`；`GET /state` 查看機台狀態。
eap 模式下，監控畫面的故障按鈕會轉送到這裡。

### Docker

`Dockerfile.equipment`、`Dockerfile.eap`（.NET 10 SDK 建置、ASP.NET runtime 執行、非 root）。
根目錄的 `compose.demo.yaml` 以這兩個映像加上 mosquitto 組成整套展示；HSMS、MQTT、EAP 指令與故障注入都只在 compose 內部網路，
只有監控畫面發布到主機的 127.0.0.1:8082。

## 測試

```sh
cd services/eap
dotnet test
```

| 測試 | 內容 |
| --- | --- |
| `LineRunParityTests` | C# 片子移動規則與 `simulator/equipment.py` 逐 tick 對照（正常、卡片、卡片後解除） |
| `EquipmentHandlerTests` | S1F3 全部／指定 SVID、未知 SVID 回零長度、S1F17 重複要求、未建立通訊回 SxF0、S9F3／S9F5 的 MHEAD |
| `HsmsIntegrationTests` | 同一 process 內起真實 TCP 的 Passive／Active：完整交握與心跳、未知訊息收到 S9F5／S9F3、機台重啟後自動重連並重新交握、指數退避、T3 逾時 |
| `EventReportTests` | S2F33／F35／F37 設定與 E5 錯誤碼、停用事件不送、S5F3／F5、一批完整事件序列、量測故障不觸發警報、卡片警報設定與解除、EAP 轉換與格式檢查 |
| `HostCommandTests` | S2F41 狀態機與 HCACK、START 參數錯誤的 CPACK、未知配方、ALARM 中拒絕 START、golden checksum |
| `CommandIntegrationTests` | 真實 HSMS＋HTTP：RMS 通過後開工、重複 START 回 5、配方遭改或不存在時擋下、ALARM 中 START 回 2、斷線 503、斷線期間事件 spool 補送、token 驗證 |
| `MqttIntegrationTests` | 機台 ⇄ HSMS ⇄ EAP → MQTT broker（in-process）→ 訂閱端：事件順序、epoch／seq、retained status、警報、正常結束的 OFFLINE |

對照資料由 Python 產生；修改 `equipment.py` 後執行 `python3 scripts/export_equipment_trace.py` 更新，
CI 以 `--check` 確認兩邊一致。

## 狀態變數（SVID）

| SVID | 名稱 | 格式 | 值 |
| --- | --- | --- | --- |
| 1001 | ControlState | U1 | 1 = EQUIPMENT OFF-LINE、5 = ON-LINE REMOTE（GEM 編號） |
| 1002 | ProcessState | U1 | 0 IDLE、1 READY、2 EXECUTING、3 PAUSED、4 ALARM（本專案定義） |
| 1003 | CurrentPPID | A | 目前配方名稱 |
| 1004 | StageTemperature | F4 | 展示用載台溫度（°C） |
| 1005 | LotId | A | 目前批號 |

## 事件與警報 ID

| CEID | 事件 | 報告（RPTID → VID） |
| --- | --- | --- |
| 100 | WaferArrived（sensor ON） | 10 → Clock、LotId、WaferId、SensorId |
| 101 | WaferDeparted（sensor OFF） | 10 |
| 200 | ProcessStarted | 20 → Clock、LotId、CurrentPPID |
| 201 | ProcessCompleted（三片出料） | 21 → Clock、LotId |
| 300 | MeasurementCollected（片子到 S04） | 30 → Clock、LotId、WaferId、Value、Unit |
| 400 | ProcessStateChanged | 40 → Clock、ProcessState |

事件資料變數：2001 WaferId（A）、2002 SensorId（A）、2003 MeasurementValue（F4）、2004 MeasurementUnit（A）；
狀態變數另有 1006 Clock（A，`YYYYMMDDhhmmsscc`）。報告與連結由 EAP 在 `Eap.Host/EventReports.cs` 定義並於連線後下載，
機台端只認得 VID 與 CEID。

| ALID | 名稱 | 觸發 |
| --- | --- | --- |
| 1 | WAFER_JAM | 片子卡在 S03 不動（展示故障 jam），解除後送 clear |
| 2 | STAGE_TEMP_SENSOR_FAIL | 已定義，目前不觸發 |

## 訊息

| 訊息 | 方向 | 用途 | 機台回應 |
| --- | --- | --- | --- |
| S1F13／S1F14 | EAP → 機台 | 建立 GEM 通訊 | COMMACK=0，附 MDLN、SOFTREV |
| S1F17／S1F18 | EAP → 機台 | 要求 Online（Remote） | ONLACK=0；已 Online 時為 2 |
| S1F3／S1F4 | EAP → 機台 | 讀取狀態變數 | 空清單回全部 SVID；未知 SVID 回零長度項目 |
| S1F1／S1F2 | EAP → 機台 | 應用層心跳 | MDLN、SOFTREV |
| S2F33／S2F34 | EAP → 機台 | 定義報告（空清單＝刪除全部） | DRACK：0 接受、2 格式錯誤、3 RPTID 已定義、4 VID 不存在 |
| S2F35／S2F36 | EAP → 機台 | 連結事件與報告 | LRACK：0 接受、3 已連結、4 CEID 不存在、5 RPTID 未定義 |
| S2F37／S2F38 | EAP → 機台 | 啟用／停用事件（空清單＝全部） | ERACK：0 接受、1 CEID 不存在 |
| S5F3／S5F4 | EAP → 機台 | 啟用／停用警報回報 | ACKC5=0 |
| S5F5／S5F6 | EAP → 機台 | 列出警報與目前狀態 | 每筆 ALCD、ALID、ALTX |
| S6F11／S6F12 | 機台 → EAP | 事件報告 | EAP 回 ACKC6=0；格式不符回 1 |
| S5F1／S5F2 | 機台 → EAP | 警報發生／解除（ALCD bit 8） | EAP 回 ACKC5=0 |
| S2F41／S2F42 | EAP → 機台 | 遠端指令 START（LOTID、PPID、WAFERIDS）、PAUSE、RESUME | HCACK 與每個錯誤參數的 CPACK |
| S7F19／S7F20 | EAP → 機台 | 列出機台上的配方 | PPID 清單 |
| S7F5／S7F6 | EAP → 機台 | 下載配方內容 | `<L PPID PPBODY>`；不存在回零長度清單 |
| SxF0 | 機台 → EAP | 尚未 S1F13 就送其他訊息 | 中止該交易 |
| S9F3／S9F5 | 機台 → EAP | 不支援的 stream／function | 帶回原訊息 10 bytes 標頭（MHEAD） |

SML 範例（取自 EAP 日誌）：

```text
EstablishCommunicationsRequest:'S1F13'W
    <L [0]
    >
.
'S1F14'
    <L [2]
        <B [1] 0x00>
        <L [2]
            <A [15] 'ARRAY-DEMO-EXPO'>
            <A [5] '1.0.0'>
        >
    >
.
SelectedEquipmentStatusRequest:'S1F3'W
    <L [0]
    >
.
'S1F4'
    <L [5]
        <U1 [1] 5>
        <U1 [1] 0>
        <A [0] ''>
        <F4 [1] 23.5>
        <A [0] ''>
    >
.
```

事件報告設定（每次連線交握後執行）：

```text
S2F37 W <L <Boolean False> <L>>                    停用全部事件
S2F33 W <L <U4 1> <L>>                             刪除全部報告
S2F33 W <L <U4 1> <L <L <U4 10> <L <U4 1006> <U4 1005> <U4 2001> <U4 2002>>> …>>   定義報告
S2F35 W <L <U4 1> <L <L <U4 100> <L <U4 10>>> …>>  連結事件
S2F37 W <L <Boolean True> <L>>                     啟用全部事件
S5F3  W <L <B 0x80> <U4>>                          啟用全部警報
```

## 機台製程狀態機

```mermaid
stateDiagram-v2
  [*] --> IDLE
  IDLE --> EXECUTING: S2F41 START（HCACK 0）
  EXECUTING --> PAUSED: S2F41 PAUSE
  PAUSED --> EXECUTING: S2F41 RESUME
  EXECUTING --> ALARM: 片子卡在 S03（S5F1 WAFER_JAM set）
  ALARM --> EXECUTING: 故障解除（S5F1 clear）
  EXECUTING --> IDLE: 三片出料（CEID 201）
```

| 目前狀態 | START | PAUSE | RESUME |
| --- | --- | --- | --- |
| IDLE | 0（配方不存在 6、參數錯誤 3） | 2 | 2 |
| EXECUTING | 5 | 0 | 5 |
| PAUSED | 2 | 5 | 0 |
| ALARM | 2 | 2 | 2 |

不認得的 RCMD 回 1。每次狀態改變送 CEID 400。

```text
S2F41 W <L <A 'START'> <L <L <A 'LOTID'> <A 'SIM-…'>> <L <A 'PPID'> <A 'PH-DEMO-A'>> <L <A 'WAFERIDS'> <L <A …> <A …> <A …>>>>>
S2F42   <L <B 0x00> <L>>                                   HCACK=0，沒有參數錯誤
S2F42   <L <B 0x03> <L <L <A 'PPID'> <B 0x01>>>>           HCACK=3，PPID 不存在（CPACK=1）
S7F19 W                                                    列出配方
S7F20   <L <A 'PH-DEMO-A'> <A 'PH-DEMO-B'>>
S7F5 W  <A 'PH-DEMO-A'>                                    下載配方
S7F6    <L <A 'PH-DEMO-A'> <A '{"ppid":"PH-DEMO-A",…}'>>
```

## 連線設計

```mermaid
stateDiagram-v2
  [*] --> Connecting
  Connecting --> Selected: TCP 連上＋HSMS Select
  Connecting --> Backoff: 連線失敗／逾時
  Selected --> Online: S1F13 → S1F17 → S1F3 成功
  Selected --> Backoff: 交握失敗（T3、SxF0、COMMACK≠0）
  Online --> Online: 每 2 秒 S1F1；HSMS Linktest
  Online --> Backoff: 斷線、連續 3 次心跳失敗
  Backoff --> Connecting: 等待 1、2、4… 秒（上限 30 秒）
```

- **整條連線重建**：任何失敗都丟棄整個 HSMS 連線物件，等待後重新建立，再從 S1F13 開始完整交握。
  secs4net 連線失敗時只透過 logger 回報並自行等待固定的 T5，因此重試時間由 `EquipmentLink` 自己控制，T5 設得很長不使用。
- **兩層心跳**：HSMS Linktest 確認 TCP／HSMS 連線；S1F1 確認機台應用程式仍在回應。
- **事件暫存（spool）**：HSMS 中斷期間產生的 S6F11／S5F1 依序暫存（上限 500 筆），EAP 重連並重新啟用事件後補送；
  因此斷線時機台仍可把手上的批次跑完，monitor 收到補送事件後位置與完成狀態一致。
- **機台端**：斷線就回到「未建立通訊」，EAP 重連後必須重新送 S1F13；Control State 維持，因此第二次 S1F17 回 ONLACK=2。
- **日誌**：每則訊息記錄方向、SxFy、SystemBytes 與 SML；回覆以相同 SystemBytes 對應送出時間算出 `elapsedMs`。
  T3 逾時記為 `secs.t3_timeout`，SxF0／S9Fx 記為 `secs.transaction_failed`。

## 限制

- 只實作 HSMS-SS（單一 session），不支援 SECS-I（RS-232）。
- 事件暫存是簡化版：放在記憶體、斷線後重新啟用事件即補送，未實作 GEM 的 S6F23 spool 控制與持久化。
- RMS 只做 checksum 比對，未實作配方上傳（S7F3）或版本管理。
- 未實作 E40、E87、E90、E94 等 GEM300 標準。
