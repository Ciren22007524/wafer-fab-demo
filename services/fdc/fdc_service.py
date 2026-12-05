"""FDC 服務：訂閱 EAP 的機台事件，用 SPC 管制圖判斷 chamber 量測值，異常時發布 FDC 事件。

    poetry run python services/fdc/fdc_service.py --broker localhost:1883

- 訂閱 fab/+/+/events（QoS 1），用固定的 client id 與 clean_session=False：
  FDC 停機期間 broker 會替它保留 QoS 1 的事件，重新連線後補收。
- 發布到 fab/{area}/{equipmentId}/fdc（QoS 1），格式見 contracts/fdc-events.md。
- 自己的在線狀態發布在 fab/fdc/status（retained，異常斷線時由 Last Will 代發 OFFLINE）。
- 加 --log 時每筆 FDC 事件另外附加到 JSONL 檔。
"""
import argparse
import json
import signal
import sys
import threading
from pathlib import Path

import paho.mqtt.client as mqtt

from engine import FdcEngine, utc_now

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
    def __init__(self, host, port, engine, log_file=None, client_id=CLIENT_ID, echo=print):
        self.engine = engine
        self.log_file = Path(log_file) if log_file else None
        self.echo = echo
        self.subscribed = threading.Event()
        self.published = 0
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=client_id, clean_session=False)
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
        client.subscribe(EVENTS_TOPIC, qos=1)
        self.echo(f"已連上 broker，訂閱 {EVENTS_TOPIC}")
        self.subscribed.set()

    def _on_message(self, client, userdata, message):
        target = fdc_topic(message.topic)
        try:
            event = json.loads(message.payload)
        except (ValueError, UnicodeDecodeError):
            self.echo(f"略過無法解析的訊息：{message.topic}")
            return
        if target is None or not isinstance(event, dict):
            return
        for out in self.engine.handle(event):
            payload = json.dumps(out, ensure_ascii=False)
            client.publish(target, payload, qos=1)
            self.published += 1
            if self.log_file:
                with self.log_file.open("a", encoding="utf-8") as f:
                    f.write(payload + "\n")
            self.echo(describe(out))

    def start(self):
        self.client.connect_async(self.host, self.port, keepalive=30)
        self.client.loop_start()

    def stop(self):
        info = self.client.publish(STATUS_TOPIC, self._status("OFFLINE"), qos=1, retain=True)
        info.wait_for_publish(timeout=5)
        self.client.disconnect()
        self.client.loop_stop()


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
    args = parser.parse_args(argv)
    host, _, port = args.broker.rpartition(":")
    service = FdcService(host or "localhost", int(port), FdcEngine(args.baseline, args.min_sigma), args.log)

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
