"""FDC 服務：訂閱 EAP 的機台事件，用 SPC 管制圖判斷 chamber 量測值，異常時發布 FDC 事件。

    poetry run python services/fdc/fdc_service.py --broker localhost:1883

- 訂閱 fab/+/+/events（QoS 1），用固定的 client id 與 clean_session=False：
  FDC 停機期間 broker 會替它保留 QoS 1 的事件，重新連線後補收。
- 發布到 fab/{area}/{equipmentId}/fdc（QoS 1），格式見 contracts/fdc-events.md。
- 自己的在線狀態發布在 fab/fdc/status（retained，異常斷線時由 Last Will 代發 OFFLINE）。
- 加 --log 時每筆 FDC 事件另外附加到 JSONL 檔。
- 加 --amqp 時（RabbitMQ 搬遷階段 2，docs/adr/0001-rabbitmq-message-bus.md）改從 RabbitMQ 的 fdc.eap-events 收機台事件，
  結果同時發到 MQTT（MES 還在用）與 fab.events（routing key fdc.{area}.{equipmentId}），心跳發到 fab.status。
"""
import argparse
import json
import signal
import sys
import threading
from pathlib import Path

import paho.mqtt.client as mqtt

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from engine import FdcEngine, utc_now  # noqa: E402

EVENTS_TOPIC = "fab/+/+/events"
STATUS_TOPIC = "fab/fdc/status"
CLIENT_ID = "fdc-service"


def fdc_topic(events_topic):
    """fab/etch/ETCH-DEMO-01/events → fab/etch/ETCH-DEMO-01/fdc"""
    parts = events_topic.split("/")
    if len(parts) != 4 or parts[0] != "fab" or parts[3] != "events":
        return None
    return "/".join(parts[:3] + ["fdc"])


class FdcService:
    def __init__(self, host, port, engine, log_file=None, client_id=CLIENT_ID, echo=print, amqp=None):
        self.engine = engine
        self.log_file = Path(log_file) if log_file else None
        self.echo = echo
        self.subscribed = threading.Event()
        self.published = 0
        # 有 RabbitMQ 時機台事件從 fdc.eap-events 收；MQTT 只用來發結果給 MES，不需要保留 session
        self.bus = fabbus.ServiceBus(amqp, "fdc", on_event=self.process, log=echo) if amqp else None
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
        return json.dumps({"state": state, "service": "fdc", "at": utc_now()})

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
        target = fdc_topic(message.topic)
        try:
            event = json.loads(message.payload)
        except (ValueError, UnicodeDecodeError):
            self.echo(f"略過無法解析的訊息：{message.topic}")
            return
        if target is None:
            return
        self.process(target.split("/")[1], event)

    def process(self, area, event):
        """處理一筆機台事件（MQTT 或 RabbitMQ），結果發到 fab/{area}/{equipmentId}/fdc，有 RabbitMQ 時也發到 fab.events。"""
        if not isinstance(event, dict):
            return
        for out in self.engine.handle(event):
            payload = json.dumps(out, ensure_ascii=False)
            self.client.publish(f"fab/{area}/{out['equipmentId']}/fdc", payload, qos=1)
            if self.bus:
                self.bus.publish(area, out["equipmentId"], out, message_id=out["fdcEventId"], kind=out["kind"])
            signal = lot_signal_for(out)
            if signal:
                fabbus.send_lot_signal(signal, bus=self.bus, mqtt_client=self.client)
            self.published += 1
            if self.log_file:
                with self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            self.echo(describe(out))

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
    """每筆有批號的 FDC 事件都通知 MES：帶 HOLD_LOT 的要求 hold（FDC_OOC），其他只記履歷。"""
    if not out.get("lotId"):
        return None
    return fabbus.lot_signal("FDC", kind=out["kind"], action="HOLD_LOT" if out.get("action") == "HOLD_LOT" else "RECORD",
                             reason_code=HOLD_REASON, lot_id=out["lotId"], wafer_id=out.get("waferId"),
                             equipment_id=out.get("equipmentId"), chamber=out.get("chamber"), summary=summarize(out),
                             source_event_id=out["fdcEventId"], at=out.get("detectedAt"))


def describe(out):
    rules = "、".join(r["rule"] for r in out["rules"])
    action = f" → {out['action']} {out['lotId']}" if out.get("action") else ""
    return (f"[{out['severity']}] {out['equipmentId']} {out.get('chamber')} {out.get('waferId')} "
            f"{out['value']} {out.get('unit', '')}（{out['limits']['lcl']}–{out['limits']['ucl']}）{rules}{action}")


def main(argv=None):
    parser = argparse.ArgumentParser(description="FDC：SPC 管制圖判斷 EAP 的量測事件")
    parser.add_argument("--broker", default="localhost:1883", help="MQTT broker，host:port")
    parser.add_argument("--baseline", type=int, default=30,
                        help="每個管制圖用前幾筆量測算界限（Phase I）；越少越快開始監控，但界限估得越不準、誤報越多")
    parser.add_argument("--min-sigma", type=float, default=0.01, help="σ 的下限，避免界限過窄")
    parser.add_argument("--log", help="FDC 事件另外附加到這個 JSONL 檔")
    parser.add_argument("--amqp", help="RabbitMQ 的 AMQP URL：機台事件改從 fdc.eap-events 收（例如 amqp://fdc:…@127.0.0.1:5672/%%2Ffab）")
    args = parser.parse_args(argv)
    host, _, port = args.broker.rpartition(":")
    service = FdcService(host or "localhost", int(port), FdcEngine(args.baseline, args.min_sigma), args.log, amqp=args.amqp)

    done = threading.Event()
    signal.signal(signal.SIGINT, lambda *_: done.set())
    service.start()
    try:
        # Windows 上沒有逾時的 wait 收不到 Ctrl+C，所以分段等
        while not done.wait(0.5):
            pass
    finally:
        service.stop()
        print(json.dumps(service.engine.snapshot(), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    sys.exit(main())
