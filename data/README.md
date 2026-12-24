# 資料集

這個資料夾放公開資料集，檔案太大不放進 git。

## WM-811K 晶圓圖（`LSWMD.pkl`）

- 內容：811,457 片晶圓的晶圓圖（每格 0 = 晶圓外、1 = 正常晶粒、2 = 缺陷晶粒），
  其中 172,950 片有人工標註的缺陷類型（8 種缺陷 + `none`）。
- 來源：MIR Lab 公開的 WM-811K 資料集，Kaggle 上可搜尋「WM-811K wafer map」下載。
- 論文：M.-J. Wu, J.-S. R. Jang, J.-L. Chen, "Wafer Map Failure Pattern Recognition and
  Similarity Ranking for Large-Scale Data Sets," *IEEE Transactions on Semiconductor
  Manufacturing*, 2015.
- 下載後把 `LSWMD.pkl`（約 2 GB）放在這個資料夾：`data/LSWMD.pkl`。

這個檔案是用舊版 pandas／Python 2 存的，直接 `pd.read_pickle` 會失敗，
請用 `services/defect-inspection/lswmd.py` 的 `load_lswmd()` 讀取。

## SECOM 半導體製程資料（`secom/`）

- 內容：一條半導體產線 1,567 筆生產紀錄、590 個感測器特徵（缺值是 `NaN`），
  每筆標示良品（-1）或不良（1，共 104 筆）與時間戳。
- 來源：UCI Machine Learning Repository 的「SECOM」資料集（McCann & Johnston, 2008），CC BY 4.0。
- 下載解壓後把兩個檔案放成：`data/secom/secom.data`、`data/secom/secom_labels.data`（合計約 5 MB）。
- 給 `services/fdc/secom.py` 驗證 PCA 異常偵測用。

## LAM 9600 金屬蝕刻資料（`lam/`）

- 內容：129 片晶圓的蝕刻過程感測器資料（108 片正常、21 片故意調偏 TCP／RF 功率、壓力、氣體流量或 He chuck），
  分屬三次實驗（29、31、33）。三個 MATLAB 檔：機台參數（`MACHINE_Data.mat`，2.1 MB）、RF 監測（`RFM_DATA.mat`，1.9 MB）、
  光譜（`OES_DATA.mat`，4.7 MB）。原始資料來自 SEMATECH J-88 計畫（Texas Instruments）。
- 來源：Eigenvector Research 的「Metal Etch Data for Fault Detection Evaluation」（eigenvector.com/data/Etch），
  網頁上沒有寫授權條款。
- 論文：B.M. Wise, N.B. Gallagher, S.W. Butler, D.D. White, Jr., G.G. Barna, "A Comparison of Principal Components Analysis,
  Multi-way Principal Components Analysis, Tri-linear Decomposition and Parallel Factor Analysis for Fault Detection in a
  Semiconductor Etch Process," *Journal of Chemometrics*, 13, 379–396, 1999.
- 下載三個檔案放成 `data/lam/MACHINE_Data.mat`、`data/lam/RFM_DATA.mat`、`data/lam/OES_DATA.mat`。
  只有 `MACHINE_Data.mat` 也能跑，其他兩種感測器會略過。
- 給 `services/fdc/lam_etch.py` 驗證多變量 FDC 用。

## BOSCH 矽深蝕刻資料（`bosch/`）

- 內容：10 批 96 片 200 mm 晶圓的蝕刻過程，每 0.2 秒一點，31 個每批都有的機台參數，以及 88 片的 89 點蝕刻深度。
- 來源：Zenodo 上的「A Multi-Model Dataset for BOSCH Plasma-Etching」（doi.org/10.5281/zenodo.17122442），CC BY 4.0。
- `scripts/etch.py` 第一次啟動會自動下載（約 9 MB）並轉檔，也可以單獨執行 `python services/fdc/bosch_data.py`。
  光譜檔（每天約 830 MB）沒有用到，不下載。
