"""讀取 WM-811K（LSWMD.pkl）晶圓圖資料集的共用程式。

其他程式這樣用：
    from lswmd import load_lswmd, CLASSES, DATA_FILE
    df = load_lswmd()
"""
import sys
import pickle
from pathlib import Path

import pandas as pd

# 專案根目錄（這個檔案在 services/defect-inspection/ 底下，往上兩層）
PROJECT_ROOT = Path(__file__).resolve().parents[2]
DATA_FILE = PROJECT_ROOT / "data" / "LSWMD.pkl"
OUTPUT_DIR = PROJECT_ROOT / "output"

# 9 個類別，順序固定：模型輸出的第 0 類是 Center，以此類推
CLASSES = ["Center", "Donut", "Edge-Loc", "Edge-Ring", "Loc",
           "Near-full", "Random", "Scratch", "none"]

# 沒有缺陷標籤的晶圓，用這個字代替空值
UNLABELED = "未標註"


def take_label(value):
    """把 [['Center']] 這種包了兩層的標籤取出裡面的文字 'Center'。

    沒有標籤的資料是空陣列 []，回傳 None。
    """
    if len(value) == 0:
        return None
    return value[0][0]


def load_lswmd():
    """讀取資料集，回傳整理好的 DataFrame（約 81 萬列，第一次讀約 1 分鐘）。

    欄位：
        waferMap        晶圓圖（2D 陣列，0 = 晶圓外、1 = 正常晶粒、2 = 缺陷晶粒）
        dieSize         這片晶圓的晶粒數
        lotName         批號
        waferIndex      在批裡的晶圓編號（整數 1~25）
        trianTestLabel  'Training' / 'Test' / None（欄位名稱是原始資料拼錯）
        failureType     缺陷類型（CLASSES 之一）或 None
    """
    if not DATA_FILE.exists():
        raise FileNotFoundError(
            f"找不到 {DATA_FILE}。請依照 data/README.md 下載資料集。"
        )

    # 這個檔案是用舊版 pandas、Python 2 時代存的：
    # 1. 新版 pandas 找不到 pandas.indexes 模組，告訴它去新位置找
    # 2. 文字要用 latin1 解碼
    sys.modules["pandas.indexes"] = pd.core.indexes
    with open(DATA_FILE, "rb") as f:
        df = pickle.load(f, encoding="latin1")

    df["failureType"] = df["failureType"].map(take_label)
    df["trianTestLabel"] = df["trianTestLabel"].map(take_label)
    df["waferIndex"] = df["waferIndex"].astype(int)
    return df
