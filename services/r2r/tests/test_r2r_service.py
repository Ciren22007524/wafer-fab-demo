"""整合測試：R2R 操作用 HTTP API。"""
import json
import threading
import urllib.error
import urllib.request

import pytest

from controller import R2rEngine
from r2r_service import R2rService, lot_signal_for, summarize

TIMEOUT = 10
TOKEN = "r2r-test-token-at-least-32-characters"


@pytest.fixture
def fab(tmp_path, monkeypatch):
    service = R2rService("amqp://localhost/%2Ffab", R2rEngine(state_file=tmp_path / "state.json"), TOKEN,
                         ("127.0.0.1", 0), echo=lambda _: None)
    monkeypatch.setattr(service.bus, "publish", lambda *_args, **_kwargs: None)
    thread = threading.Thread(target=service.http.serve_forever, daemon=True)
    thread.start()
    try:
        yield service.http.server_port
    finally:
        service.http.shutdown()
        service.http.server_close()
        thread.join()


def call(port, method, path, body=None, token=TOKEN):
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", method=method,
                                     data=None if body is None else json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, json.loads(error.read())


def test_http_requires_the_token_except_health(fab):
    http_port = fab
    assert call(http_port, "GET", "/health", token=None)[0] == 200
    assert call(http_port, "GET", "/threads", token=None)[0] == 401
    assert call(http_port, "POST", "/recommendations", {"lotId": "L"}, token="wrong" * 10)[0] == 401
    code, error = call(http_port, "POST", "/recommendations", {"lotId": "L"})
    assert (code, error["error"]) == (400, "invalid_request")


def test_chunked_request_body_is_read(fab):
    # 人工呼叫的 HTTP API 也接受 chunked request body。
    import http.client
    http_port = fab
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
