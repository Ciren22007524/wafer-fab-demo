import pytest

pytest.importorskip("ortools")

from dispatcher import Dispatcher
from shadow import ApsShadow
from test_dispatcher import FakeFab


def test_shadow_comparison_keeps_cr_decision():
    class DivergentShadow:
        def suggest(self, ready, lots, tool, now):
            return {"suggestedLotId": ready[-1]["lotId"], "different": True, "solveMs": 1, "status": "optimal"}

    fab = FakeFab()
    fab.add("OLD", waited=20)
    fab.add("NEW", waited=10)
    dispatcher = Dispatcher(fab, enabled=True, shadow=DivergentShadow())
    [event] = dispatcher.tick()
    assert event["kind"] == "DISPATCHED"
    assert event["lotId"] == "OLD"
    assert event["apsShadow"]["suggestedLotId"] == "NEW"


def test_real_solver_handles_missing_due_and_reports_timing():
    class FabWithRoute:
        def route_definitions(self):
            return [{"routeId": "R", "steps": [{"operation": "etch"}, {"operation": "over"}]}]

    dispatcher = Dispatcher(FabWithRoute())
    now = 1_767_225_600
    lots = {
        "A": {"lotId": "A", "routeId": "R", "priority": 3, "stepIndex": 0},
        "B": {"lotId": "B", "routeId": "R", "priority": 1, "stepIndex": 1, "dueAt": "2026-01-01T00:02:00Z"},
    }
    result = ApsShadow().suggest([{"lotId": "A"}, {"lotId": "B"}], lots, dispatcher, now)
    assert result["suggestedLotId"] == "B"
    assert result["different"] and result["solveMs"] >= 0
