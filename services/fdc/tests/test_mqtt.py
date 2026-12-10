"""整合測試：真實的 MQTT broker（amqtt）、FDC 服務、模擬的 EAP 發布端與下游訂閱端。"""
import json
import socket
import threading

import paho.mqtt.client as mqtt
import pytest

from dev_broker import BackgroundBroker
from engine import FdcEngine
from fdc_service import STATUS_TOPIC, FdcService, fdc_topic, lot_signal_for, summarize

TIMEOUT = 10


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class Collector:
    """訂閱指定 topic，收到的訊息放進 list。"""

    def __init__(self, port, topic):
        self.messages = []
        self.ready = threading.Event()
        self.arrived = threading.Condition()
        # client id 要不同：同一個 id 第二次連線會把第一個踢掉
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"collector-{port}-{id(self)}")
        self.client.on_connect = lambda c, *_: (c.subscribe(topic, qos=1), self.ready.set())
        self.client.on_message = self._on_message
        self.client.connect("127.0.0.1", port)
        self.client.loop_start()
        assert self.ready.wait(TIMEOUT)

    def _on_message(self, client, userdata, message):
        with self.arrived:
            self.messages.append((message.topic, json.loads(message.payload), message.retain))
            self.arrived.notify_all()

    def wait_for(self, count):
        with self.arrived:
            assert self.arrived.wait_for(lambda: len(self.messages) >= count, TIMEOUT), self.messages
        return self.messages

    def close(self):
        self.client.disconnect()
        self.client.loop_stop()


@pytest.fixture
def port():
    p = free_port()
    with BackgroundBroker(p):
        yield p


def test_topic_mapping():
    assert fdc_topic("fab/etch/ETCH-DEMO-01/events") == "fab/etch/ETCH-DEMO-01/fdc"
    assert fdc_topic("fab/etch/ETCH-DEMO-01/status") is None
    assert fdc_topic("other/etch/x/events") is None


def test_measurements_over_mqtt_produce_fdc_alarm(port, tmp_path):
    log = tmp_path / "fdc.jsonl"
    service = FdcService("127.0.0.1", port, FdcEngine(baseline=5), log, client_id=f"fdc-{port}", echo=lambda _: None)
    service.start()
    assert service.subscribed.wait(TIMEOUT)
    downstream = Collector(port, "fab/+/+/fdc")
    status = Collector(port, STATUS_TOPIC)
    signals = Collector(port, "fab/mes/+/lot-signal")

    eap = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"eap-{port}")
    eap.connect("127.0.0.1", port)
    eap.loop_start()
    topic = "fab/etch/ETCH-DEMO-01/events"
    seq = 0

    def send(kind, **fields):
        nonlocal seq
        seq += 1
        body = {"eventId": f"e{seq}", "epoch": "ep", "seq": seq, "equipmentId": "ETCH-DEMO-01", "kind": kind, **fields}
        eap.publish(topic, json.dumps(body), qos=1).wait_for_publish(TIMEOUT)

    send("PROCESS_STARTED", lotId="LOT-1", ppid="ET-DEMO-A")
    for i, v in enumerate([30.3, 30.4, 30.5, 30.35, 30.45, 30.41]):
        send("MEASUREMENT", lotId="LOT-1", waferId=f"LOT-1-{i:02}", location="PM1", value=v, unit="mTorr")
    send("MEASUREMENT", lotId="LOT-1", waferId="LOT-1-09", location="PM1", value=45.0, unit="mTorr")

    [(out_topic, alarm, _)] = downstream.wait_for(1)
    assert out_topic == "fab/etch/ETCH-DEMO-01/fdc"
    assert (alarm["kind"], alarm["waferId"], alarm["action"], alarm["ppid"]) == ("FDC_ALARM", "LOT-1-09", "HOLD_LOT", "ET-DEMO-A")
    assert json.loads(log.read_text(encoding="utf-8").splitlines()[0])["fdcEventId"] == alarm["fdcEventId"]
    # 沒有 RabbitMQ 時批次訊號走 MQTT（過渡用）
    # amqtt 會把剛訂閱時的 retained 訊息（fab/fdc/status）也送給不相符的訂閱，所以照 topic 過濾
    def alarms(messages):
        return [s for topic, s, _ in messages if topic == "fab/mes/fdc/lot-signal" and s["kind"] == "FDC_ALARM"]

    with signals.arrived:
        assert signals.arrived.wait_for(lambda: alarms(signals.messages), TIMEOUT), signals.messages
    [signal] = alarms(signals.messages)
    assert (signal["signalId"], signal["action"], signal["reasonCode"]) == (alarm["fdcEventId"], "HOLD_LOT", "FDC_OOC")
    signals.close()
    # 在線狀態是 retained
    assert status.wait_for(1)[0][1]["state"] == "ONLINE"

    service.stop()
    assert status.wait_for(2)[1][1]["state"] == "OFFLINE"
    eap.disconnect()
    eap.loop_stop()
    downstream.close()
    status.close()


def test_summary_and_lot_signal_for_mes():
    alarm = {"fdcEventId": "f1", "kind": "FDC_ALARM", "equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "lotId": "LOT-0001",
             "waferId": "LOT-0001-02", "parameter": "chamberPressure", "value": 45.0, "unit": "mTorr",
             "rules": [{"rule": "BEYOND_3_SIGMA", "description": "…"}], "limits": {"center": 30.4, "sigma": 0.1, "ucl": 30.7, "lcl": 30.1},
             "action": "HOLD_LOT"}
    assert summarize(alarm) == "PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)"
    signal = lot_signal_for(alarm)
    assert (signal["signalId"], signal["source"], signal["action"], signal["reasonCode"]) == ("f1", "FDC", "HOLD_LOT", "FDC_OOC")
    warning = {**alarm, "kind": "FDC_WARNING"}
    del warning["action"]
    assert lot_signal_for(warning)["action"] == "RECORD"
    assert lot_signal_for({**alarm, "lotId": None}) is None
