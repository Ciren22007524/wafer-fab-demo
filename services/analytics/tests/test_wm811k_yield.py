import numpy as np
import pandas as pd
import pytest

from wm811k_yield import factor_effect, lot_clustering, pattern_summary, product_concentration, stacked_maps, wafer_table


def wafer(defects: int, size: int = 4) -> np.ndarray:
    """size×size 全部在晶圓上，前 defects 顆是缺陷。"""
    m = np.ones(size * size, dtype=np.uint8)
    m[:defects] = 2
    return m.reshape(size, size)


def test_wafer_table_counts_dies_and_skips_unlabeled():
    edge = np.zeros((3, 3), dtype=np.uint8)
    edge[1, :] = [1, 2, 2]
    df = pd.DataFrame({
        "waferMap": [wafer(4), edge, wafer(0)],
        "lotName": ["lot1", "lot1", "lot2"],
        "waferIndex": [1.0, 2.0, 1.0],
        "failureType": ["Loc", "Edge-Ring", None],
    })
    t = wafer_table(df)
    assert list(t["dies"]) == [16, 3]
    assert list(t["defect_dies"]) == [4, 2]
    assert t["yield"].round(3).tolist() == [0.75, 0.333]
    assert list(t["product"]) == ["4x4", "3x3"]
    assert list(t["slot"]) == [1, 2]


def test_pattern_summary_charges_only_loss_beyond_the_none_baseline():
    t = pd.DataFrame({
        "pattern": ["none"] * 3 + ["Center", "Scratch"],
        "dies": [100] * 5,
        "yield": [0.9, 0.9, 0.9, 0.5, 0.9],
    })
    s = pattern_summary(t)
    assert s.loc["Center", "excess_loss_share"] == pytest.approx(1.0)
    assert s.loc["Scratch", "excess_loss_share"] == 0
    assert s.loc["none", "wafers"] == 3


def make_lots(clustered: bool, lots: int = 40, per_lot: int = 20, hits: int = 40, seed: int = 0) -> pd.DataFrame:
    """同一產品 40 批 × 20 片，共 hits 片 Edge-Loc：集中時塞在 6 批裡（每批 6–7 片），否則每批最多 1 片。"""
    rng = np.random.default_rng(seed)
    labels = np.array(["none"] * (lots * per_lot), dtype=object)
    if clustered:
        idx = np.concatenate([np.arange(b * per_lot, b * per_lot + 7) for b in range(6)])[:hits]
    else:
        idx = rng.choice(lots, size=min(hits, lots), replace=False) * per_lot
    labels[idx] = "Edge-Loc"
    return pd.DataFrame({"lot": np.repeat([f"L{i}" for i in range(lots)], per_lot), "product": "P", "pattern": labels})


def test_clustered_patterns_stand_out_from_the_shuffled_baseline():
    result = lot_clustering(make_lots(clustered=True), shuffles=10)
    assert result.loc["Edge-Loc", "observed"] == 1.0
    assert result.loc["Edge-Loc", "ratio"] > 5
    spread = lot_clustering(make_lots(clustered=False), shuffles=10)
    assert spread.loc["Edge-Loc", "observed"] == 0.0
    assert "none" not in spread.index


def test_shuffling_stays_within_product_so_product_level_patterns_are_not_lot_signals():
    # 產品 A 每片都是 Edge-Ring、產品 B 都是 none：觀察值和打散後一樣高，ratio 約 1。
    a = pd.DataFrame({"lot": np.repeat(["A1", "A2"], 20), "product": "A", "pattern": "Edge-Ring"})
    b = pd.DataFrame({"lot": np.repeat(["B1", "B2"], 20), "product": "B", "pattern": "none"})
    t = pd.concat([a, b], ignore_index=True)
    result = lot_clustering(t, shuffles=5)
    assert result.loc["Edge-Ring", "ratio"] == pytest.approx(1.0)
    assert product_concentration(t)["Edge-Ring"] == 1.0


def test_small_lots_are_left_out_of_the_clustering():
    t = make_lots(clustered=True)
    t = pd.concat([t, pd.DataFrame({"lot": ["tiny"] * 3, "product": "P", "pattern": ["Edge-Loc"] * 3})])
    result = lot_clustering(t, shuffles=2)
    assert result.attrs["lots"] == 40


def test_factor_effect_detects_a_slot_dependency():
    rng = np.random.default_rng(1)
    slots = np.tile(np.arange(1, 26), 200)
    hit = rng.random(len(slots)) < np.where(slots == 1, 0.5, 0.05)
    t = pd.DataFrame({"slot": slots, "pattern": np.where(hit, "Center", "none")})
    rates, p = factor_effect(t, "slot")
    assert p < 1e-6
    assert rates.loc[1, "Center"] > 0.4
    flat = t.assign(pattern=np.where(rng.random(len(slots)) < 0.05, "Center", "none"))
    assert factor_effect(flat, "slot")[1] > 0.001


def test_stacked_maps_average_defects_and_mask_off_wafer():
    ring = np.array([[0, 2, 0], [2, 1, 2], [0, 2, 0]], dtype=np.uint8)
    center = np.array([[0, 1, 0], [1, 2, 1], [0, 1, 0]], dtype=np.uint8)
    df = pd.DataFrame({"waferMap": [ring, ring, center, wafer(1)], "failureType": ["Edge-Ring", "Edge-Ring", "Center", "Center"]})
    maps = stacked_maps(df, (3, 3), ["Edge-Ring", "Center"])
    assert maps["Edge-Ring"][0, 1] == 1.0 and maps["Edge-Ring"][1, 1] == 0.0
    assert maps["Center"][1, 1] == 1.0
    assert np.isnan(maps["Center"][0, 0])
