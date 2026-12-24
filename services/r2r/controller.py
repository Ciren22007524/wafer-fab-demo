"""R2R（run-to-run）控制：每個「機台 × chamber × 配方」一個 EWMA 控制器，調整下一批的蝕刻時間。

模型（線性、只估截距）：深度 y = b·u + a
- u：蝕刻時間（秒），b：增益（nm/s，設定值，代表標稱蝕刻速率），a：偏差（nm），由 EWMA 從量測估計。
- 每量到一片：a ← λ·(y − b·u) + (1 − λ)·a。
- 下一次 track-in 的建議：u = (目標 − a) / b，限制在 [u_min, u_max]；超出時用邊界值並標記 saturated。
- 「沒有 R2R 時」的估計值：y − b·(u − u_標稱)，給畫面比較用（用模型增益換算，是估計不是量測）。

chamber 老化讓蝕刻速率慢慢變慢，a 跟著往下走，控制器把蝕刻時間慢慢拉長；
PM 清潔後速率跳回去，要重設控制器（reset），不然下一批會過蝕刻。
所有數值都是展示資料。
"""
import json
import math
import os
import uuid
from collections import deque
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


@dataclass(frozen=True)
class ThreadConfig:
    """一個受控配方的設定（每個 chamber 共用，狀態各自獨立）。"""
    ppid: str
    target: float
    lsl: float
    usl: float
    nominal: float
    gain: float
    min_input: float
    max_input: float
    weight: float = 0.3
    parameter: str = "etchDepth"
    unit: str = "nm"
    input_name: str = "EtchTimeS"
    digits: int = 1  # 畫面上「沒有 R2R」估計值的小數位數
    # True：每量完一片就調整同一批的下一片（EAP 送 S2F41），而且每批從標稱時間重新開始
    per_wafer: bool = False
    chambers: tuple | None = None  # 只控制這些 chamber；None 是機台的全部 chamber

    def __post_init__(self):
        if not (self.lsl < self.target < self.usl):
            raise ValueError("需要 lsl < target < usl")
        if not (self.min_input <= self.nominal <= self.max_input) or self.gain <= 0:
            raise ValueError("需要 min_input ≤ nominal ≤ max_input 且 gain > 0")
        if not (0 < self.weight <= 1):
            raise ValueError("EWMA 權重要在 (0, 1]")

    @property
    def initial_bias(self):
        """控制器重設時的偏差：假設標稱蝕刻時間剛好做到目標。"""
        return self.target - self.gain * self.nominal

    def plausible(self, value):
        """量測合理範圍（目標的 ±50%），超出視為量測錯誤，不拿來更新控制器。"""
        return abs(value - self.target) <= 0.5 * self.target


# 展示設定：主蝕刻（ET-DEMO-A）目標 500 nm、規格 ±20 nm，標稱 50 秒、10 nm/s；
# 調整範圍 ±8%（46–54 秒），比機台接受的 ±10% 窄。過蝕刻（ET-DEMO-B）不受控。
DEMO_THREADS = {
    "ET-DEMO-A": ThreadConfig("ET-DEMO-A", target=500, lsl=480, usl=520, nominal=50, gain=10, min_input=46, max_input=54),
    # BOSCH 矽深蝕刻：目標取各批第一片的平均深度 44.2 µm，標稱 600 秒（100 個循環 × 6 秒）。
    # 規格 ±1.5 µm 是展示設定，資料集沒有給規格。每批前都清洗過 chamber，所以每批重新估計。
    "BOSCH-DSIE": ThreadConfig("BOSCH-DSIE", target=44.2, lsl=42.7, usl=45.7, nominal=600, gain=44.2 / 600,
                               min_input=546, max_input=654, weight=0.5, unit="um", digits=3, per_wafer=True, chambers=("PM1",)),
}
DEMO_CHAMBERS = {"ETCH-DEMO-01": ("PM1", "PM2")}
HISTORY_KEPT = 200


@dataclass
class ThreadState:
    equipment_id: str
    chamber: str
    ppid: str
    bias: float
    count: int = 0
    last_value: float | None = None
    last_input: float | None = None
    updated_at: str | None = None
    reset_at: str | None = None
    lot_id: str | None = None

    @property
    def key(self):
        return thread_key(self.equipment_id, self.chamber, self.ppid)


def thread_key(equipment_id, chamber, ppid):
    return f"{equipment_id}/{chamber}/{ppid}"


class R2rEngine:
    """處理 EAP 的 METROLOGY 事件、回答 track-in 的建議、保存控制器狀態。不碰網路，執行緒安全由呼叫端負責。"""

    def __init__(self, threads=None, chambers=None, state_file=None, dedupe_size=10000):
        self.threads = dict(DEMO_THREADS if threads is None else threads)
        self.chambers = dict(DEMO_CHAMBERS if chambers is None else chambers)
        self.state_file = Path(state_file) if state_file else None
        self.states = {}
        self.seen = deque(maxlen=dedupe_size)
        self.seen_set = set()
        self.history = deque(maxlen=HISTORY_KEPT)
        # 已經要求過 hold 的「批 × thread」：同一批同一個 chamber 只要求一次，之後超規的片只回報不再 hold
        self.held = deque(maxlen=1000)
        self.counts = {"metrology": 0, "ignored": 0, "rejected": 0, "alarms": 0, "recommendations": 0}
        if self.state_file and self.state_file.exists():
            self._load()

    # ─────────────────────────── 狀態 ───────────────────────────

    def state(self, equipment_id, chamber, ppid):
        key = thread_key(equipment_id, chamber, ppid)
        if key not in self.states:
            self.states[key] = ThreadState(equipment_id, chamber, ppid, self.threads[ppid].initial_bias)
        return self.states[key]

    def recommendation(self, state):
        """(建議的輸入, 是否碰到邊界)。"""
        config = self.threads[state.ppid]
        ideal = (config.target - state.bias) / config.gain
        clipped = min(max(ideal, config.min_input), config.max_input)
        return round(clipped, 3), not math.isclose(clipped, ideal, abs_tol=1e-9)

    def _load(self):
        data = json.loads(self.state_file.read_text(encoding="utf-8"))
        for item in data.get("threads", []):
            if item.get("ppid") in self.threads:
                state = ThreadState(**item)
                self.states[state.key] = state

    def save(self):
        if not self.state_file:
            return
        self.state_file.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.state_file.with_suffix(".tmp")
        tmp.write_text(json.dumps({"savedAt": utc_now(), "threads": [asdict(s) for s in self.states.values()]},
                                  ensure_ascii=False, indent=2), encoding="utf-8")
        os.replace(tmp, self.state_file)

    def _first_time(self, event_id):
        if not event_id:
            return True
        if event_id in self.seen_set:
            return False
        if len(self.seen) == self.seen.maxlen:
            self.seen_set.discard(self.seen[0])
        self.seen.append(event_id)
        self.seen_set.add(event_id)
        return True

    # ─────────────────────────── 事件 ───────────────────────────

    def handle(self, event):
        """處理一筆 EAP 事件，回傳要發布的 R2R 事件（只看 METROLOGY）。"""
        if not isinstance(event, dict) or event.get("kind") != "METROLOGY":
            return []
        if not self._first_time(event.get("eventId")):
            return []
        equipment_id, chamber, ppid = event.get("equipmentId"), event.get("location"), event.get("ppid")
        value, etch_time = event.get("value"), event.get("etchTimeS")
        if ppid not in self.threads or not equipment_id or not chamber:
            self.counts["ignored"] += 1
            return []
        if not all(isinstance(v, (int, float)) and math.isfinite(v) for v in (value, etch_time)):
            self.counts["rejected"] += 1
            return []
        config = self.threads[ppid]
        state = self.state(equipment_id, chamber, ppid)
        self._start_lot(state, event.get("lotId"))
        base = self._base(event, config, state)
        if not config.plausible(value):
            self.counts["rejected"] += 1
            return [{**base, "kind": "R2R_WARNING", "severity": "WARNING",
                     "reason": f"metrology {value} {config.unit} rejected as implausible; controller not updated"}]

        self.counts["metrology"] += 1
        residual = value - config.gain * etch_time
        state.bias = config.weight * residual + (1 - config.weight) * state.bias
        state.count += 1
        state.last_value, state.last_input, state.updated_at = value, etch_time, utc_now()
        next_input, saturated = self.recommendation(state)
        update = {
            **base, "kind": "R2R_UPDATE", "severity": "INFO",
            "bias": round(state.bias, 3),
            "openLoopValue": round(value - config.gain * (etch_time - config.nominal), config.digits),
            "nextEtchTimeS": next_input, "saturated": saturated, "n": state.count,
        }
        self.history.append(update)
        out = [update]
        if not (config.lsl <= value <= config.usl):
            self.counts["alarms"] += 1
            side = "below" if value < config.lsl else "above"
            alarm = {**base, "kind": "R2R_ALARM", "severity": "ALARM", "reason": f"etch depth {side} spec",
                     "nextEtchTimeS": next_input, "saturated": saturated}
            # 同一批這一段已經用同一組蝕刻時間在跑，後面幾片一定也超規：只 hold 一次，
            # 不然工程師解除 hold 之後下一片又停機。後面的片仍發 R2R_ALARM（MES 記在履歷）。
            held_key = (event.get("lotId"), state.key)
            if held_key not in self.held:
                self.held.append(held_key)
                alarm["action"] = "HOLD_LOT"
            out.append(alarm)
        self.save()
        return out

    def _start_lot(self, state, lot_id):
        """per_wafer：換批時偏差回到初始值，這一批從標稱時間開始。"""
        config = self.threads[state.ppid]
        if config.per_wafer and lot_id and state.lot_id != lot_id:
            state.lot_id, state.bias, state.count = lot_id, config.initial_bias, 0

    def adjustment(self, update):
        """per_wafer 的配方：R2R_UPDATE 之後要送給機台的參數；其他配方為 None（等下一批 track-in 才調整）。"""
        config = self.threads.get(update.get("ppid"))
        if update.get("kind") != "R2R_UPDATE" or config is None or not config.per_wafer or not update.get("lotId"):
            return None
        return {"lotId": update["lotId"], "parameters": {f"{update['chamber']}.{config.input_name}": update["nextEtchTimeS"]}}

    def _base(self, event, config, state):
        return {
            "r2rEventId": str(uuid.uuid4()), "detectedAt": utc_now(),
            "equipmentId": state.equipment_id, "chamber": state.chamber, "ppid": state.ppid,
            "lotId": event.get("lotId"), "waferId": event.get("waferId"), "slot": event.get("slot"),
            "parameter": config.parameter, "value": event.get("value"), "unit": config.unit,
            "etchTimeS": event.get("etchTimeS"),
            "spec": {"lsl": config.lsl, "target": config.target, "usl": config.usl},
            "source": {k: event.get(k) for k in ("eventId", "epoch", "seq", "equipmentTime") if event.get(k) is not None},
        }

    # ─────────────────────────── 建議與重設 ───────────────────────────

    def recommend(self, lot_id, equipment_id, ppid, operation=None):
        """track-in 前的建議。回傳 (回應, 要發布的事件)。配方不受控時 parameters 為空。"""
        recommendation_id = f"r2r-{uuid.uuid4().hex[:12]}"
        response = {"recommendationId": recommendation_id, "lotId": lot_id, "equipmentId": equipment_id, "ppid": ppid,
                    "operation": operation, "parameters": {}, "threads": []}
        if ppid not in self.threads or equipment_id not in self.chambers:
            return response, []
        self.counts["recommendations"] += 1
        config = self.threads[ppid]
        events = []
        for chamber in config.chambers or self.chambers[equipment_id]:
            state = self.state(equipment_id, chamber, ppid)
            self._start_lot(state, lot_id)
            value, saturated = self.recommendation(state)
            response["parameters"][f"{chamber}.{config.input_name}"] = value
            response["threads"].append({"chamber": chamber, "etchTimeS": value, "bias": round(state.bias, 3),
                                        "n": state.count, "saturated": saturated})
            if saturated:
                events.append({
                    "r2rEventId": str(uuid.uuid4()), "detectedAt": utc_now(), "kind": "R2R_WARNING", "severity": "WARNING",
                    "equipmentId": equipment_id, "chamber": chamber, "ppid": ppid, "lotId": lot_id,
                    "parameter": config.parameter, "etchTimeS": value,
                    "spec": {"lsl": config.lsl, "target": config.target, "usl": config.usl},
                    "reason": f"recommended etch time at limit {config.min_input}–{config.max_input} s; "
                              f"controller cannot reach target, check the chamber",
                })
        events.insert(0, {"r2rEventId": recommendation_id, "detectedAt": utc_now(), "kind": "R2R_RECOMMENDATION",
                          "severity": "INFO", "lotId": lot_id, "equipmentId": equipment_id, "ppid": ppid,
                          "operation": operation, "parameters": response["parameters"], "threads": response["threads"]})
        return response, events

    def reset(self, equipment_id, chamber, ppid=None, reason=None):
        """重設控制器（例如 PM 清潔後）：偏差回到初始值，下一批用標稱蝕刻時間。回傳 (重設的 thread, 事件)。"""
        # per_wafer 的配方每批都會重新開始，不指定配方時不必重設
        targets = [ppid] if ppid else [name for name, config in self.threads.items() if not config.per_wafer]
        reset, events = [], []
        for name in targets:
            if name not in self.threads:
                continue
            state = self.state(equipment_id, chamber, name)
            state.bias, state.count = self.threads[name].initial_bias, 0
            state.last_value = state.last_input = None
            state.reset_at = utc_now()
            reset.append(state.key)
            events.append({"r2rEventId": str(uuid.uuid4()), "detectedAt": state.reset_at, "kind": "R2R_RESET",
                           "severity": "INFO", "equipmentId": equipment_id, "chamber": chamber, "ppid": name,
                           "reason": reason or "reset", "nextEtchTimeS": self.recommendation(state)[0]})
        self.save()
        return reset, events

    def snapshot(self):
        threads = []
        for state in sorted(self.states.values(), key=lambda s: s.key):
            config = self.threads[state.ppid]
            next_input, saturated = self.recommendation(state)
            threads.append({**asdict(state), "key": state.key, "nextEtchTimeS": next_input, "saturated": saturated,
                            "config": {"target": config.target, "lsl": config.lsl, "usl": config.usl,
                                       "nominal": config.nominal, "gain": config.gain, "weight": config.weight,
                                       "minInput": config.min_input, "maxInput": config.max_input}})
        return {"threads": threads, "counts": dict(self.counts)}
