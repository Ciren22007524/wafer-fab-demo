"""服務之間的 RabbitMQ 匯流排（見 docs/adr/0001-rabbitmq-message-bus.md）。

三種傳遞方式各一個類別，加上心跳：

- ① 事件：`Publisher` 發布到 `fab.events`；`Consumer` 收自己的 queue（手動 ack）或用 `bindings` 開一個只看的 exclusive queue。
- ② 批次訊號：一樣用 `Publisher`，發到 `mes.requests`，routing key `lot-signal.{source}`。
- ③ 指令：`RpcClient.call()` 送到 `fab.rpc`，等 direct reply-to 的回覆；`RpcServer` 處理請求並回覆，以 commandId 去重。
- `Heartbeat`：每 5 秒發到 `fab.status`，routing key 是服務名稱。

pika 的連線不是執行緒安全的，所以 `Publisher`、`Consumer`、`RpcServer` 各自在自己的執行緒持有連線；
`Publisher.publish()` 可以從任何執行緒呼叫。`RpcClient` 用一把鎖讓呼叫依序進行。
連線中斷時自動重連（1 秒起跳、最多 30 秒）。

用 pika 的 BlockingConnection（pika 1.5 標成棄用，2.0 移除）：1.5 新的執行緒安全 Connection 沒有 channel 被 broker
關閉的通知，Publisher 需要它來立刻回報權限錯誤（403）。換掉時只動這個檔案。

連線位址用 AMQP URL，例如 `amqp://fdc:fdc-demo-password@127.0.0.1:5672/%2Ffab`（vhost `/fab` 要寫成 `%2Ffab`）。
"""
import json
import math
import queue
import re
import threading
import time
import uuid
from collections import OrderedDict
from concurrent.futures import Future
from dataclasses import dataclass, field
from datetime import datetime, timezone
from urllib.parse import unquote, urlparse

import pika
import pika.exceptions

EVENTS = "fab.events"
LOT_SIGNALS = "mes.requests"
RPC = "fab.rpc"
STATUS = "fab.status"
REPLY_TO = "amq.rabbitmq.reply-to"
MAX_ATTEMPTS = 5  # handler 失敗幾次後送進 dead-letter（和 definitions.json 的 x-delivery-limit 相同）
SCHEMA_VERSION = 1
DEFAULT_URL = "amqp://guest:guest@127.0.0.1:5672/%2Ffab"


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def url_user(url):
    return unquote(urlparse(url).username or "guest")


def parameters(url, name):
    params = pika.URLParameters(url)
    params.client_properties = {"connection_name": name}
    params.heartbeat = 30
    params.blocked_connection_timeout = 30
    params.connection_attempts = 1
    return params


class Drop(Exception):
    """處理不了、重送也一樣：記錄後 ack，不重送、不進 dead-letter（例如格式錯誤、找不到批次）。"""


class BusError(Exception):
    pass


class RpcError(BusError):
    """對方回覆 ok=false。error 沿用 HTTP API 的錯誤碼（例如 lot_on_hold）。"""

    def __init__(self, error, detail=None):
        super().__init__(f"{error}: {detail}" if detail else error)
        self.error, self.detail = error, detail


class RpcTimeout(BusError):
    pass


@dataclass
class Message:
    body: dict
    routing_key: str
    exchange: str
    message_id: str = None
    type: str = None
    user_id: str = None
    headers: dict = field(default_factory=dict)
    redelivered: bool = False

    @property
    def attempts(self):
        """之前已經被取走幾次（第一次收到是 0）。

        RabbitMQ 4 的 quorum queue：nack 重新排隊只會增加 x-acquired-count，不算進 x-delivery-limit
        （x-delivery-count 只在消費者斷線、沒 ack 時增加），所以兩個都看，取大的。"""
        headers = self.headers or {}
        return max(int(headers.get("x-acquired-count", 0)), int(headers.get("x-delivery-count", 0)))


def _properties(message_id, kind, user_id, headers=None, **extra):
    return pika.BasicProperties(
        content_type="application/json", delivery_mode=pika.DeliveryMode.Persistent, message_id=message_id,
        type=kind, user_id=user_id, timestamp=int(time.time()),
        headers={"x-schema-version": SCHEMA_VERSION, **(headers or {})}, **extra)


def _encode(body):
    return json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


class _Backoff:
    def __init__(self, first=1.0, longest=30.0):
        self.first, self.longest, self.delay = first, longest, first

    def reset(self):
        self.delay = self.first

    def wait(self, stopping):
        stopping.wait(self.delay)
        self.delay = min(self.delay * 2, self.longest)


# ───────────────────────────── 發布 ─────────────────────────────

class Publisher:
    """在自己的執行緒持有連線，用 publisher confirm：broker 確認收下才算發布成功。

    `publish()` 回傳 Future；`wait=True`（預設）時等確認。連線中斷時訊息留在記憶體佇列，重連後依序補送，
    所以呼叫方逾時放棄的訊息之後仍可能送出——收方要以 message_id 去重（at-least-once）。
    AMQP 的 user_id 自動填連線帳號，broker 會驗證，收方可以信任它是誰發的。
    """

    def __init__(self, url, name, log=print, max_buffer=10_000):
        self.url, self.name, self.log = url, name, log
        self.user_id = url_user(url)
        self._items = queue.Queue(max_buffer)
        self._stopping = threading.Event()
        self.connected = threading.Event()
        self._thread = threading.Thread(target=self._run, name=f"publisher-{name}", daemon=True)
        self._thread.start()

    def publish(self, exchange, routing_key, body, *, message_id=None, kind=None, headers=None, wait=True, timeout=10):
        if self._stopping.is_set():
            raise BusError("publisher closed")
        future = Future()
        properties = _properties(message_id or str(uuid.uuid4()), kind or body.get("kind"), self.user_id, headers)
        try:
            self._items.put_nowait((exchange, routing_key, _encode(body), properties, future))
        except queue.Full:
            raise BusError("publish buffer full") from None
        if wait:
            future.result(timeout)
        return future

    def close(self, timeout=5):
        """送完佇列裡的訊息（最多等 timeout 秒）再關閉。"""
        deadline = time.monotonic() + timeout
        while not self._items.empty() and time.monotonic() < deadline and self.connected.is_set():
            time.sleep(0.05)
        self._stopping.set()
        self._thread.join(timeout)

    def _run(self):
        backoff = _Backoff()
        pending = None
        while not self._stopping.is_set():
            try:
                connection = pika.BlockingConnection(parameters(self.url, self.name))
            except pika.exceptions.AMQPError as error:
                self.log(f"[bus] {self.name} publisher connect failed: {error!r}")
                backoff.wait(self._stopping)
                continue
            try:
                channel = connection.channel()
                channel.confirm_delivery()
                self.connected.set()
                backoff.reset()
                while not self._stopping.is_set():
                    if pending is None:
                        try:
                            pending = self._items.get(timeout=0.2)
                        except queue.Empty:
                            connection.process_data_events(0)  # 處理 heartbeat
                            continue
                    exchange, routing_key, body, properties, future = pending
                    if future.done():  # 呼叫方已經取消
                        pending = None
                        continue
                    try:
                        channel.basic_publish(exchange, routing_key, body, properties)
                    except pika.exceptions.NackError:
                        future.set_exception(BusError(f"broker rejected message to {exchange}/{routing_key}"))
                    else:
                        future.set_result(True)
                    pending = None
            except pika.exceptions.ChannelClosedByBroker as error:
                # 權限不足（403）、exchange 不存在（404）等：這筆訊息重送也一樣，回報錯誤後丟掉
                if pending is not None and not pending[4].done():
                    pending[4].set_exception(BusError(f"{error.reply_code} {error.reply_text}"))
                pending = None
                self.log(f"[bus] {self.name} publish refused: {error.reply_code} {error.reply_text}")
            except pika.exceptions.AMQPError as error:
                self.log(f"[bus] {self.name} publisher disconnected: {error!r}")
            finally:
                self.connected.clear()
                _close(connection)
            if not self._stopping.is_set():
                backoff.wait(self._stopping)
        if pending is not None and not pending[4].done():
            pending[4].set_exception(BusError("publisher closed"))
        while not self._items.empty():
            item = self._items.get_nowait()
            if not item[4].done():
                item[4].set_exception(BusError("publisher closed"))


def _close(connection):
    try:
        if connection.is_open:
            connection.close()
    except Exception:  # noqa: BLE001（已經斷了）
        pass


# ───────────────────────────── 接收 ─────────────────────────────

class Consumer:
    """在自己的執行緒收一個 queue。

    - `queue`：收定義好的 queue（被動宣告：不存在就報錯，不會自己建立），手動 ack。
      handler 正常結束 → ack；丟出 `Drop` → 記錄後 ack；其他例外 → 等一下再 nack 重送（0.2、0.4… 最多 5 秒，
      避免同一筆錯誤訊息高速打轉；single active consumer 的 queue 本來就要等它處理完才能往下），
      第 MAX_ATTEMPTS 次失敗時 nack 不重送，由 queue 的 dead-letter 設定送進 `{queue}.dead`。
      消費者當掉、沒 ack 的訊息由 broker 的 x-delivery-limit 兜底。
    - `bindings=[(exchange, routing_key), …]`：只看用。開一個伺服器命名的 exclusive queue（斷線就刪），自動 ack。
    """

    def __init__(self, url, name, handler, *, queue=None, bindings=None, prefetch=10, log=print):
        if (queue is None) == (bindings is None):
            raise ValueError("give either queue or bindings")
        self.url, self.name, self.handler, self.log = url, name, handler, log
        self.queue, self.bindings, self.prefetch = queue, bindings, prefetch
        self.ready = threading.Event()
        self._stopping = threading.Event()
        self._thread = None

    def start(self):
        self._thread = threading.Thread(target=self._run, name=f"consumer-{self.name}", daemon=True)
        self._thread.start()
        return self

    def stop(self, timeout=5):
        self._stopping.set()
        if self._thread:
            self._thread.join(timeout)

    def _run(self):
        backoff = _Backoff()
        while not self._stopping.is_set():
            try:
                connection = pika.BlockingConnection(parameters(self.url, self.name))
            except pika.exceptions.AMQPError as error:
                self.log(f"[bus] {self.name} consumer connect failed: {error!r}")
                backoff.wait(self._stopping)
                continue
            try:
                channel = connection.channel()
                channel.basic_qos(prefetch_count=self.prefetch)
                if self.queue is not None:
                    channel.queue_declare(self.queue, passive=True)
                    channel.basic_consume(self.queue, self._deliver, auto_ack=False)
                else:
                    name = channel.queue_declare("", exclusive=True, auto_delete=True).method.queue
                    for exchange, key in self.bindings:
                        channel.queue_bind(name, exchange, key)
                    channel.basic_consume(name, self._deliver, auto_ack=True)
                self.ready.set()
                backoff.reset()
                while not self._stopping.is_set():
                    connection.process_data_events(0.2)
            except pika.exceptions.AMQPError as error:
                self.log(f"[bus] {self.name} consumer disconnected: {error!r}")
            finally:
                self.ready.clear()
                _close(connection)
            if not self._stopping.is_set():
                backoff.wait(self._stopping)

    def _deliver(self, channel, method, properties, body):
        manual = self.queue is not None
        try:
            payload = json.loads(body)
            if not isinstance(payload, dict):
                raise ValueError("not a JSON object")
        except ValueError:
            self.log(f"[bus] {self.name} bad message on {method.routing_key}")
            if manual:
                channel.basic_ack(method.delivery_tag)
            return
        message = Message(payload, method.routing_key, method.exchange, properties.message_id, properties.type,
                          properties.user_id, properties.headers or {}, method.redelivered)
        try:
            self.handle(channel, properties, message)
        except Drop as reason:
            self.log(f"[bus] {self.name} dropped {message.message_id}: {reason}")
        except Exception as error:  # noqa: BLE001（交給 broker 重送）
            attempt = message.attempts + 1
            give_up = attempt >= MAX_ATTEMPTS
            self.log(f"[bus] {self.name} handler failed ({attempt}/{MAX_ATTEMPTS}) {message.message_id}: {error!r}"
                     + (" -> dead-letter" if give_up and manual else ""))
            if manual:
                if not give_up:
                    self._stopping.wait(min(0.2 * 2 ** (attempt - 1), 5.0))
                channel.basic_nack(method.delivery_tag, requeue=not give_up)
            return
        if manual:
            channel.basic_ack(method.delivery_tag)

    def handle(self, channel, properties, message):
        self.handler(message)


# ───────────────────────────── 心跳 ─────────────────────────────

class Heartbeat:
    """每 interval 秒發一筆 `{"service","state":"ONLINE","at"}` 到 fab.status；stop() 時發 OFFLINE。
    看的一方超過 3 個 interval 沒收到就當作離線。"""

    def __init__(self, publisher, service, interval=5.0, extra=None):
        self.publisher, self.service, self.interval, self.extra = publisher, service, interval, extra or (lambda: {})
        self._stopping = threading.Event()
        self._thread = threading.Thread(target=self._run, name=f"heartbeat-{service}", daemon=True)

    def body(self, state):
        return {"service": self.service, "state": state, "at": utc_now(), **self.extra()}

    def start(self):
        self._thread.start()
        return self

    def _run(self):
        while not self._stopping.is_set():
            self.publisher.publish(STATUS, self.service, self.body("ONLINE"), kind="HEARTBEAT", wait=False)
            self._stopping.wait(self.interval)

    def stop(self):
        self._stopping.set()
        self._thread.join(self.interval + 1)
        try:
            self.publisher.publish(STATUS, self.service, self.body("OFFLINE"), kind="HEARTBEAT", timeout=3)
        except Exception:  # noqa: BLE001（broker 不在就算了）
            pass


# ───────────────────────────── RPC ─────────────────────────────

class RpcClient:
    """送請求到 fab.rpc（routing key = 目標 queue），等 direct reply-to 的回覆。

    請求帶 expiration = 逾時毫秒數：呼叫方放棄之後 broker 會丟掉還沒被處理的請求。
    要重試時用同一個 command_id，對方以它去重，不會重複執行。
    """

    def __init__(self, url, name, timeout=10.0, log=print):
        self.url, self.name, self.timeout, self.log = url, name, timeout, log
        self.user_id = url_user(url)
        self._lock = threading.Lock()
        self._connection = self._channel = None
        self._replies = {}

    def call(self, target, operation, args=None, *, command_id=None, timeout=None):
        timeout = timeout or self.timeout
        command_id = command_id or str(uuid.uuid4())
        request = {"commandId": command_id, "operation": operation, "args": args or {}}
        with self._lock:
            for attempt in (1, 2):  # 閒置太久連線被 broker 關掉時重連一次
                try:
                    channel = self._ensure_channel()
                    channel.basic_publish(RPC, target, _encode(request), _properties(
                        command_id, operation, self.user_id, reply_to=REPLY_TO, correlation_id=command_id,
                        expiration=str(int(timeout * 1000))))
                    reply = self._wait(command_id, timeout)
                    break
                except pika.exceptions.ChannelClosedByBroker as error:
                    self._reset()
                    raise BusError(f"{error.reply_code} {error.reply_text}") from None
                except pika.exceptions.AMQPError:
                    self._reset()
                    if attempt == 2:
                        raise
        if reply is None:
            raise RpcTimeout(f"{target} {operation} {command_id}: no reply in {timeout:g} s")
        if not reply.get("ok"):
            raise RpcError(reply.get("error", "rpc_failed"), reply.get("detail"))
        return reply.get("result")

    def close(self):
        with self._lock:
            self._reset()

    def _ensure_channel(self):
        if self._channel is None or not self._channel.is_open:
            self._reset()
            self._connection = pika.BlockingConnection(parameters(self.url, self.name))
            self._channel = self._connection.channel()
            self._channel.basic_consume(REPLY_TO, self._on_reply, auto_ack=True)
        return self._channel

    def _on_reply(self, channel, method, properties, body):
        try:
            self._replies[properties.correlation_id] = json.loads(body)
        except ValueError:
            self.log(f"[bus] {self.name} bad rpc reply {properties.correlation_id}")

    def _wait(self, command_id, timeout):
        deadline = time.monotonic() + timeout
        while command_id not in self._replies:
            left = deadline - time.monotonic()
            if left <= 0:
                return None
            self._connection.process_data_events(min(left, 0.2))
        reply = self._replies.pop(command_id)
        self._replies.clear()  # 之前逾時的呼叫晚到的回覆
        return reply

    def _reset(self):
        if self._connection is not None:
            _close(self._connection)
        self._connection = self._channel = None
        self._replies.clear()


class RpcServer(Consumer):
    """處理一個 RPC queue：handler(operation, args, message) 回傳 result（dict），
    丟出 `RpcError` 回覆 ok=false。同一個 commandId 重送時回覆第一次的結果，不再執行（記在記憶體，最近 1000 筆）。
    handler 丟出其他例外時回覆 `internal_error`，不重送（呼叫方自己決定要不要用同一個 commandId 重試）。

    `callers`：允許的呼叫帳號（AMQP user_id，broker 驗證過）。必須檢查：回覆要經預設 exchange，
    所以每個 RPC 服務的帳號都有 amq.default 的 write 權限，而預設 exchange 可以直接送進任何 queue，
    繞過 fab.rpc 的 topic 權限。不在名單裡的請求回覆 `forbidden`，不執行。
    """

    def __init__(self, url, name, queue, handler, *, callers, remember=1000, log=print):
        super().__init__(url, name, handler, queue=queue, prefetch=1, log=log)
        self.callers = frozenset(callers)
        self.remember = remember
        self._done = OrderedDict()

    def handle(self, channel, properties, message):
        request = message.body
        command_id = request.get("commandId") or message.message_id
        if message.user_id not in self.callers:
            self.log(f"[bus] {self.name} refused rpc {request.get('operation')} from {message.user_id!r}")
            reply = {"commandId": command_id, "ok": False, "error": "forbidden", "detail": message.user_id}
        elif command_id in self._done:
            reply = self._done[command_id]
        else:
            try:
                result = self.handler(request.get("operation"), request.get("args") or {}, message)
                reply = {"commandId": command_id, "ok": True, "result": result}
            except RpcError as error:
                reply = {"commandId": command_id, "ok": False, "error": error.error, "detail": error.detail}
            except Exception as error:  # noqa: BLE001
                self.log(f"[bus] {self.name} rpc {request.get('operation')} failed: {error!r}")
                reply = {"commandId": command_id, "ok": False, "error": "internal_error", "detail": str(error)}
            if command_id:
                self._done[command_id] = reply
                while len(self._done) > self.remember:
                    self._done.popitem(last=False)
        if properties.reply_to:
            channel.basic_publish("", properties.reply_to, _encode(reply), pika.BasicProperties(
                content_type="application/json", correlation_id=properties.correlation_id or command_id))


# ───────────────────────────── 服務的匯流排 ─────────────────────────────

def parse_event_key(routing_key):
    """`{source}.{area}.{equipmentId}` → (source, area, equipmentId)；格式不對回 None。"""
    parts = routing_key.split(".")
    if len(parts) != 3 or not all(parts):
        return None
    return tuple(parts)


class ServiceBus:
    """一個服務在 RabbitMQ 上要用的東西：收機台事件（`{service}.eap-events`）、發布結果到 fab.events、心跳。

    `on_event(area, event)` 在收訊執行緒呼叫；正常結束才 ack，丟出例外會重送（見 `Consumer`）。
    結果用 `publish(area, equipment_id, body, message_id)` 發到 `fab.events`，routing key `{service}.{area}.{equipmentId}`；
    不等 broker 確認（斷線時暫存、重連後補送），收訊端以 message_id 去重。
    """

    def __init__(self, url, service, *, on_event=None, heartbeat_interval=5.0, log=print):
        self.service, self.on_event, self.log = service, on_event, log
        self.publisher = Publisher(url, service, log=log)
        self.heartbeat = Heartbeat(self.publisher, service, heartbeat_interval)
        self.consumer = (Consumer(url, service, self._deliver, queue=f"{service}.eap-events", log=log)
                         if on_event else None)

    def _deliver(self, message):
        key = parse_event_key(message.routing_key)
        if key is None or key[0] != "eap":
            raise Drop(f"unexpected routing key {message.routing_key}")
        self.on_event(key[1], message.body)

    def publish(self, area, equipment_id, body, message_id=None, kind=None):
        return self.publisher.publish(EVENTS, f"{self.service}.{area}.{equipment_id}", body,
                                      message_id=message_id, kind=kind, wait=False)

    def send_lot_signal(self, signal):
        """批次訊號送到 mes.requests，routing key `lot-signal.{service}`（broker 只讓這個帳號用自己的 key）。"""
        return self.publisher.publish(LOT_SIGNALS, f"lot-signal.{self.service}", signal,
                                      message_id=signal["signalId"], kind=signal["kind"], wait=False)

    @property
    def connected(self):
        return self.publisher.connected.is_set() and (self.consumer is None or self.consumer.ready.is_set())

    def start(self):
        self.heartbeat.start()
        if self.consumer:
            self.consumer.start()
        return self

    def stop(self):
        if self.consumer:
            self.consumer.stop()
        self.heartbeat.stop()
        self.publisher.close()


# ───────────────────────────── ② 批次訊號 ─────────────────────────────

LOT_SIGNAL_ACTIONS = ("HOLD_LOT", "RECORD")
REASON_CODE = re.compile(r"^[A-Z][A-Z0-9_]{2,31}$")
MAX_SUMMARY = 500
# 沒有 RabbitMQ 時（一鍵啟動 --rabbitmq off）改走 MQTT 的同一個格式；寄件者就是 topic 第三段，沒有驗證，階段 5 移除
LOT_SIGNAL_MQTT_TOPIC = "fab/mes/{source}/lot-signal"


def lot_signal(source, *, kind, action, reason_code, lot_id, equipment_id, summary, wafer_id=None, chamber=None,
               source_event_id=None, at=None):
    """組一筆送給 MES 的批次訊號（格式見 contracts/lot-signals.md）。

    signalId 用來源事件的 ID（例如 fdcEventId）：MES 的 hold 與履歷 refId 指回 fab.events 上的那一筆，重送也是同一個 ID。
    """
    if action not in LOT_SIGNAL_ACTIONS:
        raise ValueError(f"action must be one of {LOT_SIGNAL_ACTIONS}: {action!r}")
    if not REASON_CODE.match(reason_code):
        raise ValueError(f"bad reason code {reason_code!r}")
    if not lot_id:
        raise ValueError("lot_id is required")
    signal = {
        "signalId": source_event_id or str(uuid.uuid4()),
        "source": source,
        "kind": kind,
        "action": action,
        "reasonCode": reason_code,
        "lotId": lot_id,
        "waferId": wafer_id,
        "equipmentId": equipment_id,
        "chamber": chamber,
        "summary": summary[:MAX_SUMMARY],
        "sourceEventId": source_event_id,
        "at": at or utc_now(),
    }
    return {key: value for key, value in signal.items() if value is not None}


def send_lot_signal(signal, *, bus=None, mqtt_client=None):
    """有 RabbitMQ 就送到 mes.requests（routing key lot-signal.{來源}），沒有就送 MQTT（過渡用）。"""
    if bus is not None:
        return bus.send_lot_signal(signal)
    if mqtt_client is not None:
        topic = LOT_SIGNAL_MQTT_TOPIC.format(source=signal["source"].lower())
        return mqtt_client.publish(topic, json.dumps(signal, ensure_ascii=False), qos=1)
    return None


def number(value, digits=None):
    """摘要裡的數字：整數不帶小數點（45 而不是 45.0）；digits 給了就最多幾位小數、去掉尾端的 0。"""
    value = float(value)
    if digits is not None:
        text = f"{value:.{digits}f}".rstrip("0").rstrip(".")
        return "0" if text in ("-0", "") else text
    if value.is_integer() and math.isfinite(value) and abs(value) < 1e15:
        return str(int(value))
    return repr(value)


class StatusBoard:
    """看 fab.status 的心跳：`online(name)` 是最近 `stale` 秒內收過 ONLINE 心跳（name 是 routing key，例如 fdc、eap.ETCH-DEMO-01）。"""

    def __init__(self, url, name, stale=15.0, log=print):
        self.stale = stale
        self.states = {}
        self._lock = threading.Lock()
        self.consumer = Consumer(url, name, self._on_status, bindings=[(STATUS, "#")], log=log)

    def _on_status(self, message):
        with self._lock:
            self.states[message.routing_key] = (message.body.get("state"), time.monotonic(), message.body)

    def online(self, name):
        with self._lock:
            state, seen, _ = self.states.get(name, (None, 0, None))
        return state == "ONLINE" and time.monotonic() - seen < self.stale

    def snapshot(self):
        now = time.monotonic()
        with self._lock:
            return {name: {**body, "state": state if state != "ONLINE" or now - seen < self.stale else "STALE"}
                    for name, (state, seen, body) in self.states.items()}

    def start(self):
        self.consumer.start()
        return self

    def stop(self):
        self.consumer.stop()
