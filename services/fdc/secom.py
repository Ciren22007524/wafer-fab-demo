"""用公開的 SECOM 資料集驗證多變量 FDC：PCA 的 Hotelling T² 與 SPE（Q 統計量）。

SECOM（UCI Machine Learning Repository）：一條半導體產線 1,567 筆生產紀錄、590 個感測器特徵，
每筆標示良品（-1）或不良（1，約 6.6%），附時間戳。下載後放成：

    data/secom/secom.data          特徵，空白分隔，缺值是 NaN
    data/secom/secom_labels.data   標籤與時間："-1 "19/07/2008 11:55:00""

做法（照時間切，不打亂：FDC 只能用過去的資料建模型）：
1. 前 60% 是訓練期，只拿其中的良品建立「正常」的 PCA 模型；後 40% 是測試期。
2. 前處理只用訓練期良品的統計量：去掉缺值超過 50% 或幾乎不變的特徵，用中位數補缺值，標準化。
3. PCA 保留解釋 80% 變異的主成分。T² 看主成分空間裡離中心多遠，SPE 看模型解釋不了的殘差。
4. 管制界限取訓練期良品 T²、SPE 的 99 百分位。測試期任一個超出就判異常。
5. 報告測試期的不良檢出率與良品誤報率，另存 output/secom-fdc.csv 與 output/secom-fdc.png。

    poetry run python services/fdc/secom.py
"""
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from sklearn.decomposition import PCA
from sklearn.metrics import roc_auc_score

PROJECT_ROOT = Path(__file__).resolve().parents[2]
DATA_DIR = PROJECT_ROOT / "data" / "secom"
OUTPUT_DIR = PROJECT_ROOT / "output"

# 特徵欄位的前綴；不能用 "f"，不然 "fail" 也會被當成特徵
FEATURE_PREFIX = "sensor_"
TRAIN_FRACTION = 0.6
MAX_MISSING = 0.5
VARIANCE_KEPT = 0.8
QUANTILE = 0.99


def load(data_dir=DATA_DIR):
    features = pd.read_csv(data_dir / "secom.data", sep=r"\s+", header=None)
    # 時間有引號包住，pandas 會把 "19/07/2008 11:55:00" 當成一個欄位
    labels = pd.read_csv(data_dir / "secom_labels.data", sep=r"\s+", header=None, names=["label", "stamp"])
    timestamp = pd.to_datetime(labels["stamp"], format="%d/%m/%Y %H:%M:%S")
    frame = pd.concat([features.add_prefix(FEATURE_PREFIX),
                       pd.DataFrame({"fail": labels["label"].eq(1), "timestamp": timestamp})], axis=1)
    return frame.sort_values("timestamp", kind="stable").reset_index(drop=True)


def feature_columns(frame):
    return [c for c in frame.columns if c.startswith(FEATURE_PREFIX)]


class PcaMonitor:
    """在「正常」資料上建立 PCA，之後對新資料算 T² 與 SPE。"""

    def fit(self, normal: pd.DataFrame):
        missing = normal.isna().mean()
        usable = normal.loc[:, missing <= MAX_MISSING]
        self.median = usable.median()
        filled = usable.fillna(self.median)
        std = filled.std()
        self.columns = std[std > 1e-8].index
        self.mean, self.std = filled[self.columns].mean(), std[self.columns]
        x = self._scale(normal)
        self.pca = PCA(n_components=VARIANCE_KEPT, svd_solver="full").fit(x)
        t2, spe = self.statistics(normal)
        self.t2_limit, self.spe_limit = np.quantile(t2, QUANTILE), np.quantile(spe, QUANTILE)
        return self

    def _scale(self, frame):
        filled = frame[self.columns].fillna(self.median[self.columns])
        return ((filled - self.mean) / self.std).to_numpy()

    def statistics(self, frame):
        x = self._scale(frame)
        scores = self.pca.transform(x)
        t2 = np.sum(scores ** 2 / self.pca.explained_variance_, axis=1)
        residual = x - self.pca.inverse_transform(scores)
        spe = np.sum(residual ** 2, axis=1)
        return t2, spe

    def flag(self, frame):
        t2, spe = self.statistics(frame)
        return t2, spe, (t2 > self.t2_limit) | (spe > self.spe_limit)


def evaluate(frame):
    """照時間切成訓練期與測試期，回傳 (monitor, 測試期結果表, 摘要)。"""
    split = int(len(frame) * TRAIN_FRACTION)
    train, test = frame.iloc[:split], frame.iloc[split:].copy()
    features = feature_columns(frame)
    monitor = PcaMonitor().fit(train.loc[~train["fail"], features])
    test["t2"], test["spe"], test["flagged"] = monitor.flag(test[features])
    fails, passes = test[test["fail"]], test[~test["fail"]]
    summary = {
        "train": len(train), "test": len(test), "testFails": len(fails),
        "features": len(features), "featuresUsed": len(monitor.columns), "components": monitor.pca.n_components_,
        "detectionRate": float(fails["flagged"].mean()) if len(fails) else float("nan"),
        "falseAlarmRate": float(passes["flagged"].mean()) if len(passes) else float("nan"),
    }
    # 不判異常、隨機挑同樣比例的基準：檢出率若沒明顯高過誤報率，表示模型其實沒有分辨力
    summary["lift"] = summary["detectionRate"] / summary["falseAlarmRate"] if summary["falseAlarmRate"] else float("nan")
    # 不看界限設在哪，只看統計量能不能把不良排在良品前面：0.5 等於亂猜、1.0 完美
    if len(fails) and len(passes):
        summary["aucT2"] = float(roc_auc_score(test["fail"], test["t2"]))
        summary["aucSpe"] = float(roc_auc_score(test["fail"], test["spe"]))
    return monitor, test, summary


def plot(test, monitor, path):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    fig, axes = plt.subplots(2, 1, figsize=(11, 6), sharex=True)
    for ax, column, limit, title in [(axes[0], "t2", monitor.t2_limit, "Hotelling T²"), (axes[1], "spe", monitor.spe_limit, "SPE (Q)")]:
        ok, bad = test[~test["fail"]], test[test["fail"]]
        ax.scatter(ok["timestamp"], ok[column], s=8, c="#7a8ca5", label="pass")
        ax.scatter(bad["timestamp"], bad[column], s=18, c="#d1495b", label="fail")
        ax.axhline(limit, color="black", linestyle="--", linewidth=1, label=f"99% limit {limit:.1f}")
        ax.set_yscale("log")
        ax.set_ylabel(title)
        ax.legend(loc="upper right", fontsize=8)
    axes[0].set_title("SECOM test period: PCA monitoring built on training-period passes")
    fig.tight_layout()
    fig.savefig(path, dpi=120)
    plt.close(fig)


def main():
    if not (DATA_DIR / "secom.data").exists():
        print(f"找不到 {DATA_DIR / 'secom.data'}。依 data/README.md 下載 SECOM 放到 data/secom/。")
        return 1
    frame = load()
    monitor, test, summary = evaluate(frame)
    print(f"訓練期 {summary['train']} 筆（只用良品建模型）、測試期 {summary['test']} 筆，其中不良 {summary['testFails']} 筆")
    print(f"特徵 {summary['features']} 個，前處理後用 {summary['featuresUsed']} 個，PCA 保留 {summary['components']} 個主成分")
    print(f"不良檢出率 {summary['detectionRate']:.1%}、良品誤報率 {summary['falseAlarmRate']:.1%}、"
          f"lift {summary['lift']:.2f}")
    print(f"AUC：T² {summary['aucT2']:.3f}、SPE {summary['aucSpe']:.3f}（0.5 等於亂猜）")
    OUTPUT_DIR.mkdir(exist_ok=True)
    test[["timestamp", "fail", "t2", "spe", "flagged"]].to_csv(OUTPUT_DIR / "secom-fdc.csv", index=False)
    plot(test, monitor, OUTPUT_DIR / "secom-fdc.png")
    print(f"已存成 {OUTPUT_DIR / 'secom-fdc.csv'} 與 {OUTPUT_DIR / 'secom-fdc.png'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
