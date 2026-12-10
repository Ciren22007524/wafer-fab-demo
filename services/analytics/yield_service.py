"""即時良率監控服務：訂閱 EAP 的 WAFER_MAP，用 CNN 分類晶圓圖，同一個 chamber 連續出現同一種缺陷形狀就要求 MES hold。

    poetry run python services/analytics/yield_service.py --broker localhost:1883

- 訂閱 fab/+/+/events（QoS 1），固定 client id、clean_session=False：服務停機期間 broker 會保留事件，重連後補收。
- 發布到 fab/{area}/{equipmentId}/yield（QoS 1），格式見 contracts/yield-events.md。
- 自己的在線狀態發布在 fab/yield/status（retained，異常斷線時由 Last Will 代發 OFFLINE）。
- 加 --log 時每片的分類結果與每筆 YIELD_ALARM 另外附加到 JSONL 檔，給離線分析用。
- 模型是 defect-inspection 用 WM-811K 訓練的 CNN（output/wafer_cnn.pt），先執行 train.py。
- 加 --amqp 時（RabbitMQ 搬遷階段 2，docs/adr/0001-rabbitmq-message-bus.md）改從 RabbitMQ 的 yield.eap-events 收機台事件，
  結果同時發到 MQTT（MES 還在用）與 fab.events（routing key yield.{area}.{equipmentId}），心跳發到 fab.status。
"""
import argparse
import json
import signal
import sys
import threading
from pathlib import Path

import paho.mqtt.client as mqtt

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "services" / "defect-inspection"))
sys.path.insert(0, str(ROOT / "services" / "common"))

import fabbus  # noqa: E402
from pattern_monitor import PatternMonitor, utc_now  # noqa: E402

EVENTS_TOPIC = "fab/+/+/events"
STATUS_TOPIC = "fab/yield/status"
CLIENT_ID = "yield-service"
MODEL_FILE = ROOT / "output" / "wafer_cnn.pt"


def yield_topic(events_topic):
    """fab/etch/ETCH-DEMO-01/events → fab/etch/ETCH-DEMO-01/yield"""
    parts = events_topic.split("/")
    if len(parts) != 4 or parts[0] != "fab" or parts[3] != "events":
        return None
    return "/".join(parts[:3] + ["yield"])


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
    def __init__(self, host, port, monitor, log_file=None, client_id=CLIENT_ID, echo=print, amqp=None):
        self.monitor = monitor
        self.log_file = Path(log_file) if log_file else None
        self.echo = echo
        self.subscribed = threading.Event()
        self.published = 0
        # 有 RabbitMQ 時機台事件從 yield.eap-events 收；MQTT 只用來發結果給 MES，不需要保留 session
        self.bus = fabbus.ServiceBus(amqp, "yield", on_event=self.process, log=echo) if amqp else None
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=client_id, clean_session=self.bus is not None)
        self.client.will_set(STATUS_TOPIC, self._status("OFFLINE"), qos=1, retain=True)
        self.client.on_connect = self._on_connect
        self.client.on_message = self._on_message
        self.client.reconnect_delay_set(min_delay=1, max_delay=30)
        self.host, self.port = host, port
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)

    @staticmethod
    def _status(state):
        return json.dumps({"state": state, "service": "yield", "at": utc_now()})

    def _on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            self.echo(f"無法連上 broker：{reason_code}")
            return
        client.publish(STATUS_TOPIC, self._status("ONLINE"), qos=1, retain=True)
        if self.bus is None:
            client.subscribe(EVENTS_TOPIC, qos=1)
            self.echo(f"已連上 broker，訂閱 {EVENTS_TOPIC}")
        else:
            self.echo("已連上 MQTT broker（只發布結果；機台事件從 RabbitMQ 收）")
        self.subscribed.set()

    def _on_message(self, client, userdata, message):
        target = yield_topic(message.topic)
        try:
            event = json.loads(message.payload)
        except (ValueError, UnicodeDecodeError):
            self.echo(f"略過無法解析的訊息：{message.topic}")
            return
        if target is None:
            return
        self.process(target.split("/")[1], event)

    def process(self, area, event):
        """處理一筆機台事件（MQTT 或 RabbitMQ），結果發到 fab/{area}/{equipmentId}/yield，有 RabbitMQ 時也發到 fab.events。"""
        if not isinstance(event, dict):
            return
        alarms = self.monitor.handle(event)
        for wafer in self.monitor.classified:
            self._log({"kind": "WAFER_CLASSIFIED", "at": utc_now(), **wafer})
            if wafer["pattern"] != "none":
                self.echo(f"  {wafer['equipmentId']} {wafer['chamber']} {wafer['waferId']} {wafer['pattern']} ({wafer['confidence']})")
        for out in alarms:
            payload = json.dumps(out, ensure_ascii=False)
            self.client.publish(f"fab/{area}/{out['equipmentId']}/yield", payload, qos=1)
            if self.bus:
                self.bus.publish(area, out["equipmentId"], out, message_id=out["yieldEventId"], kind=out["kind"])
            signal = lot_signal_for(out)
            if signal:
                fabbus.send_lot_signal(signal, bus=self.bus, mqtt_client=self.client)
            self.published += 1
            self._log(out)
            self.echo(describe(out))

    def _log(self, record):
        if self.log_file:
            with self.log_file.open("a", encoding="utf-8") as f:
                f.write(json.dumps(record, ensure_ascii=False) + "\n")

    def start(self):
        self.client.connect_async(self.host, self.port, keepalive=30)
        self.client.loop_start()
        if self.bus:
            self.bus.start()

    def stop(self):
        if self.bus:
            self.bus.stop()
        info = self.client.publish(STATUS_TOPIC, self._status("OFFLINE"), qos=1, retain=True)
        info.wait_for_publish(timeout=5)
        self.client.disconnect()
        self.client.loop_stop()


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
    parser.add_argument("--broker", default="localhost:1883", help="MQTT broker，host:port")
    parser.add_argument("--window", type=int, default=5, help="每個 chamber 看最近幾片")
    parser.add_argument("--min-hits", type=int, default=3, help="最近幾片裡有幾片同形狀就 ALARM")
    parser.add_argument("--min-confidence", type=float, default=0.6, help="CNN 信心低於這個值當成 none")
    parser.add_argument("--model", default=str(MODEL_FILE), help="CNN 權重檔")
    parser.add_argument("--log", help="分類結果與 YIELD_ALARM 另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", help="RabbitMQ 的 AMQP URL：機台事件改從 yield.eap-events 收")
    args = parser.parse_args(argv)
    host, _, port = args.broker.rpartition(":")
    monitor = PatternMonitor(CnnClassifier(args.model), args.window, args.min_hits, args.min_confidence)
    service = YieldService(host or "localhost", int(port), monitor, args.log, amqp=args.amqp)

    done = threading.Event()
    signal.signal(signal.SIGINT, lambda *_: done.set())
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
