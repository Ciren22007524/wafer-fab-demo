"""即時服務：從 RabbitMQ 的 yield.eap-events 收機台事件，結果發到 fab.events，批次訊號發到 mes.requests。"""
import argparse
import json
import signal
import sys
import threading
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "services" / "defect-inspection"))
sys.path.insert(0, str(ROOT / "services" / "common"))

import fabbus  # noqa: E402
from pattern_monitor import PatternMonitor, utc_now  # noqa: E402

MODEL_FILE = ROOT / "output" / "wafer_cnn.pt"


class CnnClassifier:
    """defect-inspection 的 CNN，前處理和訓練時相同（classify_eap_maps.to_model_input）。"""

    def __init__(self, model_file=MODEL_FILE):
        import torch
        from classify_eap_maps import to_model_input
        from lswmd import CLASSES
        from model import WaferCNN

        if not Path(model_file).exists():
            raise FileNotFoundError(f"找不到 {model_file}，先執行 services/defect-inspection/train.py")
        self.torch, self.prepare, self.classes = torch, to_model_input, CLASSES
        self.model = WaferCNN(len(CLASSES))
        self.model.load_state_dict(torch.load(model_file, map_location="cpu"))
        self.model.eval()

    def __call__(self, wafer_map):
        batch = self.torch.tensor(self.prepare(wafer_map))[None, None, :, :]
        with self.torch.no_grad():
            probabilities = self.torch.softmax(self.model(batch), dim=1)[0].numpy()
        best = int(probabilities.argmax())
        return self.classes[best], float(probabilities[best])


class YieldService:
    def __init__(self, amqp, monitor, log_file=None, echo=print):
        self.monitor = monitor
        self.log_file = Path(log_file) if log_file else None
        self.echo = echo
        self.published = 0
        self.bus = fabbus.ServiceBus(amqp, "yield", on_event=self.process, log=echo)
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)

    def process(self, area, event):
        if not isinstance(event, dict):
            return
        alarms = self.monitor.handle(event)
        for wafer in self.monitor.classified:
            self._log({"kind": "WAFER_CLASSIFIED", "at": utc_now(), **wafer})
            if wafer["pattern"] != "none":
                self.echo(f"  {wafer['equipmentId']} {wafer['chamber']} {wafer['waferId']} {wafer['pattern']} ({wafer['confidence']})")
        for out in alarms:
            self.bus.publish(area, out["equipmentId"], out, message_id=out["yieldEventId"], kind=out["kind"])
            signal = lot_signal_for(out)
            if signal:
                self.bus.send_lot_signal(signal)
            self.published += 1
            self._log(out)
            self.echo(describe(out))

    def _log(self, record):
        if self.log_file:
            with self.log_file.open("a", encoding="utf-8") as f:
                f.write(json.dumps(record, ensure_ascii=False) + "\n")

    def start(self):
        self.bus.start()

    def stop(self):
        self.bus.stop()


HOLD_REASON = "YIELD_PATTERN"


def summarize(out):
    """給 MES 的一行，例如「PM2 Edge-Ring 3/5 wafers (LOT-0001-02,LOT-0001-04,LOT-0001-06) confidence 0.91」。"""
    parts = [out[name] for name in ("chamber", "pattern") if isinstance(out.get(name), str)]
    window = out.get("window") or {}
    if isinstance(window.get("hits"), int) and isinstance(window.get("seen"), int):
        parts.append(f"{window['hits']}/{window['seen']} wafers")
        if isinstance(window.get("wafers"), list):
            parts.append("(" + ",".join(w for w in window["wafers"] if isinstance(w, str)) + ")")
    if isinstance(out.get("confidence"), (int, float)):
        parts.append(f"confidence {out['confidence']:.2f}")
    return " ".join(parts)


def lot_signal_for(out):
    """有批號的良率事件通知 MES：帶 HOLD_LOT 的要求 hold（YIELD_PATTERN），其他只記履歷。"""
    if not out.get("lotId"):
        return None
    return fabbus.lot_signal("YIELD", kind=out["kind"], action="HOLD_LOT" if out.get("action") == "HOLD_LOT" else "RECORD",
                             reason_code=HOLD_REASON, lot_id=out["lotId"], wafer_id=out.get("waferId"),
                             equipment_id=out.get("equipmentId"), chamber=out.get("chamber"), summary=summarize(out),
                             source_event_id=out["yieldEventId"], at=out.get("detectedAt"))


def describe(out):
    window = out["window"]
    action = f" → {out['action']} {out['lotId']}" if out.get("action") else ""
    return (f"[{out['kind']}] {out['equipmentId']} {out['chamber']} {out['pattern']} "
            f"{window['hits']}/{window['seen']} 片（{', '.join(window['wafers'])}）{action}")


def main(argv=None):
    parser = argparse.ArgumentParser(description="良率監控：CNN 分類晶圓圖，同一 chamber 連續出現同一種缺陷形狀就要求 hold")
    parser.add_argument("--window", type=int, default=5, help="每個 chamber 看最近幾片")
    parser.add_argument("--min-hits", type=int, default=3, help="最近幾片裡有幾片同形狀就 ALARM")
    parser.add_argument("--min-confidence", type=float, default=0.6, help="CNN 信心低於這個值當成 none")
    parser.add_argument("--model", default=str(MODEL_FILE), help="CNN 權重檔")
    parser.add_argument("--log", help="分類結果與 YIELD_ALARM 另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", required=True, help="RabbitMQ 的 AMQP URL：機台事件改從 yield.eap-events 收")
    args = parser.parse_args(argv)
    monitor = PatternMonitor(CnnClassifier(args.model), args.window, args.min_hits, args.min_confidence)
    service = YieldService(args.amqp, monitor, args.log)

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
        print(json.dumps(monitor.snapshot(), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    sys.exit(main())
