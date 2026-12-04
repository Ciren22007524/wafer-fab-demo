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
