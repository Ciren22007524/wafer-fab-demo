"""R2R：從 r2r.eap-events 收量測，發布結果與批次訊號，提供 RabbitMQ RPC 與操作用 HTTP API。"""
import argparse
import hmac
import json
import os
import signal
import sys
import threading
import uuid
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from controller import R2rEngine, utc_now  # noqa: E402

DEFAULT_AREA = "etch"
MAX_BODY = 64 * 1024


RPC_QUEUE = "r2r.rpc"
RPC_CALLERS = ("mes", "dispatch")
RPC_RECOMMEND = "recommendation.get"
RPC_RESET = "thread.reset"
RPC_ADJUST = "process.adjust-etch-time"  # EAP 的操作，只有 r2r 帳號能呼叫


class R2rService:
    def __init__(self, amqp, engine, token, http_address=("127.0.0.1", 8087), log_file=None, echo=print):
        if len(token) < 32:
            raise ValueError("R2R service token must contain at least 32 characters")
        self.engine = engine
        self.token = token
        self.echo = echo
        self.lock = threading.Lock()
        self.log_file = Path(log_file) if log_file else None
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)
        self.areas = {}
        self.bus = fabbus.ServiceBus(amqp, "r2r", on_event=self.process, log=echo)
        self.eap = fabbus.RpcClient(amqp, "r2r-eap", timeout=3, log=echo)
        self.rpc = fabbus.RpcServer(amqp, "r2r-rpc", RPC_QUEUE, self._rpc, callers=RPC_CALLERS, log=echo)
        self.http = ThreadingHTTPServer(http_address, self._handler())
        self.http.daemon_threads = True

    def process(self, area, event):
        if isinstance(event, dict) and event.get("equipmentId"):
            self.areas[event["equipmentId"]] = area
        with self.lock:
            out = self.engine.handle(event)
        self.publish(out)
        for update in out:
            self.adjust(update)

    def adjust(self, update):
        """加工中的批次：請 EAP 改下一片的蝕刻時間。失敗時下一片沿用目前的時間，量測後再算一次，所以不重試。"""
        request = self.engine.adjustment(update)
        if request is None:
            return
        try:
            self.eap.call(f"eap.{update['equipmentId']}.commands", RPC_ADJUST, request)
        except (fabbus.BusError, fabbus.pika.exceptions.AMQPError, OSError) as error:
            detail = getattr(error, "detail", None)
            if isinstance(detail, dict) and detail.get("hcack") == 2:
                return  # 最後一片量完，沒有下一片了
            self.publish([{**{k: update[k] for k in ("equipmentId", "chamber", "ppid", "lotId", "waferId", "parameter")},
                           "r2rEventId": str(uuid.uuid4()), "detectedAt": utc_now(), "kind": "R2R_WARNING", "severity": "WARNING",
                           "reason": f"etch time adjustment not applied: {error}"}])

    def publish(self, events):
        for out in events:
            area = self.areas.get(out.get("equipmentId"), DEFAULT_AREA)
            payload = json.dumps(out, ensure_ascii=False)
            self.bus.publish(area, out["equipmentId"], out, message_id=out["r2rEventId"], kind=out["kind"])
            signal = lot_signal_for(out)
            if signal:
                self.bus.send_lot_signal(signal)
            if self.log_file:
                with self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            if out["kind"] != "R2R_UPDATE":
                self.echo(describe(out))

    # ─────────────────────────── HTTP ───────────────────────────

    # ───────────────── 給 HTTP 與 RPC 共用的操作（參數錯誤丟 fabbus.RpcError） ─────────────────

    def recommend(self, body):
        """下一批的配方參數（MES track-in 前呼叫）。"""
        lot_id, equipment_id, ppid = body.get("lotId"), body.get("equipmentId"), body.get("ppid")
        if not all(isinstance(v, str) and v for v in (lot_id, equipment_id, ppid)):
            raise fabbus.RpcError("invalid_request", "lotId, equipmentId and ppid are required")
        with self.lock:
            response, events = self.engine.recommend(lot_id, equipment_id, ppid, body.get("operation"))
        self.publish(events)
        return response

    def reset_thread(self, body):
        """PM 之後重設控制器（派工呼叫）。"""
        equipment_id, chamber = body.get("equipmentId"), body.get("chamber")
        if not all(isinstance(v, str) and v for v in (equipment_id, chamber)):
            raise fabbus.RpcError("invalid_request", "equipmentId and chamber are required")
        with self.lock:
            reset, events = self.engine.reset(equipment_id, chamber, body.get("ppid"), body.get("reason"))
        self.publish(events)
        return {"reset": reset}

    def _rpc(self, operation, args, message):
        handler = {RPC_RECOMMEND: self.recommend, RPC_RESET: self.reset_thread}.get(operation)
        if handler is None:
            raise fabbus.RpcError("unknown_operation", operation)
        return handler(args)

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

            def _read_chunked(self):
                data = b""
                while True:
                    size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                    if size == 0:
                        self.rfile.readline()  # 最後一個 chunk 後的空行
                        return data
                    data += self.rfile.read(size)
                    self.rfile.readline()
                    if len(data) > MAX_BODY:
                        raise ValueError("body too large")

            def _body(self):
                # .NET 的 JsonContent 用 chunked 傳送、沒有 Content-Length，兩種都要能讀
                if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
                    raw = self._read_chunked()
                else:
                    length = int(self.headers.get("Content-Length") or 0)
                    if length > MAX_BODY:
                        raise ValueError("body too large")
                    raw = self.rfile.read(length)
                body = json.loads(raw or b"{}")
                if not isinstance(body, dict):
                    raise ValueError("body must be a JSON object")
                return body

            def do_GET(self):
                if self.path == "/health":
                    return self._reply(HTTPStatus.OK, {"service": "r2r",
                                                       "amqp": service.bus.connected,
                                                       "rpc": service.rpc.ready.is_set(),
                                                       **service.engine.counts})
                if not self._authorized():
                    return
                if self.path == "/threads":
                    with service.lock:
                        return self._reply(HTTPStatus.OK, service.engine.snapshot())
                self._reply(HTTPStatus.NOT_FOUND, {"error": "not_found"})

            def do_POST(self):
                if not self._authorized():
                    return
                try:
                    body = self._body()
                except ValueError as error:
                    return self._reply(HTTPStatus.BAD_REQUEST, {"error": "invalid_json", "reason": str(error)})
                operation = {"/recommendations": service.recommend, "/threads/reset": service.reset_thread}.get(self.path)
                if operation is None:
                    return self._reply(HTTPStatus.NOT_FOUND, {"error": "not_found"})
                try:
                    return self._reply(HTTPStatus.OK, operation(body))
                except fabbus.RpcError as error:
                    return self._reply(HTTPStatus.BAD_REQUEST, {"error": error.error, "reason": error.detail})

        return Handler

    # ─────────────────────────── 啟停 ───────────────────────────

    def start(self):
        self.bus.start()
        self.rpc.start()
        threading.Thread(target=self.http.serve_forever, name="r2r-http", daemon=True).start()

    def stop(self):
        self.http.shutdown()
        self.http.server_close()
        self.rpc.stop()
        self.bus.stop()
        self.eap.close()


HOLD_REASON = "R2R_OOS"
# R2R_UPDATE、R2R_RECOMMENDATION、R2R_RESET 是給畫面看的，不通知 MES
SIGNAL_KINDS = ("R2R_ALARM", "R2R_WARNING")


def summarize(out):
    """給 MES 的一行，例如「PM1 etchDepth 463.2 nm spec 480–520 etchTimeS 50」。"""
    parts = [out[name] for name in ("chamber", "parameter") if isinstance(out.get(name), str)]
    if isinstance(out.get("value"), (int, float)):
        parts.append(fabbus.number(out["value"], 3) + (f" {out['unit']}" if out.get("unit") else ""))
    spec = out.get("spec") or {}
    if "lsl" in spec and "usl" in spec:
        parts.append(f"spec {fabbus.number(spec['lsl'], 3)}–{fabbus.number(spec['usl'], 3)}")
    if isinstance(out.get("etchTimeS"), (int, float)):
        parts.append(f"etchTimeS {fabbus.number(out['etchTimeS'], 3)}")
    if out.get("reason"):
        parts.append(out["reason"])
    return " ".join(parts)


def lot_signal_for(out):
    """R2R_ALARM（量測超出規格，帶 HOLD_LOT）要求 hold（R2R_OOS）；R2R_WARNING 與沒帶 action 的 ALARM 只記履歷。"""
    if out.get("kind") not in SIGNAL_KINDS or not out.get("lotId"):
        return None
    return fabbus.lot_signal("R2R", kind=out["kind"], action="HOLD_LOT" if out.get("action") == "HOLD_LOT" else "RECORD",
                             reason_code=HOLD_REASON, lot_id=out["lotId"], wafer_id=out.get("waferId"),
                             equipment_id=out.get("equipmentId"), chamber=out.get("chamber"), summary=summarize(out),
                             source_event_id=out["r2rEventId"], at=out.get("detectedAt"))


def describe(out):
    kind = out["kind"]
    if kind == "R2R_RECOMMENDATION":
        values = "、".join(f"{k}={v}" for k, v in out["parameters"].items())
        return f"[建議] {out['lotId']} {out['ppid']} {values}"
    if kind == "R2R_RESET":
        return f"[重設] {out['equipmentId']} {out['chamber']} {out['ppid']}（{out['reason']}）→ {out['nextEtchTimeS']} s"
    action = f" → {out['action']} {out['lotId']}" if out.get("action") else ""
    value = f" {out['value']} {out.get('unit', '')}" if out.get("value") is not None else ""
    return f"[{out['severity']}] {out['equipmentId']} {out.get('chamber')} {out.get('waferId') or out.get('lotId')}{value} {out.get('reason', '')}{action}"


def main(argv=None):
    parser = argparse.ArgumentParser(description="R2R：EWMA 調整下一批的蝕刻時間")
    parser.add_argument("--http", default="127.0.0.1:8087", help="HTTP 綁定位址，host:port")
    parser.add_argument("--state", default="output/r2r-state.json", help="控制器狀態檔")
    parser.add_argument("--log", help="R2R 事件另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", required=True, help="RabbitMQ 的 AMQP URL：機台事件改從 r2r.eap-events 收")
    args = parser.parse_args(argv)
    token = os.environ.get("R2R_SERVICE_TOKEN", "")
    if len(token) < 32:
        print("需要設定 R2R_SERVICE_TOKEN（至少 32 字元）", file=sys.stderr)
        return 2
    http_host, _, http_port = args.http.rpartition(":")
    service = R2rService(args.amqp, R2rEngine(state_file=args.state), token,
                         (http_host or "127.0.0.1", int(http_port)), args.log)

    done = threading.Event()
    signal.signal(signal.SIGINT, lambda *_: done.set())
    if hasattr(signal, "SIGBREAK"):
        signal.signal(signal.SIGBREAK, lambda *_: done.set())
    service.start()
    print(f"R2R HTTP http://{args.http}，狀態檔 {args.state}")
    try:
        # Windows 上沒有逾時的 wait 收不到 Ctrl+C，所以分段等
        while not done.wait(0.5):
            pass
    finally:
        service.stop()
        print(json.dumps(service.engine.snapshot()["counts"], ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
