"""即時良率監控的判斷邏輯：吃 EAP 的 WAFER_MAP 事件（contracts/eap-events.md），吐 YIELD_ALARM（contracts/yield-events.md）。

每片晶圓圖用 CNN 分類，每個「機台 × chamber」記最近 window 片的形狀；
同一個缺陷形狀（none 以外）在最近 window 片裡出現 min_hits 片以上，而且這一片也是，就發 YIELD_ALARM 要求 hold。

為什麼看 chamber、看連續幾片：單片的形狀可能是來料或偶發，同一個 chamber 連續出現同一種形狀才指向 chamber 本身。
FDC 只看得到有感測器的參數；像 focus ring 磨耗這類問題，壓力正常、只有晶圓圖看得出來。

這裡不碰 MQTT 與 PyTorch，分類器由外面傳入，方便單元測試；連線與模型在 yield_service.py。
"""
import uuid
from collections import OrderedDict, deque
from datetime import datetime, timezone

import numpy as np

NONE = "none"
HOLD_LOT = "HOLD_LOT"
# EAP 事件裡的晶圓圖每列一個字串：. 晶圓外、1 良品、X 缺陷 → WM-811K 編碼 0／1／2。
BIN_CODES = {".": 0, "1": 1, "X": 2}


def utc_now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def decode_map(lines) -> np.ndarray | None:
    """['..11X..', …] → 0/1/2 陣列；格式不對回傳 None。"""
    if not isinstance(lines, list) or not lines or not all(isinstance(line, str) for line in lines):
        return None
    width = len(lines[0])
    if width == 0 or any(len(line) != width for line in lines):
        return None
    try:
        return np.array([[BIN_CODES[c] for c in line] for line in lines], dtype=np.uint8)
    except KeyError:
        return None


class RecentIds:
    """記住最近處理過的 eventId（有上限），丟掉重送的事件。"""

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


class PatternMonitor:
    def __init__(self, classify, window=5, min_hits=3, min_confidence=0.6, clock=utc_now):
        """classify(wafer_map) → (形狀, 信心)。信心低於 min_confidence 的當成 none（不確定就不算）。"""
        if not 1 <= min_hits <= window:
            raise ValueError("需要 1 <= min_hits <= window")
        self.classify = classify
        self.window, self.min_hits, self.min_confidence = window, min_hits, min_confidence
        self.clock = clock
        self.history: dict[tuple[str, str], deque] = {}
        self._ids = RecentIds()
        self._sequence: dict[str, tuple[str, int]] = {}
        self.stats = {"maps": 0, "badMaps": 0, "duplicates": 0, "outOfOrder": 0, "patterns": {}, "alarms": 0}
        self.classified: list[dict] = []  # 最近一次 handle 的分類結果，給服務記檔

    def accept(self, event):
        """依 contracts/eap-events.md 丟掉重送（eventId）與同一個 epoch 內倒退的 seq。"""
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

    def handle(self, event) -> list[dict]:
        """處理一筆 EAP 事件，回傳要發布的良率事件（可能是空的）。"""
        self.classified = []
        if not isinstance(event, dict) or not self.accept(event) or event.get("kind") != "WAFER_MAP":
            return []
        wafer_map = decode_map(event.get("waferMap"))
        chamber, equipment = event.get("location"), event.get("equipmentId")
        if wafer_map is None or not chamber or not equipment:
            self.stats["badMaps"] += 1
            return []
        self.stats["maps"] += 1
        predicted, confidence = self.classify(wafer_map)
        pattern = predicted if confidence >= self.min_confidence else NONE
        self.stats["patterns"][pattern] = self.stats["patterns"].get(pattern, 0) + 1
        recent = self.history.setdefault((equipment, chamber), deque(maxlen=self.window))
        recent.append({"waferId": event.get("waferId"), "lotId": event.get("lotId"), "pattern": pattern,
                       "predicted": predicted, "confidence": round(float(confidence), 3)})
        self.classified.append({**recent[-1], "equipmentId": equipment, "chamber": chamber, "defectDies": event.get("defectDies")})
        if pattern == NONE:
            return []
        hits = [w for w in recent if w["pattern"] == pattern]
        if len(hits) < self.min_hits:
            return []
        self.stats["alarms"] += 1
        return [self._alarm(event, equipment, chamber, pattern, confidence, hits, len(recent))]

    def _alarm(self, event, equipment, chamber, pattern, confidence, hits, seen):
        out = {
            "yieldEventId": str(uuid.uuid4()),
            "kind": "YIELD_ALARM",
            "severity": "ALARM",
            "detectedAt": self.clock(),
            "equipmentId": equipment,
            "chamber": chamber,
            "lotId": event.get("lotId"),
            "waferId": event.get("waferId"),
            "pattern": pattern,
            "confidence": round(float(confidence), 3),
            "defectDies": event.get("defectDies"),
            "window": {"size": self.window, "seen": seen, "hits": len(hits), "minHits": self.min_hits,
                       "wafers": [w["waferId"] for w in hits]},
            "source": {k: event.get(k) for k in ("eventId", "epoch", "seq", "equipmentTime") if event.get(k) is not None},
        }
        if event.get("lotId"):
            out["action"] = HOLD_LOT
        return out

    def snapshot(self):
        return {
            "stats": self.stats,
            "chambers": {f"{e}/{c}": [w["pattern"] for w in recent] for (e, c), recent in self.history.items()},
        }
