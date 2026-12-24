"""用即時佇列做單台機台的 CP-SAT 影子推演，不送任何機台指令。"""

from dataclasses import dataclass

from aps import RollingScheduler
from dispatcher import DEFAULT_STEP_SECONDS, parse_time


@dataclass
class ShadowLot:
    lot_id: str
    priority: int
    step: int
    due: float


class ApsShadow:
    def __init__(self):
        self.routes = None

    def suggest(self, ranked, lots_by_id, tool, now):
        scheduler = RollingScheduler()
        candidates = [lots_by_id[row["lotId"]] for row in ranked[:scheduler.window]]
        if self.routes is None:
            self.routes = {r["routeId"]: r["steps"] for r in tool.fab.route_definitions()}
        route_ids = {lot["routeId"] for lot in candidates}
        if len(route_ids) != 1 or (route_id := next(iter(route_ids))) not in self.routes:
            return {"status": "unsupported_route"}
        operations = self.routes[route_id]
        if not operations or any(not 0 <= lot["stepIndex"] < len(operations) for lot in candidates):
            return {"status": "unsupported_route"}
        minutes = [max(1, tool.step_seconds.get(step["operation"], DEFAULT_STEP_SECONDS)) / 60
                   for step in operations]
        now_minutes = now / 60
        # 無交期的批次不產生逾期成本，但仍納入工序順序與機台時間。
        horizon = now_minutes + len(candidates) * (sum(minutes) + len(operations) * tool.pm_seconds / 60) + 1
        tentative = []
        for lot in candidates:
            due = parse_time(lot.get("dueAt"))
            tentative.append(ShadowLot(lot["lotId"], lot.get("priority", 3), lot["stepIndex"],
                                       horizon if due is None else due / 60))
        choice = scheduler.choose(tentative, now_minutes, minutes, tool.since_pm, tool.pm_every, tool.pm_seconds / 60)
        status = ("fallback_cr" if scheduler.fallbacks else "feasible" if scheduler.feasible_only
                  else "optimal" if scheduler.solve_times else "single_candidate")
        return {"suggestedLotId": choice.lot_id, "different": choice.lot_id != ranked[0]["lotId"],
                "solveMs": round(sum(scheduler.solve_times) * 1000, 2), "status": status}
