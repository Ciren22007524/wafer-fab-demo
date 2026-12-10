"""儀表板的即時資料：訂閱 fab/#，把 EAP、FDC、良率、R2R 事件整理成畫面要用的樣子。

只看、不判斷：管制界限來自 FDC 事件裡的 limits，缺陷形狀來自良率監控的分類紀錄（JSONL），
R2R 的「沒有 R2R 時」估計值與建議的蝕刻時間來自 R2R 事件，
儀表板自己不重算，畫面和真正做判斷的服務才不會不一致。

資料來源二選一：MQTT（FabSubscriber，訂閱 fab/#），或 RabbitMQ（AmqpSubscriber，設了 FAB_AMQP_URL 時；
只看用的 exclusive queue 綁 fab.events 與 fab.status，見 docs/adr/0001-rabbitmq-message-bus.md）。
"""
import json
import sys
import threading
import time
from collections import OrderedDict, defaultdict, deque
from pathlib import Path

import paho.mqtt.client as mqtt

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402

SERVICE_TOPICS = {
    "fab/fdc/status": "fdc",
    "fab/yield/status": "yield",
    "fab/r2r/status": "r2r",
    "fab/dispatch/status": "dispatch",
}
FEED_KINDS = {
    "PROCESS_STARTED", "PROCESS_COMPLETED", "PROCESS_STATE", "ALARM_SET", "ALARM_CLEAR", "CONNECTION",
    "RMS_CHECK", "CARRIER_CHECK",
}


def decode_map(lines):
    """EAP 晶圓圖字串 → 0 晶圓外、1 良品、2 缺陷（和 WM-811K 相同）。"""
    codes = {".": 0, "1": 1, "X": 2}
    return [[codes.get(ch, 0) for ch in line] for line in lines]


def _describe(event):
    kind = event.get("kind")
    if kind == "PROCESS_STATE":
        return f"機台 {event.get('processState')}"
    if kind in ("PROCESS_STARTED", "PROCESS_COMPLETED"):
        return f"{event.get('lotId')} {event.get('ppid', '')}".strip()
    if kind in ("ALARM_SET", "ALARM_CLEAR"):
        return f"ALID {event.get('alid')} {event.get('alarmText', '')}".strip()
    if kind == "CONNECTION":
        return "HSMS 連線" if event.get("connected") else "HSMS 斷線"
    if kind in ("RMS_CHECK", "CARRIER_CHECK"):
        return "通過" if event.get("ok") else f"未通過：{event.get('reason', '')}"
    return ""


class FabState:
    """執行緒安全：MQTT 的背景執行緒呼叫 apply()，畫面用 snapshot() 讀一份複本。"""

    def __init__(self, points=300, alarms=200, maps=48, feed=200, stale=None):
        self._lock = threading.Lock()
        self.stale = stale  # RabbitMQ 心跳：超過幾秒沒收到就當作離線（MQTT 用 retained + Last Will，不需要）
        self._seen = OrderedDict()
        self._points = points
        self.status = {}
        self.measurements = defaultdict(lambda: deque(maxlen=self._points))
        self.limits = {}
        self.ppid = {}
        self.alarms = deque(maxlen=alarms)
        self.maps = OrderedDict()
        self.max_maps = maps
        self.feed = deque(maxlen=feed)
        self.counts = defaultdict(int)
        # R2R：每個「機台 × chamber × 配方」一串量測（R2R_UPDATE），重設的位置，最近的建議
        self.r2r = defaultdict(lambda: deque(maxlen=self._points))
        self.r2r_resets = defaultdict(list)
        self.recommendations = deque(maxlen=20)
        # 派工：每次派工、PM 的紀錄（排隊表另外用 HTTP 問派工服務）
        self.dispatches = deque(maxlen=50)

    # ---------- 收訊 ----------

    def apply(self, topic, payload):
        try:
            event = json.loads(payload)
        except (ValueError, UnicodeDecodeError):
            return
        if not isinstance(event, dict):
            return
        with self._lock:
            if topic.endswith("/status"):
                self._status(topic, event)
            else:
                self._event(topic.rsplit("/", 1)[-1], event)

    # RabbitMQ routing key 第一段（發布者）對應 MQTT topic 最後一段
    SOURCES = {"eap": "events", "fdc": "fdc", "yield": "yield", "r2r": "r2r", "dispatch": "dispatch"}

    def apply_amqp(self, exchange, routing_key, event):
        """RabbitMQ 收到的一筆：fab.events 的 `{source}.{area}.{equipmentId}`，或 fab.status 的心跳（`fdc`、`eap.{equipmentId}`）。"""
        if not isinstance(event, dict):
            return
        with self._lock:
            if exchange == fabbus.STATUS:
                source = routing_key.split(".", 1)[0]
                self._set_status(source, event)
                return
            key = fabbus.parse_event_key(routing_key)
            if key and key[0] in self.SOURCES:
                self._event(self.SOURCES[key[0]], event)

    def _event(self, kind, event):
        if kind == "events":
            self._eap(event)
        elif kind == "fdc":
            self._fdc(event)
        elif kind == "yield":
            self._yield(event)
        elif kind == "r2r":
            self._r2r(event)
        elif kind == "dispatch":
            self._dispatch(event)

    def _first_time(self, event_id):
        """重送（QoS 1、重連補收）的事件只算一次；沒有 ID 的照收。"""
        if not event_id:
            return True
        if event_id in self._seen:
            return False
        self._seen[event_id] = None
        if len(self._seen) > 5000:
            self._seen.popitem(last=False)
        return True

    def _status(self, topic, event):
        self._set_status(SERVICE_TOPICS.get(topic) or ("eap" if topic.count("/") == 3 else topic), event)

    def _set_status(self, name, event):
        self.status[name] = {"state": event.get("state"), "at": event.get("at"), "seen": time.monotonic()}

    def _statuses(self):
        now = time.monotonic()
        out = {}
        for name, entry in self.status.items():
            entry = dict(entry)
            seen = entry.pop("seen")
            if self.stale is not None and entry["state"] == "ONLINE" and now - seen > self.stale:
                entry["state"] = "STALE"
            out[name] = entry
        return out

    def _eap(self, event):
        if not self._first_time(event.get("eventId")):
            return
        kind = event.get("kind")
        self.counts["events"] += 1
        at = event.get("equipmentTime") or event.get("receivedAt")
        equipment = event.get("equipmentId")
        if kind == "PROCESS_STARTED":
            self.ppid[(equipment, event.get("lotId"))] = event.get("ppid")
        elif kind == "MEASUREMENT" and isinstance(event.get("value"), (int, float)):
            key = (equipment, event.get("location"))
            series = self.measurements[key]
            ppid = self.ppid.get((equipment, event.get("lotId")))
            limits = self.limits.get((*key, ppid), {})
            series.append({
                "n": (series[-1]["n"] + 1) if series else 1,
                "at": at, "eventId": event.get("eventId"), "equipmentId": equipment, "chamber": event.get("location"),
                "ppid": ppid, "lotId": event.get("lotId"), "waferId": event.get("waferId"), "slot": event.get("slot"),
                "value": event["value"], "unit": event.get("unit"),
                "center": limits.get("center"), "ucl": limits.get("ucl"), "lcl": limits.get("lcl"),
                "fdc": None, "rules": "",
            })
        elif kind == "WAFER_MAP" and event.get("waferMap"):
            wafer = event.get("waferId")
            previous = self.maps.pop(wafer, {})
            self.maps[wafer] = {
                **previous, "waferId": wafer, "lotId": event.get("lotId"), "equipmentId": equipment,
                "chamber": event.get("location"), "defectDies": event.get("defectDies"), "at": at,
                "map": decode_map(event["waferMap"]),
            }
            while len(self.maps) > self.max_maps:
                self.maps.popitem(last=False)
        if kind in FEED_KINDS:
            severity = "ALARM" if kind == "ALARM_SET" or event.get("ok") is False else "INFO"
            self.feed.append({"at": at, "source": "EAP", "kind": kind, "severity": severity,
                              "lotId": event.get("lotId"), "waferId": event.get("waferId"), "detail": _describe(event)})

    def _fdc(self, event):
        if not self._first_time(event.get("fdcEventId")):
            return
        self.counts["fdc"] += 1
        key = (event.get("equipmentId"), event.get("chamber"), event.get("ppid"))
        if event.get("limits"):
            self.limits[key] = event["limits"]
        source = (event.get("source") or {}).get("eventId")
        for point in self.measurements.get(key[:2], ()):
            if point["eventId"] == source:
                point["fdc"] = event.get("severity")
                point["rules"] = ", ".join(r.get("rule", "") for r in event.get("rules", []))
            # 界限是 Phase I 結束後才有的：補到同配方、還沒有界限的點上，管制圖才畫得出整條線
            if point["ppid"] == key[2] and point["ucl"] is None and event.get("limits"):
                point.update(center=event["limits"].get("center"), ucl=event["limits"].get("ucl"), lcl=event["limits"].get("lcl"))
        rules = ", ".join(r.get("rule", "") for r in event.get("rules", []))
        self.alarms.append({
            "at": event.get("detectedAt"), "source": "FDC", "kind": event.get("kind"), "severity": event.get("severity"),
            "equipmentId": event.get("equipmentId"), "chamber": event.get("chamber"), "lotId": event.get("lotId"),
            "waferId": event.get("waferId"), "action": event.get("action"),
            "detail": f"{event.get('parameter')} {event.get('value')} {event.get('unit', '')} {rules}".strip(),
        })

    def _yield(self, event):
        if not self._first_time(event.get("yieldEventId")):
            return
        self.counts["yield"] += 1
        window = event.get("window") or {}
        for wafer in window.get("wafers", []):
            if wafer in self.maps:
                self.maps[wafer]["alarm"] = True
        self.alarms.append({
            "at": event.get("detectedAt"), "source": "YIELD", "kind": event.get("kind"), "severity": event.get("severity"),
            "equipmentId": event.get("equipmentId"), "chamber": event.get("chamber"), "lotId": event.get("lotId"),
            "waferId": event.get("waferId"), "action": event.get("action"),
            "detail": f"{event.get('pattern')} {window.get('hits')}/{window.get('size')} 片，信心 {event.get('confidence')}",
        })

    def _r2r(self, event):
        if not self._first_time(event.get("r2rEventId")):
            return
        self.counts["r2r"] += 1
        kind = event.get("kind")
        key = (event.get("equipmentId"), event.get("chamber"), event.get("ppid"))
        series = self.r2r[key]
        spec = event.get("spec") or {}
        if kind == "R2R_UPDATE":
            series.append({
                "n": (series[-1]["n"] + 1) if series else 1, "at": event.get("detectedAt"),
                "equipmentId": key[0], "chamber": key[1], "ppid": key[2], "lotId": event.get("lotId"),
                "waferId": event.get("waferId"), "value": event.get("value"), "openLoop": event.get("openLoopValue"),
                "etchTimeS": event.get("etchTimeS"), "nextEtchTimeS": event.get("nextEtchTimeS"), "bias": event.get("bias"),
                "target": spec.get("target"), "lsl": spec.get("lsl"), "usl": spec.get("usl"), "oos": False,
            })
        elif kind == "R2R_ALARM":
            for point in reversed(series):
                if point["waferId"] == event.get("waferId"):
                    point["oos"] = True
                    break
        elif kind == "R2R_RESET":
            self.r2r_resets[key].append({"after": series[-1]["n"] if series else 0, "at": event.get("detectedAt"),
                                         "reason": event.get("reason")})
        elif kind == "R2R_RECOMMENDATION":
            self.recommendations.append({"at": event.get("detectedAt"), "lotId": event.get("lotId"), "ppid": event.get("ppid"),
                                         "operation": event.get("operation"), "parameters": dict(event.get("parameters") or {}),
                                         "threads": list(event.get("threads") or [])})
        if kind in ("R2R_ALARM", "R2R_WARNING"):
            value = f"{event.get('value')} {event.get('unit', '')} " if event.get("value") is not None else ""
            self.alarms.append({
                "at": event.get("detectedAt"), "source": "R2R", "kind": kind, "severity": event.get("severity"),
                "equipmentId": key[0], "chamber": key[1], "lotId": event.get("lotId"), "waferId": event.get("waferId"),
                "action": event.get("action"),
                "detail": f"{event.get('parameter', '')} {value}{event.get('reason', '')}".strip(),
            })
        if kind in ("R2R_RECOMMENDATION", "R2R_RESET"):
            detail = ("、".join(f"{k}={v}" for k, v in (event.get("parameters") or {}).items()) if kind == "R2R_RECOMMENDATION"
                      else f"{key[1]} {event.get('reason')} → {event.get('nextEtchTimeS')} s")
            self.feed.append({"at": event.get("detectedAt"), "source": "R2R", "kind": kind, "severity": "INFO",
                              "lotId": event.get("lotId"), "waferId": None, "detail": detail})

    def _dispatch(self, event):
        if not self._first_time(event.get("dispatchEventId")):
            return
        self.counts["dispatch"] += 1
        kind = event.get("kind")
        record = {"at": event.get("at"), "kind": kind, "lotId": event.get("lotId"), "operation": event.get("operation"),
                  "priority": event.get("priority"), "rule": event.get("rule"), "reason": event.get("reason")}
        record["equipmentId"] = event.get("equipmentId")
        if isinstance(event.get("apsShadow"), dict):
            record["apsShadow"] = event["apsShadow"]
        self.dispatches.append(record)
        detail = (f"{event.get('operation')}（{event.get('rule')}：{event.get('reason')}）" if kind in ("DISPATCHED", "DISPATCH_FAILED")
                  else event.get("reason") or "")
        self.feed.append({"at": event.get("at"), "source": "DISPATCH", "kind": kind, "severity": "INFO",
                          "lotId": event.get("lotId"), "waferId": None, "detail": detail})

    def classified(self, record):
        """良率監控的分類紀錄（WAFER_CLASSIFIED）：補上晶圓圖的形狀與信心。"""
        if record.get("kind") != "WAFER_CLASSIFIED":
            return
        with self._lock:
            wafer = self.maps.get(record.get("waferId"))
            if wafer is not None:
                wafer.update(pattern=record.get("pattern"), predicted=record.get("predicted"),
                             confidence=record.get("confidence"))

    # ---------- 給畫面 ----------

    def snapshot(self):
        with self._lock:
            return {
                "status": self._statuses(),
                "measurements": {key: [dict(p) for p in series] for key, series in self.measurements.items()},
                "alarms": [dict(a) for a in self.alarms],
                "maps": [dict(m) for m in self.maps.values()],
                "feed": [dict(f) for f in self.feed],
                "counts": dict(self.counts),
                "r2r": {key: [dict(p) for p in series] for key, series in self.r2r.items()},
                "r2rResets": {key: [dict(r) for r in resets] for key, resets in self.r2r_resets.items()},
                "recommendations": [dict(r) for r in self.recommendations],
                "dispatches": [dict(d) for d in self.dispatches],
            }


class JsonlTail:
    """一直讀檔案新增的行（良率監控的 --log）。檔案被重建（變小）時從頭讀。"""

    def __init__(self, path):
        self.path = Path(path) if path else None
        self._offset = 0
        self._partial = b""

    def read(self):
        if not self.path or not self.path.exists():
            return []
        size = self.path.stat().st_size
        if size < self._offset:
            self._offset, self._partial = 0, b""
        with self.path.open("rb") as f:
            f.seek(self._offset)
            data = self._partial + f.read()
            self._offset = f.tell()
        *lines, self._partial = data.split(b"\n")
        records = []
        for line in lines:
            try:
                records.append(json.loads(line))
            except ValueError:
                continue
        return records


class FabSubscriber:
    """MQTT 訂閱：固定 client id、clean_session=False，儀表板重新整理或短暫斷線不會漏事件。"""

    def __init__(self, state, host="127.0.0.1", port=1883, client_id="fab-dashboard"):
        self.state = state
        self.connected = False
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=client_id, clean_session=False)
        self.client.on_connect = self._on_connect
        self.client.on_disconnect = self._on_disconnect
        self.client.on_message = lambda c, u, message: state.apply(message.topic, message.payload)
        self.client.reconnect_delay_set(1, 10)
        self.client.connect_async(host, port)
        self.client.loop_start()

    def _on_connect(self, client, userdata, flags, reason_code, properties):
        self.connected = not reason_code.is_failure
        client.subscribe("fab/#", qos=1)

    def _on_disconnect(self, *args):
        self.connected = False

    def stop(self):
        self.client.loop_stop()
        self.client.disconnect()


class AmqpSubscriber:
    """RabbitMQ 版的 FabSubscriber：只看用的 exclusive queue（斷線就刪，重連時重建）綁 fab.events # 與 fab.status #。

    和 MQTT 的 clean_session=False 不同，儀表板沒開著的時候不累積事件；重新整理頁面不會重連（Streamlit cache_resource），
    broker 斷線期間的事件會漏掉，畫面本來就只顯示最近的資料。"""

    def __init__(self, state, url, name="dashboard"):
        self.state = state
        self.consumer = fabbus.Consumer(url, name, self._on_message,
                                        bindings=[(fabbus.EVENTS, "#"), (fabbus.STATUS, "#")], log=lambda *_: None)
        self.consumer.start()

    def _on_message(self, message):
        self.state.apply_amqp(message.exchange, message.routing_key, message.body)

    @property
    def connected(self):
        return self.consumer.ready.is_set()

    def stop(self):
        self.consumer.stop()
