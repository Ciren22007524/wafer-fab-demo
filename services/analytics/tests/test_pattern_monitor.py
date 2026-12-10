import json
import socket
import threading

import numpy as np
import paho.mqtt.client as mqtt
import pytest

from dev_broker import BackgroundBroker
from pattern_monitor import HOLD_LOT, PatternMonitor, decode_map
from yield_service import STATUS_TOPIC, YieldService, lot_signal_for, summarize, yield_topic

GOOD = [".11.", "1111", "1111", ".11."]
RING = [".XX.", "X11X", "X11X", ".XX."]


def by_rows(wafer_map: np.ndarray):
    """假分類器：外圈全是缺陷就是 Edge-Ring，否則 none；信心由第一顆 die 決定，方便測低信心。"""
    ring = wafer_map[0, 1] == 2 and wafer_map[1, 0] == 2
    return ("Edge-Ring", 0.9) if ring else ("none", 0.95)


class Feed:
    def __init__(self, monitor, equipment="ETCH-DEMO-01", epoch="E1"):
        self.monitor, self.equipment, self.epoch, self.seq = monitor, equipment, epoch, 0

    def wafer(self, wafer_id, chamber, bins, lot="LOT-0001", **extra):
        self.seq += 1
        event = {"eventId": f"{self.epoch}-{self.seq}", "epoch": self.epoch, "seq": self.seq, "equipmentId": self.equipment,
                 "kind": "WAFER_MAP", "lotId": lot, "waferId": wafer_id, "location": chamber, "waferMap": bins,
                 "defectDies": sum(line.count("X") for line in bins), **extra}
        return event, self.monitor.handle(event)


def test_decode_map_converts_eap_lines_to_wm811k_codes():
    assert decode_map([".1X", "X1."]).tolist() == [[0, 1, 2], [2, 1, 0]]
    assert decode_map([".1", "1"]) is None
    assert decode_map([".1?"]) is None
    assert decode_map([]) is None
    assert decode_map("..11") is None


def test_alarm_when_the_same_pattern_repeats_on_one_chamber():
    feed = Feed(PatternMonitor(by_rows, window=5, min_hits=3, clock=lambda: "T"))
    assert feed.wafer("W1", "PM2", RING)[1] == []
    assert feed.wafer("W2", "PM2", GOOD)[1] == []
    assert feed.wafer("W3", "PM2", RING)[1] == []
    _, alarms = feed.wafer("W4", "PM2", RING)
    assert len(alarms) == 1
    alarm = alarms[0]
    assert (alarm["kind"], alarm["chamber"], alarm["pattern"], alarm["action"], alarm["lotId"]) == ("YIELD_ALARM", "PM2", "Edge-Ring", HOLD_LOT, "LOT-0001")
    assert alarm["window"] == {"size": 5, "seen": 4, "hits": 3, "minHits": 3, "wafers": ["W1", "W3", "W4"]}
    assert alarm["source"]["seq"] == 4 and alarm["detectedAt"] == "T"
    # 異常持續：之後每片同形狀都再要求一次 hold，要不要再 hold 由 MES 決定。
    assert len(feed.wafer("W5", "PM2", RING)[1]) == 1
    # 正常片不發。
    assert feed.wafer("W6", "PM2", GOOD)[1] == []


def test_chambers_are_tracked_separately():
    feed = Feed(PatternMonitor(by_rows, window=5, min_hits=3))
    for i, chamber in enumerate(["PM1", "PM2", "PM1", "PM2", "PM1", "PM2"]):
        _, alarms = feed.wafer(f"W{i}", chamber, RING if chamber == "PM2" else GOOD)
        assert alarms == [] or chamber == "PM2"
    assert feed.monitor.stats["alarms"] == 1
    assert [w for w in feed.monitor.snapshot()["chambers"]["ETCH-DEMO-01/PM1"]] == ["none"] * 3


def test_window_spans_lots_and_old_hits_age_out():
    feed = Feed(PatternMonitor(by_rows, window=3, min_hits=2))
    feed.wafer("A-25", "PM1", RING, lot="LOT-A")
    _, alarms = feed.wafer("B-01", "PM1", RING, lot="LOT-B")
    assert alarms[0]["lotId"] == "LOT-B" and alarms[0]["window"]["wafers"] == ["A-25", "B-01"]
    feed.wafer("B-02", "PM1", GOOD, lot="LOT-B")
    feed.wafer("B-03", "PM1", GOOD, lot="LOT-B")
    assert feed.wafer("B-04", "PM1", RING, lot="LOT-B")[1] == []  # 前兩片 Edge-Ring 已經移出 window


def test_low_confidence_counts_as_none():
    monitor = PatternMonitor(lambda m: ("Edge-Ring", 0.4), window=3, min_hits=1, min_confidence=0.6)
    feed = Feed(monitor)
    assert feed.wafer("W1", "PM1", RING)[1] == []
    assert monitor.classified[0]["pattern"] == "none" and monitor.classified[0]["predicted"] == "Edge-Ring"


def test_duplicates_out_of_order_and_bad_maps_are_dropped():
    monitor = PatternMonitor(by_rows, window=3, min_hits=1)
    feed = Feed(monitor)
    event, alarms = feed.wafer("W1", "PM1", RING)
    assert len(alarms) == 1
    assert monitor.handle(event) == []  # 重送
    assert monitor.handle({**event, "eventId": "other", "seq": 1}) == []  # 倒退
    feed.wafer("W2", "PM1", [".1", "1"])
    feed.wafer("W3", None, RING)
    assert monitor.stats["duplicates"] == 1 and monitor.stats["outOfOrder"] == 1 and monitor.stats["badMaps"] == 2
    assert monitor.handle({"kind": "MEASUREMENT", "eventId": "m1"}) == []


def test_alarm_without_lot_has_no_hold_action():
    feed = Feed(PatternMonitor(by_rows, window=1, min_hits=1))
    _, alarms = feed.wafer("W1", "PM1", RING, lot=None)
    assert "action" not in alarms[0]


def test_window_must_fit_min_hits():
    with pytest.raises(ValueError):
        PatternMonitor(by_rows, window=2, min_hits=3)


# ---------- 真實 MQTT broker ----------

TIMEOUT = 10


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def test_topic_mapping():
    assert yield_topic("fab/etch/ETCH-DEMO-01/events") == "fab/etch/ETCH-DEMO-01/yield"
    assert yield_topic("fab/etch/ETCH-DEMO-01/fdc") is None


def test_wafer_maps_over_mqtt_produce_yield_alarm(tmp_path):
    port = free_port()
    with BackgroundBroker(port):
        log = tmp_path / "yield.jsonl"
        monitor = PatternMonitor(by_rows, window=5, min_hits=3)
        service = YieldService("127.0.0.1", port, monitor, log, client_id=f"yield-{port}", echo=lambda _: None)
        service.start()
        assert service.subscribed.wait(TIMEOUT)

        received, arrived = [], threading.Condition()

        def on_message(client, userdata, message):
            with arrived:
                received.append((message.topic, json.loads(message.payload)))
                arrived.notify_all()

        ready = threading.Event()
        downstream = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"mes-{port}")
        downstream.on_connect = lambda c, *_: (c.subscribe("fab/+/+/yield", qos=1), c.subscribe(STATUS_TOPIC, qos=1),
                                                   c.subscribe("fab/mes/+/lot-signal", qos=1), ready.set())
        downstream.on_message = on_message
        downstream.connect("127.0.0.1", port)
        downstream.loop_start()
        assert ready.wait(TIMEOUT)

        eap = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"eap-{port}")
        eap.connect("127.0.0.1", port)
        eap.loop_start()
        for seq, bins in enumerate([RING, GOOD, RING, RING], start=1):
            event = {"eventId": f"e{seq}", "epoch": "E", "seq": seq, "equipmentId": "ETCH-DEMO-01", "kind": "WAFER_MAP",
                     "lotId": "LOT-0001", "waferId": f"LOT-0001-0{seq}", "location": "PM2", "waferMap": bins, "defectDies": 0}
            eap.publish("fab/etch/ETCH-DEMO-01/events", json.dumps(event), qos=1).wait_for_publish(TIMEOUT)
        eap.publish("fab/etch/ETCH-DEMO-01/events", b"not json", qos=1).wait_for_publish(TIMEOUT)

        with arrived:
            assert arrived.wait_for(lambda: any(t.endswith("/yield") for t, _ in received), TIMEOUT), received
        alarms = [p for t, p in received if t == "fab/etch/ETCH-DEMO-01/yield"]
        assert len(alarms) == 1 and alarms[0]["waferId"] == "LOT-0001-04" and alarms[0]["action"] == HOLD_LOT
        assert any(t == STATUS_TOPIC and p["state"] == "ONLINE" for t, p in received)
        # 沒有 RabbitMQ 時批次訊號走 MQTT（過渡用）
        with arrived:
            assert arrived.wait_for(lambda: any(t == "fab/mes/yield/lot-signal" for t, _ in received), TIMEOUT), received
        [signal] = [p for t, p in received if t == "fab/mes/yield/lot-signal"]
        assert (signal["signalId"], signal["source"], signal["action"], signal["reasonCode"], signal["lotId"]) == (
            alarms[0]["yieldEventId"], "YIELD", "HOLD_LOT", "YIELD_PATTERN", "LOT-0001")

        service.stop()
        eap.loop_stop(); eap.disconnect()
        downstream.loop_stop(); downstream.disconnect()
        lines = [json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()]
        assert [r["kind"] for r in lines].count("WAFER_CLASSIFIED") == 4
        assert [r["kind"] for r in lines].count("YIELD_ALARM") == 1


def test_summary_and_lot_signal_for_mes():
    alarm = {"yieldEventId": "y1", "kind": "YIELD_ALARM", "equipmentId": "ETCH-DEMO-01", "chamber": "PM2",
             "lotId": "LOT-0001", "waferId": "LOT-0001-06", "pattern": "Edge-Ring", "confidence": 0.912,
             "window": {"size": 5, "seen": 5, "hits": 3, "minHits": 3, "wafers": ["LOT-0001-02", "LOT-0001-04", "LOT-0001-06"]},
             "action": "HOLD_LOT", "detectedAt": "2026-12-10T00:00:00.000Z"}
    assert summarize(alarm) == "PM2 Edge-Ring 3/5 wafers (LOT-0001-02,LOT-0001-04,LOT-0001-06) confidence 0.91"
    signal = lot_signal_for(alarm)
    assert signal == {"signalId": "y1", "source": "YIELD", "kind": "YIELD_ALARM", "action": "HOLD_LOT", "reasonCode": "YIELD_PATTERN",
                      "lotId": "LOT-0001", "waferId": "LOT-0001-06", "equipmentId": "ETCH-DEMO-01", "chamber": "PM2",
                      "summary": summarize(alarm), "sourceEventId": "y1", "at": "2026-12-10T00:00:00.000Z"}
    assert lot_signal_for({**alarm, "action": None})["action"] == "RECORD"
    assert lot_signal_for({**alarm, "lotId": None}) is None
