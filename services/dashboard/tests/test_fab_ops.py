import pytest

from fab_ops import FabClient, FabError


class FakeFab(FabClient):
    """MES 與模擬機台的最小模擬：記下呼叫，依序回應 load port 狀態。"""

    def __init__(self, lot=None, process="IDLE", carrier=None):
        super().__init__(token="t" * 32, sleep=lambda s: None)
        self.lot_record = lot
        self.process = process
        self.carrier = carrier
        self.transfer = "READY_TO_UNLOAD" if carrier else "READY_TO_LOAD"
        self.calls = []

    def _call(self, method, url, body=None, auth=False):
        path = url.split("/", 3)[3]
        self.calls.append((method, path))
        if path.startswith("lots/") and method == "GET":
            if self.lot_record is None:
                raise FabError("404")
            return self.lot_record
        if path == "lots" and method == "POST":
            self.lot_record = {"lotId": body["lotId"], "carrierId": body["carrierId"], "state": "WAITING", "onHold": False,
                               "waferIds": [f"{body['lotId']}-{i:02d}" for i in range(1, 26)]}
            return self.lot_record
        if path.startswith("outbox"):
            return []
        if path == "state":
            carrier = {"id": self.carrier, "accessStatus": "CARRIER_COMPLETE", "slotMapStatus": "VERIFICATION_OK"} if self.carrier else None
            return {"processState": self.process, "loadPort": {"transferState": self.transfer, "carrier": carrier}}
        if path == "carriers" and method == "DELETE":
            self.carrier, self.transfer = None, "READY_TO_LOAD"
            return {"ok": True}
        if path == "carriers" and method == "POST":
            self.carrier, self.transfer = body["carrierId"], "TRANSFER_BLOCKED"
            return {"ok": True}
        if path.endswith("/track-in"):
            return {**self.lot_record, "state": "RUNNING", "operation": "1100-MAIN-ETCH", "ppid": "ET-DEMO-A"}
        raise AssertionError(path)


def test_new_lot_is_created_docked_and_tracked_in():
    fab = FakeFab()
    lot = fab.run_lot("LOT-1001", "FOUP-1001", progress=lambda m: None)
    assert lot["state"] == "RUNNING"
    assert ("POST", "lots") in fab.calls
    assert ("POST", "carriers") in fab.calls
    assert fab.calls[-1] == ("POST", "lots/LOT-1001/track-in")


def test_next_step_swaps_the_finished_carrier():
    waiting = {"lotId": "LOT-1", "carrierId": "FOUP-1", "state": "WAITING", "onHold": False, "waferIds": ["a", "b"]}
    fab = FakeFab(lot=waiting, carrier="FOUP-1")
    fab.run_lot("LOT-1", progress=lambda m: None)
    methods = [c for c in fab.calls if c[1] == "carriers"]
    assert methods == [("DELETE", "carriers"), ("POST", "carriers")]


@pytest.mark.parametrize("lot, process, message", [
    ({"lotId": "L", "carrierId": "F", "state": "RUNNING", "onHold": False, "waferIds": []}, "IDLE", "RUNNING"),
    ({"lotId": "L", "carrierId": "F", "state": "WAITING", "onHold": True, "waferIds": []}, "IDLE", "hold"),
    ({"lotId": "L", "carrierId": "F", "state": "WAITING", "onHold": False, "waferIds": []}, "EXECUTING", "EXECUTING"),
])
def test_refuses_to_start_when_it_cannot(lot, process, message):
    fab = FakeFab(lot=lot, process=process)
    with pytest.raises(FabError, match=message):
        fab.run_lot("L", progress=lambda m: None)
    assert not any(c[1].endswith("track-in") for c in fab.calls)


def test_new_lot_needs_a_carrier():
    with pytest.raises(FabError, match="FOUP"):
        FakeFab().run_lot("LOT-9", None, progress=lambda m: None)


def test_wait_times_out():
    ticks = iter(range(100))
    fab = FabClient(sleep=lambda s: None, clock=lambda: next(ticks))
    with pytest.raises(FabError, match="等不到"):
        fab.wait("never", lambda: False, seconds=5)


def test_unknown_fault_is_rejected_before_calling():
    fab = FakeFab()
    with pytest.raises(FabError):
        fab.fault("meltdown")
    assert fab.calls == []


def test_maintenance_cleans_the_chamber_then_resets_r2r():
    calls = []

    class Recorder(FabClient):
        def _call(self, method, url, body=None, auth=False):
            calls.append((method, url.split("/", 3)[3], body, auth))
            return {"reset": ["ETCH-DEMO-01/PM1/ET-DEMO-A"]}

    Recorder(token="m" * 32, r2r_token="r" * 32).maintenance("PM1")
    assert calls == [
        ("POST", "maintenance", {"chamber": "PM1"}, False),
        ("POST", "threads/reset", {"equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "reason": "PM clean"}, "r" * 32),
    ]

def test_create_lot_and_dispatch_config_calls():
    calls = []

    class Recorder(FabClient):
        def _call(self, method, url, body=None, auth=False):
            calls.append((method, url.split("/", 3)[3], body, auth))
            return {}

    fab = Recorder(token="m" * 32, dispatch_token="d" * 32)
    fab.create_lot("LOT-1", "FOUP-1", priority=1, due_at="2026-12-06T00:00:00Z")
    fab.create_lot("LOT-2", "FOUP-2")
    fab.configure_dispatch(enabled=True, rule="CR", pmEvery=None)
    assert calls == [
        ("POST", "lots", {"lotId": "LOT-1", "carrierId": "FOUP-1", "waferCount": 25, "priority": 1, "dueAt": "2026-12-06T00:00:00Z"}, True),
        ("POST", "lots", {"lotId": "LOT-2", "carrierId": "FOUP-2", "waferCount": 25, "priority": 3}, True),
        ("POST", "config", {"enabled": True, "rule": "CR"}, "d" * 32),
    ]
