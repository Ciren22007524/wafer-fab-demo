# 缺陷檢查（defect-inspection）

用公開的 WM-811K 晶圓圖資料集，判斷晶圓上缺陷晶粒排出的形狀（Center、Edge-Ring、Scratch…）。
形狀可以幫忙推回是哪個製程步驟或機台出問題，之後交給 `services/analytics` 和 FDC 使用。

先依照 [data/README.md](../../data/README.md) 把資料集放到 `data/LSWMD.pkl`。
以下指令都在專案根目錄執行。

## 檔案

| 檔案 | 做什麼 |
| --- | --- |
| `lswmd.py` | 讀資料集的共用程式（處理舊版 pandas 格式、攤平標籤） |
| `viewer.py` | 晶圓檢視 app：選批號看 25 片晶圓，點圖片放大，滑鼠移上去看晶粒座標 |
| `export_images.py` | 把每張有缺陷的晶圓圖存成 PNG，加上統計圖 |
| `prepare_data.py` | 訓練前準備：縮放成 64×64，存成 `output/wafer_data.npz` |
| `model.py` | CNN 模型定義 |
| `train.py` | 訓練模型並用測試集評分，輸出混淆矩陣 |
| `classify_eap_maps.py` | 分類 EAP 從機台取回的晶圓圖（Stream 12） |

## 晶圓檢視 app

```sh
poetry run streamlit run services/defect-inspection/viewer.py
```

第一次讀資料約 1 分鐘。選擇記在網址（`?lot=lot1&wafer=20`），可以直接分享某一片。

## 訓練缺陷分類模型

```sh
poetry run python services/defect-inspection/prepare_data.py
poetry run python services/defect-inspection/train.py
```

- 使用原始資料的 `Training`／`Test` 分法；訓練集再切 10% 當驗證集，挑驗證成績最好的那一輪。
- 類別很不平衡（`none` 14.7 萬張、Near-full 149 張），用類別權重和隨機旋轉／翻轉處理。
- 成績看「各類平均正確率」，不只看整體正確率（全部猜 `none` 也有 85%）。

### 入門版成績（測試集 118,595 張，RTX 3070 Laptop GPU 訓練 15 輪）

| 類別 | 召回率（真的是這類，模型認出幾成） |
| --- | --- |
| Near-full | 100% |
| none | 93% |
| Edge-Loc | 74% |
| Edge-Ring | 70% |
| Random | 61% |
| Donut | 46% |
| Scratch | 39% |
| Loc | 30% |
| Center | 5% |

整體正確率 89.9%，但各類平均只有 57.4%：

- **Center 幾乎認不出來**：大多被猜成 none、Loc、Edge-Loc。
- **Scratch 有 42% 被當成 none**：細線在縮成 64×64 時容易斷掉。
- **驗證集和測試集落差大**：驗證集最好 83.9%，測試集只有 57.4%，而且驗證成績每輪上下跳動。
  原始的 Training／Test 分法兩邊分布不一樣，很多研究會改成重新隨機分層切分。

混淆矩陣在 `output/confusion_matrix.png`。

## 分類 EAP 取回的晶圓圖

EAP 加上 `--wafer-map-dir output/eap-wafer-maps` 時，每片晶圓放回 FOUP 後會用 SECS Stream 12 取回晶圓圖，
存成和 WM-811K 相同編碼的 JSON（0 晶圓外、1 良品、2 缺陷）。用同一個模型分類：

```sh
poetry run python services/defect-inspection/classify_eap_maps.py
```

結果印成表格（片號、批號、加工 chamber、缺陷 die 數、預測類別、信心），並存成 `output/eap-wafer-maps.csv`。
執行方式見 [EAP README](../eap/README.md#執行)。

模擬機台的晶圓圖是展示資料：正常片只有零星缺陷；chamber 壓力異常的片子是 Edge-Ring；手臂卡片那片有一道刮傷。
實測 70 片時，Edge-Ring 10 片全部分對；刮傷那片被分成 Loc，和上面 Scratch 召回率只有 39% 的結果一致。

## 9 個類別

| 類型 | 缺陷晶粒的樣子 |
| --- | --- |
| Center | 集中在晶圓中心 |
| Donut | 中心外圍一圈，正中心是好的 |
| Edge-Ring | 沿著邊緣整整一圈 |
| Edge-Loc | 邊緣的某一段 |
| Loc | 內部某處一團 |
| Scratch | 細長的線或弧線 |
| Random | 大量缺陷散落各處，沒有形狀 |
| Near-full | 幾乎整片都是缺陷 |
| none | 零星缺陷，沒有特定形狀（不代表良率好） |
