"""即時服務：從 RabbitMQ 的 fdc.eap-events 收機台事件，結果發到 fab.events，批次訊號發到 mes.requests。"""
import argparse
import json
import signal
import sys
import threading
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from engine import FdcEngine  # noqa: E402
from trace_fdc import TraceEngine  # noqa: E402



class FdcService:
    def __init__(self, amqp, engine, log_file=None, echo=print, trace_engine=None):
        self.engine = engine
        self.log_file = Path(log_file) if log_file else None
        self.echo = echo
        self.published = 0
        self.bus = fabbus.ServiceBus(amqp, "fdc", on_event=self.process, log=echo)
        # 感測訊號走自己的 queue（fdc.trace），不會拖慢事件
        self.trace_engine = trace_engine
        self.traces = (fabbus.Consumer(amqp, "fdc-trace", self._on_trace, queue="fdc.trace", log=echo) if trace_engine else None)
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)

    def process(self, area, event):
        if not isinstance(event, dict):
            return
        self.publish(area, self.engine.handle(event))

    def _on_trace(self, message):
        key = fabbus.parse_event_key(message.routing_key)
        if key is None:
            raise fabbus.Drop(f"unexpected routing key {message.routing_key}")
        self.publish(key[1], self.trace_engine.handle(message.body))

    def publish(self, area, events):
        for out in events:
            payload = json.dumps(out, ensure_ascii=False)
            self.bus.publish(area, out["equipmentId"], out, message_id=out["fdcEventId"], kind=out["kind"])
            signal = lot_signal_for(out)
            if signal:
                self.bus.send_lot_signal(signal)
            self.published += 1
            if self.log_file:
                with self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            self.echo(describe(out))

    def start(self):
        self.bus.start()
        if self.traces:
            self.traces.start()

    def stop(self):
        if self.traces:
            self.traces.stop()
        self.bus.stop()


HOLD_REASON = "FDC_OOC"


def summarize(out):
    """給 MES hold 註解與履歷的一行，例如「PM1 chamberPressure 45 mTorr BEYOND_3_SIGMA (30.1–30.7)」。"""
    parts = [out[name] for name in ("chamber", "parameter") if isinstance(out.get(name), str)]
    if isinstance(out.get("value"), (int, float)):
        parts.append(fabbus.number(out["value"]) + (f" {out['unit']}" if out.get("unit") else ""))
    rules = [r["rule"] for r in out.get("rules") or [] if isinstance(r, dict) and isinstance(r.get("rule"), str)]
    if out.get("rules") is not None:
        parts.append(",".join(rules))
    limits = out.get("limits") or {}
    if "lcl" in limits and "ucl" in limits:
        parts.append(f"({fabbus.number(limits['lcl'])}–{fabbus.number(limits['ucl'])})")
    return " ".join(parts)


def lot_signal_for(out):
    """每筆有批號的 FDC 警報與警告都通知 MES：帶 HOLD_LOT 的要求 hold（FDC_OOC），其他只記履歷。"""
    if not out.get("lotId") or out.get("severity") == "INFO":
        return None
    return fabbus.lot_signal("FDC", kind=out["kind"], action="HOLD_LOT" if out.get("action") == "HOLD_LOT" else "RECORD",
                             reason_code=HOLD_REASON, lot_id=out["lotId"], wafer_id=out.get("waferId"),
                             equipment_id=out.get("equipmentId"), chamber=out.get("chamber"), summary=summarize(out),
                             source_event_id=out["fdcEventId"], at=out.get("detectedAt"))


def describe(out):
    if "limits" not in out:
        return f"[{out['severity']}] {out['equipmentId']} {out.get('waferId')} {out.get('reason', '')} {out.get('samples', '')}"
    rules = "、".join(r["rule"] for r in out["rules"])
    action = f" → {out['action']} {out['lotId']}" if out.get("action") else ""
    return (f"[{out['severity']}] {out['equipmentId']} {out.get('chamber')} {out.get('waferId')} "
            f"{out['value']} {out.get('unit', '')}（{out['limits']['lcl']}–{out['limits']['ucl']}）{rules}{action}")


def main(argv=None):
    parser = argparse.ArgumentParser(description="FDC：SPC 管制圖判斷 EAP 的量測事件")
    parser.add_argument("--baseline", type=int, default=30,
                        help="每個管制圖用前幾筆量測算界限（Phase I）；越少越快開始監控，但界限估得越不準、誤報越多")
    parser.add_argument("--min-sigma", type=float, default=0.01, help="σ 的下限，避免界限過窄")
    parser.add_argument("--trace-limits", help="感測訊號的界限檔（bosch_data.py 產生的 fdc-limits.json）；有給才收 fdc.trace")
    parser.add_argument("--log", help="FDC 事件另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", required=True, help="RabbitMQ 的 AMQP URL：機台事件改從 fdc.eap-events 收（例如 amqp://fdc:…@127.0.0.1:5672/%%2Ffab）")
    args = parser.parse_args(argv)
    traces = TraceEngine(json.loads(Path(args.trace_limits).read_text(encoding="utf-8"))) if args.trace_limits else None
    service = FdcService(args.amqp, FdcEngine(args.baseline, args.min_sigma), args.log, trace_engine=traces)

    done = threading.Event()
    signal.signal(signal.SIGINT, lambda *_: done.set())
    if hasattr(signal, "SIGBREAK"):
        signal.signal(signal.SIGBREAK, lambda *_: done.set())
    service.start()
    try:
        # Windows 上沒有逾時的 wait 收不到 Ctrl+C，所以分段等
        while not done.wait(0.5):
            pass
    finally:
        service.stop()
        print(json.dumps((traces or service.engine).snapshot(), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    sys.exit(main())
