# EAP 與模擬蝕刻機（C# / .NET 10）

機台自動化程式（EAP）：用 SECS/GEM（HSMS）和一台模擬蝕刻機通訊，處理載具、晶圓、工作與晶圓圖，
把機台事件轉成 JSON 經 RabbitMQ 送給下游。所有機台、批號、片號與數值都是展示資料。

事件格式見 [contracts/eap-events.md](../../contracts/eap-events.md)。
這份程式碼延伸自 [array-line-demo](https://github.com/Ciren22007524/array-line-demo) 的 TFT 產線版本，改成晶圓廠的蝕刻機。

## 模擬機台

```text
  FOUP（25 slot）            機械手臂            chamber
  ┌─────┐                  ┌─────┐           ┌─────┐
  │ LP1 │ ───────────────▶ │ TM  │ ────────▶ │ PM1 │
  └─────┘ ◀─────────────── └─────┘ ◀──────── │ PM2 │
                                              └─────┘
```

- 一個 load port（LP1）、一支機械手臂（TM）、兩個 chamber（PM1、PM2）。
- 每片：FOUP → 手臂 → chamber 加工 3 個 tick → 手臂 → 放回原 slot。手臂每個 tick 只做一個動作。
- 每片加工完回報 chamber 壓力（正常 30.0–30.8 mTorr，以片號為種子的近似常態雜訊，σ≈0.12）；
  放回 FOUP 後可用 Stream 12 取晶圓圖。
- 每片另外回報 integrated metrology 量到的蝕刻深度（CEID 310）：深度 = chamber 速率 × 蝕刻時間 + 雜訊，
  PM2 比 PM1 慢 1.5%，每加工一片速率再掉 0.04%（chamber 老化），`POST /maintenance {"chamber":"PM1"}`（PM 清潔）回到基準。
  蝕刻時間可以由 host 在 S16F11 調整（R2R，見 [R2R README](../r2r/README.md)）。
- 展示用故障（`POST /faults`，只在模擬機台上有）：
  - `measurement`：壓力變成 45 mTorr，那幾片的晶圓圖出現 Edge-Ring。
  - `drift`：壓力每片多偏 0.1 mTorr，慢慢超出範圍，給 FDC 的趨勢規則抓。
  - `focus-ring`：PM2 的 focus ring 磨耗，PM2 加工的晶圓出現 Edge-Ring，壓力正常；FDC 看不到，給良率監控抓
    （見 [analytics README](../analytics/README.md#3-即時良率監控fdc-看不到的-chamber-問題)）。
  - `jam`：手臂拿著晶圓停住，發出 `ROBOT_WAFER_JAM` 警報，那片的晶圓圖出現刮傷（Scratch）。
  - `disconnect`：HSMS 斷線一段時間，機台暫存事件，重連後補送。
  - `recipe-tamper`：機台上的配方被改，開工前的 RMS 檢查會擋下來。
  - `etch-rate`：PM1 蝕刻速率掉 7%，壓力正常，只有蝕刻深度看得出來；給 R2R 抓。

## 實作的 SEMI 標準

| 標準 | 內容 | SECS 訊息 |
| --- | --- | --- |
| GEM | 交握、上線、狀態變數、動態事件報告、警報、遠端指令、配方 | S1F13／F17／F3、S2F33／F35／F37、S6F11、S5F1、S2F41、S7F19／F5 |
| E87 載具管理 | FOUP 放上 load port → 讀 ID → host 確認 → 掃描 slot map → host 確認（帶 ContentMap）→ 加工 → 可取走 | S3F17／F18、CEID 500–503 |
| E90 晶圓追蹤 | 每片的位置狀態（AT_SOURCE／AT_WORK／AT_DESTINATION）與加工狀態（NEEDS_PROCESSING／IN_PROCESS／PROCESSED） | CEID 100、101、600 |
| E40 Process Job | 指定 FOUP、slot、配方的加工工作；PAUSE／RESUME 時跟著改變。PRRECIPEMETHOD=2 可帶配方參數（`PM1.EtchTimeS`、`PM2.EtchTimeS`，F4／F8，配方值 ±10% 內），其他參數或超出範圍就拒絕 | S16F11／F12、CEID 700 |
| E94 Control Job | 依序執行一組 process job，自動開始；同一個 FOUP 的多個 process job 之間 carrier 維持 IN_ACCESS | S14F9／F10、CEID 710 |
| Stream 12 | 晶圓圖：對位設定（列數、行數、bin 代碼）與 bin 資料 | S12F3／F4、S12F15／F16、CEID 800 |

晶圓圖用 host 主動取（S12F3、S12F15），不用機台主動送（S12F9）：機台在晶圓放回 FOUP 時發 `WAFER_MAP_READY`，
EAP 收到後再取，EAP 忙或斷線時機台不用等。

## EAP 負責什麼

- HSMS Active 連線、斷線退避重連、Linktest 與 S1F1 兩層心跳。
- 連線後用 S2F33／S2F35／S2F37 下載事件報告定義，機台端不寫死任何報告。
- 自動驗證載具：FOUP ID 要屬於某個登記的批次、slot map 只能有 EMPTY 和 CORRECTLY_OCCUPIED，
  而且有片的格數要等於批次片數；通過送 `ProceedWithCarrier`，否則 `CancelCarrier`，結果發布成 `CARRIER_CHECK`。
- 開工（`POST /commands/start`）：確認 FOUP 在 load port 上 → RMS 配方檢查（SHA-256 比對 golden）
  → S16F11 建立 process job（批次登記時帶了 `recipeParameters` 就用 PRRECIPEMETHOD=2 送給機台）→ S14F9 建立 control job，機台閒置就開始。
- 晶圓追蹤（E90 的 host 視角）：整理每片的路徑、加工的 chamber 與量測值，`GET /substrates/{waferId}` 查詢。
- 晶圓圖：S12F3＋S12F15 取回，轉成 WM-811K 編碼，發布 `WAFER_MAP`，可另存 JSON 給 defect-inspection 分類。

判斷「這片有沒有問題、要不要 hold」不是 EAP 的工作，交給下游的 FDC 與良率分析。

## HTTP 介面

EAP（設定 `EAP_SERVICE_TOKEN`，至少 32 字元才啟用；預設只綁 `127.0.0.1:8085`，Bearer token 驗證）：

| 方法 | 路徑 | 內容 |
| --- | --- | --- |
| POST | `/lots` | 登記批次 `{lotId, carrierId, waferIds, ppid, recipeParameters?}`，片號依 slot 由小到大；`recipeParameters` 例如 `{"PM1.EtchTimeS": 50.4}`，不合法回 400 `invalid_recipe_parameter` |
| POST | `/commands/start` | `{lotId}`：建立 process job 與 control job 開工 |
| POST | `/commands/pause`、`/commands/resume` | `{lotId}`：S2F41 PAUSE／RESUME |
| GET | `/substrates/{waferId}`、`/substrates?lotId=` | 晶圓追蹤紀錄 |
| GET | `/wafer-maps/{waferId}` | 取回的晶圓圖 |
| GET | `/health` | 不需要 token |

模擬機台（預設 `127.0.0.1:8084`，只供展示）：`GET /state`、`POST /carriers {carrierId, slots}`（放上 FOUP）、
`DELETE /carriers`（取走 FOUP）、`POST /faults {type}`、`POST /maintenance {chamber}`（PM 清潔）；`/state` 另帶每個 chamber 的 `wafersSinceClean`、`etchRateNmPerS`。
`POST /maintenance/records` 讓模擬設備以 S6F11 上報已完成的維修，範例與欄位見 [設備維修紀錄](../../contracts/eap-events.md#設備維修紀錄)。

## 執行

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。在這個資料夾執行：

```sh
dotnet build
dotnet test
```

完整流程（三個終端機）：

```sh
# 1. 模擬機台；--tick-ms 加快動作（預設 2000）
dotnet run --project src/Equipment.Simulator -- --tick-ms 300

# 2. EAP；晶圓圖存到專案的 output/eap-wafer-maps
EAP_SERVICE_TOKEN=demo-token-at-least-32-characters-long \
  dotnet run --project src/Eap.Host -- --wafer-map-dir ../../output/eap-wafer-maps

# 3. 登記批次、放上 FOUP、開工
curl -X POST localhost:8085/lots -H "Authorization: Bearer demo-token-at-least-32-characters-long" \
  -H "Content-Type: application/json" \
  -d '{"lotId":"LOT-0001","carrierId":"FOUP-0001","ppid":"ET-DEMO-A","waferIds":["LOT-0001-01","LOT-0001-02","LOT-0001-03"]}'
curl -X POST localhost:8084/carriers -H "Content-Type: application/json" -d '{"carrierId":"FOUP-0001","slots":[1,2,3]}'
curl -X POST localhost:8085/commands/start -H "Authorization: Bearer demo-token-at-least-32-characters-long" \
  -H "Content-Type: application/json" -d '{"lotId":"LOT-0001"}'
```

只想看事件持續流動時，模擬機台加 `--auto-run`：EAP 完成事件設定、load port 沒有 FOUP 時，
機台自己每次開一批 25 片（不經過 E87／E40／E94）。加 `--amqp amqp://eap:eap-demo-password@127.0.0.1:5672/%2Ffab` 讓 EAP 發布到已載入[拓樸](../../infra/rabbitmq/README.md)的 RabbitMQ。

跑完後在專案根目錄用 CNN 分類取回的晶圓圖：

```sh
poetry run python services/defect-inspection/classify_eap_maps.py
```

實測（`--auto-run`，70 片，中途注入 `measurement` 與 `jam`）：壓力異常的 10 片都被分成 Edge-Ring（信心 0.73–0.98），
其餘正常片分成 none；手臂卡片那片的刮傷被分成 Loc——模型的 Scratch 召回率本來就只有 39%（見 defect-inspection README）。

## 測試

62 個 xUnit 測試，涵蓋：

- 機台模型：25 片 FOUP、手臂一次一個動作、chamber 容量、卡片、E90 狀態、壓力雜訊、drift 與 focus ring 磨耗。
- E87：slot map 決定晶圓所在 slot、取消、CAACK 錯誤碼、ContentMap、加工完可取走。
- E40／E94：建立驗證、依序執行兩個 process job、PAUSE／RESUME 時 job 狀態跟著變、完成後重用同一個 job ID。
- Stream 12：對位設定、bin 資料、不認得的片號、缺陷形狀。
- 配方參數與量測：S16F11 參數檢查、METROLOGY 帶調整後或標稱的蝕刻時間、老化與 PM 清潔。
- 整合（真實 HSMS socket 與 HTTP）：載具自動驗證、RMS、開工到完工的事件順序、斷線 spool 補送、晶圓圖存檔。
- RabbitMQ（測試 broker）：HSMS 到 AMQP 的事件順序、心跳與正常下線。
