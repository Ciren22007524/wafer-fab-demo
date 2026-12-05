# FDC（Python）

從機台量測判斷製程異常，異常時要求 MES hold。分兩部分：

| 程式 | 內容 |
| --- | --- |
| `fdc_service.py` | 即時 FDC：訂閱 EAP 的 MQTT 事件，SPC 管制圖判斷 chamber 壓力，發布 `FDC_ALARM`／`FDC_WARNING` |
| `secom.py` | 離線驗證多變量方法：在公開的 SECOM 資料集上用 PCA 的 T² 與 SPE 偵測不良 |

事件格式見 [contracts/fdc-events.md](../../contracts/fdc-events.md)。

## 即時 FDC：SPC 管制圖

- 每個「機台 × chamber × 配方 × 參數」一張個別值管制圖（I chart）。chamber 和配方不同，正常值本來就不同，不能共用界限。
- 前 N 筆（`--baseline`）算界限：先用中位數與 MAD 排除明顯異常點，再用平均與標準差。
  要排除的超過 20% 時不排除：點數少時 MAD 可能估得太小，把正常點也當成異常（和 MES 一起實跑時遇到，見下方）。
- 判異用 Western Electric 規則：超出 3σ 是 ALARM，帶 `HOLD_LOT`；其他規則（2 of 3 超過 2σ、4 of 5 超過 1σ、
  連續 8 點同側、連續 6 點趨勢）是 WARNING，用來在超出界限前提早看到偏移。
- 每筆 ALARM 都要求 hold，要不要真的再 hold 由 MES 決定：批次目前有沒有 hold、hold 何時被解除只有 MES 知道。
  早期版本是 FDC 自己記「這批 hold 過了」，結果工程師解除後再出現的真異常不會再 hold，和 MES 一起實跑時發現後改掉。
- 丟掉重送（同一個 `eventId`）與倒退（同一個 epoch 內 `seq` 變小）的事件。

### Phase I 要多少筆

界限是估出來的，基準資料太少時 σ 常被低估、界限太窄、誤報變多。穩定製程（常態分布）各跑 500 點、200 次的平均：

| `--baseline` | 每 500 點的 ALARM 誤報 | 每 500 點的 WARNING |
| --- | --- | --- |
| 20 | 6.6 | 16.8 |
| 30 | 3.5 | 13.1 |
| 50 | 2.4 | 10.7 |
| 100 | 1.9 | 9.6 |
| 真實界限（理論值） | 1.35 | — |

ALARM 會 hold 批次，誤報的代價高，所以預設用 30；實務上通常用更長期的歷史資料建立界限。
WARNING 本來就比較常出現（多條規則合在一起），所以只通知、不 hold。

## 執行

需要 MQTT broker。沒有 Docker／Mosquitto 時，可以用內附的開發用 broker（amqtt，只綁 127.0.0.1）：

```sh
# 專案根目錄，四個終端機
poetry run python services/fdc/dev_broker.py
poetry run python services/fdc/fdc_service.py --broker localhost:1883 --log output/fdc-events.jsonl

cd services/eap
dotnet run --project src/Equipment.Simulator -- --auto-run --tick-ms 100
EAP_SERVICE_TOKEN=demo-token-at-least-32-characters-long dotnet run --project src/Eap.Host -- --mqtt localhost:1883
```

等管制圖建好（每個 chamber 收滿 baseline 筆）後注入故障：

```sh
curl -X POST localhost:8084/faults -H "Content-Type: application/json" -d '{"type":"drift"}'        # 壓力每片 +0.1 mTorr
curl -X POST localhost:8084/faults -H "Content-Type: application/json" -d '{"type":"measurement"}'  # 壓力 45 mTorr
curl -X POST localhost:8084/faults -H "Content-Type: application/json" -d '{"type":"clear"}'
```

實測（`--baseline 20`，約 100 片後注入 drift，之後再注入 measurement）：

- drift：PM1 先出現兩次 `FOUR_OF_FIVE_BEYOND_1_SIGMA` WARNING，再過兩片才超出 3σ 變成 ALARM 並要求 hold；
  PM2 先出現 `SIX_TRENDING`。也就是趨勢規則比 3σ 早一步看到偏移。
- measurement（45 mTorr）：第一片就 ALARM 並要求 hold。
- drift 之前有 1 次 WARNING 誤報，和上表的預期一致。

## SECOM 離線驗證

SECOM（UCI Machine Learning Repository）：1,567 筆生產紀錄、590 個感測器特徵、約 6.6% 不良。
依 [data/README.md](../../data/README.md) 下載後：

```sh
poetry run python services/fdc/secom.py
```

照時間切（前 60% 訓練、後 40% 測試，不打亂），只用訓練期的良品建立 PCA 模型，
T² 或 SPE 超過訓練期良品的 99 百分位就判異常，報告測試期的不良檢出率、良品誤報率，
另存 `output/secom-fdc.csv` 與 `output/secom-fdc.png`。

### 結果：在 SECOM 上幾乎分不出不良

訓練期 940 筆、測試期 627 筆（不良 28 筆）；590 個特徵前處理後剩 444 個，PCA 保留 80 個主成分：

| 指標 | 結果 |
| --- | --- |
| 不良檢出率 | 17.9% |
| 良品誤報率 | 14.0%（設計值 1%） |
| AUC（T²／SPE） | 0.505／0.559（0.5 等於亂猜） |

改變保留的變異比例只是在檢出與誤報之間交換，分辨力（lift 約 1.2–1.5）沒有改善：

| 保留變異 | 主成分 | 檢出率 | 誤報率 |
| --- | --- | --- | --- |
| 50% | 29 | 7.1% | 6.2% |
| 70% | 58 | 14.3% | 10.2% |
| 80%（預設） | 80 | 17.9% | 14.0% |
| 90% | 120 | 57.1% | 39.1% |

這是誠實的負面結果，原因有兩個：

- **標籤不是 FDC 要抓的東西。** SECOM 的良／不良是最終測試結果，大多數不良和這些感測器沒有直接關係。
  T² 抓到的不良是 0 筆，被它判異常的是少數數值大到 10⁸–10⁹ 的紀錄。這些比較像感測器讀值異常，
  正好是 FDC 該抓的「機台異常」，只是不對應到不良標籤。
- **製程隨時間漂移。** 測試期良品的誤報率是 14%，遠高於設計的 1%，表示測試期的正常狀態已經和訓練期不同；
  不良率也從訓練期的 8.1% 變成測試期的 4.5%。實務上 FDC 模型要定期用新的正常資料重建，或改用遞迴更新的 PCA。

要從 SECOM 預測不良，需要用標籤做有監督的特徵選擇與分類。那是良率分析（analytics）的題目，不是 FDC。

## 測試

```sh
poetry run pytest
```

29 個測試：判異規則、界限估計（含少量基準時不過度排除）、誤報率隨 baseline 變化、去重與倒退、
每 chamber／配方分開的管制圖、每筆 ALARM 都要求 hold、真實 MQTT broker 的整合測試（含 Last Will 與狀態 topic），
以及用合成資料測試 SECOM 的流程。

FDC 和 MES、EAP 一起跑的完整閉環（hold → 機台 PAUSE → 解除 → RESUME）見 [MES README](../mes/README.md)。

## 之後

- LAM 金屬蝕刻資料（Eigenvector Research）：多變量時間序列，把 PCA 方法用在批次內的感測器軌跡。
- 機台模擬器目前只回報一個參數（chamber 壓力）；多參數時可以把 PCA 監控接到即時服務。
