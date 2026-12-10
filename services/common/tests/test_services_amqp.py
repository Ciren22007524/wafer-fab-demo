# ruff: noqa: F811
"""整合測試：Python 服務接上 RabbitMQ（docs/adr/0001-rabbitmq-message-bus.md）。

EAP 用 fabbus.Publisher 模擬。
沒有 RabbitMQ 時整個檔案略過（FAB_AMQP_REQUIRED=1 時改成失敗），和 test_fabbus.py 相同。
"""
import json
import socket

import pytest

import fabbus
from test_fabbus import admin, closing, until, url  # noqa: F401  admin、closing 是 fixture

EQ = "ETCH-DEMO-01"
TOKEN = "service-test-token-at-least-32-characters"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def watch(channel, key):
    """admin 開一個 exclusive queue 綁 fab.events 的 key，回傳 queue 名稱。"""
    name = channel.queue_declare("", exclusive=True).method.queue
    channel.queue_bind(name, fabbus.EVENTS, key)
    return name


def collect(channel, queue_name, n, timeout=10.0):
    """收 n 筆。用同一個 consume 收完（一筆一筆 get 會在取消時丟掉已經 auto-ack 送到本地的訊息）。"""
    out = []
    try:
        for method, properties, body in channel.consume(queue_name, auto_ack=True, inactivity_timeout=timeout):
            assert method is not None, f"only {len(out)} of {n}: {out}"
            out.append((properties, json.loads(body)))
            if len(out) == n:
                return out
    finally:
        channel.cancel()


def collect_until(channel, queue_name, predicate, timeout=10.0):
    """一直收到 predicate(body) 成立的那一筆（含）為止。"""
    out = []
    try:
        for method, properties, body in channel.consume(queue_name, auto_ack=True, inactivity_timeout=timeout):
            assert method is not None, f"stopped after {len(out)}: {out}"
            out.append((properties, json.loads(body)))
            if predicate(out[-1][1]):
                return out
    finally:
        channel.cancel()


@pytest.fixture
def eap(closing):
    publisher = fabbus.Publisher(url("eap"), "test-eap")
    closing(publisher)
    seq = 0

    def send(kind, **fields):
        nonlocal seq
        seq += 1
        body = {"eventId": f"e{seq}", "epoch": "ep", "seq": seq, "equipmentId": EQ, "kind": kind, **fields}
        publisher.publish(fabbus.EVENTS, f"eap.etch.{EQ}", body, message_id=body["eventId"], kind=kind)
    return send


def test_service_bus_consumes_publishes_and_heartbeats(admin, closing, eap):
    out = watch(admin, "fdc.#")
    received = []
    board = fabbus.StatusBoard(url("launcher"), "test-launcher", stale=2.0).start()
    closing(board)
    bus = fabbus.ServiceBus(url("fdc"), "fdc", on_event=lambda area, event: received.append((area, event["eventId"])),
                            heartbeat_interval=0.3).start()
    until(lambda: bus.connected)
    until(lambda: board.online("fdc"))

    eap("PROCESS_STARTED", lotId="LOT-1")
    until(lambda: received == [("etch", "e1")])
    bus.publish("etch", EQ, {"fdcEventId": "f1", "kind": "FDC_ALARM"}, message_id="f1", kind="FDC_ALARM").result(10)
    [(properties, body)] = collect(admin, out, 1)
    assert body == {"fdcEventId": "f1", "kind": "FDC_ALARM"}
    assert (properties.message_id, properties.type, properties.user_id) == ("f1", "FDC_ALARM", "fdc")

    bus.stop()
    until(lambda: not board.online("fdc"))
    assert board.snapshot()["fdc"]["state"] == "OFFLINE"


def test_service_bus_drops_events_not_from_eap(admin, closing):
    received = []
    bus = fabbus.ServiceBus(url("fdc"), "fdc", on_event=lambda *a: received.append(a), log=lambda _: None).start()
    closing(bus)
    until(lambda: bus.connected)
    admin.basic_publish("", "fdc.eap-events", b'{"kind":"X"}')  # admin 直接放進 queue，routing key 不是 eap.*
    until(lambda: admin.queue_declare("fdc.eap-events", passive=True).method.message_count == 0)
    assert received == [] and admin.queue_declare("fdc.eap-events.dead", passive=True).method.message_count == 0


def test_fdc_service_over_rabbitmq(admin, closing, eap, tmp_path):
    from engine import FdcEngine
    from fdc_service import FdcService
    out = watch(admin, "fdc.#")
    service = FdcService(url("fdc"), FdcEngine(baseline=5), tmp_path / "fdc.jsonl",
                         echo=lambda _: None)
    service.start()
    closing(service)
    until(lambda: service.bus.connected)

    eap("PROCESS_STARTED", lotId="LOT-1", ppid="ET-DEMO-A")
    for i, v in enumerate([30.3, 30.4, 30.5, 30.35, 30.45, 30.41]):
        eap("MEASUREMENT", lotId="LOT-1", waferId=f"LOT-1-{i:02}", location="PM1", value=v, unit="mTorr")
    eap("MEASUREMENT", lotId="LOT-1", waferId="LOT-1-09", location="PM1", value=45.0, unit="mTorr")

    [(properties, alarm)] = collect(admin, out, 1)
    assert (alarm["kind"], alarm["waferId"], alarm["action"]) == ("FDC_ALARM", "LOT-1-09", "HOLD_LOT")
    assert (properties.message_id, properties.user_id) == (alarm["fdcEventId"], "fdc")
    # 批次訊號：mes.lot-signals 裡依序有 FDC 的每一筆（Phase I 之後的判異），最後一筆是要求 hold 的
    signals = collect_until(admin, "mes.lot-signals", lambda body: body["action"] == "HOLD_LOT")
    properties, signal = signals[-1]
    assert (signal["signalId"], signal["source"], signal["reasonCode"], signal["lotId"]) == (
        alarm["fdcEventId"], "FDC", "FDC_OOC", "LOT-1")
    assert (properties.message_id, properties.type, properties.user_id) == (alarm["fdcEventId"], "FDC_ALARM", "fdc")
    assert signal["summary"].startswith("PM1 ") and "BEYOND_3_SIGMA" in signal["summary"]


def test_r2r_service_over_rabbitmq(admin, closing, eap, tmp_path):
    from controller import R2rEngine
    from r2r_service import R2rService
    out = watch(admin, "r2r.etch.#")
    service = R2rService(url("r2r"), R2rEngine(state_file=tmp_path / "state.json"), TOKEN,
                         ("127.0.0.1", free_port()), echo=lambda _: None)
    service.start()
    closing(service)
    until(lambda: service.bus.connected)

    for n, value in enumerate([497.0, 462.0], start=1):
        eap("METROLOGY", location="PM1", ppid="ET-DEMO-A", lotId="LOT-1", waferId=f"LOT-1-{n:02d}", slot=n,
            value=value, unit="nm", etchTimeS=50.0)
    events = [body for _, body in collect(admin, out, 3)]
    assert [e["kind"] for e in events] == ["R2R_UPDATE", "R2R_UPDATE", "R2R_ALARM"]
    assert service.areas[EQ] == "etch"
    # 只有 R2R_ALARM 通知 MES；R2R_UPDATE 不送
    [(properties, signal)] = collect(admin, "mes.lot-signals", 1)
    assert (signal["signalId"], signal["kind"], signal["action"], signal["reasonCode"]) == (
        events[2]["r2rEventId"], "R2R_ALARM", "HOLD_LOT", "R2R_OOS")
    assert properties.user_id == "r2r"
    assert admin.queue_declare("mes.lot-signals", passive=True).method.message_count == 0


def test_dispatch_service_publishes_to_rabbitmq(admin, closing, tmp_path):
    from dispatch_service import DispatchService

    class Idle:
        counts = {}

        def tick(self):
            return []

        def config(self):
            return {}

    out = watch(admin, "dispatch.#")
    service = DispatchService(url("dispatch"), Idle(), TOKEN, ("127.0.0.1", free_port()), interval=3600,
                              echo=lambda _: None)
    service.start()
    closing(service)
    until(lambda: service.bus.connected)
    service.publish([{"dispatchEventId": "d1", "kind": "PM_STARTED", "at": "now", "equipmentId": EQ, "reason": "test"}])
    [(properties, body)] = collect(admin, out, 1)
    assert (body["kind"], properties.message_id, properties.user_id) == ("PM_STARTED", "d1", "dispatch")


def test_dashboard_reads_events_and_heartbeats_from_rabbitmq(closing, eap):
    from fab_state import AmqpSubscriber, FabState
    state = FabState(stale=1.0)
    subscriber = AmqpSubscriber(state, url("dashboard"), "test-dashboard")
    closing(subscriber)
    until(lambda: subscriber.connected)
    yield_bus = fabbus.ServiceBus(url("yield"), "yield", heartbeat_interval=0.3).start()
    closing(yield_bus)

    eap("PROCESS_STARTED", lotId="LOT-7", ppid="ET-DEMO-A")
    eap("PROCESS_STARTED", lotId="LOT-7", ppid="ET-DEMO-A")  # 不同 eventId，兩筆都算
    until(lambda: state.snapshot()["status"].get("yield", {}).get("state") == "ONLINE")
    until(lambda: any(f.get("kind") == "PROCESS_STARTED" for f in state.snapshot()["feed"]))
    yield_bus.heartbeat._stopping.set()  # 不發 OFFLINE、只是停止心跳：看 stale
    until(lambda: state.snapshot()["status"]["yield"]["state"] == "STALE", timeout=5)


def test_r2r_recommendation_and_dispatch_reset_over_rpc(admin, closing, tmp_path):
    from controller import R2rEngine
    from fab_client import FabClient
    from r2r_service import R2rService

    service = R2rService(url("r2r"), R2rEngine(state_file=tmp_path / "state.json"), TOKEN,
                         ("127.0.0.1", free_port()), echo=lambda _: None)
    service.start()
    closing(service)
    assert service.rpc.ready.wait(10)
    mes = fabbus.RpcClient(url("mes"), "test-mes")
    dispatch = fabbus.RpcClient(url("dispatch"), "test-dispatch")
    closing(mes)
    closing(dispatch)
    result = mes.call("r2r.rpc", "recommendation.get", {
        "lotId": "LOT-1", "equipmentId": EQ, "ppid": "ET-DEMO-A", "operation": "1100-MAIN-ETCH", "waferCount": 25,
    })
    assert result["recommendationId"]
    assert "PM1.EtchTimeS" in result["parameters"]
    client = FabClient(rpc=dispatch)
    calls = []
    client.sim_call = lambda *args: calls.append(args)
    client.maintenance("PM1", EQ)
    assert calls == [("POST", "maintenance", {"chamber": "PM1"})]


def test_dispatch_uses_mes_rpc(admin, closing):
    from fab_client import FabClient

    calls = []
    replies = {"lot.list": [{"lotId": "LOT-1"}], "route.list": [{"routeId": "R", "steps": [{}]}],
               "outbox.list": [], "lot.track-in": {"state": "RUNNING"}}

    def handle(operation, args, _):
        calls.append((operation, args))
        return replies[operation]

    server = fabbus.RpcServer(url("mes"), "test-mes", "mes.rpc", handle, callers={"dispatch"}).start()
    closing(server)
    assert server.ready.wait(10)
    dispatch = fabbus.RpcClient(url("dispatch"), "test-dispatch")
    closing(dispatch)
    client = FabClient(rpc=dispatch)
    assert client.lots() == [{"lotId": "LOT-1"}]
    assert client.routes() == {"R": 1}
    assert client.pending_outbox() == []
    assert client.track_in("LOT-1") == {"state": "RUNNING"}
    assert calls == [("lot.list", {}), ("route.list", {}), ("outbox.list", {"status": "PENDING"}),
                     ("lot.track-in", {"lotId": "LOT-1"})]

def test_yield_alarm_and_classification_over_rabbitmq(admin, closing, eap, tmp_path):
    from pattern_monitor import PatternMonitor
    from yield_service import YieldService

    output = watch(admin, "yield.#")
    monitor = PatternMonitor(lambda _: ("Edge-Ring", 0.9), window=5, min_hits=3)
    log = tmp_path / "yield.jsonl"
    service = YieldService(url("yield"), monitor, log, echo=lambda _: None)
    service.start()
    closing(service)
    until(lambda: service.bus.connected)
    for wafer in range(1, 4):
        eap("WAFER_MAP", lotId="LOT-Y", waferId=f"LOT-Y-{wafer}", location="PM2", waferMap=[".X.", "X1X", ".X."])
    [(_, alarm)] = collect(admin, output, 1)
    [(properties, signal)] = collect(admin, "mes.lot-signals", 1)
    assert (alarm["waferId"], alarm["action"]) == ("LOT-Y-3", "HOLD_LOT")
    assert (properties.user_id, signal["reasonCode"], signal["signalId"]) == (
        "yield", "YIELD_PATTERN", alarm["yieldEventId"])
    until(lambda: len(log.read_text().splitlines()) == 4)
    assert [json.loads(line)["kind"] for line in log.read_text().splitlines()].count("WAFER_CLASSIFIED") == 3
