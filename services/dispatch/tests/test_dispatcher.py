"""即時派工的決策（假的 MES 與機台）。"""
import pytest

from dispatcher import RETRY_SECONDS, Dispatcher
from fab_client import FabError

T0 = 1_796_000_000.0  # 2026-11 左右


def iso(seconds):
    from datetime import datetime, timezone
    return datetime.fromtimestamp(seconds, timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z")


class FakeFab:
    def __init__(self):
        self.lots_by_id = {}
        self.process_state = "IDLE"
        self.carrier = None
        self.ran, self.maintained = [], []
        self.fail = set()

    def add(self, lot_id, waited, priority=3, due=None, step=0, state="WAITING", hold=False, now=T0):
        operation = ("1100-MAIN-ETCH", "1200-OVER-ETCH")[step]
        self.lots_by_id[lot_id] = {
            "lotId": lot_id, "carrierId": "FOUP-" + lot_id, "routeId": "ETCH-DEMO", "stepIndex": step, "state": state,
            "operation": operation, "equipmentId": "ETCH-DEMO-01", "priority": priority,
            "dueAt": iso(due) if due else None, "waitingSince": iso(now - waited), "onHold": hold, "waferIds": ["a", "b"]}

    def lots(self):
        return list(self.lots_by_id.values())

    def routes(self):
        return {"ETCH-DEMO": 2}

    def equipment_state(self):
        return {"processState": self.process_state, "loadPort": {"carrier": self.carrier}}

    def run_lot(self, lot, progress=None):
        if lot["lotId"] in self.fail:
            raise FabError("EAP rejected")
        self.ran.append(lot["lotId"])
        self.lots_by_id[lot["lotId"]]["state"] = "RUNNING"

    def maintenance(self, chamber, equipment_id):
        self.maintained.append(chamber)

    def finish(self, lot_id):
        lot = self.lots_by_id[lot_id]
        if lot["stepIndex"] == 0:
            lot.update(state="WAITING", stepIndex=1, operation="1200-OVER-ETCH")
        else:
            lot.update(state="COMPLETED", operation=None, equipmentId=None)


class Clock:
    def __init__(self):
        self.now = T0

    def __call__(self):
        return self.now


@pytest.fixture
def setup():
    fab, clock = FakeFab(), Clock()
    return fab, clock, Dispatcher(fab, rule="CR", enabled=True, clock=clock)


def test_disabled_dispatcher_does_nothing(setup):
    fab, clock, d = setup
    fab.add("LOT-1", waited=60)
    d.configure(enabled=False)
    assert d.tick() == [] and fab.ran == []


def test_dispatches_the_top_ranked_lot_with_its_reason(setup):
    fab, clock, d = setup
    fab.add("OLD", waited=1800)
    fab.add("HOT", waited=60, priority=1)
    fab.add("HELD", waited=3600, priority=1, hold=True)
    [event] = d.tick()
    assert (event["kind"], event["lotId"], fab.ran) == ("DISPATCHED", "HOT", ["HOT"])
    assert event["reason"].startswith("急件")
    assert [row["lotId"] for row in event["queue"]] == ["HOT", "OLD", "HELD"]
    assert event["queue"][-1]["reason"] == "hold 中" and event["queue"][-1]["rank"] is None


@pytest.mark.parametrize("busy", ["running_lot", "tool_not_idle", "carrier_in_access"])
def test_waits_while_the_tool_is_busy(setup, busy):
    fab, clock, d = setup
    fab.add("LOT-1", waited=60)
    if busy == "running_lot":
        fab.add("LOT-0", waited=0, state="RUNNING")
    elif busy == "tool_not_idle":
        fab.process_state = "EXECUTING"
    else:
        fab.carrier = {"id": "FOUP-X", "accessStatus": "IN_ACCESS"}
    assert d.tick() == [] and fab.ran == []


def test_failed_lot_is_skipped_until_retry_time(setup):
    fab, clock, d = setup
    fab.add("BAD", waited=3600)
    fab.add("GOOD", waited=60)
    fab.fail.add("BAD")
    d.configure(rule="FIFO")
    [failed] = d.tick()
    assert (failed["kind"], failed["lotId"], failed["reason"]) == ("DISPATCH_FAILED", "BAD", "EAP rejected")
    [ok] = d.tick()
    assert (ok["lotId"], fab.ran) == ("GOOD", ["GOOD"])
    queue = d.queue(fab.lots())
    assert "派工失敗" in next(r for r in queue if r["lotId"] == "BAD")["reason"]
    fab.finish("GOOD")
    fab.fail.clear()
    clock.now += RETRY_SECONDS + 1
    assert d.tick()[0]["lotId"] == "BAD"


def test_pm_after_n_lots_blocks_dispatch_until_it_ends(setup):
    fab, clock, d = setup
    d.configure(pm_every=2, pm_seconds=30)
    for i in range(3):
        fab.add(f"LOT-{i}", waited=300 - i)
    for _ in range(2):
        event = d.tick()[0]
        assert event["kind"] == "DISPATCHED"
        fab.finish(event["lotId"])
    [pm] = d.tick()
    assert pm["kind"] == "PM_STARTED" and fab.maintained == ["PM1", "PM2"]
    clock.now += 10
    assert d.tick() == [] and d.config()["inPm"]
    clock.now += 25
    kinds = [e["kind"] for e in d.tick()]
    assert kinds[0] == "PM_COMPLETED" and kinds[1] == "DISPATCHED"
    assert d.config()["sincePm"] == 1 and d.counts["pms"] == 1


def test_learns_step_time_from_observed_lots(setup):
    fab, clock, d = setup
    fab.add("LOT-1", waited=10)
    d.tick()
    clock.now += 120
    fab.finish("LOT-1")  # 第一站做完，回到 WAITING 等第二站
    d.tick()  # 同時派第二站
    assert d.step_seconds == {"1100-MAIN-ETCH": pytest.approx(120)}


def test_configure_validates_input(setup):
    _, _, d = setup
    event = d.configure(rule="PRIORITY", pm_every=4, pm_seconds=45)
    assert event["kind"] == "CONFIG_CHANGED" and "每 4 批 PM 45 秒" in event["reason"]
    for bad in ({"rule": "LIFO"}, {"pm_every": -1}, {"pm_seconds": "x"}):
        with pytest.raises(ValueError):
            d.configure(**bad)


def test_q_time_dispatch_uses_the_nearest_deadline_and_excludes_expired_lots():
    fab = FakeFab()
    fab.add("HOT", waited=400, priority=1)
    fab.add("NEAR", waited=10, step=1)
    fab.add("NEARER", waited=5, step=1)
    fab.add("LATE", waited=500, step=1)
    fab.lots_by_id["NEAR"].update(qTimeStatus="DUE_SOON", qTimeDueAt=iso(T0 + 22))
    fab.lots_by_id["NEARER"].update(qTimeStatus="DUE_SOON", qTimeDueAt=iso(T0 + 11))
    fab.lots_by_id["LATE"].update(qTimeStatus="DUE_SOON", qTimeDueAt=iso(T0 - 1))
    dispatch = Dispatcher(fab, enabled=True, clock=lambda: T0)

    queue = dispatch.queue(fab.lots())
    assert [row["lotId"] for row in queue] == ["NEARER", "NEAR", "HOT", "LATE"]
    assert (queue[0]["qTimeRemainingSeconds"], queue[0]["rank"]) == (11, 1)
    assert (queue[-1]["qTimeStatus"], queue[-1]["rank"]) == ("EXPIRED", None)
    assert dispatch.tick()[0]["lotId"] == "NEARER"
