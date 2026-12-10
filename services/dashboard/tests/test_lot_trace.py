from lot_trace import timeline


def test_lot_history_and_dispatch_are_merged_in_chronological_order():
    history = [
        {"action": "TRACK_IN", "source": "API", "at": "2026-12-10T01:00:00Z", "detail": "ETCH-DEMO-01 ET-DEMO-A"},
        {"action": "HOLD", "source": "FDC", "at": "2026-12-10T01:01:00+00:00", "equipmentId": "ETCH-DEMO-01"},
        {"action": "RELEASE", "source": "API", "at": "2026-12-10T01:03:00Z"},
        {"action": "TRACK_OUT", "source": "EAP", "at": "2026-12-10T01:04:01Z",
         "detail": "finished 1100-MAIN-ETCH on ETCH-DEMO-01"},
        {"action": "TRACK_IN", "source": "EAP", "at": "2026-12-10T09:05:03+08:00",
         "equipmentId": "ETCH-DEMO-02", "ppid": "ET-DEMO-B"},
    ]
    decisions = [{"kind": "DISPATCHED", "equipmentId": "ETCH-DEMO-02", "at": "2026-12-10T01:05:02Z",
                  "reason": "CR 2.5", "peerTools": [{"equipmentId": "ETCH-DEMO-01", "inPm": True}]}]
    trace = timeline(history, decisions)
    assert [row["action"] for row in trace] == ["TRACK_IN", "HOLD", "RELEASE", "TRACK_OUT", "DISPATCHED", "TRACK_IN"]
    assert (trace[0]["equipmentId"], trace[0]["ppid"]) == ("ETCH-DEMO-01", "ET-DEMO-A")
    assert trace[3]["equipmentId"] == "ETCH-DEMO-01"
    assert trace[4]["detail"] == "CR 2.5；ETCH-DEMO-01 保養中"
    assert trace[-1]["ppid"] == "ET-DEMO-B"
