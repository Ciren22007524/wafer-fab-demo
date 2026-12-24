"""感測訊號的 FDC：收 EAP 的 TRACE 訊息（contracts/trace-data.md），每片算特徵、和界限比較。

判斷以一片為單位，在主蝕刻結束、收到 TRACE_END 後做一次：

1. 主蝕刻區間：RF 來源功率超過 1500 W 的第一點到最後一點。前後各有一段約 1 kW 的步驟，不算主蝕刻。
2. 去掉開頭 30 秒與結尾 5 秒（功率與氣壓還在變），取每個訊號的平均。
3. 和基準的平均比，差超過 4σ 是 ALARM（要求 hold），超過 3σ 是 WARNING（只記錄）。

4. 主蝕刻前的點火次數和基準不同也是 ALARM：製程步驟和平常不一樣，平均值看不出來。
   （這條是看過資料才加的：96 片裡只有第 8 批第 8 片多點了一次火，原因資料集沒有說明。）

σ 不小於平均的 0.2%：有些訊號（例如 RF 功率、氦氣壓力）的片間差異不到 0.01%，直接用會把無害的微小變化也當成異常。
這裡不依賴匯流排，連線與收發在 fdc_service.py。
"""
import math
import uuid
from dataclasses import dataclass, field

import numpy as np

from engine import HOLD_LOT, RecentIds, utc_now

SOURCE_POWER = "SourceRFLoadPower"
MAIN_ETCH_W = 1500
PLASMA_ON_W = 500
SKIP_START_S, SKIP_END_S = 30, 5
ALARM_SIGMA, WARNING_SIGMA = 4.0, 3.0
MIN_SIGMA_FRACTION = 0.002
MAX_MISSING = 0.02  # 缺的取樣點超過 2% 就不判斷

# 訊號與單位。原始資料沒有寫單位，寫得出來的是依數值範圍推論的（README 有說明），其他留空。
# Heater4Temp 不看：7 月和 8 月的平均差 4σ 以上，是日期造成的偏移，會一直誤報。
SENSORS = {
    "Pressure": "", "Gas4Flow": "sccm", "Gas5Flow": "sccm",
    "SourceRFLoadPower": "W", "SourceRFReflectedPower": "W", "SourceRFPeakToPeak": "V",
    "PlatenRFLoadPower": "W", "PlatenRFReflectedPower": "W", "PlatenRFPeakToPeak": "V",
    "HeliumBPPressure": "", "HeliumBPFlow": "", "ForeLinePressure": "", "Heater2Temp": "°C",
}
DURATION = "mainEtchSeconds"
IGNITIONS = "ignitionsBeforeEtch"


def features(sensors, trace, period_s=0.2):
    """一片的特徵：{訊號: 主蝕刻平均, mainEtchSeconds: 秒}。找不到主蝕刻時回傳 None。"""
    trace = np.asarray(trace, dtype=float)
    power = trace[:, sensors.index(SOURCE_POWER)]
    on = np.flatnonzero(power > MAIN_ETCH_W)
    if len(on) == 0:
        return None
    start, end = on[0] + round(SKIP_START_S / period_s), on[-1] + 1 - round(SKIP_END_S / period_s)
    if end <= start:
        return None
    means = trace[start:end].mean(axis=0)
    result = {name: float(means[sensors.index(name)]) for name in SENSORS if name in sensors}
    result[DURATION] = float((on[-1] - on[0] + 1) * period_s)
    plasma = power[:on[0] + 1] > PLASMA_ON_W
    result[IGNITIONS] = int(plasma[0]) + int(np.count_nonzero(plasma[1:] & ~plasma[:-1]))
    return result


def fit_limits(rows):
    """用正常片的特徵算每個訊號的平均與 σ。"""
    if len(rows) < 5 or any(row is None for row in rows):
        raise ValueError("界限至少要 5 片，而且每片都要有主蝕刻")
    parameters = {}
    for name in rows[0]:
        if name == IGNITIONS:
            continue
        values = np.array([row[name] for row in rows])
        center = float(values.mean())
        parameters[name] = {"center": center, "sigma": max(float(values.std(ddof=1)), MIN_SIGMA_FRACTION * abs(center), 1e-9),
                            "unit": "s" if name == DURATION else SENSORS[name]}
    return {"alarmSigma": ALARM_SIGMA, "warningSigma": WARNING_SIGMA, "parameters": parameters,
            IGNITIONS: sorted({row[IGNITIONS] for row in rows})}


@dataclass
class Buffer:
    lot: str | None
    sensors: list
    period: float
    first: dict
    rows: dict = field(default_factory=dict)  # 取樣序號 → 一列


class TraceEngine:
    """每台機台、每片收集訊號，TRACE_END 時判斷。"""

    MAX_OPEN = 50

    def __init__(self, limits, clock=utc_now):
        self.limits, self.clock = limits, clock
        self.open: dict[tuple, Buffer] = {}
        self._done = RecentIds()
        self.stats = {"wafers": 0, "alarms": 0, "warnings": 0, "incomplete": 0}

    def handle(self, message):
        kind = message.get("kind")
        key = (message.get("equipmentId"), message.get("epoch"), message.get("waferId"))
        if not key[0] or not key[2]:
            return []
        if kind == "TRACE":
            self._collect(key, message)
            return []
        if kind != "TRACE_END" or self._done.seen(message.get("traceId")):
            return []
        return [self._judge(message, self.open.pop(key, None))]

    def _collect(self, key, message):
        buffer = self.open.get(key)
        if buffer is None:
            while len(self.open) >= self.MAX_OPEN:  # 沒等到 TRACE_END 的（例如斷線），丟掉最舊的
                self.open.pop(next(iter(self.open)))
            buffer = self.open[key] = Buffer(message.get("lotId"), message["sensors"], message["periodS"], message)
        for row, at in zip(message["values"], message["t"]):
            buffer.rows[round(at / buffer.period)] = row

    def _judge(self, end, buffer):
        self.stats["wafers"] += 1
        out = {
            "fdcEventId": str(uuid.uuid4()), "detectedAt": self.clock(), "equipmentId": end["equipmentId"],
            "chamber": end.get("chamber"), "ppid": end.get("ppid"), "lotId": end.get("lotId"), "waferId": end["waferId"],
            "slot": end.get("slot"), "source": {"eventId": end.get("traceId"), "epoch": end.get("epoch")},
        }
        out = {k: v for k, v in out.items() if v is not None}
        received = len(buffer.rows) if buffer else 0
        expected = max(buffer.rows) + 1 if received else 0
        out["samples"] = {"received": received, "missing": expected - received}
        # 開頭或中間缺太多點、或沒有主蝕刻：不能當成正常，明白標成無法判斷
        values = None
        if received and expected - received <= MAX_MISSING * expected:
            values = features(buffer.sensors, [buffer.rows[n] for n in sorted(buffer.rows)], buffer.period)
        if values is None:
            self.stats["incomplete"] += 1
            return {**out, "kind": "FDC_WARNING", "severity": "WARNING", "parameter": "trace",
                    "reason": "trace incomplete, wafer not judged", "rules": []}

        results = []
        for name, limit in self.limits["parameters"].items():
            if name in values and math.isfinite(values[name]):
                z = (values[name] - limit["center"]) / limit["sigma"]
                results.append({"parameter": name, "value": round(values[name], 4), "unit": limit["unit"], "z": round(z, 2)})
        worst = max(results, key=lambda r: abs(r["z"]))
        limit = self.limits["parameters"][worst["parameter"]]
        alarm, warning = self.limits["alarmSigma"], self.limits["warningSigma"]
        severity = "ALARM" if abs(worst["z"]) > alarm else "WARNING" if abs(worst["z"]) > warning else "INFO"
        threshold = warning if severity == "WARNING" else alarm
        out.update({
            "kind": {"ALARM": "FDC_ALARM", "WARNING": "FDC_WARNING", "INFO": "FDC_WAFER"}[severity], "severity": severity,
            **worst, "parameters": results, IGNITIONS: values[IGNITIONS],
            "rules": [] if severity == "INFO" else [{"rule": f"BEYOND_{threshold:g}_SIGMA",
                                                     "description": f"主蝕刻平均偏離基準超過 {threshold:g}σ"}],
            "limits": {"center": round(limit["center"], 4), "sigma": round(limit["sigma"], 4),
                       "lcl": round(limit["center"] - alarm * limit["sigma"], 4),
                       "ucl": round(limit["center"] + alarm * limit["sigma"], 4)},
        })
        allowed = self.limits[IGNITIONS]
        if values[IGNITIONS] not in allowed:
            severity = "ALARM"
            out.pop("z", None)
            out.update({"kind": "FDC_ALARM", "severity": severity, "parameter": IGNITIONS, "value": values[IGNITIONS], "unit": "",
                        "rules": [{"rule": "STEP_SEQUENCE", "description": "主蝕刻前的點火次數和基準不同"}],
                        "limits": {"center": allowed[0], "lcl": allowed[0], "ucl": allowed[-1]}})
        if severity == "ALARM":
            self.stats["alarms"] += 1
            if out.get("lotId"):
                out["action"] = HOLD_LOT
        elif severity == "WARNING":
            self.stats["warnings"] += 1
        return out

    def snapshot(self):
        return {"stats": dict(self.stats), "openWafers": len(self.open)}
