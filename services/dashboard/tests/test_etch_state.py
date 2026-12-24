from etch_state import EtchState


def trace(wafer, start, count=2):
    return {"kind": "TRACE", "waferId": wafer, "lotId": "L", "sensors": ["Pressure"],
            "t": [round((start + i) * 0.2, 1) for i in range(count)], "values": [[1.0]] * count}


def test_traces_are_joined_per_wafer_and_restart_clears_old_points():
    state = EtchState()
    for message in (trace("W1", 0), trace("W1", 2), trace("W2", 0)):
        state.apply_amqp("fab.trace", "eap.etch.E", message)
    assert state.trace("W1") == (["Pressure"], [0.0, 0.2, 0.4, 0.6], [[1.0]] * 4)
    state.apply_amqp("fab.trace", "eap.etch.E", trace("W1", 0))
    assert state.trace("W1")[1] == [0.0, 0.2]
    assert state.trace("missing") is None


def test_normal_wafers_are_kept_as_results_but_not_as_alarms():
    state = EtchState()
    event = {"kind": "FDC_WAFER", "severity": "INFO", "fdcEventId": "1", "waferId": "W1", "lotId": "L", "rules": []}
    state.apply_amqp("fab.events", "fdc.etch.E", event)
    state.apply_amqp("fab.events", "fdc.etch.E", {**event, "kind": "FDC_ALARM", "severity": "ALARM", "fdcEventId": "2", "waferId": "W2"})
    assert set(state.etch()["judged"]) == {"W1", "W2"}
    assert [a["waferId"] for a in state.snapshot()["alarms"]] == ["W2"]
