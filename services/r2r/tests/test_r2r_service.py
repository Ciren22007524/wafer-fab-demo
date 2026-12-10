"""整合測試：真實的 MQTT broker（amqtt）、R2R 服務的 MQTT 與 HTTP。"""
import json
import socket
import threading
import urllib.error
import urllib.request

import paho.mqtt.client as mqtt
import pytest

from controller import R2rEngine
from dev_broker import BackgroundBroker
from r2r_service import STATUS_TOPIC, R2rService, lot_signal_for, summarize

TIMEOUT = 10
TOKEN = "r2r-test-token-at-least-32-characters"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class Collector:
    def __init__(self, port, topic):
        self.messages = []
        self.ready = threading.Event()
        self.arrived = threading.Condition()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"r2r-collector-{port}-{id(self)}")
        self.client.on_connect = lambda c, *_: (c.subscribe(topic, qos=1), self.ready.set())
        self.client.on_message = self._on_message
        self.client.connect("127.0.0.1", port)
        self.client.loop_start()
        assert self.ready.wait(TIMEOUT)

    def _on_message(self, client, userdata, message):
        with self.arrived:
            self.messages.append((message.topic, json.loads(message.payload)))
            self.arrived.notify_all()

    def wait_for(self, predicate, what):
        with self.arrived:
            assert self.arrived.wait_for(lambda: predicate(self.messages), TIMEOUT), (what, self.messages)
        return self.messages

    def close(self):
        self.client.disconnect()
        self.client.loop_stop()


@pytest.fixture
def fab(tmp_path):
    broker_port, http_port = free_port(), free_port()
    with BackgroundBroker(broker_port):
        service = R2rService("127.0.0.1", broker_port, R2rEngine(state_file=tmp_path / "state.json"), TOKEN,
                             ("127.0.0.1", http_port), tmp_path / "r2r.jsonl", client_id=f"r2r-test-{broker_port}", echo=lambda _: None)
        service.start()
        assert service.connected.wait(TIMEOUT)
        yield broker_port, http_port, service, tmp_path
        service.stop()


def call(port, method, path, body=None, token=TOKEN):
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", method=method,
                                     data=None if body is None else json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read())


def test_metrology_events_update_the_controller_and_raise_holds(fab):
    broker_port, http_port, service, tmp_path = fab
    collector = Collector(broker_port, "fab/+/+/r2r")
    status = Collector(broker_port, STATUS_TOPIC)
    status.wait_for(lambda m: m and m[-1][1]["state"] == "ONLINE", "retained ONLINE")

    publisher = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"eap-sim-{broker_port}")
    publisher.connect("127.0.0.1", broker_port)
    publisher.loop_start()
    for n, value in enumerate([497.0, 462.0], start=1):
        event = {"eventId": f"m{n}", "kind": "METROLOGY", "equipmentId": "ETCH-DEMO-01", "location": "PM1", "ppid": "ET-DEMO-A",
                 "lotId": "LOT-1", "waferId": f"LOT-1-{n:02d}", "slot": n, "value": value, "unit": "nm", "etchTimeS": 50.0}
        publisher.publish("fab/etch/ETCH-DEMO-01/events", json.dumps(event), qos=1).wait_for_publish(TIMEOUT)
    messages = collector.wait_for(lambda m: len(m) >= 3, "2 updates and 1 alarm")
    assert {t for t, _ in messages} == {"fab/etch/ETCH-DEMO-01/r2r"}
    assert [p["kind"] for _, p in messages] == ["R2R_UPDATE", "R2R_UPDATE", "R2R_ALARM"]
    assert messages[2][1]["action"] == "HOLD_LOT"
    assert len((tmp_path / "r2r.jsonl").read_text(encoding="utf-8").splitlines()) == 3

    code, response = call(http_port, "POST", "/recommendations",
                          {"lotId": "LOT-2", "equipmentId": "ETCH-DEMO-01", "ppid": "ET-DEMO-A", "operation": "1100-MAIN-ETCH"})
    assert code == 200
    assert response["parameters"]["PM1.EtchTimeS"] > 50 and response["parameters"]["PM2.EtchTimeS"] == 50
    collector.wait_for(lambda m: m[-1][1]["kind"] == "R2R_RECOMMENDATION", "recommendation event")

    code, reset = call(http_port, "POST", "/threads/reset", {"equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "reason": "PM clean"})
    assert (code, reset["reset"]) == (200, ["ETCH-DEMO-01/PM1/ET-DEMO-A"])
    code, threads = call(http_port, "GET", "/threads")
    pm1 = next(t for t in threads["threads"] if t["chamber"] == "PM1")
    assert (pm1["nextEtchTimeS"], pm1["count"]) == (50.0, 0)
    for c in (collector, status):
        c.close()
    publisher.disconnect()
    publisher.loop_stop()


def test_http_requires_the_token_except_health(fab):
    _, http_port, _, _ = fab
    assert call(http_port, "GET", "/health", token=None)[0] == 200
    assert call(http_port, "GET", "/threads", token=None)[0] == 401
    assert call(http_port, "POST", "/recommendations", {"lotId": "L"}, token="wrong" * 10)[0] == 401
    code, error = call(http_port, "POST", "/recommendations", {"lotId": "L"})
    assert (code, error["error"]) == (400, "invalid_request")


def test_chunked_request_body_is_read(fab):
    # .NET 的 JsonContent 不帶 Content-Length、用 chunked 傳送（MES 的 HttpClient 實際遇到過）
    import http.client
    _, http_port, _, _ = fab
    connection = http.client.HTTPConnection("127.0.0.1", http_port, timeout=TIMEOUT)
    body = json.dumps({"lotId": "LOT-9", "equipmentId": "ETCH-DEMO-01", "ppid": "ET-DEMO-A"}).encode()
    connection.request("POST", "/recommendations", body=iter([body[:10], body[10:]]), encode_chunked=True,
                       headers={"Authorization": f"Bearer {TOKEN}", "Content-Type": "application/json"})
    response = connection.getresponse()
    assert response.status == 200
    assert json.loads(response.read())["parameters"]["PM1.EtchTimeS"] == 50.0
    connection.close()

def test_summary_and_which_events_become_lot_signals():
    alarm = {"r2rEventId": "a1", "kind": "R2R_ALARM", "equipmentId": "ETCH-DEMO-01", "chamber": "PM1", "lotId": "LOT-0001",
             "waferId": "LOT-0001-03", "parameter": "etchDepth", "value": 463.2, "unit": "nm", "etchTimeS": 50.0,
             "spec": {"lsl": 480.0, "target": 500.0, "usl": 520.0}, "action": "HOLD_LOT"}
    assert summarize(alarm) == "PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50"
    signal = lot_signal_for(alarm)
    assert (signal["signalId"], signal["source"], signal["action"], signal["reasonCode"]) == ("a1", "R2R", "HOLD_LOT", "R2R_OOS")
    assert lot_signal_for({**alarm, "kind": "R2R_WARNING", "action": None, "reason": "x"})["action"] == "RECORD"
    assert lot_signal_for({**alarm, "kind": "R2R_UPDATE"}) is None
    assert lot_signal_for({**alarm, "kind": "R2R_RECOMMENDATION"}) is None
