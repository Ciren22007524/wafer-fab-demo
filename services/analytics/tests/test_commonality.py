import numpy as np
import pandas as pd
import pytest

from commonality import ROUTE, benjamini_hochberg, commonality, evaluate, lot_response, plant, simulate_history


def test_benjamini_hochberg_matches_the_textbook_example():
    q = benjamini_hochberg(np.array([0.01, 0.04, 0.03, 0.005]))
    assert q.round(4).tolist() == [0.02, 0.04, 0.04, 0.02]
    assert benjamini_hochberg(np.array([0.9, 0.95])).max() <= 1.0


def test_a_tool_that_takes_all_bad_lots_is_ranked_first_and_significant():
    lots = [f"L{i}" for i in range(60)]
    bad = pd.Series([i < 10 for i in range(60)], index=lots)
    rows = [{"lot": lot, "step": "ETCH", "tool": "ETCH-A" if i < 10 or i % 5 == 0 else "ETCH-B"} for i, lot in enumerate(lots)]
    rows += [{"lot": lot, "step": "CMP", "tool": f"CMP-{i % 2}"} for i, lot in enumerate(lots)]
    result = commonality(pd.DataFrame(rows), bad)
    top = result.iloc[0]
    assert (top["step"], top["tool"]) == ("ETCH", "ETCH-A")
    assert top["bad_lots"] == 10 and top["q"] < 0.001
    assert result.loc[result["step"] == "CMP", "q"].min() > 0.05


def test_tools_with_too_few_lots_are_not_tested():
    lots = [f"L{i}" for i in range(20)]
    history = pd.DataFrame({"lot": lots, "step": "S", "tool": ["RARE"] * 3 + ["MAIN"] * 17})
    result = commonality(history, pd.Series(True, index=lots[:3]).reindex(lots, fill_value=False))
    assert result["tool"].tolist() == ["MAIN"]


def test_plant_moves_bad_lots_without_changing_tool_volumes():
    rng = np.random.default_rng(0)
    lots = [f"L{i}" for i in range(400)]
    bad = pd.Series(np.arange(400) < 40, index=lots)
    history = simulate_history(lots, ROUTE, rng)
    planted = plant(history, bad, "2100-ETCH", "ETCH-02-PM2", 0.5, rng)
    volume = lambda h: h.groupby(["step", "tool"]).size()
    pd.testing.assert_series_equal(volume(history), volume(planted))
    on_culprit = lambda h: int(h[(h["tool"] == "ETCH-02-PM2") & h["lot"].map(bad)].shape[0])
    assert on_culprit(planted) >= on_culprit(history) + 20 - 1
    # 其他站沒動。
    other = history["step"] != "2100-ETCH"
    pd.testing.assert_frame_equal(history[other], planted[other])


def test_null_runs_rarely_flag_and_strong_plants_are_found():
    rng = np.random.default_rng(3)
    bad = pd.Series(rng.random(3000) < 0.1, index=[f"L{i}" for i in range(3000)])
    null = evaluate(bad, lots=500, share=0.0, reps=40, seed=1)
    # 無植入時仍可能偶爾誤報（BH 控制在 5% 左右），但不會常常發生。
    assert null["culprit_found"] <= 0.05 and null["any_flagged"] <= 0.15
    strong = evaluate(bad, lots=500, share=0.5, reps=20, seed=2)
    assert strong["culprit_found"] >= 0.9
    assert strong["culprit_ranked_first"] >= strong["culprit_found"]


def test_lot_response_needs_enough_labeled_wafers():
    t = pd.DataFrame({
        "lot": ["A"] * 20 + ["B"] * 20 + ["C"] * 5,
        "pattern": ["Edge-Loc"] * 3 + ["none"] * 17 + ["Edge-Loc"] * 2 + ["none"] * 18 + ["Edge-Loc"] * 5,
    })
    bad = lot_response(t, "Edge-Loc")
    assert bad.to_dict() == {"A": True, "B": False}
