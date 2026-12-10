# RabbitMQ

服務之間的訊息匯流排（設計見 [ADR 0001](../../docs/adr/0001-rabbitmq-message-bus.md)）。

| 檔案 | 內容 |
| --- | --- |
| `build_definitions.py` | **拓樸與帳號的唯一來源**：exchange、queue、binding、帳號、權限、topic 權限 |
| `definitions.json` | 由上面產生，broker 啟動時載入；不要手改 |
| `rabbitmq.conf` | 共用設定（預設 vhost `/fab`） |
| `docker.conf` | Docker 用：從 `/etc/rabbitmq/definitions.json` 載入 |

改了拓樸或帳號：

```sh
python infra/rabbitmq/build_definitions.py
```

CI 會用 `--check` 確認 `definitions.json` 和產生器一致。

## 啟動

一鍵啟動（`scripts/fab.py`）有 Docker 時會自動啟動 RabbitMQ（`--rabbitmq docker`），每次都是乾淨的 broker。
自己啟動：

```sh
docker run --rm --name fab-rabbitmq -p 127.0.0.1:5672:5672 -p 127.0.0.1:15672:15672 \
  -v "$PWD/infra/rabbitmq/rabbitmq.conf:/etc/rabbitmq/conf.d/20-fab.conf:ro" \
  -v "$PWD/infra/rabbitmq/docker.conf:/etc/rabbitmq/conf.d/30-definitions.conf:ro" \
  -v "$PWD/infra/rabbitmq/definitions.json:/etc/rabbitmq/definitions.json:ro" \
  rabbitmq:4-management
```

管理介面 <http://127.0.0.1:15672>，帳號 `fab-admin`／`fab-admin-demo-password`。

不用 Docker、自己安裝 RabbitMQ（Windows 要先裝 Erlang）時，匯入一次定義，之後用 `--rabbitmq external`：

```sh
rabbitmqctl import_definitions infra/rabbitmq/definitions.json
```

## 帳號

每個服務一個帳號，密碼是展示值 `{帳號}-demo-password`（和 README 的 demo token 一樣只給本機展示用）。
服務用 `--amqp amqp://{帳號}:{帳號}-demo-password@127.0.0.1:5672/%2Ffab` 接上（一鍵啟動自動帶）；
儀表板用環境變數 `FAB_AMQP_URL`（`dashboard` 帳號）；一鍵啟動看心跳用 `launcher` 帳號（只能看 `fab.status`）。
權限的設計見 ADR 0001 第 4.7 節；`services/common/tests/test_fabbus.py` 逐條驗證。

## 實測發現（RabbitMQ 4.4）

- **nack 重新排隊不算進 `x-delivery-limit`**：quorum queue 只增加 `x-acquired-count`，一直失敗的訊息會無限重送。
  `fabbus.Consumer` 自己數次數，第 5 次失敗時 nack 不重送，交給 dead-letter。`x-delivery-limit` 只在消費者當掉、沒 ack 時生效。
- **single active consumer 的 quorum queue 不支援 `basic.get`**，查看內容要用管理介面或 consume。
- **RPC 回覆要 `amq.default` 的 write 權限**（direct reply-to 經預設 exchange），而預設 exchange 能直接送進任何 queue，
  繞過 topic 權限。所以 `fabbus.RpcServer` 一定要用 broker 驗證過的 `user_id` 檢查呼叫者（`callers`）；
  MES 處理批次訊號時也要檢查 `user_id` 與 `source` 是否相符。
- **auto-ack 的 consumer 取消時，已經送到本地緩衝的訊息就丟了**（pika 的 `channel.consume` 產生器取消後不會退回）。
  測試裡一筆一筆 consume 再 cancel 會漏訊息，要用同一個 consume 收完。

## 手動呼叫 RPC

用 `scripts/fab.py` 啟動模擬廠後，在另一個終端機執行：

```sh
poetry run python scripts/rpc.py --as dispatch mes.rpc lot.list '{"state":"WAITING"}'
poetry run python scripts/rpc.py --as dispatch mes.rpc route.list
poetry run python scripts/rpc.py --as mes r2r.rpc recommendation.get '{"lotId":"LOT-0001","equipmentId":"ETCH-DEMO-01","ppid":"ET-DEMO-A","operation":"1100-MAIN-ETCH","waferCount":25}'
```

第三個參數是 JSON 物件，可省略。範例只使用本機展示帳號。`--command-id` 可指定重送時沿用的 ID，
`--timeout` 以秒為單位。CI 的 Python 與 .NET 整合測試都會使用測試專用 RabbitMQ。
