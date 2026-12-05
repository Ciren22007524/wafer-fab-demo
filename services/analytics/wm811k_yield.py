"""WM-811K 上的良率分析：缺陷形狀 × 批號 × slot × 產品。

WM-811K 只有晶圓圖、批號、批內編號和缺陷標籤，沒有機台履歷，所以這裡只回答資料本身答得了的問題：

1. 每種形狀吃掉多少良率（die 良率 = 良品 die ÷ 晶圓上的 die）。
2. 形狀是不是集中在某些批：集中代表批次層級的原因（機台、批次處理），散在各批比較像隨機事件。
   用「同一產品內打散標籤」當基準比較，避免把產品差異誤當成批次集中。
3. 批內 slot（waferIndex）和產品（晶圓圖尺寸）對形狀比例的影響。

執行（專案根目錄）：
    poetry run python services/analytics/wm811k_yield.py

結果存到 output/analytics/。
"""
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.stats import chi2_contingency

ROOT = Path(__file__).resolve().parents[2]
OUT_DIR = ROOT / "output" / "analytics"
NONE = "none"


def wafer_table(df: pd.DataFrame) -> pd.DataFrame:
    """每片一列：批號、slot、產品、die 數、缺陷 die 數、良率、形狀。只留有標籤的晶圓。

    產品用晶圓圖尺寸代表：WM-811K 沒有產品欄位，同一產品的晶圓圖尺寸相同。
    """
    labeled = df[df["failureType"].notna()]
    maps = labeled["waferMap"]
    dies = np.fromiter((np.count_nonzero(m) for m in maps), dtype=np.int64, count=len(maps))
    defects = np.fromiter((np.count_nonzero(m == 2) for m in maps), dtype=np.int64, count=len(maps))
    table = pd.DataFrame({
        "lot": labeled["lotName"].astype(str).to_numpy(),
        "slot": labeled["waferIndex"].astype(int).to_numpy(),
        "product": [f"{m.shape[0]}x{m.shape[1]}" for m in maps],
        "dies": dies,
        "defect_dies": defects,
        "pattern": labeled["failureType"].to_numpy(),
    })
    table = table[table["dies"] > 0].reset_index(drop=True)
    table["yield"] = 1 - table["defect_dies"] / table["dies"]
    return table


def pattern_summary(t: pd.DataFrame) -> pd.DataFrame:
    """每種形狀的片數、良率，以及「比 none 多損失的 die」佔全部多損失 die 的比例。

    none 的晶圓也有零星缺陷，那是基本損失；形狀造成的損失要扣掉這部分，才知道修哪個形狀回收最多良率。
    """
    base = t.loc[t["pattern"] == NONE, "yield"].median()
    excess = ((base - t["yield"]).clip(lower=0) * t["dies"]).groupby(t["pattern"]).sum()
    s = t.groupby("pattern").agg(wafers=("yield", "size"), median_yield=("yield", "median"), mean_yield=("yield", "mean"))
    s["wafer_share"] = s["wafers"] / s["wafers"].sum()
    s["excess_loss_share"] = excess / excess.sum()
    return s.sort_values("excess_loss_share", ascending=False)


def _clustered_share(t: pd.DataFrame, labels: pd.Series, threshold: int) -> pd.Series:
    """每種形狀有多少比例的晶圓，落在「同批有 threshold 片以上同形狀」的批裡。"""
    counts = pd.crosstab(t["lot"], labels)
    per_wafer = counts.stack()
    clustered = per_wafer[per_wafer >= threshold].groupby(level=1).sum().reindex(counts.columns, fill_value=0)
    return clustered / counts.sum()


def lot_clustering(t: pd.DataFrame, min_wafers: int = 20, threshold: int = 5, shuffles: int = 20, seed: int = 0) -> pd.DataFrame:
    """形狀在批內集中的程度，和「同產品內隨機打散標籤」的基準比較。

    只用有標籤片數 >= min_wafers 的批（WM-811K 很多批只有一兩片有標籤，看不出集中）。
    ratio = 觀察值 ÷ 打散後的平均；遠大於 1 代表形狀集中在某些批，是批次層級的原因。
    """
    sizes = t.groupby("lot")["pattern"].transform("size")
    t = t[sizes >= min_wafers].reset_index(drop=True)
    observed = _clustered_share(t, t["pattern"], threshold)
    rng = np.random.default_rng(seed)
    shuffled = []
    order = t.groupby("product").indices
    for _ in range(shuffles):
        labels = t["pattern"].to_numpy().copy()
        for idx in order.values():
            labels[idx] = rng.permutation(labels[idx])
        shuffled.append(_clustered_share(t, pd.Series(labels, index=t.index), threshold))
    null = pd.concat(shuffled, axis=1).reindex(observed.index, fill_value=0.0)
    result = pd.DataFrame({
        "wafers": t["pattern"].value_counts().reindex(observed.index),
        "observed": observed,
        "null_mean": null.mean(axis=1),
        "null_max": null.max(axis=1),
    })
    # 打散後完全沒有集中（null 為 0）而觀察到有：ratio 記為無限大；兩者都是 0：NaN（無從比較）。
    with np.errstate(divide="ignore", invalid="ignore"):
        result["ratio"] = result["observed"] / result["null_mean"]
    result.attrs["lots"] = t["lot"].nunique()
    result.attrs["wafers"] = len(t)
    return result.drop(index=NONE, errors="ignore").sort_values("observed", ascending=False)


def product_concentration(t: pd.DataFrame, dominant: float = 0.5) -> pd.Series:
    """每種形狀有多少比例的晶圓，來自「這個形狀佔該產品一半以上」的產品。

    比例高代表這個形狀幾乎是某些產品的固有特性（或該產品只標了這一類），不是批次或機台事件。
    """
    rates = pd.crosstab(t["product"], t["pattern"], normalize="index")
    counts = pd.crosstab(t["product"], t["pattern"])
    share = (counts * (rates > dominant)).sum() / counts.sum()
    return share.drop(index=NONE, errors="ignore")


def factor_effect(t: pd.DataFrame, factor: str, min_count: int = 0) -> tuple[pd.DataFrame, float]:
    """各形狀比例隨某個因子（slot、product）變化：回傳比例表與卡方檢定的 p 值。

    min_count：片數少於這個值的因子水準不列入（例如很少見的產品）。
    """
    counts = pd.crosstab(t[factor], t["pattern"])
    counts = counts[counts.sum(axis=1) >= min_count]
    p = chi2_contingency(counts.to_numpy())[1]
    return counts.div(counts.sum(axis=1), axis=0), float(p)


def stacked_maps(df: pd.DataFrame, shape: tuple[int, int], patterns: list[str]) -> dict[str, np.ndarray]:
    """同一產品（晶圓圖尺寸）內，每種形狀的晶圓在每個 die 位置的缺陷頻率；晶圓外為 NaN。"""
    same = df[df["failureType"].isin(patterns) & (df["waferMap"].map(np.shape) == shape)]
    result = {}
    for pattern, group in same.groupby("failureType"):
        stack = np.stack(group["waferMap"].to_numpy())
        freq = (stack == 2).mean(axis=0)
        freq[(stack == 0).all(axis=0)] = np.nan
        result[pattern] = freq
    return result


# ---------- 圖 ----------

BLUE = "#257de0"
GRAY = "#8a8a8a"
INK = "#2b2b2b"


def _style(ax):
    ax.spines[["top", "right"]].set_visible(False)
    ax.spines[["left", "bottom"]].set_color("#bdbdbd")
    ax.tick_params(colors=INK, labelsize=9)
    ax.grid(axis="x", color="#e6e6e6", linewidth=0.8)
    ax.set_axisbelow(True)


def plot_summary(summary: pd.DataFrame, clustering: pd.DataFrame, path: Path):
    import matplotlib.pyplot as plt
    loss = summary.drop(index=NONE, errors="ignore")["excess_loss_share"].sort_values()
    clus = clustering.reindex(loss.index)
    fig, axes = plt.subplots(1, 2, figsize=(11, 4.2), sharey=True)
    axes[0].barh(loss.index, loss * 100, color=BLUE, height=0.6)
    for y, v in enumerate(loss * 100):
        axes[0].text(v + 0.6, y, f"{v:.0f}%", va="center", fontsize=9, color=INK)
    axes[0].set_title("Share of excess die loss (vs. none median)", fontsize=10, color=INK, loc="left")
    axes[0].set_xlabel("%", color=INK)
    y = np.arange(len(clus))
    axes[1].barh(y, clus["observed"] * 100, color=BLUE, height=0.6, label="observed")
    axes[1].scatter(clus["null_mean"] * 100, y, color=GRAY, marker="|", s=220, linewidths=2.5, zorder=3, label="labels shuffled within product")
    axes[1].set_title("Wafers in lots with >= 5 of the same pattern", fontsize=10, color=INK, loc="left")
    axes[1].set_xlabel("%", color=INK)
    axes[1].legend(frameon=False, fontsize=8, loc="lower right")
    for ax in axes:
        _style(ax)
    fig.tight_layout()
    fig.savefig(path, dpi=130)
    plt.close(fig)


def plot_slot_effect(rates: pd.DataFrame, patterns: list[str], path: Path):
    import matplotlib.pyplot as plt
    fig, axes = plt.subplots(1, len(patterns), figsize=(3 * len(patterns), 2.8), sharex=True)
    for ax, pattern in zip(np.atleast_1d(axes), patterns):
        values = rates[pattern] * 100
        ax.plot(values.index, values.to_numpy(), color=BLUE, linewidth=2, marker="o", markersize=3)
        ax.axhline(values.mean(), color=GRAY, linewidth=1, linestyle="--")
        ax.set_title(pattern, fontsize=10, color=INK, loc="left")
        ax.set_xlabel("slot", color=INK)
        ax.set_ylim(bottom=0)
        _style(ax)
        ax.grid(axis="y", color="#e6e6e6", linewidth=0.8)
        ax.grid(axis="x", visible=False)
    np.atleast_1d(axes)[0].set_ylabel("% of wafers", color=INK)
    fig.tight_layout()
    fig.savefig(path, dpi=130)
    plt.close(fig)


def plot_stacked(maps: dict[str, np.ndarray], shape, count: dict[str, int], path: Path):
    import matplotlib.pyplot as plt
    from matplotlib.colors import LinearSegmentedColormap
    ramp = LinearSegmentedColormap.from_list("blue", ["#f4f8fd", "#9dc8f7", "#338ced", "#1757ac", "#0e3d7e"])
    ramp.set_bad("white")
    names = list(maps)
    fig, axes = plt.subplots(1, len(names), figsize=(2.3 * len(names) + 0.8, 2.8))
    for ax, name in zip(np.atleast_1d(axes), names):
        image = ax.imshow(maps[name], cmap=ramp, vmin=0, vmax=1, interpolation="nearest")
        ax.set_title(f"{name}\n{count[name]} wafers", fontsize=9, color=INK)
        ax.axis("off")
    bar = fig.colorbar(image, ax=axes, fraction=0.025, pad=0.02)
    bar.set_label("defect frequency", color=INK, fontsize=9)
    fig.suptitle(f"Stacked wafer maps, product {shape[0]}x{shape[1]}", fontsize=10, color=INK, x=0.01, ha="left")
    fig.savefig(path, dpi=130, bbox_inches="tight")
    plt.close(fig)


def main():
    sys.path.insert(0, str(ROOT / "services" / "defect-inspection"))
    from lswmd import load_lswmd

    print("讀取 WM-811K…")
    df = load_lswmd()
    t = wafer_table(df)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    print(f"有標籤的晶圓 {len(t):,} 片、{t['lot'].nunique():,} 批、{t['product'].nunique():,} 種產品（晶圓圖尺寸）\n")

    summary = pattern_summary(t)
    print("== 每種形狀的良率與損失")
    print(summary.round(3).to_string(), "\n")

    clustering = lot_clustering(t)
    clustering["from_dominated_products"] = product_concentration(t)
    print(f"== 批內集中（有標籤 >= 20 片的批：{clustering.attrs['lots']:,} 批、{clustering.attrs['wafers']:,} 片）")
    print("observed：同批 >= 5 片同形狀的比例；null：同產品內打散後；from_dominated_products：來自該形狀佔一半以上的產品")
    print(clustering.round(3).to_string(), "\n")

    slot_rates, slot_p = factor_effect(t, "slot")
    defect = t.assign(pattern=np.where(t["pattern"] == NONE, NONE, "defect"))
    _, slot_p_any = factor_effect(defect, "slot")
    print(f"== slot：形狀組成 × slot 卡方 p = {slot_p:.2g}；有無形狀 × slot p = {slot_p_any:.2g}")
    print((slot_rates.drop(columns=NONE) * 100).round(2).iloc[[0, 1, 2, 11, 12, 22, 23, 24]].to_string(), "\n")

    product_rates, product_p = factor_effect(t, "product", min_count=1000)
    print(f"== 產品（>= 1000 片的 {len(product_rates)} 種）：卡方 p = {product_p:.2g}")
    spread = (product_rates.drop(columns=NONE) * 100).agg(["min", "median", "max"]).T.round(1)
    print(spread.to_string(), "\n")

    top_product = t["product"].value_counts().index[0]
    shape = tuple(int(x) for x in top_product.split("x"))
    patterns = [p for p in summary.index if p not in (NONE, "Near-full")]
    maps = stacked_maps(df, shape, patterns)
    counts = t[t["product"] == top_product]["pattern"].value_counts().to_dict()

    summary.to_csv(OUT_DIR / "pattern-summary.csv")
    clustering.to_csv(OUT_DIR / "lot-clustering.csv")
    slot_rates.to_csv(OUT_DIR / "slot-rates.csv")
    plot_summary(summary, clustering, OUT_DIR / "pattern-loss-and-clustering.png")
    plot_slot_effect(slot_rates, ["Edge-Ring", "Edge-Loc", "Center", "Scratch"], OUT_DIR / "slot-effect.png")
    plot_stacked(maps, shape, counts, OUT_DIR / "stacked-maps.png")
    print(f"已存到 {OUT_DIR}")


if __name__ == "__main__":
    main()
