"""共通性分析（commonality analysis）：出問題的批，共同經過哪一台機台？

良率工程師最常用的追查方法：把一段時間內的批分成「異常批」與「正常批」，
對每一站的每一台機台比較「經過它的批的異常比例」和「沒經過它的批」，
用 Fisher 精確檢定算 p 值，再對所有（站點 × 機台）做 Benjamini–Hochberg 校正，避免多重比較造成誤報。

WM-811K 沒有機台履歷，所以驗證用「真實的批與真實的缺陷標籤＋模擬的機台履歷」：
- 無植入：履歷完全隨機，量測誤報率（任何一台被判有問題都算誤報）。
- 有植入：把一部分異常批換到指定機台（和該機台上的正常批交換，各機台的批數不變），
  量測在不同批數、不同植入比例下，能不能把那台機台排在第一且通過顯著水準。
機台履歷與植入都是模擬的，結果代表「方法在這種資料量下的能力」，不代表 WM-811K 的晶圓真的經過哪台機台。

執行（專案根目錄）：
    poetry run python services/analytics/commonality.py
"""
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.stats import fisher_exact

ROOT = Path(__file__).resolve().parents[2]
OUT_DIR = ROOT / "output" / "analytics"

# 模擬路線：每站的候選機台（蝕刻站到 chamber 層級）。
ROUTE = {
    "1100-LITHO": ["SCAN-01", "SCAN-02", "SCAN-03", "SCAN-04"],
    "2100-ETCH": [f"ETCH-0{t}-PM{c}" for t in (1, 2, 3) for c in (1, 2)],
    "3100-CVD": ["CVD-01", "CVD-02", "CVD-03"],
    "4100-CMP": ["CMP-01", "CMP-02", "CMP-03"],
}
CULPRIT = ("2100-ETCH", "ETCH-02-PM2")


def benjamini_hochberg(p: np.ndarray) -> np.ndarray:
    """BH 校正後的 q 值（控制錯誤發現率）。"""
    p = np.asarray(p, dtype=float)
    n = len(p)
    order = np.argsort(p)
    ranked = p[order] * n / np.arange(1, n + 1)
    q = np.minimum.accumulate(ranked[::-1])[::-1].clip(max=1.0)
    result = np.empty(n)
    result[order] = q
    return result


def commonality(history: pd.DataFrame, bad: pd.Series, min_lots: int = 5) -> pd.DataFrame:
    """每個（站點、機台）的異常比例、和其他機台比的勝算比、單尾 Fisher p 值與 BH q 值，依 p 排序。

    history：lot、step、tool 三欄，每批每站一列。bad：以批號為索引的 bool。
    經過的批少於 min_lots 的機台不檢定（樣本太少，p 值沒意義）。
    """
    h = history.assign(bad=history["lot"].map(bad).fillna(False).astype(bool))
    rows = []
    for step, group in h.groupby("step"):
        total, total_bad = len(group), int(group["bad"].sum())
        for tool, g in group.groupby("tool"):
            n, k = len(g), int(g["bad"].sum())
            if n < min_lots:
                continue
            rest_n, rest_k = total - n, total_bad - k
            table = [[k, n - k], [rest_k, rest_n - rest_k]]
            p = fisher_exact(table, alternative="greater")[1]
            odds = ((k + 0.5) * (rest_n - rest_k + 0.5)) / ((n - k + 0.5) * (rest_k + 0.5))
            rows.append({"step": step, "tool": tool, "lots": n, "bad_lots": k, "bad_rate": k / n,
                         "rest_rate": rest_k / rest_n if rest_n else np.nan, "odds_ratio": odds, "p": p})
    result = pd.DataFrame(rows)
    if result.empty:
        return result
    result["q"] = benjamini_hochberg(result["p"].to_numpy())
    return result.sort_values(["p", "odds_ratio"], ascending=[True, False]).reset_index(drop=True)


def simulate_history(lots, route: dict[str, list[str]], rng: np.random.Generator) -> pd.DataFrame:
    """每批每站隨機分到一台機台。"""
    lots = np.asarray(lots)
    frames = [pd.DataFrame({"lot": lots, "step": step, "tool": rng.choice(tools, size=len(lots))})
              for step, tools in route.items()]
    return pd.concat(frames, ignore_index=True)


def plant(history: pd.DataFrame, bad: pd.Series, step: str, tool: str, share: float, rng: np.random.Generator) -> pd.DataFrame:
    """把 share 比例的異常批換到指定機台：和該機台上隨機的正常批交換，各機台的批數不變。"""
    h = history.copy()
    at_step = h["step"] == step
    is_bad = h["lot"].map(bad).fillna(False).astype(bool)
    candidates = h.index[at_step & is_bad & (h["tool"] != tool)].to_numpy()
    partners = h.index[at_step & ~is_bad & (h["tool"] == tool)].to_numpy()
    count = min(int(round(share * int(bad.sum()))), len(candidates), len(partners))
    if count == 0:
        return h
    moved = rng.choice(candidates, size=count, replace=False)
    swapped = rng.choice(partners, size=count, replace=False)
    h.loc[swapped, "tool"] = h.loc[moved, "tool"].to_numpy()
    h.loc[moved, "tool"] = tool
    return h


def evaluate(bad_all: pd.Series, lots: int, share: float, reps: int, alpha: float = 0.05, seed: int = 0) -> dict:
    """重複 reps 次：抽 lots 批、模擬履歷、植入、分析。

    回傳：有任何一台通過 q < alpha 的比例（無植入時就是誤報率）、
    植入的機台排第一且 q < alpha 的比例（檢出率）、植入的機台排第一的比例（不管顯著與否，
    工程師實際會從清單最上面開始查）、平均被誤判的其他機台數。
    """
    rng = np.random.default_rng(seed)
    flagged_any = found = top_ranked = 0
    others = 0
    for _ in range(reps):
        sample = bad_all.sample(n=lots, random_state=int(rng.integers(2**31)))
        history = simulate_history(sample.index, ROUTE, rng)
        if share > 0:
            history = plant(history, sample, *CULPRIT, share, rng)
        result = commonality(history, sample)
        hits = result[result["q"] < alpha]
        flagged_any += not hits.empty
        is_culprit = (hits["step"] == CULPRIT[0]) & (hits["tool"] == CULPRIT[1])
        others += int((~is_culprit).sum())
        top = result.iloc[0]
        top_ranked += bool((top["step"], top["tool"]) == CULPRIT)
        found += bool((top["step"], top["tool"]) == CULPRIT and top["q"] < alpha)
    return {"lots": lots, "share": share, "any_flagged": flagged_any / reps,
            "culprit_found": found / reps, "culprit_ranked_first": top_ranked / reps,
            "other_flags_per_run": others / reps}


def lot_response(t: pd.DataFrame, pattern: str, min_wafers: int = 20, at_least: int = 3) -> pd.Series:
    """有標籤片數 >= min_wafers 的批，是否有 >= at_least 片指定形狀（異常批）。"""
    per_lot = t.groupby("lot")["pattern"].agg(size="size", hits=lambda s: int((s == pattern).sum()))
    per_lot = per_lot[per_lot["size"] >= min_wafers]
    return per_lot["hits"] >= at_least


def main():
    sys.path[:0] = [str(ROOT / "services" / "defect-inspection"), str(Path(__file__).parent)]
    from lswmd import load_lswmd
    from wm811k_yield import wafer_table

    print("讀取 WM-811K…")
    t = wafer_table(load_lswmd())
    # Edge-Loc：WM-811K 上明顯集中在某些批（批次層級的原因），適合用共通性分析追機台。
    bad = lot_response(t, "Edge-Loc")
    print(f"候選批 {len(bad):,}（有標籤 >= 20 片），異常批（>= 3 片 Edge-Loc）{int(bad.sum()):,}，比例 {bad.mean():.1%}")
    print(f"模擬路線 {sum(map(len, ROUTE.values()))} 台機台／chamber，植入 {CULPRIT[1]}（{CULPRIT[0]}）\n")

    rng = np.random.default_rng(7)
    example = bad.sample(n=500, random_state=7)
    history = plant(simulate_history(example.index, ROUTE, rng), example, *CULPRIT, 0.3, rng)
    print("== 範例：500 批，30% 的異常批來自植入機台")
    print(commonality(history, example).head(6).round(4).to_string(index=False), "\n")

    rows = []
    for lots in (100, 300, 1000):
        for share in (0.0, 0.1, 0.2, 0.3, 0.5):
            rows.append(evaluate(bad, lots, share, reps=200, seed=lots * 10 + int(share * 10)))
            print(rows[-1])
    table = pd.DataFrame(rows)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    table.to_csv(OUT_DIR / "commonality-validation.csv", index=False)
    print("\n== 驗證（每格 200 次）：any_flagged 在 share=0 時是誤報率；culprit_found 是檢出率")
    print(table.pivot(index="share", columns="lots", values="culprit_found").round(2).to_string())
    print("\nculprit_ranked_first（排第一，不管顯著；16 台隨機猜約 0.06）")
    print(table.pivot(index="share", columns="lots", values="culprit_ranked_first").round(2).to_string())
    print(table[table["share"] == 0][["lots", "any_flagged", "other_flags_per_run"]].round(3).to_string(index=False))
    print(f"\n已存到 {OUT_DIR / 'commonality-validation.csv'}")


if __name__ == "__main__":
    main()
