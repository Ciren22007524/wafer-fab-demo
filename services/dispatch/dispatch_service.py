"""派工服務（RTD）：每隔幾秒檢查機台，空出來時依規則從 MES 挑下一批送上機台，並依批數排 PM。

    set DISPATCH_SERVICE_TOKEN=...（至少 32 字元）
    set MES_SERVICE_TOKEN=...      （呼叫 MES）
    set R2R_SERVICE_TOKEN=...      （PM 後重設 R2R，可省略）
    poetry run python services/dispatch/dispatch_service.py --broker localhost:1883 --http 127.0.0.1:8088 [--enabled] [--rule CR] [--pm-every 6]

- 事件發布到 fab/{area}/{equipmentId}/dispatch（QoS 1）：DISPATCHED、DISPATCH_FAILED、PM_STARTED、PM_COMPLETED、CONFIG_CHANGED，
  格式見 contracts/dispatch.md。
- 在線狀態發布在 fab/dispatch/status（retained，異常斷線時由 Last Will 代發 OFFLINE）。
- HTTP（Bearer token，/health 除外）：GET /queue、GET /decisions、GET /config、POST /config。
- 預設關閉自動派工（--enabled 或 POST /config 打開），手動開工和自動派工不會同時搶同一台機台。
- 加 --amqp 時（RabbitMQ 搬遷階段 2）事件同時發到 fab.events（routing key dispatch.{area}.{equipmentId}），心跳發到 fab.status；
  呼叫 MES（批次、track-in）與 R2R（PM 後重設）改走 RPC（階段 4）。
"""
import argparse
import hmac
import json
import os
import signal
import sys
import threading
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import paho.mqtt.client as mqtt

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from dispatcher import Dispatcher, ToolGroupDispatcher, utc_now  # noqa: E402
from fab_client import FabClient, FabError  # noqa: E402
from rules import DEFAULT_RULE, RULES  # noqa: E402

STATUS_TOPIC = "fab/dispatch/status"
CLIENT_ID = "dispatch-service"
AREA = "etch"
MAX_BODY = 16 * 1024


class DispatchService:
    def __init__(self, host, port, dispatcher, token, http_address=("127.0.0.1", 8088), interval=2.0, log_file=None,
                 client_id=CLIENT_ID, echo=print, amqp=None):
        if len(token) < 32:
            raise ValueError("dispatch service token must contain at least 32 characters")
        self.dispatcher, self.token, self.interval, self.echo = dispatcher, token, interval, echo
        self.lock = threading.Lock()
        self.stopping = threading.Event()
        self.last_error = None
        self.log_file = Path(log_file) if log_file else None
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)
        self.connected = threading.Event()
        self.bus = fabbus.ServiceBus(amqp, "dispatch", log=echo) if amqp else None  # 只發布，不收事件
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=client_id, clean_session=True)
        self.client.will_set(STATUS_TOPIC, self._status("OFFLINE"), qos=1, retain=True)
        self.client.on_connect = self._on_connect
        self.client.on_disconnect = lambda *_: self.connected.clear()
        self.client.reconnect_delay_set(min_delay=1, max_delay=30)
        self.host, self.port = host, port
        self.http = ThreadingHTTPServer(http_address, self._handler())
        self.http.daemon_threads = True

    @staticmethod
    def _status(state):
        return json.dumps({"state": state, "service": "dispatch", "at": utc_now()})

    def _on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            self.echo(f"無法連上 broker：{reason_code}")
            return
        client.publish(STATUS_TOPIC, self._status("ONLINE"), qos=1, retain=True)
        self.connected.set()
        self.echo("已連上 broker")

    def publish(self, events):
        for event in events:
            payload = json.dumps(event, ensure_ascii=False)
            self.client.publish(f"fab/{AREA}/{event['equipmentId']}/dispatch", payload, qos=1)
            if self.bus:
                self.bus.publish(AREA, event["equipmentId"], event, message_id=event["dispatchEventId"], kind=event["kind"])
            if self.log_file:
                with self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            self.echo(describe(event))

    # ─────────────────────────── 派工迴圈 ───────────────────────────

    def run_once(self):
        try:
            with self.lock:
                events = self.dispatcher.tick()
            self.last_error = None
        except FabError as error:  # MES 或機台暫時連不上：下一輪再試
            if str(error) != self.last_error:
                self.echo(f"略過這一輪：{error}")
            self.last_error = str(error)
            return
        self.publish(events)

    def _loop(self):
        while not self.stopping.wait(self.interval):
            self.run_once()

    # ─────────────────────────── HTTP ───────────────────────────

    def _handler(self):
        service = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def _reply(self, status, body):
                data = json.dumps(body, ensure_ascii=False).encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def _authorized(self):
                supplied = self.headers.get("Authorization", "").encode("utf-8")
                if hmac.compare_digest(supplied, f"Bearer {service.token}".encode("utf-8")):
                    return True
                self._reply(HTTPStatus.UNAUTHORIZED, {"error": "unauthorized"})
                return False

            def do_GET(self):
                d = service.dispatcher
                if self.path == "/health":
                    return self._reply(HTTPStatus.OK, {"service": "dispatch", "mqtt": service.connected.is_set(),
                                                       "amqp": service.bus.connected if service.bus else None,
                                                       "lastError": service.last_error, **d.config(), **d.counts})
                if not self._authorized():
                    return
                if self.path == "/config":
                    return self._reply(HTTPStatus.OK, d.config())
                if self.path == "/decisions":
                    return self._reply(HTTPStatus.OK, list(d.recent))
                if self.path == "/queue":
                    try:
                        lots = d.fab.lots()
                    except FabError as error:
                        return self._reply(HTTPStatus.BAD_GATEWAY, {"error": "mes_unavailable", "reason": str(error)})
                    return self._reply(HTTPStatus.OK, {**d.config(), "queue": d.queue(lots)})
                self._reply(HTTPStatus.NOT_FOUND, {"error": "not_found"})

            def do_POST(self):
                if not self._authorized():
                    return
                if self.path != "/config":
                    return self._reply(HTTPStatus.NOT_FOUND, {"error": "not_found"})
                try:
                    length = int(self.headers.get("Content-Length") or 0)
                    if length > MAX_BODY:
                        raise ValueError("body too large")
                    body = json.loads(self.rfile.read(length) or b"{}")
                    if not isinstance(body, dict):
                        raise ValueError("body must be a JSON object")
                    with service.lock:
                        event = service.dispatcher.configure(body.get("enabled"), body.get("rule"),
                                                             body.get("pmEvery"), body.get("pmSeconds"))
                except ValueError as error:
                    return self._reply(HTTPStatus.BAD_REQUEST, {"error": "invalid_config", "reason": str(error)})
                service.publish([event])
                self._reply(HTTPStatus.OK, service.dispatcher.config())

        return Handler

    # ─────────────────────────── 啟停 ───────────────────────────

    def start(self):
        self.client.connect_async(self.host, self.port, keepalive=30)
        self.client.loop_start()
        if self.bus:
            self.bus.start()
        threading.Thread(target=self.http.serve_forever, name="dispatch-http", daemon=True).start()
        threading.Thread(target=self._loop, name="dispatch-loop", daemon=True).start()

    def stop(self):
        self.stopping.set()
        self.http.shutdown()
        self.http.server_close()
        info = self.client.publish(STATUS_TOPIC, self._status("OFFLINE"), qos=1, retain=True)
        info.wait_for_publish(timeout=5)
        self.client.disconnect()
        self.client.loop_stop()
        if self.bus:
            self.bus.stop()


def describe(event):
    kind = event["kind"]
    if kind in ("DISPATCHED", "DISPATCH_FAILED"):
        verb = "派工" if kind == "DISPATCHED" else "派工失敗"
        return f"[{verb}] {event['lotId']} {event['operation']}（{event['rule']}：{event['reason']}）"
    return f"[{kind}] {event['reason']}"


def main(argv=None):
    parser = argparse.ArgumentParser(description="派工：機台空出來時依規則挑下一批，依批數排 PM")
    parser.add_argument("--broker", default="localhost:1883", help="MQTT broker，host:port")
    parser.add_argument("--http", default="127.0.0.1:8088", help="HTTP 綁定位址，host:port")
    parser.add_argument("--mes", default="http://127.0.0.1:8086")
    parser.add_argument("--equipment-api", default="http://127.0.0.1:8084", help="模擬機台的控制介面（代替 AMHS）")
    parser.add_argument("--r2r", default="http://127.0.0.1:8087")
    parser.add_argument("--equipment-id", default="ETCH-DEMO-01")
    parser.add_argument("--secondary-equipment-api", help="ETCH-DEMO-02 的模擬機台控制網址（需要 RabbitMQ）")
    parser.add_argument("--rule", default=DEFAULT_RULE, choices=RULES)
    parser.add_argument("--aps-shadow", action="store_true", help="記錄 CP-SAT 的建議，維持 CR 派工")
    parser.add_argument("--enabled", action="store_true", help="啟動時就打開自動派工")
    parser.add_argument("--pm-every", type=int, default=0, help="每幾批做一次 PM，0 = 不排")
    parser.add_argument("--pm-seconds", type=float, default=60.0)
    parser.add_argument("--interval", type=float, default=2.0, help="檢查間隔（秒）")
    parser.add_argument("--log", help="派工事件另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", help="RabbitMQ 的 AMQP URL：事件同時發到 fab.events，呼叫 MES／R2R 改走 RPC")
    args = parser.parse_args(argv)
    if args.secondary_equipment_api and not args.amqp:
        parser.error("雙機台需要 --amqp")
    token, mes_token = os.environ.get("DISPATCH_SERVICE_TOKEN", ""), os.environ.get("MES_SERVICE_TOKEN", "")
    if len(token) < 32 or (len(mes_token) < 32 and not args.amqp):
        print("需要設定 DISPATCH_SERVICE_TOKEN 與 MES_SERVICE_TOKEN（至少 32 字元；有 --amqp 時不需要 MES_SERVICE_TOKEN）",
              file=sys.stderr)
        return 2
    # 有 RabbitMQ 時呼叫 MES 與 R2R 走 RPC（dispatch 帳號，broker 驗證身分），不需要它們的 token
    rpc = fabbus.RpcClient(args.amqp, "dispatch-rpc", log=print) if args.amqp else None
    shadow = None
    if args.aps_shadow:
        try:
            from shadow import ApsShadow
        except ModuleNotFoundError as error:
            if error.name != "ortools":
                raise
            parser.error("--aps-shadow 需要 services/dispatch/requirements-aps.txt")
        shadow = ApsShadow()

    def tool(equipment_id, url):
        client = FabClient(args.mes, url, args.r2r, mes_token, os.environ.get("R2R_SERVICE_TOKEN", ""),
                           rpc=rpc, equipment_id=equipment_id if args.secondary_equipment_api else None)
        return Dispatcher(client, equipment_id, args.rule, args.enabled, args.pm_every, args.pm_seconds,
                          progress=lambda message: print(f"  {equipment_id}: {message}"), shadow=shadow)

    primary = tool(args.equipment_id, args.equipment_api)
    dispatcher = (ToolGroupDispatcher([primary, tool("ETCH-DEMO-02", args.secondary_equipment_api)])
                  if args.secondary_equipment_api else primary)
    host, _, port = args.broker.rpartition(":")
    http_host, _, http_port = args.http.rpartition(":")
    service = DispatchService(host or "localhost", int(port), dispatcher, token, (http_host or "127.0.0.1", int(http_port)),
                              args.interval, args.log, amqp=args.amqp)

    done = threading.Event()
    signal.signal(signal.SIGINT, lambda *_: done.set())
    if hasattr(signal, "SIGBREAK"):
        signal.signal(signal.SIGBREAK, lambda *_: done.set())
    service.start()
    print(f"派工 HTTP http://{args.http}，{dispatcher.describe_config()}")
    try:
        while not done.wait(0.5):
            pass
    finally:
        service.stop()
        if rpc:
            rpc.close()
        print(json.dumps(dispatcher.counts, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
