"""FDC 判斷邏輯：吃 EAP 事件（contracts/eap-events.md），吐 FDC 事件（contracts/fdc-events.md）。

這裡不碰 MQTT，方便單元測試；連線與收發在 fdc_service.py。
"""
import uuid
from collections import OrderedDict
from datetime import datetime, timezone

from spc import ALARM, RULES, ControlChart

# 量測值在 EAP 事件裡沒有參數名稱；模擬蝕刻機目前只回報 chamber 壓力。
PARAMETER = "chamberPressure"
HOLD_LOT = "HOLD_LOT"


def utc_now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


class RecentIds:
    """記住最近處理過的 eventId（有上限），用來丟掉重送的事件。"""

    def __init__(self, capacity=10000):
        self.capacity = capacity
        self._ids = OrderedDict()

    def seen(self, event_id):
        if event_id in self._ids:
            return True
        self._ids[event_id] = None
        if len(self._ids) > self.capacity:
            self._ids.popitem(last=False)
        return False


class FdcEngine:
    def __init__(self, baseline=20, min_sigma=0.01, clock=utc_now):
        self.baseline = baseline
        self.min_sigma = min_sigma
        self.clock = clock
        self.charts: dict[tuple, ControlChart] = {}
        self._ids = RecentIds()
        # 每台機台的 (epoch, 最後的 seq)
        self._sequence: dict[str, tuple[str, int]] = {}
        # 每台機台、每個批號用的配方（來自 PROCESS_STARTED）
        self._ppid: dict[tuple[str, str], str] = {}
        # 已經要求 hold 的批號：同一批之後的 ALARM 照樣發布，但不重複要求 hold
        self._held: set[tuple[str, str]] = set()
        self.stats = {"events": 0, "duplicates": 0, "outOfOrder": 0, "measurements": 0, "alarms": 0, "warnings": 0}

    def accept(self, event):
        """依 contracts/eap-events.md 的建議丟掉重送與倒退的事件；回傳 False 表示忽略。"""
        event_id, equipment = event.get("eventId"), event.get("equipmentId")
        if event_id and self._ids.seen(event_id):
            self.stats["duplicates"] += 1
            return False
        epoch, seq = event.get("epoch"), event.get("seq")
        if equipment and epoch and isinstance(seq, int):
            last = self._sequence.get(equipment)
            if last and last[0] == epoch and seq <= last[1]:
                self.stats["outOfOrder"] += 1
                return False
            self._sequence[equipment] = (epoch, seq)
        return True

    def handle(self, event):
        """處理一筆 EAP 事件，回傳要發布的 FDC 事件（可能是空的）。"""
        if not self.accept(event):
            return []
        self.stats["events"] += 1
        kind, equipment = event.get("kind"), event.get("equipmentId")
        if kind == "PROCESS_STARTED" and event.get("lotId") and event.get("ppid"):
            self._ppid[(equipment, event["lotId"])] = event["ppid"]
        elif kind == "MEASUREMENT" and isinstance(event.get("value"), (int, float)):
            return self._measurement(event)
        return []

    def chart_for(self, key):
        chart = self.charts.get(key)
        if chart is None:
            chart = self.charts[key] = ControlChart(self.baseline, self.min_sigma)
        return chart

    def _measurement(self, event):
        self.stats["measurements"] += 1
        equipment, lot = event.get("equipmentId"), event.get("lotId")
        chamber = event.get("location")
        ppid = self._ppid.get((equipment, lot))
        key = (equipment, chamber, ppid, PARAMETER)
        verdict = self.chart_for(key).add(event["value"])
        if verdict.severity is None:
            return []
        alarm = verdict.severity == ALARM
        self.stats["alarms" if alarm else "warnings"] += 1
        action = None
        if alarm and lot and (equipment, lot) not in self._held:
            self._held.add((equipment, lot))
            action = HOLD_LOT
        out = {
            "fdcEventId": str(uuid.uuid4()),
            "kind": "FDC_ALARM" if alarm else "FDC_WARNING",
            "severity": verdict.severity,
            "detectedAt": self.clock(),
            "equipmentId": equipment,
            "chamber": chamber,
            "ppid": ppid,
            "lotId": lot,
            "waferId": event.get("waferId"),
            "slot": event.get("slot"),
            "parameter": PARAMETER,
            "value": verdict.value,
            "unit": event.get("unit"),
            "rules": [{"rule": r, "description": RULES[r][1]} for r in verdict.rules],
            "limits": verdict.limits.as_dict(),
            "action": action,
            "source": {"eventId": event.get("eventId"), "epoch": event.get("epoch"), "seq": event.get("seq"),
                       "equipmentTime": event.get("equipmentTime")},
        }
        return [{k: v for k, v in out.items() if v is not None}]

    def snapshot(self):
        """每個管制圖目前的狀態，給狀態 topic 與日誌用。"""
        charts = []
        for (equipment, chamber, ppid, parameter), chart in self.charts.items():
            charts.append({
                "equipmentId": equipment, "chamber": chamber, "ppid": ppid, "parameter": parameter,
                "phase": "MONITORING" if chart.limits else "BASELINE",
                "baselinePoints": min(len(chart._phase1), chart.baseline), "baselineSize": chart.baseline,
                **({"limits": chart.limits.as_dict()} if chart.limits else {}),
            })
        return {"stats": dict(self.stats), "charts": charts}
