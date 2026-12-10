"""fabbus 與 RabbitMQ 拓樸（infra/rabbitmq/definitions.json）的整合測試。

需要載入了 definitions.json 的 RabbitMQ，例如：

    docker run -d --name fab-rabbitmq -p 127.0.0.1:5672:5672 \\
      -v $PWD/infra/rabbitmq/rabbitmq.conf:/etc/rabbitmq/conf.d/20-fab.conf:ro \\
      -v $PWD/infra/rabbitmq/docker.conf:/etc/rabbitmq/conf.d/30-definitions.conf:ro \\
      -v $PWD/infra/rabbitmq/definitions.json:/etc/rabbitmq/definitions.json:ro rabbitmq:4-management

連不上 127.0.0.1:5672（或 FAB_AMQP_HOST）時略過；CI 會先啟動 broker，設 FAB_AMQP_REQUIRED=1 讓連不上變成失敗。
測試會清空用到的 queue，不要對正在跑的模擬廠執行。
"""
import json
import os
import socket
import threading
import time
import uuid

import pika
import pika.exceptions
import pytest

import fabbus

HOST = os.environ.get("FAB_AMQP_HOST", "127.0.0.1")
PASSWORDS = {user: f"{user}-demo-password" for user in ("eap", "fdc", "yield", "r2r", "mes", "dispatch", "dashboard")}
PASSWORDS["fab-admin"] = "fab-admin-demo-password"


def url(user):
    return f"amqp://{user}:{PASSWORDS[user]}@{HOST}:5672/%2Ffab"


def broker_up():
    try:
        with socket.create_connection((HOST, 5672), timeout=1):
            return True
    except OSError:
        return False


if not broker_up():
    if os.environ.get("FAB_AMQP_REQUIRED") == "1":
        raise RuntimeError(f"RabbitMQ not reachable at {HOST}:5672")
    pytest.skip(f"RabbitMQ not reachable at {HOST}:5672", allow_module_level=True)

EVENT_QUEUES = ["fdc.eap-events", "yield.eap-events", "r2r.eap-events", "mes.eap-events"]
ALL_QUEUES = EVENT_QUEUES + [f"{q}.dead" for q in EVENT_QUEUES] + [
    "mes.lot-signals", "mes.lot-signals.dead", "eap.ETCH-DEMO-01.commands", "r2r.rpc", "mes.rpc", "fab.unrouted"]


@pytest.fixture
def admin():
    connection = pika.BlockingConnection(pika.URLParameters(url("fab-admin")))
    channel = connection.channel()
    for name in ALL_QUEUES:
        channel.queue_purge(name)
    yield channel
    connection.close()


@pytest.fixture
def closing():
    things = []
    yield things.append
    for thing in reversed(things):
        (getattr(thing, "stop", None) or thing.close)()


def get(channel, queue_name, timeout=5.0):
    """從 queue 取一筆（ack），等最多 timeout 秒。用 consume：single active consumer 的 quorum queue 不支援 basic_get。"""
    try:
        for method, properties, body in channel.consume(queue_name, auto_ack=True, inactivity_timeout=timeout):
            if method is None:
                return None, None
            return properties, json.loads(body)
    finally:
        channel.cancel()


def count(channel, queue_name):
    return channel.queue_declare(queue_name, passive=True).method.message_count


def until(condition, timeout=10.0):
    deadline = time.monotonic() + timeout
    while not condition():
        if time.monotonic() > deadline:
            raise TimeoutError
        time.sleep(0.05)


def refused(user, action):
    """以 user 連線執行 action(channel)，回傳 broker 關閉 channel 的錯誤碼（沒被拒絕回 None）。"""
    connection = pika.BlockingConnection(pika.URLParameters(url(user)))
    try:
        channel = connection.channel()
        channel.confirm_delivery()
        action(channel)
        return None
    except pika.exceptions.ChannelClosedByBroker as error:
        return error.reply_code
    finally:
        if connection.is_open:
            connection.close()


def publish_raw(exchange, key, **properties):
    return lambda channel: channel.basic_publish(exchange, key, b"{}", pika.BasicProperties(**properties))


# ───────────────────────────── ① 事件 ─────────────────────────────

def test_eap_event_reaches_every_subscribing_service(admin, closing):
    publisher = fabbus.Publisher(url("eap"), "test-eap")
    closing(publisher)
    publisher.publish(fabbus.EVENTS, "eap.etch.ETCH-DEMO-01", {"eventId": "e1", "kind": "PROCESS_STARTED"}, message_id="e1")
    for name in EVENT_QUEUES:
        properties, body = get(admin, name)
        assert body == {"eventId": "e1", "kind": "PROCESS_STARTED"}, name
        assert (properties.message_id, properties.type, properties.user_id) == ("e1", "PROCESS_STARTED", "eap")
        assert properties.headers["x-schema-version"] == fabbus.SCHEMA_VERSION
        assert properties.delivery_mode == 2


def test_events_nobody_listens_to_go_to_unrouted(admin, closing):
    publisher = fabbus.Publisher(url("dispatch"), "test-dispatch")
    closing(publisher)
    publisher.publish(fabbus.EVENTS, "dispatch.etch.ETCH-DEMO-01", {"kind": "DISPATCHED"})
    _, body = get(admin, "fab.unrouted")
    assert body == {"kind": "DISPATCHED"}


def test_consumer_acks_drops_and_dead_letters(admin, closing):
    seen = []

    def handler(message):
        seen.append((message.body["n"], message.attempts))
        if message.body["n"] == 2:
            raise fabbus.Drop("bad lot")
        if message.body["n"] == 3:
            raise RuntimeError("database down")

    consumer = fabbus.Consumer(url("fdc"), "test-fdc", handler, queue="fdc.eap-events").start()
    closing(consumer)
    assert consumer.ready.wait(10)
    publisher = fabbus.Publisher(url("eap"), "test-eap")
    closing(publisher)
    for n in (1, 2, 3):
        publisher.publish(fabbus.EVENTS, "eap.etch.ETCH-DEMO-01", {"n": n})
    # 第 3 筆一直失敗：第 MAX_ATTEMPTS 次失敗後進 fdc.eap-events.dead，不會無限重送
    until(lambda: count(admin, "fdc.eap-events.dead") == 1)
    assert [n for n, _ in seen].count(1) == 1 and [n for n, _ in seen].count(2) == 1
    assert [c for n, c in seen if n == 3] == list(range(fabbus.MAX_ATTEMPTS))
    _, body = get(admin, "fdc.eap-events.dead")
    assert body == {"n": 3}
    assert count(admin, "fdc.eap-events") == 0


def test_viewer_sees_everything_but_cannot_publish(admin, closing):
    seen = []
    viewer = fabbus.Consumer(url("dashboard"), "test-dashboard", seen.append,
                             bindings=[(fabbus.EVENTS, "#"), (fabbus.STATUS, "#")]).start()
    closing(viewer)
    assert viewer.ready.wait(10)
    publisher = fabbus.Publisher(url("fdc"), "test-fdc")
    closing(publisher)
    publisher.publish(fabbus.EVENTS, "fdc.etch.ETCH-DEMO-01", {"kind": "FDC_ALARM"})
    until(lambda: any(m.routing_key == "fdc.etch.ETCH-DEMO-01" for m in seen))
    assert refused("dashboard", publish_raw(fabbus.EVENTS, "eap.etch.ETCH-DEMO-01")) == 403


def test_bad_json_is_dropped_not_redelivered(admin, closing):
    seen = []
    consumer = fabbus.Consumer(url("mes"), "test-mes", seen.append, queue="mes.eap-events").start()
    closing(consumer)
    assert consumer.ready.wait(10)
    connection = pika.BlockingConnection(pika.URLParameters(url("eap")))
    channel = connection.channel()
    channel.basic_publish(fabbus.EVENTS, "eap.etch.ETCH-DEMO-01", b"{oops")
    channel.basic_publish(fabbus.EVENTS, "eap.etch.ETCH-DEMO-01", b'{"ok":1}')
    connection.close()
    until(lambda: len(seen) == 1)
    assert seen[0].body == {"ok": 1}
    until(lambda: count(admin, "mes.eap-events") == 0)
    assert count(admin, "mes.eap-events.dead") == 0


# ───────────────────────────── 權限 ─────────────────────────────

@pytest.mark.parametrize("user, exchange, key", [
    ("fdc", fabbus.EVENTS, "eap.etch.ETCH-DEMO-01"),        # 不能冒充 EAP 發事件
    ("fdc", fabbus.LOT_SIGNALS, "lot-signal.yield"),        # 不能冒充其他來源送批次訊號
    ("eap", fabbus.LOT_SIGNALS, "lot-signal.eap"),          # EAP 不能要求 hold
    ("dispatch", fabbus.LOT_SIGNALS, "lot-signal.dispatch"),
    ("fdc", fabbus.RPC, "eap.ETCH-DEMO-01.commands"),       # 只有 MES 能對機台下指令
    ("dispatch", fabbus.RPC, "eap.ETCH-DEMO-01.commands"),
    ("mes", fabbus.STATUS, "fdc"),                          # 心跳只能用自己的名字
])
def test_topic_permissions_refuse(admin, user, exchange, key):
    assert refused(user, publish_raw(exchange, key)) == 403


@pytest.mark.parametrize("user, exchange, key", [
    ("fdc", fabbus.LOT_SIGNALS, "lot-signal.fdc"),
    ("yield", fabbus.LOT_SIGNALS, "lot-signal.yield"),
    ("r2r", fabbus.LOT_SIGNALS, "lot-signal.r2r"),
    ("mes", fabbus.RPC, "eap.ETCH-DEMO-01.commands"),
    ("mes", fabbus.RPC, "r2r.rpc"),
    ("dispatch", fabbus.RPC, "mes.rpc"),
])
def test_topic_permissions_allow(admin, user, exchange, key):
    assert refused(user, publish_raw(exchange, key)) is None


def test_cannot_read_other_services_queues_or_spoof_user_id(admin):
    assert refused("mes", lambda channel: channel.basic_consume("fdc.eap-events", lambda *a: None)) == 403
    assert refused("fdc", lambda channel: channel.basic_consume("mes.lot-signals", lambda *a: None)) == 403
    assert refused("fdc", lambda channel: channel.queue_declare("my-own-queue", durable=True)) == 403
    # AMQP user_id 必須等於登入帳號：MES 可以信任批次訊號的 user_id
    assert refused("fdc", publish_raw(fabbus.LOT_SIGNALS, "lot-signal.fdc", user_id="yield")) == 406


def test_lot_signal_carries_verified_sender(admin, closing):
    publisher = fabbus.Publisher(url("fdc"), "test-fdc")
    closing(publisher)
    publisher.publish(fabbus.LOT_SIGNALS, "lot-signal.fdc", {"signalId": "s1", "source": "FDC", "action": "HOLD_LOT"},
                      message_id="s1")
    properties, body = get(admin, "mes.lot-signals")
    assert (properties.user_id, properties.message_id, body["signalId"]) == ("fdc", "s1", "s1")


def test_publisher_reports_refusal_and_keeps_working(admin, closing):
    publisher = fabbus.Publisher(url("fdc"), "test-fdc", log=lambda _: None)
    closing(publisher)
    with pytest.raises(fabbus.BusError, match="403"):
        publisher.publish(fabbus.LOT_SIGNALS, "lot-signal.yield", {"x": 1})
    publisher.publish(fabbus.LOT_SIGNALS, "lot-signal.fdc", {"x": 2})  # 重連後照常
    _, body = get(admin, "mes.lot-signals")
    assert body == {"x": 2}


# ───────────────────────────── ③ RPC ─────────────────────────────

def test_rpc_round_trip_errors_and_dedup(admin, closing):
    executed = []

    def handler(operation, args, message):
        executed.append((operation, args.get("lotId")))
        if args.get("lotId") == "LOT-HELD":
            raise fabbus.RpcError("lot_on_hold", {"holds": 1})
        if operation == "boom":
            raise RuntimeError("bug")
        return {"accepted": True, "by": message.user_id}

    server = fabbus.RpcServer(url("eap"), "test-eap", "eap.ETCH-DEMO-01.commands", handler,
                            callers={"mes"}, log=lambda _: None).start()
    closing(server)
    assert server.ready.wait(10)
    client = fabbus.RpcClient(url("mes"), "test-mes", timeout=5)
    closing(client)

    assert client.call("eap.ETCH-DEMO-01.commands", "process.pause", {"lotId": "LOT-1"}, command_id="c1") == \
        {"accepted": True, "by": "mes"}
    # 同一個 commandId 重送：回覆第一次的結果，不再執行
    assert client.call("eap.ETCH-DEMO-01.commands", "process.pause", {"lotId": "LOT-1"}, command_id="c1")["accepted"]
    assert executed == [("process.pause", "LOT-1")]

    with pytest.raises(fabbus.RpcError) as error:
        client.call("eap.ETCH-DEMO-01.commands", "process.start", {"lotId": "LOT-HELD"})
    assert (error.value.error, error.value.detail) == ("lot_on_hold", {"holds": 1})
    with pytest.raises(fabbus.RpcError, match="internal_error"):
        client.call("eap.ETCH-DEMO-01.commands", "boom")


def test_rpc_timeout_and_expired_request_is_not_executed_later(admin, closing):
    client = fabbus.RpcClient(url("mes"), "test-mes")
    closing(client)
    with pytest.raises(fabbus.RpcTimeout):
        client.call("r2r.rpc", "recommendation.get", {"lotId": "LOT-1"}, timeout=0.5)
    time.sleep(0.6)
    # 沒有人收的請求過期後被 broker 丟掉；之後才上線的 R2R 不會執行它
    executed = []
    server = fabbus.RpcServer(url("r2r"), "test-r2r", "r2r.rpc", lambda *a: executed.append(a) or {},
                            callers={"mes", "dispatch"}).start()
    closing(server)
    assert server.ready.wait(10)
    time.sleep(0.5)
    assert executed == []
    assert count(admin, "r2r.rpc") == 0


def test_rpc_client_is_safe_from_many_threads(admin, closing):
    server = fabbus.RpcServer(url("mes"), "test-mes", "mes.rpc", lambda op, args, m: {"n": args["n"]},
                            callers={"dispatch"}).start()
    closing(server)
    assert server.ready.wait(10)
    client = fabbus.RpcClient(url("dispatch"), "test-dispatch", timeout=5)
    closing(client)
    results = {}

    def worker(n):
        results[n] = client.call("mes.rpc", "lot.list", {"n": n})["n"]

    threads = [threading.Thread(target=worker, args=(n,)) for n in range(20)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    assert results == {n: n for n in range(20)}


# ───────────────────────────── 心跳 ─────────────────────────────

def test_heartbeat_online_then_offline(admin, closing):
    states = []
    viewer = fabbus.Consumer(url("dashboard"), "test-dashboard", lambda m: states.append((m.routing_key, m.body["state"])),
                             bindings=[(fabbus.STATUS, "#")]).start()
    closing(viewer)
    assert viewer.ready.wait(10)
    publisher = fabbus.Publisher(url("fdc"), "test-fdc")
    closing(publisher)
    heartbeat = fabbus.Heartbeat(publisher, "fdc", interval=0.2, extra=lambda: {"baseline": 8}).start()
    until(lambda: states.count(("fdc", "ONLINE")) >= 2)
    heartbeat.stop()
    until(lambda: ("fdc", "OFFLINE") in states)


def test_rpc_refuses_callers_outside_the_allowlist(admin, closing):
    """R2R 的帳號為了回覆 RPC 有 amq.default 的 write，能直接送進 eap.*.commands，繞過 fab.rpc 的 topic 權限。
    RpcServer 以 broker 驗證過的 user_id 擋下。"""
    executed = []
    server = fabbus.RpcServer(url("eap"), "test-eap", "eap.ETCH-DEMO-01.commands", lambda *a: executed.append(a) or {},
                              callers={"mes"}, log=lambda _: None).start()
    closing(server)
    assert server.ready.wait(10)
    connection = pika.BlockingConnection(pika.URLParameters(url("r2r")))
    channel = connection.channel()
    replies = []
    channel.basic_consume(fabbus.REPLY_TO, lambda ch, m, p, body: replies.append(json.loads(body)), auto_ack=True)
    channel.basic_publish("", "eap.ETCH-DEMO-01.commands", json.dumps({"commandId": "x1", "operation": "process.start"}),
                          pika.BasicProperties(user_id="r2r", reply_to=fabbus.REPLY_TO, correlation_id="x1"))
    deadline = time.monotonic() + 5
    while not replies and time.monotonic() < deadline:
        connection.process_data_events(0.1)
    connection.close()
    assert replies == [{"commandId": "x1", "ok": False, "error": "forbidden", "detail": "r2r"}]
    assert executed == []
