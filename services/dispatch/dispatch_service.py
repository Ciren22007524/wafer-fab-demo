"""派工服務：透過 RabbitMQ RPC 向 MES 查批及開工、向 R2R 重設，並提供操作用 HTTP API。"""
import argparse
import hmac
import json
import os
import re
import signal
import sys
import threading
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from dispatcher import Dispatcher, ToolGroupDispatcher  # noqa: E402
from fab_client import FabClient, FabError  # noqa: E402
from rules import DEFAULT_RULE, RULES  # noqa: E402

AREA = "etch"
MAX_BODY = 16 * 1024


class DispatchService:
    def __init__(self, amqp, dispatcher, token, http_address=("127.0.0.1", 8088), interval=2.0, log_file=None, echo=print):
        if len(token) < 32:
            raise ValueError("dispatch service token must contain at least 32 characters")
        self.dispatcher, self.token, self.interval, self.echo = dispatcher, token, interval, echo
        self.lock = threading.Lock()
        self.log_lock = threading.Lock()
        self.stopping = threading.Event()
        self.last_error = None
        self.log_file = Path(log_file) if log_file else None
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)
        self.bus = fabbus.ServiceBus(amqp, "dispatch", log=echo)
        self.http = ThreadingHTTPServer(http_address, self._handler())
        self.http.daemon_threads = True

    def publish(self, events):
        for event in events:
            payload = json.dumps(event, ensure_ascii=False)
            self.bus.publish(AREA, event["equipmentId"], event, message_id=event["dispatchEventId"], kind=event["kind"])
            if self.log_file:
                with self.log_lock, self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            self.echo(describe(event))

    def lot_decisions(self, lot_id):
        """從 JSONL 查完整批次紀錄；未啟用 JSONL 時查最近的事件。"""
        if self.log_file is not None:
            try:
                records = []
                with self.log_lock, self.log_file.open(encoding="utf-8", errors="replace") as lines:
                    for line in lines:
                        try:
                            record = json.loads(line)
                        except ValueError:
                            continue
                        if isinstance(record, dict) and record.get("lotId") == lot_id:
                            records.append(record)
                return list(reversed(records))
            except FileNotFoundError:
                pass
        with self.lock:
            return [event for event in self.dispatcher.recent if event.get("lotId") == lot_id]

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
                    return self._reply(HTTPStatus.OK, {"service": "dispatch",
                                                       "amqp": service.bus.connected,
                                                       "lastError": service.last_error, **d.config(), **d.counts})
                if not self._authorized():
                    return
                if self.path == "/config":
                    return self._reply(HTTPStatus.OK, d.config())
                path = urlsplit(self.path)
                if path.path == "/decisions":
                    if not path.query:
                        with service.lock:
                            return self._reply(HTTPStatus.OK, list(d.recent))
                    query = parse_qs(path.query, keep_blank_values=True)
                    lot_ids = query.get("lotId", [])
                    if len(lot_ids) != 1 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,63}", lot_ids[0]):
                        return self._reply(HTTPStatus.BAD_REQUEST, {"error": "invalid_lot_id"})
                    try:
                        return self._reply(HTTPStatus.OK, service.lot_decisions(lot_ids[0]))
                    except OSError as error:
                        service.echo(f"派工紀錄讀取失敗：{error}")
                        return self._reply(HTTPStatus.SERVICE_UNAVAILABLE, {"error": "decision_log_unavailable"})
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
        self.bus.start()
        threading.Thread(target=self.http.serve_forever, name="dispatch-http", daemon=True).start()
        threading.Thread(target=self._loop, name="dispatch-loop", daemon=True).start()

    def stop(self):
        self.stopping.set()
        self.http.shutdown()
        self.http.server_close()
        self.bus.stop()


def describe(event):
    kind = event["kind"]
    if kind in ("DISPATCHED", "DISPATCH_FAILED"):
        verb = "派工" if kind == "DISPATCHED" else "派工失敗"
        return f"[{verb}] {event['lotId']} {event['operation']}（{event['rule']}：{event['reason']}）"
    return f"[{kind}] {event['reason']}"


def main(argv=None):
    parser = argparse.ArgumentParser(description="派工：機台空出來時依規則挑下一批，依批數排 PM")
    parser.add_argument("--http", default="127.0.0.1:8088", help="HTTP 綁定位址，host:port")
    parser.add_argument("--equipment-api", default="http://127.0.0.1:8084", help="模擬機台的控制介面（代替 AMHS）")
    parser.add_argument("--equipment-id", default="ETCH-DEMO-01")
    parser.add_argument("--secondary-equipment-api", help="ETCH-DEMO-02 的模擬機台控制網址（需要 RabbitMQ）")
    parser.add_argument("--rule", default=DEFAULT_RULE, choices=RULES)
    parser.add_argument("--aps-shadow", action="store_true", help="記錄 CP-SAT 的建議，維持 CR 派工")
    parser.add_argument("--enabled", action="store_true", help="啟動時就打開自動派工")
    parser.add_argument("--pm-every", type=int, default=0, help="每幾批做一次 PM，0 = 不排")
    parser.add_argument("--pm-seconds", type=float, default=60.0)
    parser.add_argument("--interval", type=float, default=2.0, help="檢查間隔（秒）")
    parser.add_argument("--log", help="派工事件另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", required=True, help="RabbitMQ 的 AMQP URL：事件發到 fab.events，呼叫 MES／R2R 走 RPC")
    args = parser.parse_args(argv)
    token = os.environ.get("DISPATCH_SERVICE_TOKEN", "")
    if len(token) < 32:
        parser.error("需要 DISPATCH_SERVICE_TOKEN（至少 32 字元）")
    rpc = fabbus.RpcClient(args.amqp, "dispatch-rpc")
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
        client = FabClient(rpc=rpc, equipment=url, equipment_id=equipment_id if args.secondary_equipment_api else None)
        return Dispatcher(client, equipment_id, args.rule, args.enabled, args.pm_every, args.pm_seconds,
                          progress=lambda message: print(f"  {equipment_id}: {message}"), shadow=shadow)

    primary = tool(args.equipment_id, args.equipment_api)
    dispatcher = (ToolGroupDispatcher([primary, tool("ETCH-DEMO-02", args.secondary_equipment_api)])
                  if args.secondary_equipment_api else primary)
    http_host, _, http_port = args.http.rpartition(":")
    service = DispatchService(args.amqp, dispatcher, token, (http_host or "127.0.0.1", int(http_port)),
                              args.interval, args.log)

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
        rpc.close()
        print(json.dumps(dispatcher.counts, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
