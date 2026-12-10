"""Rolling-horizon CP-SAT policy for the single-machine dispatch simulation."""

from dataclasses import dataclass, field
from math import floor
from time import perf_counter

from ortools.sat.python import cp_model

from rules import HOT_PRIORITY


@dataclass
class RollingScheduler:
    window: int = 4
    solve_seconds: float = 0.05
    solve_times: list[float] = field(default_factory=list, init=False)
    fallbacks: int = field(default=0, init=False)
    feasible_only: int = field(default=0, init=False)

    def choose(self, ranked_lots, now, step_minutes, since_pm, pm_every, pm_minutes):
        """Return the first lot in a plan over the top CR-ranked waiting lots."""
        lots = ranked_lots[:self.window]
        if len(lots) == 1:
            return lots[0]

        started = perf_counter()
        model = cp_model.CpModel()
        # Each operation occupies one slot. A lot's remaining operations must
        # occupy increasing slots. Maintenance is tied to the slot count.
        durations = []
        routes = []
        for lot in lots:
            route = range(len(durations), len(durations) + len(step_minutes) - lot.step)
            routes.append(route)
            durations.extend(round(minutes * 60) for minutes in step_minutes[lot.step:])

        count = len(durations)
        pm_seconds = round(pm_minutes * 60)
        pm_before = [
            (since_pm + slot) // pm_every * pm_seconds if pm_every else 0
            for slot in range(count)
        ]
        horizon = sum(durations) + pm_before[-1]
        slots = [model.new_int_var(0, count - 1, f"slot_{op}") for op in range(count)]
        model.add_all_different(slots)
        slot_durations = [
            model.new_int_var(min(durations), max(durations), f"duration_{slot}")
            for slot in range(count)
        ]
        for slot, duration in zip(slots, durations):
            model.add_element(slot, slot_durations, duration)

        end_times = [
            model.new_int_var(0, horizon, f"end_{slot}") for slot in range(count)
        ]
        # The first operation starts now. Subsequent operations start as soon
        # as the machine and any mandatory maintenance are finished.
        for slot, end in enumerate(end_times):
            previous_end = end_times[slot - 1] if slot else 0
            previous_pm = pm_before[slot - 1] if slot else 0
            model.add(end == previous_end + slot_durations[slot] + pm_before[slot] - previous_pm)

        misses, delays, completions = [], [], []
        weights = []
        for index, (lot, route) in enumerate(zip(lots, routes)):
            for first, second in zip(route, route[1:]):
                model.add(slots[first] < slots[second])
            completion = model.new_int_var(0, horizon, f"completion_{index}")
            model.add_element(slots[route[-1]], end_times, completion)
            due = floor((lot.due - now) * 60)
            # Delay already incurred at the decision point is a constant.
            due = max(0, due)
            delay = model.new_int_var(0, horizon, f"delay_{index}")
            model.add_max_equality(delay, [completion - due, 0])
            late = model.new_bool_var(f"late_{index}")
            model.add(delay > 0).only_enforce_if(late)
            model.add(delay == 0).only_enforce_if(~late)
            weight = 3 if lot.priority == HOT_PRIORITY else 1
            weights.append(weight)
            misses.append(weight * late)
            delays.append(weight * delay)
            completions.append(completion)

        # One unit of weighted missed deadlines outweighs all secondary costs.
        secondary_bound = (sum(weights) + len(lots)) * horizon
        model.minimize(sum(misses) * (secondary_bound + 1) + sum(delays) + sum(completions))

        # Supply a valid starting order based on the current CR ranking.
        for slot, variable in enumerate(slots):
            model.add_hint(variable, slot)
        solver = cp_model.CpSolver()
        solver.parameters.num_search_workers = 1
        solver.parameters.max_time_in_seconds = self.solve_seconds
        status = solver.solve(model)
        self.solve_times.append(perf_counter() - started)
        if status == cp_model.UNKNOWN:
            self.fallbacks += 1
            return lots[0]
        if status not in (cp_model.OPTIMAL, cp_model.FEASIBLE):
            raise RuntimeError(f"APS model failed: {solver.status_name(status)}")
        if status == cp_model.FEASIBLE:
            self.feasible_only += 1
        return next(lot for lot, route in zip(lots, routes) if solver.value(slots[route[0]]) == 0)
