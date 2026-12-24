"""即時派工：機台空出來時，依規則從 MES 的等待批次挑一批送上機台；每做 N 批排一次 PM。

狀態都由 MES（批次）與機台（製程狀態、load port）決定，派工只決定「下一批是誰」與「什麼時候 PM」：
- 不派工的情況：自動派工關閉、PM 中、機台不是 IDLE、MES 有批次在這台機台 RUNNING、load port 上的 FOUP 還在加工。
- hold 中的批次不派；派工失敗（例如 EAP 拒絕）的批次 RETRY_SECONDS 內不再派，避免一直卡在同一批。
- 每站的加工時間用實際觀察到的 track-in → 下一站（或完成）更新（EWMA），給 CR 估剩餘時間。
"""
import math
import time
import uuid
from collections import deque
from datetime import datetime, timezone

from fab_client import FabError
from rules import DEFAULT_RULE, RULES, Candidate, rank

RETRY_SECONDS = 60.0
DEFAULT_STEP_SECONDS = 90.0
STEP_TIME_WEIGHT = 0.3
PM_CHAMBERS = ("PM1", "PM2")
QUEUE_IN_EVENT = 5


def utc_now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def parse_time(value):
    if not value:
        return None
    return datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()


class Dispatcher:
    def __init__(self, fab, equipment_id="ETCH-DEMO-01", rule=DEFAULT_RULE, enabled=False, pm_every=0, pm_seconds=60.0,
                 clock=time.time, progress=lambda _: None, shadow=None):
        self.fab, self.equipment_id = fab, equipment_id
        self.clock, self.progress = clock, progress
        self.shadow = shadow
        self.enabled, self.pm_every, self.pm_seconds = enabled, pm_every, pm_seconds
        self.rule = self._valid_rule(rule)
        self.step_seconds = {}
        self.started = {}  # lotId -> (operation, 開工時間)
        self.retry_after = {}  # lotId -> 時間
        self.since_pm = 0
        self.pm_until = None
        self.equipment_state = None
        self.route_steps = None
        self.recent = deque(maxlen=50)
        self.counts = {"dispatched": 0, "failed": 0, "pms": 0}

    @staticmethod
    def _valid_rule(rule):
        if rule not in RULES:
            raise ValueError(f"unknown rule {rule}; use one of {', '.join(RULES)}")
        return rule

    # ─────────────────────────── 設定 ───────────────────────────

    def configure(self, enabled=None, rule=None, pm_every=None, pm_seconds=None):
        if rule is not None:
            self.rule = self._valid_rule(rule)
        if enabled is not None:
            self.enabled = bool(enabled)
        if pm_every is not None:
            if not isinstance(pm_every, int) or pm_every < 0:
                raise ValueError("pmEvery must be a non-negative integer")
            self.pm_every = pm_every
        if pm_seconds is not None:
            if not isinstance(pm_seconds, (int, float)) or pm_seconds < 0:
                raise ValueError("pmSeconds must be non-negative")
            self.pm_seconds = float(pm_seconds)
        return self._event("CONFIG_CHANGED", reason=self.describe_config())

    def config(self):
        return {"enabled": self.enabled, "rule": self.rule, "pmEvery": self.pm_every, "pmSeconds": self.pm_seconds,
                "sincePm": self.since_pm, "inPm": self.pm_until is not None,
                "pmRemainingSeconds": max(0.0, self.pm_until - self.clock()) if self.pm_until else 0.0,
                "stepSeconds": dict(self.step_seconds), "apsShadow": self.shadow is not None and self.rule == "CR"}

    def describe_config(self):
        pm = f"每 {self.pm_every} 批 PM {self.pm_seconds:.0f} 秒" if self.pm_every else "不排 PM"
        return f"自動派工{'開' if self.enabled else '關'}、規則 {self.rule}、{pm}"

    # ─────────────────────────── 排隊 ───────────────────────────

    def _steps(self, route_id):
        if self.route_steps is None:
            self.route_steps = self.fab.routes()
        return self.route_steps.get(route_id, 1)

    def _estimate(self):
        return sum(self.step_seconds.values()) / len(self.step_seconds) if self.step_seconds else DEFAULT_STEP_SECONDS

    @staticmethod
    def _q_time(lot, now):
        status = lot.get("qTimeStatus")
        deadline = parse_time(lot.get("qTimeDueAt"))
        if status not in ("OPEN", "DUE_SOON", "EXPIRED") or deadline is None:
            return status, None
        remaining = deadline - now
        if status == "EXPIRED" or remaining <= 0:
            return "EXPIRED", 0
        return status, remaining

    def candidates(self, lots, now):
        """這台機台在等的批次。派工失敗冷卻中的視同不能派（和 hold 一樣列出原因）。"""
        out = []
        for lot in lots:
            if (lot["state"] != "WAITING" or lot.get("isQualification")
                    or self.equipment_id not in lot.get("eligibleEquipmentIds", [lot.get("equipmentId")])):
                continue
            cooling = self.retry_after.get(lot["lotId"], 0) > now
            out.append(Candidate(
                lot_id=lot["lotId"], operation=lot["operation"],
                remaining_steps=self._steps(lot["routeId"]) - lot["stepIndex"],
                waiting_since=parse_time(lot.get("waitingSince") or lot.get("updatedAt")) or now,
                priority=lot.get("priority", 3), due_at=parse_time(lot.get("dueAt")),
                carrier_id=lot["carrierId"], wafer_count=len(lot["waferIds"]),
                on_hold=bool(lot.get("onHold")) or cooling or self._q_time(lot, now)[0] == "EXPIRED"))
        return out

    def queue(self, lots, now=None):
        """API 與儀表板看的排隊表：可以派的依規則排序，hold 與冷卻中的附原因排在後面。"""
        now = self.clock() if now is None else now
        candidates = self.candidates(lots, now)
        by_id = {lot["lotId"]: lot for lot in lots}
        q_times = {c.lot_id: self._q_time(by_id[c.lot_id], now) for c in candidates}
        ranked = rank(candidates, now, self.rule, self._estimate())
        # Q-time 迫近者先依到限時間排；其餘批次保留原派工規則。
        ranked.sort(key=lambda r: q_times[r.candidate.lot_id][1]
                    if q_times[r.candidate.lot_id][0] == "DUE_SOON" else float("inf"))
        rows = []
        for i, ranked_lot in enumerate(ranked, start=1):
            c = ranked_lot.candidate
            status, remaining = q_times[c.lot_id]
            reason = ranked_lot.reason
            if status == "DUE_SOON" and remaining is not None:
                reason = f"Q-time 剩 {math.ceil(remaining)} 秒；{reason}"
            rows.append(self._row(c, by_id, i, ranked_lot.critical_ratio, reason, status, remaining))
        for c in candidates:
            if not c.on_hold:
                continue
            status, remaining = q_times[c.lot_id]
            if status == "EXPIRED":
                reason = "Q-time 已逾時"
            elif by_id[c.lot_id].get("onHold"):
                reason = "hold 中"
            else:
                reason = f"派工失敗，{self.retry_after[c.lot_id] - now:.0f} 秒後再試"
            rows.append(self._row(c, by_id, None, None, reason, status, remaining))
        return rows

    @staticmethod
    def _row(c, by_id, rank_no, cr, reason, q_status, q_remaining):
        lot = by_id[c.lot_id]
        return {"rank": rank_no, "lotId": c.lot_id, "operation": c.operation, "priority": c.priority,
                "dueAt": lot.get("dueAt"), "waitingSince": lot.get("waitingSince"),
                "qTimeDueAt": lot.get("qTimeDueAt"), "qTimeStatus": q_status,
                "qTimeRemainingSeconds": None if q_remaining is None else math.ceil(q_remaining),
                "criticalRatio": None if cr is None else round(cr, 2), "reason": reason}

    # ─────────────────────────── 每次檢查 ───────────────────────────

    def _learn(self, lots, now):
        """開工過的批次離開那一站（下一站 WAITING 或完成）：記下那一站花了多久。"""
        by_id = {lot["lotId"]: lot for lot in lots}
        for lot_id, (operation, started) in list(self.started.items()):
            lot = by_id.get(lot_id)
            if lot is None:
                del self.started[lot_id]
                continue
            if lot["state"] in ("RUNNING", "WAITING") and lot.get("operation") == operation:
                continue
            elapsed = now - started
            old = self.step_seconds.get(operation)
            self.step_seconds[operation] = elapsed if old is None else (1 - STEP_TIME_WEIGHT) * old + STEP_TIME_WEIGHT * elapsed
            del self.started[lot_id]

    def tick(self, peer_tools=None):
        """檢查一次，回傳這次產生的事件。"""
        now = self.clock()
        lots = self.fab.lots()
        self._learn(lots, now)
        events = []
        if self.pm_until is not None:
            if now < self.pm_until:
                return events
            self.pm_until, self.since_pm = None, 0
            events.append(self._event("PM_COMPLETED", reason="PM 結束，恢復派工"))
        if not self.enabled:
            return events
        if any(l["state"] == "RUNNING" and l.get("equipmentId") == self.equipment_id for l in lots):
            self.equipment_state = "RUNNING"
            return events
        state = self.fab.equipment_state()
        self.equipment_state = state["processState"]
        carrier = state["loadPort"]["carrier"]
        if state["processState"] != "IDLE" or (carrier and carrier.get("accessStatus") == "IN_ACCESS"):
            return events
        if self.pm_every and self.since_pm >= self.pm_every:
            return events + [self._start_pm(now)]
        verification = next((lot for lot in lots if lot.get("automaticQualification") and lot["state"] == "WAITING"
                             and not lot["onHold"] and self.equipment_id in lot["eligibleEquipmentIds"]
                             and self.retry_after.get(lot["lotId"], 0) <= now), None)
        if verification is not None:
            try:
                self.fab.run_lot(verification, self.progress)
            except FabError as error:
                self.retry_after[verification["lotId"]] = now + RETRY_SECONDS
                return events + [self._event("QUALIFICATION_DISPATCH_FAILED", lot=verification, reason=str(error))]
            self.equipment_state = "RUNNING"
            self.retry_after.pop(verification["lotId"], None)
            return events + [self._event("QUALIFICATION_DISPATCHED", lot=verification, reason="作業員已登錄粒子驗證批")]
        queue = self.queue(lots, now)
        ready = [row for row in queue if row["rank"] is not None]
        if not ready:
            return events
        chosen = ready[0]
        by_id = {lot["lotId"]: lot for lot in lots}
        lot = by_id[chosen["lotId"]]
        shadow = None
        if self.shadow is not None and self.rule == "CR":
            try:
                shadow = self.shadow.suggest(ready, by_id, self, now)
            except Exception as error:
                shadow = {"status": "error", "detail": str(error)}
        try:
            self.fab.run_lot(lot, self.progress)
        except FabError as error:
            self.retry_after[lot["lotId"]] = now + RETRY_SECONDS
            self.counts["failed"] += 1
            return events + [self._event("DISPATCH_FAILED", lot=lot, reason=str(error), queue=queue[:QUEUE_IN_EVENT], shadow=shadow, peer_tools=peer_tools)]
        self.equipment_state = "RUNNING"
        self.started[lot["lotId"]] = (lot["operation"], now)
        self.retry_after.pop(lot["lotId"], None)
        self.since_pm += 1
        self.counts["dispatched"] += 1
        return events + [self._event("DISPATCHED", lot=lot, reason=chosen["reason"], queue=queue[:QUEUE_IN_EVENT], shadow=shadow, peer_tools=peer_tools)]

    def _start_pm(self, now):
        for chamber in PM_CHAMBERS:
            self.fab.maintenance(chamber, self.equipment_id)
        self.pm_until = now + self.pm_seconds
        self.counts["pms"] += 1
        return self._event("PM_STARTED", reason=f"已做 {self.since_pm} 批，PM {self.pm_seconds:.0f} 秒（{'、'.join(PM_CHAMBERS)} 清潔、R2R 重設）")

    def _event(self, kind, lot=None, reason=None, queue=None, shadow=None, peer_tools=None):
        event = {"dispatchEventId": str(uuid.uuid4()), "kind": kind, "at": utc_now(), "equipmentId": self.equipment_id,
                 "rule": self.rule, "reason": reason}
        if lot is not None:
            event.update(lotId=lot["lotId"], operation=lot["operation"], priority=lot.get("priority"), dueAt=lot.get("dueAt"))
        if queue is not None:
            event["queue"] = queue
        if peer_tools:
            event["peerTools"] = peer_tools
        if shadow is not None:
            event["apsShadow"] = shadow
        self.recent.appendleft(event)
        return event


class ToolGroupDispatcher:
    """同一服務共用 MES 等待佇列。逐台讀取最新批次，PM 與重試冷卻各自管理。"""

    def __init__(self, tools):
        self.tools = tuple(tools)
        self.fab = self.tools[0].fab
        self.recent = deque(maxlen=50)

    @property
    def counts(self):
        return {key: sum(tool.counts[key] for tool in self.tools) for key in self.tools[0].counts}

    def describe_config(self):
        return self.tools[0].describe_config()

    def configure(self, enabled=None, rule=None, pm_every=None, pm_seconds=None):
        changed = [tool.configure(enabled, rule, pm_every, pm_seconds) for tool in self.tools]
        self.recent.appendleft(changed[0])
        return changed[0]

    def config(self):
        config = self.tools[0].config()
        config["tools"] = [
            {"equipmentId": tool.equipment_id, "state": tool.equipment_state, **tool.config()}
            for tool in self.tools
        ]
        return config

    def queue(self, lots):
        rows = {}
        for tool in self.tools:
            for row in tool.queue(lots):
                current = rows.get(row["lotId"])
                if current is None or (current["rank"] is None and row["rank"] is not None):
                    rows[row["lotId"]] = row
        ordered = sorted(rows.values(), key=lambda row: (row["rank"] is None, row["rank"] or 0))
        for number, row in enumerate((r for r in ordered if r["rank"] is not None), start=1):
            row["rank"] = number
        return ordered

    def tick(self):
        events = []
        for tool in self.tools:
            previous_state = tool.equipment_state
            try:
                peers = [{"equipmentId": peer.equipment_id,
                          "inPm": peer.pm_until is not None and peer.clock() < peer.pm_until}
                         for peer in self.tools if peer is not tool]
                events.extend(tool.tick(peer_tools=peers))
            except FabError as error:
                reason = str(error)
                if previous_state != "UNAVAILABLE":
                    events.append(tool._event("TOOL_UNAVAILABLE", reason=reason))
                tool.equipment_state = "UNAVAILABLE"
        self.recent.extendleft(events)
        return events
