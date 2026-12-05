import itertools

from engine import HOLD_LOT, FdcEngine

_seq = itertools.count(1)


def event(kind, **fields):
    n = next(_seq)
    return {"eventId": f"e-{n}", "epoch": "ep1", "seq": n, "equipmentId": "ETCH-DEMO-01", "kind": kind, **fields}


def measurement(value, wafer, lot="LOT-A", chamber="PM1"):
    return event("MEASUREMENT", lotId=lot, waferId=wafer, slot=1, location=chamber, value=value, unit="mTorr")


def engine_with_baseline(values=(30.3, 30.4, 30.5, 30.35, 30.45), lot="LOT-A", chamber="PM1"):
    engine = FdcEngine(baseline=5, clock=lambda: "2026-12-05T00:00:00.000Z")
    engine.handle(event("PROCESS_STARTED", lotId=lot, ppid="ET-DEMO-A"))
    for i, v in enumerate(values):
        assert engine.handle(measurement(v, f"{lot}-{i:02}", lot, chamber)) == []
    return engine


def test_every_alarm_requests_hold():
    engine = engine_with_baseline()
    [first] = engine.handle(measurement(45.0, "LOT-A-10"))
    assert first["kind"] == "FDC_ALARM" and first["severity"] == "ALARM"
    assert first["action"] == HOLD_LOT
    assert (first["lotId"], first["waferId"], first["chamber"], first["ppid"]) == ("LOT-A", "LOT-A-10", "PM1", "ET-DEMO-A")
    assert first["rules"][0]["rule"] == "BEYOND_3_SIGMA"
    assert first["limits"]["center"] == 30.4
    assert first["source"]["epoch"] == "ep1"
    # 要不要再 hold 由 MES 決定（同一批已有 FDC hold 時只記履歷），FDC 每筆 ALARM 都要求
    [second] = engine.handle(measurement(45.0, "LOT-A-11"))
    assert second["kind"] == "FDC_ALARM" and second["action"] == HOLD_LOT
    assert engine.stats["alarms"] == 2


def test_normal_points_publish_nothing():
    engine = engine_with_baseline()
    assert engine.handle(measurement(30.42, "LOT-A-10")) == []


def test_charts_are_separate_per_chamber_and_recipe():
    engine = engine_with_baseline()
    # PM2 還在收集基準資料，45 不會觸發
    assert engine.handle(measurement(45.0, "LOT-A-20", chamber="PM2")) == []
    engine.handle(event("PROCESS_STARTED", lotId="LOT-B", ppid="ET-DEMO-B"))
    assert engine.handle(measurement(40.0, "LOT-B-01", lot="LOT-B")) == []
    keys = {(c["chamber"], c["ppid"], c["phase"]) for c in engine.snapshot()["charts"]}
    assert keys == {("PM1", "ET-DEMO-A", "MONITORING"), ("PM2", "ET-DEMO-A", "BASELINE"), ("PM1", "ET-DEMO-B", "BASELINE")}


def test_duplicate_and_out_of_order_events_are_ignored():
    engine = engine_with_baseline()
    alarm = measurement(45.0, "LOT-A-10")
    assert len(engine.handle(alarm)) == 1
    assert engine.handle(alarm) == []  # 同一個 eventId 重送
    stale = dict(alarm, eventId="other", seq=alarm["seq"] - 1)
    assert engine.handle(stale) == []  # 同一個 epoch 裡 seq 倒退
    assert engine.stats["duplicates"] == 1 and engine.stats["outOfOrder"] == 1
    # EAP 重新啟動（新的 epoch）後 seq 從 1 開始，照常處理
    restarted = dict(alarm, eventId="new", epoch="ep2", seq=1, waferId="LOT-A-12")
    assert len(engine.handle(restarted)) == 1


def test_warning_has_no_action():
    engine = engine_with_baseline()
    sigma = engine.charts[("ETCH-DEMO-01", "PM1", "ET-DEMO-A", "chamberPressure")].limits.sigma
    engine.handle(measurement(30.4 + 2.5 * sigma, "LOT-A-10"))
    [warning] = engine.handle(measurement(30.4 + 2.5 * sigma, "LOT-A-11"))
    assert warning["kind"] == "FDC_WARNING" and "action" not in warning
    assert [r["rule"] for r in warning["rules"]] == ["TWO_OF_THREE_BEYOND_2_SIGMA"]


def test_other_events_and_bad_values_are_ignored():
    engine = engine_with_baseline()
    assert engine.handle(event("HEARTBEAT")) == []
    assert engine.handle(measurement(None, "LOT-A-10")) == []
    assert engine.handle(event("MEASUREMENT", lotId="LOT-A", value="45")) == []
