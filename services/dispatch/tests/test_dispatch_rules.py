"""派工規則與離線模擬。"""
import pytest

import simulate
from rules import Candidate, critical_ratio, rank

NOW = 10_000.0


def lot(lot_id, waited_min, priority=3, due_in_min=None, remaining=2, on_hold=False):
    return Candidate(lot_id, "1100-MAIN-ETCH", remaining, NOW - waited_min * 60, priority,
                     None if due_in_min is None else NOW + due_in_min * 60, on_hold=on_hold)


QUEUE = [
    lot("OLD", waited_min=30),
    lot("HOT", waited_min=5, priority=1, due_in_min=600),
    lot("TIGHT", waited_min=10, due_in_min=90),
    lot("LOOSE", waited_min=20, due_in_min=900),
    lot("HELD", waited_min=60, on_hold=True),
]


def order(rule):
    return [r.candidate.lot_id for r in rank(QUEUE, NOW, rule, step_seconds=60 * 60)]


def test_fifo_takes_the_longest_waiting_lot_and_skips_holds():
    assert order("FIFO") == ["OLD", "LOOSE", "TIGHT", "HOT"]


def test_priority_puts_hot_lots_first_then_fifo():
    assert order("PRIORITY") == ["HOT", "OLD", "LOOSE", "TIGHT"]


def test_critical_ratio_puts_hot_lots_first_then_tightest_due_date():
    ranked = rank(QUEUE, NOW, "CR", step_seconds=60 * 60)
    assert [r.candidate.lot_id for r in ranked] == ["HOT", "TIGHT", "LOOSE", "OLD"]
    tight = ranked[1]
    # 交期剩 90 分、還有 2 站 × 60 分 → CR 0.75，趕不上
    assert tight.critical_ratio == pytest.approx(0.75)
    assert "趕不上交期" in tight.reason and "已等 10.0 分" in tight.reason
    assert ranked[0].reason.startswith("急件") and ranked[-1].reason.startswith("無交期")


def test_critical_ratio_is_none_without_due_date_and_unknown_rule_is_rejected():
    assert critical_ratio(lot("X", 1), NOW, 60) is None
    with pytest.raises(ValueError):
        rank(QUEUE, NOW, "RANDOM")


def test_simulation_finishes_every_lot_and_schedules_pm():
    lots = simulate.make_lots(120, seed=1)
    for rule in ("FIFO", "PRIORITY", "CR"):
        done, pms = simulate.simulate(lots, rule, pm_every=20, pm_minutes=60)
        assert len(done) == 120
        assert pms == pytest.approx(2 * 120 / 20, abs=1)  # 兩站各算一次
        assert all(l.done >= l.arrival + sum(l.times) - 1e-9 for l in done)  # 不會比純加工時間快


def test_same_lots_for_every_rule_and_priority_rules_protect_hot_lots():
    table, summary = simulate.compare(runs=8, n_lots=200)
    # 共同隨機數：每個 seed 每個規則看到同一組批次，負荷一樣
    assert table.groupby("seed")["pms"].nunique().max() <= 2
    assert summary.loc["PRIORITY", "hotCycleMean"] < 0.5 * summary.loc["FIFO", "hotCycleMean"]
    assert summary.loc["CR", "hotOnTime"] > summary.loc["FIFO", "hotOnTime"] + 0.3
    # 兩站同一台機台：CR 依交期排，回來做第二站的批次不用重新排到隊尾，平均週期比 FIFO 短
    assert summary.loc["CR", "cycleMean"] < summary.loc["FIFO", "cycleMean"]
