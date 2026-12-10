import pytest

pytest.importorskip("ortools")

from aps import RollingScheduler
from simulate import SimLot, compare, make_lots, simulate


def test_reorders_cr_candidates_to_save_a_deadline():
    # In the given order the two-step lot would make the one-step lot late.
    long = SimLot("long", 0, 3, 100, [30, 15])
    short = SimLot("short", 0, 3, 16, [30, 15], step=1)
    scheduler = RollingScheduler(solve_seconds=1)
    assert scheduler.choose([long, short], 0, (30, 15), 0, 0, 0) is short


def test_pm_changes_the_first_dispatch():
    hot = SimLot("hot", 0, 1, 100, [30, 15])
    normal = SimLot("normal", 0, 3, 100, [30, 15], step=1)
    scheduler = RollingScheduler(solve_seconds=1)
    assert scheduler.choose([hot, normal], 0, (30, 15), 0, 0, 0) is normal
    # Only two operations fit before PM. Finish both steps of the hot lot
    # first to avoid its more heavily weighted missed deadline.
    assert scheduler.choose([hot, normal], 0, (30, 15), 0, 2, 120) is hot


def test_timeout_uses_cr_choice(monkeypatch):
    from aps import cp_model

    monkeypatch.setattr(cp_model.CpSolver, "solve", lambda *_: cp_model.UNKNOWN)
    lots = make_lots(2, seed=0)
    scheduler = RollingScheduler()
    assert scheduler.choose(lots, 100, (30, 15), 0, 20, 60) is lots[0]
    assert scheduler.fallbacks == 1


def test_simulation_uses_same_inputs_and_pm_count_for_all_policies():
    lots = make_lots(24, seed=0, load=0.95)
    done, pms = simulate(lots, "CR", pm_every=5, scheduler=RollingScheduler())
    assert {lot.lot_id for lot in done} == {lot.lot_id for lot in lots}
    assert all(lot.done - lot.arrival >= sum(lot.times) - 1e-9 for lot in done)
    assert pms == (2 * len(lots) - 1) // 5
    assert all(lot.done is None for lot in lots)

    rows, summary = compare(2, 24, scheduler_factory=RollingScheduler, pm_every=5)
    assert list(summary.index) == ["FIFO", "PRIORITY", "CR", "CP-SAT"]
    assert rows.groupby("seed")["pms"].nunique().eq(1).all()
    assert summary.loc["CP-SAT", "solves"] > 0
