"""整合測試：真實的 MQTT broker（amqtt）、派工服務的 HTTP 與事件發布（MES 與機台用假的）。"""
import json
import socket
import threading
import urllib.error
import urllib.request

import paho.mqtt.client as mqtt
import pytest

from dev_broker import BackgroundBroker
from dispatch_service import STATUS_TOPIC, DispatchService
from dispatcher import Dispatcher
from test_dispatcher import FakeFab

TIMEOUT = 10
TOKEN = "dispatch-test-token-at-least-32-chars"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


@pytest.fixture
def service(tmp_path):
    broker_port, http_port = free_port(), free_port()
    with BackgroundBroker(broker_port):
        messages, arrived = [], threading.Condition()

        def on_message(client, userdata, message):
            with arrived:
                messages.append((message.topic, json.loads(message.payload)))
                arrived.notify_all()

        ready = threading.Event()
        collector = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"dispatch-collector-{broker_port}")
        collector.on_connect = lambda c, *_: (c.subscribe("fab/#", qos=1), ready.set())
        collector.on_message = on_message
        collector.connect("127.0.0.1", broker_port)
        collector.loop_start()
        assert ready.wait(TIMEOUT)

        fab = FakeFab()
        svc = DispatchService("127.0.0.1", broker_port, Dispatcher(fab), TOKEN, ("127.0.0.1", http_port), interval=3600,
                              log_file=tmp_path / "dispatch.jsonl", client_id=f"dispatch-test-{broker_port}", echo=lambda _: None)
        svc.start()
        assert svc.connected.wait(TIMEOUT)

        def wait_for(predicate, what):
            with arrived:
                assert arrived.wait_for(lambda: predicate(messages), TIMEOUT), (what, messages)

        yield svc, fab, http_port, wait_for, tmp_path
        svc.stop()
        collector.disconnect()
        collector.loop_stop()


def call(port, method, path, body=None, token=TOKEN):
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=data, method=method)
    request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read())


def test_http_requires_token_and_config_turns_dispatch_on(service):
    svc, fab, port, wait_for, tmp_path = service
    assert call(port, "GET", "/health", token=None)[0] == 200
    assert call(port, "GET", "/queue", token="wrong-token-wrong-token-wrong-token")[0] == 401
    fab.add("LOT-1", waited=600)
    fab.add("HOT", waited=60, priority=1)
    status, body = call(port, "GET", "/queue")
    assert status == 200 and body["enabled"] is False
    assert [row["lotId"] for row in body["queue"]] == ["HOT", "LOT-1"]

    assert call(port, "POST", "/config", {"rule": "LIFO"})[0] == 400
    status, config = call(port, "POST", "/config", {"enabled": True, "pmEvery": 3})
    assert status == 200 and (config["enabled"], config["pmEvery"]) == (True, 3)

    svc.run_once()
    wait_for(lambda m: any(p.get("kind") == "DISPATCHED" for _, p in m), "DISPATCHED")
    topics = {t: p for t, p in service_messages(wait_for)}
    assert fab.ran == ["HOT"]
    assert call(port, "GET", "/decisions")[1][0]["kind"] == "DISPATCHED"
    lines = (tmp_path / "dispatch.jsonl").read_text(encoding="utf-8").splitlines()
    assert [json.loads(line)["kind"] for line in lines] == ["CONFIG_CHANGED", "DISPATCHED"]
    assert "fab/etch/ETCH-DEMO-01/dispatch" in topics
    assert topics[STATUS_TOPIC]["state"] == "ONLINE"


def service_messages(wait_for):
    captured = []
    wait_for(lambda m: captured.extend(m) or True, "messages")
    return captured
