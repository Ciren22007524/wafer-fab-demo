"""用公開的 LAM 9600 金屬蝕刻資料驗證多變量 FDC：每片晶圓的感測器軌跡 → PCA 的 T² 與 SPE。

資料（Eigenvector Research，原始資料來自 SEMATECH J-88 計畫）：129 片晶圓分屬三次實驗（29、31、33，
彼此相隔數週，正常狀態的平均與共變異都不同），其中 21 片故意調偏 TCP 功率、RF 功率、壓力、BCl3／Cl2 流量或
He chuck。三種感測器各一個檔，下載方式見 data/README.md：

    data/lam/MACHINE_Data.mat   機台參數 21 個（流量、壓力、RF、TCP…），每秒一筆，步驟 4、5 是主蝕刻
    data/lam/RFM_DATA.mat       RF 監測 70 個（電壓、電流、相位的諧波）
    data/lam/OES_DATA.mat       光譜 43 個波長 × 3 個位置

做法：
1. 每片轉成一列特徵：每個感測器在每個步驟的平均與標準差，加上步驟的長度（RFM、OES 沒有步驟欄，整片一起算）。
   另一種做法（multiway PCA）：每個步驟重新取樣成固定點數，整條軌跡攤平成一列。
2. 每次實驗用自己的正常晶圓中心化，標準差用三次實驗合併的組內標準差：實驗之間的差異是「換了一個正常狀態」，
   不是異常（等同 PM 後重新建立基準）。也報告不分實驗、直接共用一組平均的結果做對照。
3. PCA 保留解釋 VARIANCE_KEPT 變異的主成分。T² 與 SPE 的 99% 界限用 10 折交叉驗證的統計量估
   （g·χ²(h) 配平均與變異數），任一個超出就判異常。
4. 正常晶圓的誤報率用 leave-one-out：每次拿掉一片重建模型再判斷那一片，不用建模型的資料自己評自己。
   故障晶圓用全部正常晶圓建的模型判斷。
5. 對照組：每個特徵各自一張 3σ 管制圖（單變量 SPC），任一張超出就判異常。

    poetry run python services/fdc/lam_etch.py
"""
import sys
from dataclasses import dataclass
from pathlib import Path

import numpy as np
import pandas as pd
from scipy import stats

PROJECT_ROOT = Path(__file__).resolve().parents[2]
DATA_DIR = PROJECT_ROOT / "data" / "lam"
OUTPUT_DIR = PROJECT_ROOT / "output"

SOURCES = {"machine": ("MACHINE_Data.mat", "LAMDATA"), "rfm": ("RFM_DATA.mat", "RFMDATA"), "oes": ("OES_DATA.mat", "OESDATA")}
MAIN_ETCH_STEPS = (4, 5)
RESAMPLE_POINTS = 40
MIN_ROWS = 20
VARIANCE_KEPT = 0.8
CONFIDENCE = 0.99
UNIVARIATE_SIGMA = 3.0
CV_FOLDS = 10


@dataclass
class Wafer:
    wafer_no: str  # 4 位數，三種感測器共用（l2915、r2915、s2915 是同一片）
    experiment: str
    fault: str | None
    data: np.ndarray  # 每列一個時間點
    variables: list


def _strings(array):
    return [str(s).strip() for s in np.atleast_1d(array)]


def load(source, data_dir=DATA_DIR):
    """讀一種感測器的資料，回傳 Wafer 清單。資料筆數太少的晶圓（資料不完整）排除。"""
    from scipy.io import loadmat

    filename, key = SOURCES[source]
    raw = loadmat(data_dir / filename, squeeze_me=True, struct_as_record=False)[key]
    if hasattr(raw, "variables"):
        variables = _strings(raw.variables)
    else:  # OES：只有波長，三個位置各 43 個
        waves = np.atleast_1d(raw.wave_axis)
        per = len(waves) // 3
        variables = [f"L{i // per + 1} {w:g}nm" for i, w in enumerate(waves)]
    wafers = []
    for group, names, faults in ((raw.calibration, raw.calib_names, None), (raw.test, raw.test_names, raw.fault_names)):
        fault_list = _strings(faults) if faults is not None else None
        for i, (data, name) in enumerate(zip(_cells(group), _strings(names))):
            data = np.asarray(data, dtype=float)
            if data.ndim != 2 or data.shape[0] < MIN_ROWS:
                continue
            wafers.append(Wafer(name[1:5], name[1:3], fault_list[i] if fault_list else None, data, variables))
    return wafers


def _cells(group):
    """MATLAB 的 cell 陣列：squeeze_me 會把只有一格的 cell 直接變成那個矩陣。"""
    if isinstance(group, np.ndarray) and group.dtype == object:
        return list(group)
    return [group]


def _signal_columns(variables):
    """時間與步驟編號不是感測器。"""
    return [j for j, v in enumerate(variables) if v.lower() not in ("time", "step number")]


def _segments(wafer):
    """主蝕刻的各段：機台資料依步驟切，其他資料整片一段。"""
    if "Step Number" in wafer.variables:
        step = wafer.data[:, wafer.variables.index("Step Number")]
        return [(f"S{s}", wafer.data[step == s]) for s in MAIN_ETCH_STEPS]
    return [("all", wafer.data)]


def summary_features(wafer):
    """每個感測器在每一段的平均與標準差，加上每一段的長度。"""
    cols = _signal_columns(wafer.variables)
    out = {}
    for label, rows in _segments(wafer):
        out[f"{label} length"] = float(len(rows))
        for j in cols:
            values = rows[:, j] if len(rows) else np.array([np.nan])
            out[f"{label} {wafer.variables[j]} mean"] = float(np.mean(values))
            out[f"{label} {wafer.variables[j]} std"] = float(np.std(values)) if len(values) > 1 else np.nan
    return out


def trajectory_features(wafer, points=RESAMPLE_POINTS):
    """multiway PCA：每一段重新取樣成固定點數（依時間比例對齊），整條軌跡攤平成一列。"""
    cols = _signal_columns(wafer.variables)
    out = {}
    grid = np.linspace(0, 1, points)
    for label, rows in _segments(wafer):
        if len(rows) < 2:
            for j in cols:
                for k in range(points):
                    out[f"{label} {wafer.variables[j]} t{k:02d}"] = np.nan
            continue
        position = np.linspace(0, 1, len(rows))
        for j in cols:
            resampled = np.interp(grid, position, rows[:, j])
            for k in range(points):
                out[f"{label} {wafer.variables[j]} t{k:02d}"] = float(resampled[k])
    return out


def feature_table(wafers, features=summary_features):
    frame = pd.DataFrame([features(w) for w in wafers])
    frame.insert(0, "wafer", [w.wafer_no for w in wafers])
    frame.insert(1, "experiment", [w.experiment for w in wafers])
    frame.insert(2, "fault", [w.fault for w in wafers])
    return frame


def feature_columns(frame):
    return [c for c in frame.columns if c not in ("wafer", "experiment", "fault")]


def _scaled_chi2_limit(values, confidence):
    """用 g·χ²(h) 配平均與變異數（Box 近似），取 confidence 分位數。T² 與 SPE 都是平方和，形狀接近。"""
    mean, var = float(np.mean(values)), float(np.var(values, ddof=1))
    g, h = var / (2 * mean), 2 * mean ** 2 / var
    return g * stats.chi2.ppf(confidence, h)


class LamMonitor:
    """在正常晶圓上建立 PCA 模型，之後對新晶圓算 T²、SPE 與每個特徵的 z 分數。

    per_experiment=True：每次實驗用自己的正常晶圓平均中心化，標準差用合併的組內標準差。
    """

    def __init__(self, variance_kept=VARIANCE_KEPT, confidence=CONFIDENCE, per_experiment=True, cv_folds=CV_FOLDS):
        self.variance_kept, self.confidence, self.per_experiment = variance_kept, confidence, per_experiment
        self.cv_folds = cv_folds

    def fit(self, normal: pd.DataFrame):
        features = feature_columns(normal)
        x = normal[features].astype(float)
        groups = normal["experiment"] if self.per_experiment else pd.Series("all", index=normal.index)
        self.means = x.groupby(groups).mean()
        centered = x - self.means.loc[groups].to_numpy()
        std = centered.std(ddof=1)
        usable = std.notna() & (std > 1e-9) & centered.notna().all()
        self.columns = std[usable].index
        self.std = std[self.columns]
        z = (centered[self.columns] / self.std).to_numpy()
        n = len(z)
        _, s, vt = np.linalg.svd(z, full_matrices=False)
        eigen = s ** 2 / (n - 1)
        k = int(np.searchsorted(np.cumsum(eigen) / eigen.sum(), self.variance_kept) + 1)
        self.k = min(k, n - 2)
        self.loadings, self.eigen = vt[: self.k].T, eigen[: self.k]
        if self.cv_folds:
            self._cross_validated_limits(normal)
        else:
            t2, spe = self._statistics(z)
            self.t2_limit, self.spe_limit = _scaled_chi2_limit(t2, self.confidence), _scaled_chi2_limit(spe, self.confidence)
        return self

    def _cross_validated_limits(self, normal):
        """界限用交叉驗證的統計量估：每次拿掉一折重建模型，算被拿掉那幾片的 T² 與 SPE。

        特徵數和晶圓數差不多（78 對 107）時，PCA 會把建模資料的殘差也吸收掉一部分，
        用建模資料自己的 SPE 估界限會太窄：新的正常晶圓 SPE 中位數約是建模資料的 2 倍，留一法誤報率 87%。
        """
        folds = np.arange(len(normal)) % self.cv_folds
        t2, spe = [], []
        for fold in range(self.cv_folds):
            inner = LamMonitor(self.variance_kept, self.confidence, self.per_experiment, cv_folds=0)
            inner.fit(normal[folds != fold])
            held = inner.score(normal[folds == fold])
            t2.append(held["t2"].to_numpy())
            spe.append(held["spe"].to_numpy())
        self.t2_limit = _scaled_chi2_limit(np.concatenate(t2), self.confidence)
        self.spe_limit = _scaled_chi2_limit(np.concatenate(spe), self.confidence)

    def zscores(self, frame):
        groups = frame["experiment"] if self.per_experiment else pd.Series("all", index=frame.index)
        means = self.means.reindex(groups)[self.columns].to_numpy()
        return (frame[self.columns].astype(float).to_numpy() - means) / self.std.to_numpy()

    def _statistics(self, z):
        scores = z @ self.loadings
        t2 = np.sum(scores ** 2 / self.eigen, axis=1)
        residual = z - scores @ self.loadings.T
        return t2, np.sum(residual ** 2, axis=1)

    def score(self, frame):
        """回傳每片的 t2、spe、flagged，以及單變量 SPC 的判斷與偏最多的特徵。"""
        z = self.zscores(frame)
        t2, spe = self._statistics(np.nan_to_num(z))
        worst = np.nanargmax(np.abs(z), axis=1)
        return pd.DataFrame({
            "wafer": frame["wafer"].to_numpy(), "experiment": frame["experiment"].to_numpy(),
            "fault": frame["fault"].to_numpy(),
            "t2": t2, "spe": spe, "t2Flag": t2 > self.t2_limit, "speFlag": spe > self.spe_limit,
            "flagged": (t2 > self.t2_limit) | (spe > self.spe_limit),
            "univariateFlag": np.nanmax(np.abs(z), axis=1) > UNIVARIATE_SIGMA,
            "worstFeature": [self.columns[i] for i in worst],
            "worstZ": np.abs(z)[np.arange(len(z)), worst],
        })


def evaluate(frame, **monitor_args):
    """正常晶圓 leave-one-out 判斷，故障晶圓用全部正常晶圓的模型判斷。回傳 (monitor, 每片結果, 摘要)。"""
    normal = frame[frame["fault"].isna()].reset_index(drop=True)
    faulty = frame[frame["fault"].notna()].reset_index(drop=True)
    held_out = []
    for i in range(len(normal)):
        model = LamMonitor(**monitor_args).fit(normal.drop(index=i))
        held_out.append(model.score(normal.iloc[[i]]))
    monitor = LamMonitor(**monitor_args).fit(normal)
    results = pd.concat(held_out + [monitor.score(faulty)], ignore_index=True)
    normal_results, fault_results = results[results["fault"].isna()], results[results["fault"].notna()]
    summary = {
        "normal": len(normal_results), "faults": len(fault_results),
        "features": len(feature_columns(frame)), "featuresUsed": len(monitor.columns), "components": monitor.k,
        "detection": float(fault_results["flagged"].mean()),
        "falseAlarm": float(normal_results["flagged"].mean()),
        "detectionT2": float(fault_results["t2Flag"].mean()), "detectionSpe": float(fault_results["speFlag"].mean()),
        "univariateDetection": float(fault_results["univariateFlag"].mean()),
        "univariateFalseAlarm": float(normal_results["univariateFlag"].mean()),
    }
    # 公平的對照：把單變量的界限放寬到誤報率和 PCA 一樣，再看檢出率。
    # 界限取自同一批正常晶圓的留一法結果，對單變量略為有利。
    threshold = float(np.quantile(normal_results["worstZ"], 1 - summary["falseAlarm"]))
    summary["univariateMatchedSigma"] = threshold
    summary["univariateMatchedDetection"] = float((fault_results["worstZ"] > threshold).mean())
    return monitor, results, summary


def combined_table(tables):
    """把多種感測器的特徵依晶圓併成一列（只留每種感測器都有的晶圓）。"""
    merged = None
    for source, table in tables.items():
        renamed = table.rename(columns={c: f"{source}: {c}" for c in feature_columns(table)})
        merged = renamed if merged is None else merged.merge(renamed, on=["wafer", "experiment", "fault"], how="inner")
    return merged


def plot(results, monitor, title, path):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    fig, ax = plt.subplots(figsize=(8, 6))
    normal, faulty = results[results["fault"].isna()], results[results["fault"].notna()]
    ax.scatter(normal["t2"] / monitor.t2_limit, normal["spe"] / monitor.spe_limit, s=14, c="#7a8ca5", label="normal (leave-one-out)")
    ax.scatter(faulty["t2"] / monitor.t2_limit, faulty["spe"] / monitor.spe_limit, s=34, c="#d1495b", marker="D", label="induced fault")
    for _, row in faulty.iterrows():
        ax.annotate(row["fault"], (row["t2"] / monitor.t2_limit, row["spe"] / monitor.spe_limit), fontsize=7,
                    xytext=(3, 3), textcoords="offset points")
    ax.axvline(1, color="black", linestyle="--", linewidth=1)
    ax.axhline(1, color="black", linestyle="--", linewidth=1)
    ax.set_xscale("log")
    ax.set_yscale("log")
    ax.set_xlabel("T² / 99% limit")
    ax.set_ylabel("SPE / 99% limit")
    ax.set_title(title)
    ax.legend(loc="lower right", fontsize=8)
    fig.tight_layout()
    fig.savefig(path, dpi=120)
    plt.close(fig)


def _line(name, s):
    return (f"{name:28s} 特徵 {s['featuresUsed']:5d}  主成分 {s['components']:3d}  "
            f"檢出 {s['detection']:6.1%}（T2 {s['detectionT2']:5.1%}、SPE {s['detectionSpe']:5.1%}）  誤報 {s['falseAlarm']:5.1%}  │  "
            f"單變量 3σ：檢出 {s['univariateDetection']:6.1%}、誤報 {s['univariateFalseAlarm']:5.1%}；"
            f"同誤報（{s['univariateMatchedSigma']:.1f}σ）：檢出 {s['univariateMatchedDetection']:6.1%}")


def main():
    missing = [f for f, _ in SOURCES.values() if not (DATA_DIR / f).exists()]
    if "MACHINE_Data.mat" in missing:
        print(f"找不到 {DATA_DIR / 'MACHINE_Data.mat'}。依 data/README.md 下載 LAM 資料放到 data/lam/。")
        return 1
    wafers = {s: load(s) for s in SOURCES if SOURCES[s][0] not in missing}
    tables = {s: feature_table(w) for s, w in wafers.items()}
    runs = {}
    for source, table in tables.items():
        runs[f"{source}"] = (table, {})
    runs["machine（不分實驗）"] = (tables["machine"], {"per_experiment": False})
    runs["machine multiway PCA"] = (feature_table(wafers["machine"], trajectory_features), {})
    if len(tables) > 1:
        runs["+".join(tables)] = (combined_table(tables), {})

    OUTPUT_DIR.mkdir(exist_ok=True)
    rows, per_fault = [], {}
    for name, (table, args) in runs.items():
        monitor, results, summary = evaluate(table, **args)
        print(_line(name, summary))
        rows.append({"model": name, **summary})
        per_fault[name] = results[results["fault"].notna()].set_index("wafer")
        if name == "machine":
            plot(results, monitor, "LAM 9600 machine data: PCA on per-step summaries", OUTPUT_DIR / "lam-fdc.png")
            results.to_csv(OUTPUT_DIR / "lam-fdc.csv", index=False)
    pd.DataFrame(rows).to_csv(OUTPUT_DIR / "lam-fdc-summary.csv", index=False)

    print("\n每個故障（● = PCA 判異常、○ = 沒抓到、空白 = 這種感測器沒有這片；括號是單變量偏最多的特徵）：")
    names = list(per_fault)
    base = per_fault["machine"]
    for wafer, row in base.iterrows():
        marks = "  ".join(("●" if wafer in per_fault[n].index and per_fault[n].loc[wafer, "flagged"] else
                           ("○" if wafer in per_fault[n].index else " ")) for n in names)
        print(f"  {wafer} {row['fault']:9s} {marks}   ({row['worstFeature']} z={row['worstZ']:.1f})")
    print("  欄位：" + "、".join(names))
    print(f"\n已存成 {OUTPUT_DIR / 'lam-fdc.csv'}、{OUTPUT_DIR / 'lam-fdc-summary.csv'} 與 {OUTPUT_DIR / 'lam-fdc.png'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
