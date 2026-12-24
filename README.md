# wafer-fab-demo

[![CI](https://github.com/Ciren22007524/wafer-fab-demo/actions/workflows/ci.yml/badge.svg)](https://github.com/Ciren22007524/wafer-fab-demo/actions/workflows/ci.yml)

晶圓廠 EAP 與良率分析展示。目標是串起
**機台 ⇄ SECS/GEM ⇄ EAP → 缺陷檢查／FDC → 良率分析 → MES** 的流程，
能用公開資料集的部分就用公開資料，其餘用模擬資料並清楚標示。

這個專案延伸自 [array-line-demo](https://github.com/Ciren22007524/array-line-demo)：array-line-demo 在 TFT Array 產線上做了基礎的 EAP → FDC → MES hold 閉環，
wafer-fab-demo 把它延伸到晶圓廠，加上 SEMI E87／E90／E40／E94、資料分析（CNN、PCA、良率）、R2R 與派工。

## 現況

| 路徑 | 內容 | 狀態 |
| --- | --- | --- |
| `services/defect-inspection` | 晶圓圖檢視 app、CNN 缺陷形狀分類（WM-811K） | ✅ 已完成入門版 |
| `services/eap` | 模擬蝕刻機與 EAP：SECS/GEM、E87 載具、E90 晶圓追蹤、E40／E94 工作、Stream 12 晶圓圖 | ✅ 已完成，62 個測試 |
| `services/fdc` | 即時 SPC 管制圖（訂閱 EAP 事件、異常要求 hold）、SECOM 上的 PCA 異常偵測（AUC 0.56，負面結果與原因見 README）、LAM 蝕刻資料上的多變量 FDC（81% 檢出、2.8% 誤報，和單變量 SPC 比較） | ✅ 已完成，36 個測試 |
| `services/mes` | 批次、路線、過站、hold／release、履歷；FDC／良率 hold → EAP PAUSE 的閉環（SQLite、outbox） | ✅ 已完成，47 個測試 |
| `services/analytics` | WM-811K 上形狀 × 批 × 產品的良率分析、共通性分析（模擬機台履歷驗證）、即時晶圓圖監控（chamber 連續同形狀 → hold） | ✅ 已完成，23 個測試 |
| `services/dispatch` | 排程與派工：FIFO／優先順序／CR 規則，即時派工（急件插隊、依交期、定期 PM）與離線模擬比較（負荷 85% 時 CR 準交率 81% 對 FIFO 68%） | ✅ 已完成，另有離線 APS 對照實驗 |
| `services/r2r` | 蝕刻深度的 run-to-run 控制：每個 chamber 一個 EWMA 控制器，track-in 時經 MES → EAP 用 S16F11 調整蝕刻時間，深度超規 → hold | ✅ 已完成，12 個測試 |
| `services/dashboard`、`scripts/fab.py` | 一鍵啟動整座模擬廠（9 個服務）；儀表板：服務狀態、機台、派工排隊、批次與 hold、FDC 管制圖、晶圓圖與 CNN 分類、R2R 深度圖，可開工或自動派工、注入故障、PM 清潔、解除 hold | ✅ 已完成，21 個測試 |

## 技術棧

和機台通訊用 C#，資料分析用 Python，服務間透過 RabbitMQ 傳遞 JSON 事件、批次訊號與 RPC（契約放在 `contracts/`）。

| 模組 | 語言／框架 | 主要套件 |
| --- | --- | --- |
| EAP、模擬機台 | C# / .NET 10 | Secs4Net（SECS/HSMS）、RabbitMQ.Client、xUnit |
| MES | C# / ASP.NET Core | SQLite |
| 缺陷檢查 | Python 3.12 | PyTorch、scikit-learn、pandas |
| FDC | Python 3.12 | scikit-learn、pika、pytest |
| 良率分析 | Python 3.12 | pandas、SciPy、PyTorch、pika |
| R2R、派工 | Python 3.12 | pika、標準函式庫 HTTP 伺服器 |
| 檢視畫面、儀表板 | Python 3.12 | Streamlit、Altair |
| 訊息 | RabbitMQ | |
| CI | GitHub Actions | .NET 測試（EAP、MES）、Python 測試 |

分工原則：EAP 只負責通訊與翻譯（HSMS 連線、E87／E90／E40／E94 狀態機、S12 晶圓圖轉 JSON），
缺陷判斷、異常判斷、要不要 hold 都在下游的 Python 服務決定。

## 架構

```mermaid
flowchart LR
  TOOL["模擬機台<br/>蝕刻機／測試機"]
  EAP["EAP<br/>SECS/GEM · E87 · E90 · E40/E94"]
  DI["defect-inspection<br/>晶圓圖 CNN 分類"]
  FDC["FDC<br/>感測器異常偵測"]
  AN["analytics<br/>良率分析"]
  MES["MES<br/>批次 · hold / release"]
  R2R["R2R<br/>EWMA 蝕刻時間控制"]
  RTD["派工<br/>規則 · PM 排程"]

  TOOL <-- "HSMS" --> EAP
  EAP -- "S12 晶圓圖（JSON）" --> DI
  EAP -- "S6F11 感測器事件" --> FDC
  DI --> AN
  FDC --> AN
  FDC -- "HOLD_LOT" --> MES
  EAP -- "WAFER_MAP" --> AN
  AN -- "HOLD_LOT（chamber 連續同形狀）" --> MES
  EAP -- "METROLOGY（蝕刻深度）" --> R2R
  R2R -- "HOLD_LOT（深度超規）" --> MES
  MES -- "track-in 前取蝕刻時間" --> R2R
  MES -- "等待批次" --> RTD
  RTD -- "track-in · PM" --> MES
  MES -- "track-in（配方參數）· PAUSE / RESUME" --> EAP
```

各模組的公開資料集彼此不是同一批晶圓（例如 SECOM 的感測器資料和 WM-811K 的晶圓圖沒有對應關係），
所以每個模組各自用公開資料驗證方法，模組之間的串接用模擬資料。

## 快速開始

需要 Python 3.12 與 [Poetry](https://python-poetry.org/)。有 NVIDIA 顯卡時會用 GPU 訓練（PyTorch CUDA 12.8）。

```sh
poetry install
```

### 一鍵啟動整座模擬廠

另外需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)；良率監控需要先訓練好 CNN（見下方），沒有模型時會略過。

```powershell
poetry run python scripts/fab.py
```

需要 Docker 或已載入[拓樸](infra/rabbitmq/README.md)的 RabbitMQ。依序建置並啟動 broker、模擬機台、EAP、FDC、良率監控、R2R、MES、派工、儀表板，每個就緒才啟動下一個（約 15 秒）。
打開 <http://127.0.0.1:8501>，在左邊開工、注入故障（`drift` 給 FDC 抓、`focus-ring` 只有良率監控抓得到、`etch-rate` 只有 R2R 抓得到）、
在畫面上解除 hold、做 PM 清潔，或打開自動派工投入一批批次。Ctrl+C 全部停止。細節見 [dashboard README](services/dashboard/README.md)。

### 桌面啟動器

Windows 可在專案資料夾雙擊 **Start Fab.cmd**。把 Python 3.12、Poetry、.NET 10 SDK 和 Docker 準備好並執行一次
`poetry install` 後，按「啟動整廠」。Linux／macOS 也可執行 `poetry run python scripts/fab_launcher.py`，
如果作業系統的 Python 安裝未附帶 Tk，請先安裝 Tcl/Tk 支援。中文顯示需要系統有中文字型。

視窗會顯示每個服務是否啟動、就緒或健康檢查異常。儀表板就緒時會自動開啟瀏覽器。
可從同一畫面停止服務，也可在下次啟動前勾選雙機台。正常啟動會保留 `output/fab` 的展示資料，
外部 RabbitMQ 會繼續執行。首次啟動可能需要下載 RabbitMQ 映像或建置 .NET。

### 在公司電腦上跑（不裝 PyTorch）

`poetry install` 會從 `download.pytorch.org` 下載 CUDA 版 PyTorch，檔案很大，公司網路也可能擋。
只跑模擬廠和測試不需要 PyTorch、資料集或顯卡，用 pip 裝其餘套件即可。以下是 Windows PowerShell 的步驟。

1. 安裝 Git、Python 3.12（不支援 3.13）、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)、Docker Desktop，並先啟動 Docker。
   不能用 Docker 時，改為自己安裝 RabbitMQ 並匯入定義，見 [RabbitMQ README](infra/rabbitmq/README.md#啟動)。
2. 下載並安裝套件（套件清單和 [CI](.github/workflows/ci.yml) 相同，多一個 Streamlit）：

   ```powershell
   git clone https://github.com/Ciren22007524/wafer-fab-demo.git
   cd wafer-fab-demo
   py -3.12 -m venv .venv
   .\.venv\Scripts\python -m pip install -r services/dispatch/requirements-aps.txt "pandas>=3.1.2,<4" "numpy>=2.5.5,<3" "matplotlib>=3.11.2,<4" "scikit-learn>=1.9.1,<2" "scipy>=1.18.1,<2" "pillow>=13,<14" "pytest>=9.2,<10" "pika>=1.3.2,<2" "streamlit>=1.68,<2"
   ```

3. 啟動（第一次會下載 RabbitMQ 映像），看到「全部就緒」後打開 <http://127.0.0.1:8501>：

   ```powershell
   $env:NO_PROXY = "localhost,127.0.0.1"
   .\.venv\Scripts\python scripts/fab.py --fresh
   ```

4. 跑測試（可選；沒有 RabbitMQ 在執行時，匯流排的整合測試會略過）：

   ```powershell
   .\.venv\Scripts\python -m pytest
   dotnet test services/eap/Eap.sln
   dotnet test services/mes/Mes.slnx
   ```

常見問題：

- **卡在 `equipment` 後全部停掉**：設了 `HTTP_PROXY` 卻沒設 `NO_PROXY`，本機的就緒檢查會被送去 proxy。
  `NO_PROXY` 等套件裝完再設，否則 pip 可能抓不到 Windows 的系統 proxy。
- **防火牆跳窗**：模擬機台的 5000 port 監聽所有網路介面。這個展示只需要本機連線，不必允許外部存取。
- **連接埠被占用**：會用到 5000、5672、8084–8088、8501、15672，啟動程式會列出被占用的是哪一個。
- **下載被擋**：安裝需要連到 GitHub、PyPI，第一次啟動需要連到 NuGet 與 Docker Hub。
- **沒有良率監控**：沒有 `output/wafer_cnn.pt` 時會略過，`focus-ring` 故障不會被抓到，其他功能照常。

### 各模組

依照 [data/README.md](data/README.md) 下載 WM-811K，放到 `data/LSWMD.pkl`。

```sh
# 晶圓檢視 app
poetry run streamlit run services/defect-inspection/viewer.py

# 訓練缺陷分類模型
poetry run python services/defect-inspection/prepare_data.py
poetry run python services/defect-inspection/train.py
```

細節見 [defect-inspection](services/defect-inspection/README.md)。

EAP 與模擬蝕刻機需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)：

```sh
cd services/eap
dotnet test
```

完整流程（放上 FOUP → 載具驗證 → 開工 → 取回晶圓圖 → CNN 分類）見 [EAP README](services/eap/README.md)，
事件格式見 [contracts/eap-events.md](contracts/eap-events.md)。

FDC 訂閱 EAP 的事件，用 SPC 管制圖判斷 chamber 壓力，異常時發布 `FDC_ALARM`（要求 hold）：

```sh
poetry run pytest
```

完整流程（broker → 模擬機台 → EAP → FDC，注入 drift／measurement 故障）見 [FDC README](services/fdc/README.md)，
事件格式見 [contracts/fdc-events.md](contracts/fdc-events.md)。

良率分析：WM-811K 上哪些形狀吃掉最多良率、是批次還是產品的問題，以及共通性分析（哪台機台）需要多少批才找得到：

```sh
poetry run python services/analytics/wm811k_yield.py
poetry run python services/analytics/commonality.py
```

即時監控 FDC 看不到的問題（focus ring 磨耗：壓力正常，只有晶圓圖出現 Edge-Ring）見 [analytics README](services/analytics/README.md)，
事件格式見 [contracts/yield-events.md](contracts/yield-events.md)。

MES 接上 FDC 與 EAP 形成閉環：FDC 判異 → MES hold → EAP 暫停機台 → 工程師解除 → 繼續加工、過站：

```sh
cd services/mes
dotnet test
```

五個服務怎麼啟動、展示腳本與實跑結果見 [MES README](services/mes/README.md)，API 見 [contracts/mes-api.md](contracts/mes-api.md)。

R2R 用每片的蝕刻深度調整下一批每個 chamber 的蝕刻時間，補償 chamber 老化；PM2 不調整的話第四批就掉出規格：

```sh
poetry run pytest services/r2r/tests
```

設計、實測（`etch-rate` 故障、碰到調整上限、PM 清潔後恢復）見 [R2R README](services/r2r/README.md)，介面見 [contracts/r2r.md](contracts/r2r.md)。

派工：機台空出來時依規則（FIFO、優先順序、CR）挑下一批，每做 N 批排 PM；離線模擬比較規則：

```sh
poetry run python services/dispatch/simulate.py
```

使用 `--dual-tools` 啟動第二台蝕刻機並共用派工佇列。安裝 APS 依賴後可加 `--aps-shadow`，
在儀表板比較實際 CR 選批與 CP-SAT 建議。離線模擬支援 `--aps --disruptions`，使用相同批次比較基準與故障、hold 情境。安裝與執行方式、比較結果及即時派工實測見 [派工 README](services/dispatch/README.md)，介面見 [contracts/dispatch.md](contracts/dispatch.md)。

LAM 9600 金屬蝕刻資料上的多變量 FDC（PCA 和單變量 SPC 的比較）：

```sh
poetry run python services/fdc/lam_etch.py
```

見 [FDC README](services/fdc/README.md#lam-金屬蝕刻離線驗證)。

## 資料夾

| 路徑 | 內容 |
| --- | --- |
| `data/` | 公開資料集（不放進 git） |
| `output/` | 程式產生的圖片、訓練資料、模型（不放進 git） |
| `services/` | 各模組 |
| `contracts/` | 服務之間的 RabbitMQ／HTTP 契約 |
| `docs/` | [架構與新增服務指南](docs/architecture.md) |
| `infra/` | [RabbitMQ](infra/rabbitmq/README.md) 拓樸與帳號（搬遷中，見 [ADR 0001](docs/adr/0001-rabbitmq-message-bus.md)） |

## 授權

程式碼與文件採用 [MIT License](LICENSE)。

資料集不在這個 repo 裡，也不適用 MIT，各自依來源的條款使用（見 [data/README.md](data/README.md)）：
WM-811K 依 MIR Lab／Kaggle 頁面的條款，SECOM 是 CC BY 4.0，LAM 9600 蝕刻資料的網頁沒有寫授權條款，請自行到來源下載。

程式裡的 token（`demo-token-…`、`mes-demo-token-…` 等）都是公開的展示值，只綁在 127.0.0.1；
真正部署時請用環境變數給自己的 token，不要沿用。
