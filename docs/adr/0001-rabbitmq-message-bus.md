# ADR 0001：服務之間的訊息改用 RabbitMQ

- 狀態：**已採用並完成**：階段 1–5 完成（見[第 7 節](#7-分階段實作)）
- 日期：2026-12-10
- 取代：目前的 MQTT（Mosquitto／開發用 amqtt）與服務之間的 HTTP 指令

## 1. 背景

目前所有服務之間的訊息都走 MQTT，指令走 HTTP（見 [architecture.md](../architecture.md)）。
當初選 MQTT 的理由是「輕量、有 pub/sub」，但沒有先分析每一條訊息需要什麼樣的傳遞方式。

晶圓廠實際的訊息匯流排（常見的是 TIBCO Rendezvous、TIBCO EMS）**不只是 pub/sub**，同時提供三種傳遞方式：

| 傳遞方式 | 意思 | RV 的對應 |
| --- | --- | --- |
| ① 持久化 pub/sub（廣播） | 一筆訊息每個訂閱者各拿一份，訂閱者離線時替它保留 | 一般 subject 廣播；要保證送到用 RVCM |
| ② 佇列（點對點） | 一筆訊息只給一個處理者，失敗要重試或進 dead-letter | RVDQ（distributed queue） |
| ③ request／reply | 送出後等回覆，有逾時 | inbox |

TIBCO RV 是商業授權，沒有免費版，公開 repo 與 CI 無法使用，所以要選一套開源產品實作同樣的三種方式。

### 目前每條訊息的需求與問題

| 訊息 | 需要 | 目前做法 | 問題 |
| --- | --- | --- | --- |
| EAP 事件 → FDC、良率、R2R、MES、儀表板 | ① | MQTT QoS 1 ＋ persistent session | 同一個服務不能開多份；沒有 dead-letter |
| FDC／良率／R2R → MES 的 hold 要求 | ② | 也走 ①：MES 訂閱三個寫死的 topic | 每加一個來源都要改 MES；處理失敗只能靠 MES 主動斷線讓 broker 重送；任何程式都能發 `HOLD_LOT` |
| MES → EAP 登記、開工、暫停、繼續 | ③ | HTTP ＋ outbox | 業界是走訊息匯流排；每個服務各自一套 HTTP 位址與 token |
| MES → R2R 取配方參數 | ③ | HTTP | 同上 |
| 派工 → MES track-in | ③ | HTTP | 同上 |
| 服務上線狀態 | 狀態 | MQTT retained ＋ Last Will | AMQP 沒有對應功能，要換做法 |

## 2. 決策

1. **服務之間的訊息全部改走 RabbitMQ（AMQP 0-9-1）**，三種傳遞方式各用 RabbitMQ 的原生功能實作（第 4 節）。
2. **保留 HTTP 的地方**：給人用的介面（儀表板、工程師呼叫 MES 的 hold／release、建立批次）、
   各服務的 `/health`、模擬機台的控制 API（注入故障、PM，屬於模擬工具，不是廠內通訊）。
3. **MES 的 outbox 保留**：outbox 解決的是「資料庫與送出指令的一致性」，和用什麼傳輸無關。
4. **拓樸（exchange、queue、binding、帳號權限）放在一份 `definitions.json`**，broker 啟動時載入；服務只做被動宣告（`passive=true`）檢查拓樸存在，不自己建立。
5. **Kafka 暫不引入**：目前全部是控制面的低流量訊息。之後若加入高頻感測 trace、晶圓圖進資料湖等需要重播的資料面，再另外評估。

## 3. 考慮過的選項

| 選項 | 結論 | 理由 |
| --- | --- | --- |
| 維持 MQTT | ✗ | 只有 ①；② 要自己補（重試、dead-letter、多個處理者），MQTT 3.1.1 沒有 shared subscription；③ 要自己約定 |
| TIBCO RV | ✗ | 商業授權，沒有免費版，公開 repo 與 CI 無法使用 |
| TIBCO EMS 社群版 | ✗ | 下載要 TIBCO 帳號，放進 CI 麻煩；沒有確認到官方 Python 客戶端 |
| Kafka | ✗（目前） | ① 很強（可重播），但 ② 沒有內建 dead-letter、③ 不適合；適合資料面，不適合控制面 |
| NATS | △ | 命名與 request／reply 最像 RV、部署最簡單；佇列功能（dead-letter、重試）不如 RabbitMQ |
| **RabbitMQ** | ✓ | ①②③ 都是原生功能；routing key 與萬用字元和 RV 的 subject 幾乎一樣；有帳號權限；C# 與 Python 都有成熟客戶端 |

## 4. 設計

### 4.1 與 RV 的對應

| RV | 這個專案（RabbitMQ） |
| --- | --- |
| subject `FAB.ETCH.ETCH01.EVENT`，萬用字元 `*`、`>` | topic exchange 的 routing key `eap.etch.ETCH-DEMO-01`，萬用字元 `*`、`#` |
| 廣播 | topic exchange `fab.events` |
| RVCM（每個訂閱者保證送到） | 每個訂閱服務一個 durable queue，手動 ack |
| RVDQ | 一個 queue 多個 consumer |
| inbox request／reply | `reply_to` ＋ `correlation_id`，回覆用 direct reply-to（`amq.rabbitmq.reply-to`） |
| rvd daemon | RabbitMQ 單節點（展示用）；vhost `/fab` |

### 4.2 拓樸

```mermaid
flowchart LR
  EAP["EAP"] -- "eap.{area}.{eqp}" --> EX{{"exchange fab.events<br/>(topic)"}}
  FDC & YLD["yield"] & R2R -- "fdc／yield／r2r.{area}.{eqp}" --> EX
  RTD["dispatch"] -- "dispatch.{area}.{eqp}" --> EX

  EX -- "eap.#" --> Q1["fdc.eap-events"] --> FDC
  EX -- "eap.#" --> Q2["yield.eap-events"] --> YLD
  EX -- "eap.#" --> Q3["r2r.eap-events"] --> R2R
  EX -- "eap.#" --> Q4["mes.eap-events"] --> MES
  EX -- "#" --> Q5["儀表板（exclusive，自動刪除）"] --> DASH["dashboard"]

  FDC & YLD & R2R -- "lot-signal.{source}" --> EX2{{"exchange mes.requests<br/>(direct)"}} --> Q6["mes.lot-signals<br/>(quorum)"] --> MES
  Q6 -. "超過重送次數" .-> DLQ["mes.lot-signals.dead"]

  MES -- "RPC" --> Q7["eap.ETCH-DEMO-01.commands"] --> EAP
  MES -- "RPC" --> Q8["r2r.rpc"] --> R2R
  RTD -- "RPC" --> Q9["mes.rpc"] --> MES
```

**Exchange**

| 名稱 | 類型 | 用途 |
| --- | --- | --- |
| `fab.events` | topic | ① 所有事件，routing key `{source}.{area}.{equipmentId}`；未路由的訊息進 alternate exchange `fab.unrouted` |
| `mes.requests` | topic | ② 送給 MES 的批次訊號，routing key `lot-signal.{source}`（用 topic 才能限制每個帳號只能用自己的 source） |
| `fab.status` | topic | 心跳，routing key `{service}`（4.6） |
| `fab.rpc` | topic | ③ RPC 請求，routing key = 目標 queue 名稱（例如 `eap.ETCH-DEMO-01.commands`）；用 topic exchange 是為了能用 topic 權限限制每個帳號能呼叫誰（4.7） |
| `fab.dead` | direct | dead-letter |

routing key 的第一段是**來源**，所以 `eap.#` 是全部的機台事件、`*.etch.#` 是蝕刻區的全部事件、`fdc.#` 是全部的 FDC 結果。
equipmentId 不可以含 `.`。

**Queue**

| Queue | 類型 | binding | 消費者 | 備註 |
| --- | --- | --- | --- | --- |
| `fdc.eap-events` | quorum | `fab.events` / `eap.#` | fdc | single active consumer（SPC 要依序） |
| `yield.eap-events` | quorum | `fab.events` / `eap.#` | yield | single active consumer |
| `r2r.eap-events` | quorum | `fab.events` / `eap.#` | r2r | single active consumer |
| `mes.eap-events` | quorum | `fab.events` / `eap.#` | MES | single active consumer（track-in／track-out 要依序） |
| `mes.lot-signals` | quorum | `mes.requests` / `lot-signal.*` | MES | delivery-limit 5，超過進 `mes.lot-signals.dead` |
| `eap.{equipmentId}.commands` | quorum | `fab.rpc` / 同名 | 該機台的 EAP | 每台機台一個 |
| `r2r.rpc`、`mes.rpc` | quorum | `fab.rpc` / 同名 | r2r、MES | RPC 請求 |
| 儀表板的 queue | classic，exclusive、auto-delete | `fab.events` / `#`、`fab.status` / `#` | dashboard | 只看，關掉就刪 |

新服務要收機台事件：在 `definitions.json` 加一個 `{服務}.eap-events` queue 綁 `eap.#`，**發事件的一方不用改**。

### 4.3 ① 事件

- 內容沿用現有契約（`contracts/*-events.md`）的 JSON，不改欄位。
- AMQP properties：`message_id` = 事件 id（`eventId`、`fdcEventId`…）、`type` = `kind`、`content_type` = `application/json`、
  `delivery_mode` = 2（持久化）、header `x-schema-version` = 1。
- **發布端**用 publisher confirm，broker 確認後才從本地暫存移除。
  EAP 目前斷線時把事件放在記憶體佇列（最多 1 萬筆，滿了丟最舊的），EAP 本身當掉會掉資料；這次不改，列為已知限制。
- **消費端**手動 ack：處理完成（MES 是資料庫交易提交後）才 ack；處理失敗 nack 重新排隊。
  現有以事件 id 去重的機制保留，at-least-once 加上去重 = 效果上只處理一次。
- 判斷服務（FDC、良率、R2R）的**結果**仍然發到 `fab.events`（`fdc.*`、`yield.*`、`r2r.*`），給儀表板與紀錄用；
  **要 MES 採取動作**時另外送 ② 的批次訊號。「觀察結果」和「對 MES 的要求」分開，是這次最主要的結構改變。

### 4.4 ② 批次訊號（MES 通用格式）

所有要 MES 處理的訊號（hold 或記履歷）用同一個格式送到 `mes.requests`，routing key `lot-signal.{source}`（小寫，例如 `lot-signal.fdc`）：

```jsonc
{
  "signalId": "4f1c…",              // 唯一，MES 用它去重；同時放在 AMQP message_id
  "source": "FDC",                  // 來源服務，記在 hold 與履歷上
  "kind": "FDC_ALARM",
  "action": "HOLD_LOT",             // HOLD_LOT：沒有同原因的未解除 hold 就建立；RECORD：只記履歷
  "reasonCode": "FDC_OOC",          // hold 原因碼，^[A-Z][A-Z0-9_]{2,31}$
  "lotId": "LOT-0001",
  "waferId": "LOT-0001-02",         // 可省略
  "equipmentId": "ETCH-DEMO-01",
  "chamber": "PM1",                 // 可省略
  "summary": "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)",  // 給人看的一行，最多 500 字
  "sourceEventId": "…",             // 可省略：對應到 fab.events 上的哪一筆結果
  "at": "2026-12-10T08:00:00.000Z"
}
```

- **摘要由發送的服務產生**，MES 不再依來源解析各自的欄位（目前 `EventIntake.cs` 裡的 `Summarize`、`SummarizeYield`、`SummarizeR2r` 移到各服務）。
- **誰能送、能用哪些原因碼**：RabbitMQ 的 topic 權限限制每個帳號只能用自己的 routing key（fdc 帳號只能寫 `lot-signal.fdc`）；
  MES 再檢查 AMQP 的 `user_id` property（RabbitMQ 會驗證它等於連線帳號）與 `source`、`reasonCode` 的對應，
  對應表放在 MES 設定（例如 `fdc → FDC_OOC`、`yield → YIELD_PATTERN`、`r2r → R2R_OOS`）。
  加一個新服務 = 在 `definitions.json` 加帳號與權限、在 MES 設定加一行對應，**MES 程式碼不用改**。
- 格式錯誤、不在對應表、找不到批次：MES 記錄後 ack（重送也一樣是錯的），不進 dead-letter。
  資料庫錯誤等暫時性問題：nack 重送，第 5 次失敗進 `mes.lot-signals.dead`，由人處理。
  （實測 RabbitMQ 4.4：nack 重新排隊不算進 quorum queue 的 `x-delivery-limit`，所以次數由 `fabbus.Consumer` 自己數，
  見 [infra/rabbitmq/README.md](../../infra/rabbitmq/README.md#實測發現rabbitmq-44)；`x-delivery-limit` 只防消費者當掉。）

### 4.5 ③ 指令（RPC）

| 呼叫方 → 被呼叫方 | Queue | operation |
| --- | --- | --- |
| MES → EAP | `eap.{equipmentId}.commands`（經 `fab.rpc`） | `lot.register`、`process.start`、`process.pause`、`process.resume` |
| MES → R2R | `r2r.rpc` | `recommendation.get` |
| 派工 → MES | `mes.rpc` | `lot.list`、`route.list`、`outbox.list`、`lot.track-in` |
| 派工 → R2R | `r2r.rpc` | `thread.reset`（PM 後） |

請求：

```json
{ "commandId": "mes-outbox-42", "operation": "process.pause", "args": { "lotId": "LOT-0001" } }
```

AMQP properties：`reply_to` = `amq.rabbitmq.reply-to`、`correlation_id` = `commandId`、`expiration` = 逾時毫秒數。
回覆 `{ "commandId": "…", "ok": true, "result": { … } }` 或 `{ "ok": false, "error": "lot_on_hold", "detail": … }`，
錯誤碼沿用現有 HTTP API 的 `error` 值。

- **逾時與重送**：請求設 `expiration`，過期就由 broker 丟掉，不會在呼叫方放棄之後才被執行。
  MES 的 outbox 逾時後用**同一個 `commandId`** 重送；EAP 以 `commandId` 去重，重送的請求回覆第一次確定的結果；暫時性失敗可重新執行。
- **順序**：每個批次的指令仍由 outbox 依序送出（前一筆完成才送下一筆，PAUSE 一定在 RESUME 前）。
- **呼叫方不在線**：direct reply-to 的回覆只送給還連著的呼叫方；呼叫方斷線就收不到，靠逾時重送與去重處理。
- **檢查呼叫者**：回覆方需要預設 exchange（`amq.default`）的 write 權限（實測確認），而預設 exchange 能直接送進任何 queue，
  繞過 `fab.rpc` 的 topic 權限。所以每個 RPC 服務都要用 AMQP `user_id`（broker 驗證過）檢查呼叫者：
  EAP 只接受 `mes`、MES 的 `mes.rpc` 只接受 `dispatch`、R2R 接受 `mes` 與 `dispatch`。

### 4.6 上線狀態

AMQP 沒有 retained 與 Last Will，改成：

- 每個服務每 5 秒發一筆心跳到 `fab.status`，routing key `{service}`，內容 `{"service","state":"ONLINE","at"}`；
  正常結束時發 `OFFLINE`。超過 15 秒沒有心跳視為離線。
- 有 HTTP 的服務（EAP、MES、R2R、派工）的 `/health` 照舊，一鍵啟動腳本優先用它判斷就緒；FDC、良率用心跳。

### 4.7 帳號與權限

vhost `/fab`，每個服務一個帳號（展示用密碼寫在 `definitions.json`，和現在的展示 token 一樣只綁 127.0.0.1；正式部署用環境變數）。
RabbitMQ 有兩層權限：一般權限（對 exchange／queue 名稱的 configure／write／read 正規表示式）
與 topic 權限（對 topic exchange 的 routing key 的正規表示式）。後者用來限制「能送哪一種批次訊號、能呼叫哪個 RPC」。

| 帳號 | write（exchange） | topic 權限（write 的 routing key） | read（queue） |
| --- | --- | --- | --- |
| eap | `fab.events`、`fab.status` | `fab.events`：`^eap\.`；`fab.status`：`^eap$` | `^eap\..*\.commands$` |
| fdc | `fab.events`、`mes.requests`、`fab.status` | `fab.events`：`^fdc\.`；`mes.requests`：`^lot-signal\.fdc$` | `^fdc\.` |
| yield | `fab.events`、`mes.requests`、`fab.status` | `fab.events`：`^yield\.`；`mes.requests`：`^lot-signal\.yield$` | `^yield\.` |
| r2r | `fab.events`、`mes.requests`、`fab.status` | `fab.events`：`^r2r\.`；`mes.requests`：`^lot-signal\.r2r$` | `^r2r\.` |
| mes | `fab.rpc`、`fab.status` | `fab.rpc`：`^(eap\..*\.commands｜r2r\.rpc)$` | `^mes\.` |
| dispatch | `fab.events`、`fab.rpc`、`fab.status` | `fab.events`：`^dispatch\.`；`fab.rpc`：`^(mes｜r2r)\.rpc$` | – |
| dashboard、mcp | – | – | 自己的 exclusive queue（另需對 `fab.events`、`fab.status` 的 read 才能 bind） |

（表中的 `｜` 是正規表示式的 `|`。configure 權限全部不給，拓樸只由 `definitions.json` 建立，
儀表板與 MCP 的 exclusive queue 例外，要給 `^amq\.gen-` 的 configure。
RPC 回覆經預設 exchange，所以 eap、r2r、mes 另外有 `amq.default` 的 write（4.5 的「檢查呼叫者」）。
實際設定以 [infra/rabbitmq/build_definitions.py](../../infra/rabbitmq/build_definitions.py) 為準。）

### 4.8 對外介面：儀表板與 MCP server

儀表板與 MCP server（給 AI agent 用的介面）都是**系統的使用者，不是中樞**，規則相同：

- **讀**：訂閱 `fab.events`、`fab.status` 建立即時狀態（共用 `services/dashboard/fab_state.py` 的整理邏輯），
  批次、hold、履歷向 MES 查。
- **寫**：只透過 MES（hold、release、建立批次、track-in）與派工設定，**不直接**對 EAP、R2R 下指令，也不送批次訊號。
- 用自己的帳號與 token；MES 履歷的 `changedBy`／`releasedBy` 記成 `mcp:{呼叫者}`，事後查得到是 AI 做的。

## 5. 新增服務的流程（改完之後）

1. 在 `definitions.json` 加帳號、權限；要收機台事件就加 `{服務}.eap-events` queue 綁 `eap.#`。
2. 服務發布結果到 `fab.events`（routing key `{服務}.{area}.{equipmentId}`）、每 5 秒發心跳。
3. 要 hold 批次：送 4.4 格式到 `mes.requests`，並在 MES 設定加一行「來源 → 原因碼」。
4. 要被呼叫：開 `{服務}.rpc` queue，照 4.5 的格式回覆。
5. 契約寫在 `contracts/`，一鍵啟動與儀表板照舊加入。

和現在比：**不用改 MES 程式碼、不用改發事件的服務、不用新增 HTTP 位址與 token。**

## 6. 影響

**好處**

- 三種傳遞方式各用對的機制，概念上和晶圓廠的 RV／EMS 一致，面試時可以直接對應說明。
- 新增服務不用改 MES 與 EAP（第 5 節）。
- 處理失敗有 dead-letter 可以查，不再靠斷線讓 broker 重送。
- 誰能要求 hold 由 broker 帳號權限控制，不是任何程式都能發。
- 事件 queue 可以開多個 consumer（single active consumer 做熱備援）。

**代價**

- 改動範圍大：EAP、MES（C#），FDC、良率、R2R、派工、儀表板（Python），一鍵啟動、契約、CI 都要改。
- 本機需要 RabbitMQ server：Windows 要安裝 Erlang ＋ RabbitMQ，或用 Docker（`rabbitmq:4-management`）。目前的開發用 broker 是 Python 程式，不用另外安裝。
- 測試需要真的 broker：目前測試在程式內起 MQTT broker（amqtt、MQTTnet）。
  改成：邏輯用假的匯流排做單元測試；和 broker 有關的整合測試在 CI 用 `docker run` 啟動 RabbitMQ（service container 在 checkout 之前啟動，掛不到 repo 裡的設定檔），本機沒有 broker 時略過。
- Python 客戶端用 pika：連線不是執行緒安全的，每個執行緒自己的連線，或用 `add_callback_threadsafe` 交回連線所屬的執行緒。
- 沒有重播：quorum queue 被 ack 的訊息就刪了。需要重新計算時用各服務的 JSONL 紀錄；真的需要時再評估 RabbitMQ Streams 或 Kafka。

**已知限制（這次不處理）**

- EAP 當掉時記憶體佇列裡的事件會遺失（正式系統要有本地落地暫存）。
- RabbitMQ 單節點，沒有高可用。

## 7. 分階段實作

每個階段結束時，整座模擬廠都要能一鍵啟動、CI 全過。

| 階段 | 內容 | 過渡做法 |
| --- | --- | --- |
| 1. 基礎 ✅ | `infra/rabbitmq/`（拓樸產生器與 definitions.json）；一鍵啟動腳本用 Docker 啟動 RabbitMQ；CI 啟動 RabbitMQ 跑整合測試；Python 匯流排封裝 `services/common/fabbus.py`（發布確認、手動 ack、dead-letter、心跳、RPC） | MQTT 照舊運作。C# 的封裝移到階段 2 和 EAP 一起做（要用 CI 驗證） |
| 2. ① 事件 ✅ | EAP 改發 `fab.events`；FDC、良率、R2R、MES、儀表板改收 queue；心跳取代 retained 狀態 | EAP 這一階段**同時**發 MQTT 與 RabbitMQ，消費者可以一個一個搬 |
| 3. ② 批次訊號 ✅ | MES 收 `mes.lot-signals`（通用格式＋來源對應表）；FDC、良率、R2R 改送批次訊號；摘要移到各服務 | 移除 MES 的 `fdc`／`yield`／`r2r` topic 處理 |
| 4. ③ 指令（已完成） | MES → EAP、MES → R2R、派工 → MES／R2R 改 RPC | 服務間優先走 RPC，HTTP 過渡路徑留到階段 5 |
| 5. 收尾 ✅ | 移除 MQTT 與 amqtt、paho-mqtt、MQTTnet；更新 README、architecture.md、全部契約 | – |

Python 與 .NET 的整合測試在 CI 使用 RabbitMQ。測試會載入 repository 的拓樸。

### 階段 2 的實際做法

- 各服務加 `--amqp <URL>`（一鍵啟動有 RabbitMQ 時自動帶，帳號見 `infra/rabbitmq/README.md`）；沒給就和以前一樣只走 MQTT。
- **EAP**（`AmqpEventSink`）：事件同時發 MQTT 與 `fab.events`（`eap.{area}.{equipmentId}`），心跳發 `fab.status`（`eap.{equipmentId}`）。
- **FDC、良率、R2R**（`fabbus.ServiceBus`）：機台事件改從 `{服務}.eap-events` 收，MQTT 不再訂閱機台事件；
  結果**同時**發 MQTT（MES 在階段 3 之前還從 MQTT 收）與 `fab.events`（`{服務}.{area}.{equipmentId}`）；心跳發 `fab.status`。
- **派工**：只發布，事件同時發 MQTT 與 `fab.events`（`dispatch.etch.{equipmentId}`）。
- **MES**（`AmqpConsumer`）：機台事件改從 `mes.eap-events` 收（不再訂閱 MQTT 的機台事件），FDC／良率／R2R 結果仍從 MQTT 收（階段 3 改成批次訊號）。
- **儀表板**：設了 `FAB_AMQP_URL` 就用只看用的 exclusive queue 綁 `fab.events #`、`fab.status #`；
  心跳超過 15 秒沒來顯示離線。和 MQTT 的 persistent session 不同，儀表板沒開時不累積事件。
- **一鍵啟動**：就緒判斷改看 `fab.status` 心跳（`launcher` 帳號，只能看 `fab.status`）。

### 階段 3 的實際做法

- 格式與規則寫在 [contracts/lot-signals.md](../../contracts/lot-signals.md)。
- **FDC、良率、R2R** 各自產生摘要與批次訊號（`summarize`、`lot_signal_for`，原本在 MES 的 `Summarize*`），
  用 `fabbus.send_lot_signal` 送出。`signalId` 用來源事件的 ID（`fdcEventId` 等），hold 的 `refId` 照舊指回來源事件。
- **MES**（`LotSignalIntake`）：只認通用格式；寄件者（AMQP `user_id`）要等於 `source`，原因碼要在
  `lot-signal-sources.json` 的對應表裡。`EventIntake` 不再處理 `fdc`／`yield`／`r2r` topic。
  有 `--amqp` 時 MES 完全不用 MQTT（`mes.eap-events` 與 `mes.lot-signals` 兩個 `AmqpConsumer`）。
- **沒有 RabbitMQ 時的過渡做法**：同一個格式改送 MQTT `fab/mes/{來源}/lot-signal`，寄件者是 topic 第三段（沒有驗證，
  和原本 MQTT 的安全性相同），讓 `--rabbitmq off` 的展示仍然能 hold。階段 5 移除。
- 各服務的結果事件（`fab/…/fdc` 等與 `fab.events`）照發，給儀表板與之後的服務看；MES 不再訂閱。

### 階段 4 的實際做法

- **EAP 與 MES** 共用 `services/common/dotnet/FabRpc.cs`。每次呼叫在同一個 channel 訂閱 direct reply-to，再發布到
  `fab.rpc`。服務端以 broker 驗證過的 `user_id` 檢查呼叫者，在記憶體保留最近 1000 筆已確定的回覆。
- **EAP** 處理 `eap.{equipmentId}.commands` 的 `lot.register`、`process.start|pause|resume`，與 HTTP 共用指令服務。
  機台離線等暫時性錯誤不快取，讓 MES 可以使用同一個 `commandId` 重試。
- **MES** 的 outbox 使用 `mes-outbox-{id}` 重送。HTTP 與 RPC 共用 track-in，必要時向 `r2r.rpc` 取建議，
  再透過 EAP 登記與開工。對派工提供 `mes.rpc` 的 `lot.list`、`route.list`、`outbox.list`、`lot.track-in`。
- **R2R 與派工** 使用原有的 Python RPC。啟動器在 RabbitMQ 模式等 EAP、MES、R2R 的 RPC 消費者就緒。
  `--rabbitmq off` 仍可跑 HTTP／MQTT；給人操作的 HTTP API 也保留。
- **驗證**：Python 與 .NET 的 CI 都啟動 RabbitMQ 跑整合測試。本機可用 `scripts/rpc.py` 驗證指令（見
  [RabbitMQ README](../../infra/rabbitmq/README.md)）。


### 階段 5 的實際做法

- RabbitMQ 是模擬廠的事件、批次訊號與服務間指令匯流排。MQTT 和服務間 HTTP 過渡路徑已移除。
- MES 與派工使用 RabbitMQ RPC 互相呼叫，也透過 RPC 呼叫 EAP 或 R2R。給儀表板與操作者的 HTTP API 持續提供。
  模擬機台的控制 API 仍代替 AMHS 裝卸 FOUP 與清潔。
- 啟動器可使用已就緒的 RabbitMQ，或以 Docker 建立 broker。儀表板使用 RabbitMQ 心跳顯示服務健康。
- 整廠驗收覆蓋 FDC hold、PAUSE、解除與 RESUME，以及雙機台的 PM 改派與 APS 決策紀錄。
