# etch-eap-ees-demo

[![CI](https://github.com/Ciren22007524/wafer-fab-demo/actions/workflows/ci.yml/badge.svg)](https://github.com/Ciren22007524/wafer-fab-demo/actions/workflows/ci.yml)

一台蝕刻機的 EAP／EES 展示。模擬機台重播**真實的矽深蝕刻感測訊號**（BOSCH 公開資料集），
EAP 用 SECS/GEM 控制機台、收集訊號，FDC 判斷每一片是否異常，R2R 依量到的深度調整下一片的蝕刻時間。

![第 8 批第 8 片多點了一次火，FDC 讓機台暫停](docs/images/etch-dashboard.png)

> 想先認識製程流程，可以玩 [`game/`](game/README.md)：自己排製程順序、蓋產線的網頁小遊戲，直接打開 `game/index.html`。

## 流程

```mermaid
flowchart LR
  DATA[("BOSCH 資料集<br/>10 批 96 片")] --> TOOL["模擬蝕刻機<br/>重播 31 個感測訊號"]
  TOOL <-- "SECS/GEM（HSMS）" --> EAP["EAP"]
  EAP -- "感測訊號<br/>fab.trace" --> FDC["FDC"]
  EAP -- "事件、深度<br/>fab.events" --> R2R["R2R"]
  EAP -- "事件" --> MES["MES"]
  FDC -- "異常 → hold" --> MES
  R2R -- "下一片的蝕刻時間" --> EAP
  MES -- "開工、暫停、繼續" --> EAP
```

| 步驟 | 做什麼 | SECS 訊息 |
| --- | --- | --- |
| 1. 開工 | EAP 核對 FOUP ID、slot map、配方內容，再下開工指令 | S3F17、S7F5、S16F11、S14F9 |
| 2. 加工 | 機台一次一片，以 60 倍速重播感測訊號（一片約 11 秒） | S6F11 |
| 3. 收集 | EAP 要求每 0.2 秒取樣，機台每 25 點送一次 | S1F11、S2F23、S6F1 |
| 4. FDC | 每片做完算主蝕刻的平均，超過 4σ 就 hold 整批；機台做完目前這片，不再拿下一片 | S2F41 PAUSE |
| 5. 量測 | 回報這片的平均蝕刻深度；資料集沒量的 8 片標「未量測」 | S6F11 |
| 6. R2R | 用深度偏差調整下一片的蝕刻時間（±9% 以內） | S2F41 ADJUST_ETCH_TIME（自訂） |
| 7. 解除 | 工程師在儀表板填處理說明、解除 hold，機台繼續 | S2F41 RESUME |

## 哪些是真的、哪些是模擬的

| 項目 | 來源 |
| --- | --- |
| 31 個感測訊號、時間間隔 | 真實資料，原值重播 |
| 蝕刻深度（600 秒） | 真實量測，每片 89 點的平均 |
| 每批越後面的片越淺 | 真實現象：10 批都有，每片約淺 0.06–0.16 µm |
| 第 8 批第 8 片的異常 | 真實紀錄：主蝕刻前多點了一次火。原因資料集沒有說明 |
| R2R 調整後的深度 | **推算**：實測深度 × 蝕刻時間 ÷ 600，假設深度和時間成正比 |
| 故障（壓力、RF 反射、氦氣、氣體流量） | **注入**：真實訊號乘上倍率。資料集沒有故障標記 |
| 機台、FOUP、批號、規格 ±1.5 µm | **模擬**，是展示設定 |

## 結果

FDC 界限用第 1–5 批（7 月，50 片）計算，拿沒看過的第 6–10 批（46 片）驗證：

- 誤報 0 片：45 片沒有異常紀錄的都沒有警報，其中 2 片超過 3σ，只記警告。
- 第 8 批第 8 片會警報。抓到它的「點火次數」規則是看過這筆資料後才加的，不能當成檢出率。
- 注入四種故障，45 片都抓到，而且指出正確的訊號（壓力 +5%、RF 反射 +10%、氦氣流量 ×2、Gas5 −3%）。

R2R（離線計算，88 片有量測的，目標 44.2 µm）：

| | 標準差 | 最大偏差 |
| --- | --- | --- |
| 不調整（真實量測） | 0.40 µm | 1.26 µm |
| 逐片調整（推算） | 0.22 µm | 0.65 µm |

## 啟動

需要 Python 3.12、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 Docker。

```sh
python -m venv .venv
.venv/bin/python -m pip install -r requirements-etch.txt
.venv/bin/python scripts/etch.py
```

Windows 把 `.venv/bin/python` 換成 `.\.venv\Scripts\python`。第一次會從 Zenodo 下載約 9 MB 的資料。
看到「全部就緒」後打開 <http://127.0.0.1:8501>，選一批開工；Ctrl+C 停止。

公司網路需要連得到 Zenodo、PyPI、NuGet、Docker Hub。有設 `HTTP_PROXY` 時，裝完套件後要再設 `NO_PROXY=localhost,127.0.0.1`。

測試：

```sh
.venv/bin/python scripts/smoke_etch.py                     # 整站驗收，用合成的短資料
.venv/bin/python scripts/smoke_etch.py --bosch data/bosch  # 用真實資料，約 3 分鐘
dotnet test services/eap/Eap.sln
```

## 和實際工廠的差異

- **RabbitMQ 代替 TIBCO Rendezvous**：工廠常用的 TIBCO 是商業授權軟體，這裡用開源的 RabbitMQ 傳送服務之間的訊息。
- **感測訊號走 SECS Trace**：實際工廠的大量訊號常走另一條介面 EDA／Interface A。這裡為了簡化，用同一條 SECS 連線收，
  但在 RabbitMQ 上和事件分開（`fab.trace`、`fab.events`），訊號多的時候不會擠掉事件。
- **蝕刻時間可以連續調整**：BOSCH 製程由 100 個 6 秒循環組成，實際上只能增減整個循環（一個循環約 0.44 µm）。
- **量測接在加工後面**：深度量測通常在另一台機台，結果會晚很多，R2R 也就比較慢反應。
- **訊號的單位**：資料集沒有寫單位。畫面上的 W、V、sccm 是依數值範圍推論的。

## 程式在哪

| 路徑 | 內容 |
| --- | --- |
| `services/eap/src/Equipment.Simulator` | 模擬機台；重播在 `BoschReplay.cs`、`Traces.cs` |
| `services/eap/src/Eap.Host` | EAP；訊號收集在 `TraceCollector.cs` |
| `services/fdc` | 資料下載與轉檔 `bosch_data.py`、判斷 `trace_fdc.py` |
| `services/r2r` | EWMA 控制器 |
| `services/mes` | 批次、hold、解除 |
| `services/dashboard/etch_app.py` | 儀表板 |
| `contracts/` | 訊息格式；感測訊號見 [trace-data.md](contracts/trace-data.md) |

改做蝕刻站之前的整廠版（晶圓圖 CNN、良率、派工）仍可執行，見 [docs/full-fab.md](docs/full-fab.md)。

## 資料來源與授權

Sayyed 等人，*A Multi-Model Dataset for BOSCH Plasma-Etching*，Zenodo，[10.5281/zenodo.17122442](https://doi.org/10.5281/zenodo.17122442)，
CC BY 4.0。機台是 SPTS Omega i2L DSi Rapier，200 mm 晶圓。資料不在這個 repo 裡；本專案把它轉成重播檔，並只取 31 個每批都有的參數。

程式碼採用 [MIT License](LICENSE)。程式裡的密碼與 token 都是公開的展示值，只綁在 127.0.0.1。
