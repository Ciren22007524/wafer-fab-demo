# 良率分析（analytics）

把缺陷形狀和批號、產品、機台關聯起來，回答「良率損失在哪裡、是批次還是機台的問題、是哪一台」。分三部分：

| 程式 | 資料 | 內容 |
| --- | --- | --- |
| `wm811k_yield.py` | WM-811K（真實） | 每種形狀吃掉多少良率；形狀集中在批、產品，還是隨機出現；slot 與產品的影響 |
| `commonality.py` | WM-811K 的批與標籤（真實）＋機台履歷（**模擬**） | 共通性分析：異常批共同經過哪一台機台；驗證誤報率與需要多少批才找得到 |
| `yield_service.py`、`pattern_monitor.py` | 模擬機台的晶圓圖 | 即時：CNN 分類每片晶圓圖，同一個 chamber 連續出現同一種形狀就要求 MES hold |

WM-811K 只有晶圓圖、批號、批內編號與缺陷標籤，沒有機台履歷；需要機台的部分用模擬資料，並在結果中標明。
以下指令都在專案根目錄執行，結果存到 `output/analytics/`。

## 1. WM-811K：形狀、批、產品

```sh
poetry run python services/analytics/wm811k_yield.py
```

用有標籤的 172,950 片（10,762 批、346 種產品；WM-811K 沒有產品欄位，以晶圓圖尺寸代表產品）。
die 良率 = 良品 die ÷ 晶圓上的 die。

### 哪些形狀吃掉最多良率

`none` 的晶圓也有零星缺陷（良率中位數 90.2%），形狀造成的損失要扣掉這個基本損失才看得出修哪個形狀回收最多：

| 形狀 | 片數 | 良率中位數 | 佔「超出基本損失」的比例 |
| --- | --- | --- | --- |
| Edge-Ring | 9,680 | 86.0% | 17% |
| Edge-Loc | 5,189 | 84.4% | 9% |
| Center | 4,294 | 75.0% | 8% |
| Random | 866 | 52.3% | 8% |
| Loc | 3,593 | 85.8% | 4% |
| Donut | 555 | 74.2% | 3% |
| Near-full | 149 | 12.2% | 2% |
| Scratch | 1,193 | 90.8% | 1% |

（其餘 48% 是 `none` 晶圓裡比中位數差的部分：沒有形狀，但良率偏低。）
Random 與 Near-full 片數少但每片損失大；Scratch 幾乎不影響 die 良率（一條線只壞幾顆 die）。

### 形狀是批次的問題、產品的問題，還是偶發？

如果某個形狀是批次層級的原因造成（機台、批次處理），同一批會出現好幾片。比較方法：
「同一批有 5 片以上同形狀」的晶圓佔該形狀的比例，對照「同一產品內把標籤隨機打散」20 次的結果。
在產品內打散是關鍵：產品之間的形狀比例差很多，不控制產品會把產品差異誤當成批次集中。
只用有標籤 >= 20 片的 6,504 批（WM-811K 很多批只有一兩片有標籤）。

| 形狀 | 觀察值 | 產品內打散 | 倍數 | 來自「該形狀佔一半以上」的產品 |
| --- | --- | --- | --- | --- |
| Edge-Loc | 16.7% | 3.8% | **4.4** | 15% |
| Loc | 11.5% | 4.7% | 2.5 | 6% |
| Random | 43.8% | 20.2% | 2.2 | 16% |
| Donut | 25.8% | 12.1% | 2.1 | 8% |
| Center | 32.2% | 29.4% | 1.1 | 9% |
| Edge-Ring | 95.1% | 92.2% | 1.0 | **81%** |
| Scratch | 0.8% | 0.2% | （太少，無意義） | 8% |

三種情況：

- **批次層級**：Edge-Loc、Loc、Random、Donut 明顯集中在某些批，是用共通性分析追機台的對象（第 2 部分用 Edge-Loc）。
- **產品層級**：Edge-Ring 看起來最集中（95%），但打散後也有 92%，因為它幾乎都來自少數產品：
  81% 的 Edge-Ring 晶圓所在的產品，一半以上的晶圓都是 Edge-Ring（例如尺寸 38x36 的產品，2,127 片有 2,123 片）。
  這可能是那些產品本身的邊緣問題，也可能是資料集只對這些產品標了這一類；不管哪一種，在這份資料上它都不是機台訊號。
- **偶發**：Center、Scratch 和打散後差不多，沒有批次集中的跡象。

### slot 與產品

- **slot（批內第幾片）沒有影響**：有沒有形狀 × slot 的卡方檢定 p = 0.52；形狀組成 × slot 的 p = 0.011，
  但 25 個 slot × 9 類的表格很大，逐 slot 看沒有一致的趨勢（`slot-effect.png`）。
- **產品影響很大**：片數 >= 1000 的 31 種產品之間形狀比例差很多（p ≈ 0），例如 Edge-Loc 從 0% 到 10%、Center 0% 到 12%。

圖：`pattern-loss-and-clustering.png`（損失與批內集中）、`slot-effect.png`、`stacked-maps.png`
（片數最多的產品 25x27 上，每種形狀疊起來的缺陷頻率，可以看出形狀的典型位置）。

## 2. 共通性分析（commonality analysis）

```sh
poetry run python services/analytics/commonality.py
```

良率工程師最常用的追查方法：把一段期間的批分成異常批與正常批，對每一站的每一台機台，
比較經過它的批的異常比例和其他機台，用單尾 Fisher 精確檢定，再對全部（站 × 機台）做 Benjamini–Hochberg 校正。
結果是依 p 值排序的清單，工程師從最上面開始查。

**驗證方式**：WM-811K 的真實批與真實標籤（有標籤 >= 20 片的 6,504 批；異常批 = 有 >= 3 片 Edge-Loc，231 批、3.6%），
加上**模擬的機台履歷**：4 站共 16 台機台／chamber（`ROUTE`），每批隨機分派。
植入的方法是把一部分異常批換到 `ETCH-02-PM2`（和它上面的正常批交換，各機台批數不變），代表「這台機台造成了 x% 的異常批」。
每格重複 200 次。這量的是方法在這種資料量下的能力，不代表 WM-811K 的晶圓真的經過哪台機台。

**誤報**（沒有植入時，任何一台被判有問題）：100 批 0.5%、300 批 4%、1000 批 3%，在 BH 控制的 5% 以內。

**檢出率**（植入的機台排第一，而且校正後 q < 0.05）：

| 該機台造成的異常批比例 | 100 批 | 300 批 | 1000 批 |
| --- | --- | --- | --- |
| 10% | 0% | 2% | 6% |
| 20% | 2% | 4% | 48% |
| 30% | 3% | 22% | 92% |
| 50% | 14% | 74% | 100% |

**排第一的比例**（不管顯著與否；16 台隨機猜約 6%）：

| 該機台造成的異常批比例 | 100 批 | 300 批 | 1000 批 |
| --- | --- | --- | --- |
| 10% | 7% | 22% | 47% |
| 20% | 29% | 50% | 86% |
| 30% | 40% | 68% | 99% |
| 50% | 60% | 98% | 100% |

解讀：

- 異常批只有 3.6% 時，幾百批裡只有十來批異常，就算有一台機台造成三成，統計上也很難確定。
  要在校正後顯著，大約要 1000 批；但在 300 批時它已經有三分之二的機會排在清單第一，實務上工程師就會先查它。
- 這說明共通性分析適合「持續累積一段期間」的追查，不適合用幾批就下結論；反過來說，看到清單第一名但 q 不顯著時，
  合理的動作是加查（看那台機台的 FDC、維修紀錄），而不是直接 hold 機台。
- 範例（500 批、植入 30%）：`ETCH-02-PM2` 排第一，異常比例 7.2% 對其他 1.6%（勝算比 4.8），但 q = 0.25 不顯著。

## 3. 即時良率監控：FDC 看不到的 chamber 問題

```text
機台 ──HSMS──▶ EAP ──WAFER_MAP──▶ yield_service（CNN＋每 chamber 規則）──YIELD_ALARM (HOLD_LOT)──▶ MES ──PAUSE──▶ EAP
```

- EAP 在每片晶圓放回 FOUP 後用 Stream 12 取回晶圓圖，發布 `WAFER_MAP`（帶加工的 chamber）。
- `yield_service.py` 用 defect-inspection 訓練的 CNN 分類，每個「機台 × chamber」記最近 5 片的形狀；
  同一種形狀（`none` 以外）在最近 5 片出現 3 片以上、而且這一片也是，就發 `YIELD_ALARM` 要求 hold。
  CNN 信心低於 0.6 的當成 `none`（不確定就不算）。單片的形狀可能是來料或偶發，同一個 chamber 連續出現才指向 chamber 本身。
- 每筆 ALARM 都要求 hold，MES 在批次已有未解除的 `YIELD_PATTERN` hold 時只記履歷（和 FDC 相同的規則，兩種原因各自判斷）。
- 事件格式見 [contracts/yield-events.md](../../contracts/yield-events.md)。

模擬機台新增 `focus-ring` 故障：PM2 的 focus ring 磨耗，PM2 加工的晶圓邊緣出現 Edge-Ring，**chamber 壓力完全正常**。
這是 FDC 看不到的問題（FDC 只監控壓力），只有晶圓圖看得出來。

### 執行

也可以用 `poetry run python scripts/fab.py --no-dashboard` 一次啟動全部服務（見 [dashboard README](../dashboard/README.md)）。

六個終端機（專案根目錄）：broker、模擬機台、EAP、FDC、MES 的指令和 [MES README](../mes/README.md#執行) 相同，另外加上：

```powershell
poetry run python services/analytics/yield_service.py --amqp amqp://yield:yield-demo-password@127.0.0.1:5672/%2Ffab --log output/yield-events.jsonl
```

需要先訓練好 `output/wafer_cnn.pt`（見 [defect-inspection](../defect-inspection/README.md)）。然後：

```powershell
$env:MES_SERVICE_TOKEN = "mes-demo-token-at-least-32-characters"; powershell -ExecutionPolicy Bypass -File services/analytics/demo.ps1
```

腳本：建立批次 → track-in → FDC 建好界限（16 片）後注入 `focus-ring` → 等 YIELD hold 與機台 PAUSE
→ 換 focus ring（清除故障）、解除 → 第一站完成 → 第二站完成，印出 hold 與履歷。

### 實測

```text
hold #1 YIELD_PATTERN on LOT-0201-22: PM2 Edge-Ring 3/5 wafers (LOT-0201-18,LOT-0201-20,LOT-0201-22) confidence 0.95
FDC holds since the fault: 0 (chamber pressure never left its limits)
HOLD → EAP_PAUSE → RELEASE（focus ring replaced on PM2）→ EAP_RESUME → TRACK_OUT 1100 → … → TRACK_OUT 1200 COMPLETED
```

- 50 片晶圓圖：PM2 的 3 片 Edge-Ring 都分對（信心 0.68、0.74、0.95），其餘 47 片都是 `none`，沒有誤判。
  最低的 0.68 離門檻 0.6 不遠：模擬的 Edge-Ring 比 WM-811K 的典型 Edge-Ring 稀疏，CNN 不是每片都很有把握。
- 故障後 FDC 沒有任何 hold：壓力一直在管制界限內。
- 晶圓圖要等晶圓放回 FOUP 才取得，比壓力量測晚幾片；hold 時 PM2 已經多做了幾片。
  這是晶圓圖監控的代價，也是為什麼有感測器能看的參數還是交給 FDC。

分類結果與 ALARM 都記在 `--log` 指定的 JSONL（`WAFER_CLASSIFIED`、`YIELD_ALARM`），可以拿來做離線的 chamber 比較。

## 測試

```sh
poetry run pytest services/analytics/tests
```

23 個測試（合成資料，已知正確答案）：

- WM-811K 分析：die 計數與良率、扣除基本損失、批內集中對照產品內打散（產品層級的形狀不會被誤判成批次集中）、
  小批排除、slot 效應的卡方檢定、疊圖。
- 共通性分析：BH 校正、壞批全在某台時排第一且顯著、樣本太少的機台不檢定、植入不改變機台批數、
  無植入很少誤報且強植入找得到。
- 即時監控：晶圓圖解碼、同 chamber 連續同形狀才 ALARM、chamber 分開、window 跨批與移出、低信心當 none、
  重送／倒退／壞資料、沒有批號時不要求 hold，以及RabbitMQ 整合測試（事件、批次訊號與 JSONL 紀錄）。

## 之後

- 共通性分析接上 MES 的真實履歷（目前只有一台機台，等多機台時才有意義）。
- 用 `yield-events.jsonl` 的分類結果做 chamber 之間的良率比較。
- CNN 對 Scratch、Center 的召回率低（見 defect-inspection），這兩類目前不適合用來 hold。
