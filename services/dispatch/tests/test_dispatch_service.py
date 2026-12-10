"""整合測試：派工 HTTP API：MES、機台與匯流排用假的。"""
import json
import threading
import urllib.error
import urllib.request

import pytest

from dispatch_service import DispatchService
from dispatcher import Dispatcher
from test_dispatcher import FakeFab

TIMEOUT = 10
TOKEN = "dispatch-test-token-at-least-32-chars"


@pytest.fixture
def service(tmp_path, monkeypatch):
    fab = FakeFab()
    svc = DispatchService("amqp://localhost/%2Ffab", Dispatcher(fab), TOKEN, ("127.0.0.1", 0),
                          log_file=tmp_path / "dispatch.jsonl", echo=lambda _: None)
    messages = []
    monkeypatch.setattr(svc.bus, "publish", lambda _area, equipment, event, **_: messages.append((equipment, event)))
    thread = threading.Thread(target=svc.http.serve_forever, daemon=True)
    thread.start()
    try:
        yield svc, fab, svc.http.server_port, messages, tmp_path
    finally:
        svc.http.shutdown()
        svc.http.server_close()
        thread.join()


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
    svc, fab, port, messages, tmp_path = service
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
    assert fab.ran == ["HOT"]
    assert call(port, "GET", "/decisions")[1][0]["kind"] == "DISPATCHED"
    lines = (tmp_path / "dispatch.jsonl").read_text(encoding="utf-8").splitlines()
    assert [json.loads(line)["kind"] for line in lines] == ["CONFIG_CHANGED", "DISPATCHED"]
    assert [(equipment, event["kind"]) for equipment, event in messages] == [
        ("ETCH-DEMO-01", "CONFIG_CHANGED"), ("ETCH-DEMO-01", "DISPATCHED"),
    ]


def test_lot_decisions_use_the_full_jsonl_log(service):
    _, _, port, _, tmp_path = service
    with (tmp_path / "dispatch.jsonl").open("w", encoding="utf-8") as log:
        for lot in ["LOT-1"] + ["OTHER"] * 55 + ["LOT-1"]:
            log.write(json.dumps({"lotId": lot}) + "\n")
        log.write("{incomplete")
    assert call(port, "GET", "/decisions?lotId=LOT-1", token=None)[0] == 401
    assert call(port, "GET", "/decisions?lotId=")[0] == 400
    assert call(port, "GET", "/decisions?lotId=LOT-1") == (200, [{"lotId": "LOT-1"}, {"lotId": "LOT-1"}])
    assert call(port, "GET", "/decisions?lotId=MISSING") == (200, [])
