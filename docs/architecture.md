# 模擬晶圓廠架構

機台與 EAP 透過 HSMS／SECS-GEM 通訊。模擬廠服務以 RabbitMQ 傳遞 JSON 事件、批次訊號與 RPC。儀表板訂閱事件和心跳，透過 HTTP 提交操作者的指令。設計取捨見 [ADR 0001](adr/0001-rabbitmq-message-bus.md)。

```mermaid
flowchart LR
  EQ["模擬蝕刻機"] <-->|HSMS| EAP
  EAP -->|機台事件| AMQP["RabbitMQ"]
  AMQP --> FDC
  AMQP --> YIELD["良率監控"]
  AMQP --> R2R
  AMQP --> MES
  FDC -->|批次訊號| AMQP
  YIELD -->|批次訊號| AMQP
  R2R -->|批次訊號與建議| AMQP
  DISPATCH["派工"] -->|MES／R2R RPC| AMQP
  MES -->|EAP／R2R RPC| AMQP
  AMQP -->|事件與心跳| UI["儀表板"]
  UI -->|批次與 hold| MES
  UI -->|派工設定| DISPATCH
```

## RabbitMQ 拓樸

| Exchange | Routing key | 主要用途 |
| --- | --- | --- |
| `fab.events` | `{source}.{area}.{equipmentId}` | EAP 機台事件與下游分析結果。FDC、良率監控、R2R、MES 各自用獨立的 quorum queue 收 EAP 事件。 |
| `fab.trace` | `eap.{area}.{equipmentId}` | 蝕刻站展示的感測訊號，和事件分開；FDC 從 `fdc.trace` 收，格式見 [trace-data.md](../contracts/trace-data.md)。 |
| `mes.requests` | `lot-signal.{service}` | 將 FDC、良率或 R2R 的 hold 要求與履歷摘要送入 `mes.lot-signals`。 |
| `fab.rpc` | 目標 queue | MES 呼叫 `eap.{equipmentId}.commands` 與 `r2r.rpc`，派工呼叫 `mes.rpc` 與 `r2r.rpc`；R2R 只能呼叫 EAP 的 `process.adjust-etch-time`。 |
| `fab.status` | 服務名或 `eap.{equipmentId}` | 啟動器及儀表板查看服務心跳。 |

機台事件與批次訊號使用唯一 ID 去重。MES 先完成 SQLite 交易再回覆 broker，處理失敗的訊息依重試策略送到 dead-letter queue。RPC 用 direct reply-to，接收端檢查 broker 驗證過的 `user_id`，MES 的 outbox 重送時沿用 command ID。

## 批次開工與保護

1. MES 建立批次並登記 FOUP。自動派工在可用機台上準備批次並用模擬機台的 HTTP 控制介面搬運 FOUP。該介面代替展示中未模擬的 AMHS。
2. MES 透過 RPC 取 R2R 建議，向目標 EAP 登記配方後要求開工。機台完成工序後，EAP 的事件讓 MES 過站。
3. FDC 或良率服務發現異常時發布批次訊號。MES 寫入 hold，再透過 outbox 對實際加工機台發送 PAUSE。操作者解除 hold 後由 outbox 發 RESUME。
4. 雙機台模式中，每台機台有獨立的 PM 計數。派工可將等待中的批次送到另一台符合資格的機台，MES 保存實際選擇。

## 開發與驗證

用 `poetry run python scripts/fab.py` 啟動。Docker 會載入 [RabbitMQ 拓樸](../infra/rabbitmq/README.md)；本機已有測試 broker 時可加 `--rabbitmq external`。各服務的 HTTP 位址和契約見[專案 README](../README.md)與 [contracts](../contracts/)。

新增分析服務時，以 `services/common/fabbus.py` 的 `ServiceBus` 收機台事件、發布結果和送出批次訊號。用 `infra/rabbitmq/build_definitions.py` 產生帳號權限及 queue 定義，變更後跑 `--check`。用 `scripts/smoke_fab.py` 驗證整廠的 hold／復機，並可加 `--dual-tools --aps-shadow` 驗證 PM 改派和 APS 影子事件。

### 新增服務的入口

| 角色 | 實作入口 |
| --- | --- |
| 事件分析 | 比照 FDC 使用 `ServiceBus`。需要 hold 或履歷時新增來源與原因碼到 MES 的 `lot-signal-sources.json`，維持相同訊號格式。 |
| 回覆 MES 的服務 | 比照 R2R 宣告 RPC queue、限定可呼叫者並記錄每個 operation 的請求和回覆。MES 啟用前先決定逾時要擋下還是沿用配方預設值。 |
| 主動派工的服務 | 比照即時派工，透過 MES RPC 取得批次與要求 track-in；結果和心跳另行發布。 |
| 新機台或廠區 | 在 EAP 設定對應的識別碼與區域，更新拓樸與製程路線的機台資格。新增事件種類時，同步更新 [EAP 事件契約](../contracts/eap-events.md)。 |

將 Python 測試加入 `pyproject.toml`，對需實際 broker 的整合案例使用 CI 的測試拓樸。需要在儀表板上顯示時，再加對應的事件處理與畫面。
