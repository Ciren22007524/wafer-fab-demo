import json

from fab_state import FabState, JsonlTail, decode_map

EQ = "ETCH-DEMO-01"
EVENTS = f"fab/etch/{EQ}/events"


def eap(kind, n, **fields):
    return EVENTS, json.dumps({"eventId": f"e{n}", "epoch": "x", "seq": n, "equipmentId": EQ, "kind": kind,
                               "receivedAt": f"2026-12-06T10:00:{n:02d}Z", **fields})


def measurement(n, chamber="PM1", value=30.4, lot="LOT-1"):
    return eap("MEASUREMENT", n, lotId=lot, waferId=f"{lot}-{n:02d}", slot=n, location=chamber, value=value, unit="mTorr")


def fdc(event_id, source, chamber="PM1", ppid="ET-DEMO-A", severity="ALARM"):
    return f"fab/etch/{EQ}/fdc", json.dumps({
        "fdcEventId": event_id, "kind": "FDC_" + severity, "severity": severity, "equipmentId": EQ, "chamber": chamber,
        "ppid": ppid, "lotId": "LOT-1", "waferId": "w", "parameter": "chamberPressure", "value": 31.0, "unit": "mTorr",
        "rules": [{"rule": "BEYOND_3_SIGMA"}], "limits": {"center": 30.4, "ucl": 30.7, "lcl": 30.1},
        "action": "HOLD_LOT", "source": {"eventId": source}})


def test_measurements_are_numbered_per_chamber_and_deduplicated():
    state = FabState()
    state.apply(*eap("PROCESS_STARTED", 1, lotId="LOT-1", ppid="ET-DEMO-A"))
    for topic, payload in (measurement(2), measurement(3, "PM2"), measurement(4), measurement(4)):
        state.apply(topic, payload)
    series = state.snapshot()["measurements"]
    assert [p["n"] for p in series[(EQ, "PM1")]] == [1, 2]
    assert [p["n"] for p in series[(EQ, "PM2")]] == [1]
    assert series[(EQ, "PM1")][0]["ppid"] == "ET-DEMO-A"


def test_fdc_event_marks_its_point_and_backfills_limits_for_the_same_recipe():
    state = FabState()
    state.apply(*eap("PROCESS_STARTED", 1, lotId="LOT-1", ppid="ET-DEMO-A"))
    for n in (2, 3, 4):
        state.apply(*measurement(n))
    state.apply(*fdc("f1", source="e4"))
    state.apply(*fdc("f1", source="e4"))  # 重送
    state.apply(*measurement(5))
    points = state.snapshot()["measurements"][(EQ, "PM1")]
    assert [p["fdc"] for p in points] == [None, None, "ALARM", None]
    assert all(p["ucl"] == 30.7 for p in points)
    assert points[2]["rules"] == "BEYOND_3_SIGMA"
    assert len(state.snapshot()["alarms"]) == 1


def test_wafer_map_gets_classification_and_yield_alarm_flag():
    state = FabState()
    state.apply(*eap("WAFER_MAP", 1, lotId="LOT-1", waferId="LOT-1-01", location="PM2", waferMap=[".1.", "1X1"], defectDies=1))
    state.classified({"kind": "WAFER_CLASSIFIED", "waferId": "LOT-1-01", "pattern": "Edge-Ring", "confidence": 0.9})
    state.apply(f"fab/etch/{EQ}/yield", json.dumps({
        "yieldEventId": "y1", "kind": "YIELD_ALARM", "severity": "ALARM", "equipmentId": EQ, "chamber": "PM2",
        "waferId": "LOT-1-01", "pattern": "Edge-Ring", "confidence": 0.9,
        "window": {"size": 5, "hits": 3, "wafers": ["LOT-1-01"]}, "action": "HOLD_LOT"}))
    snapshot = state.snapshot()
    wafer = snapshot["maps"][0]
    assert wafer["map"] == [[0, 1, 0], [1, 2, 1]]
    assert (wafer["pattern"], wafer["alarm"]) == ("Edge-Ring", True)
    assert snapshot["alarms"][0]["source"] == "YIELD"


def test_wafer_maps_keep_only_the_most_recent():
    state = FabState(maps=2)
    for n in (1, 2, 3):
        state.apply(*eap("WAFER_MAP", n, waferId=f"w{n}", location="PM1", waferMap=["1"]))
    assert [m["waferId"] for m in state.snapshot()["maps"]] == ["w2", "w3"]


def test_service_status_and_bad_messages():
    state = FabState()
    state.apply("fab/fdc/status", b'{"state":"ONLINE"}')
    state.apply(f"fab/etch/{EQ}/status", b'{"state":"OFFLINE"}')
    state.apply(EVENTS, b"not json")
    state.apply(EVENTS, b"[1,2]")
    status = state.snapshot()["status"]
    assert status["fdc"]["state"] == "ONLINE"
    assert status["eap"]["state"] == "OFFLINE"


def test_feed_keeps_process_and_check_events():
    state = FabState()
    state.apply(*eap("PROCESS_STATE", 1, processState="PAUSED"))
    state.apply(*eap("CARRIER_CHECK", 2, ok=False, reason="slot map mismatch"))
    state.apply(*eap("HEARTBEAT", 3))
    feed = state.snapshot()["feed"]
    assert [f["detail"] for f in feed] == ["機台 PAUSED", "未通過：slot map mismatch"]
    assert feed[1]["severity"] == "ALARM"


def test_decode_map():
    assert decode_map(["..1X"]) == [[0, 0, 1, 2]]


def test_jsonl_tail_reads_only_complete_new_lines(tmp_path):
    path = tmp_path / "log.jsonl"
    tail = JsonlTail(path)
    assert tail.read() == []
    path.write_bytes(b'{"a":1}\n{"a":')
    assert tail.read() == [{"a": 1}]
    with path.open("ab") as f:
        f.write(b'2}\nbroken\n')
    assert tail.read() == [{"a": 2}]
    path.write_bytes(b'{"a":3}\n')  # 檔案重建
    assert tail.read() == [{"a": 3}]
