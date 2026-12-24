"""離線比較派工規則：一台蝕刻機、兩站路線（主蝕刻 → 過蝕刻，同一台機台）、急件、交期、定期 PM。

和即時派工用同一個 rules.rank()。每個規則用同一組隨機到達與加工時間（共同隨機數），差異只來自派工順序。

    poetry run python services/dispatch/simulate.py [--runs 50] [--lots 300]

模型（展示用參數，不代表任何真實產線）：
- 加工時間：主蝕刻 30 分、過蝕刻 15 分（各 ±10% 均勻分布），一次一批。
- 到達：Poisson，機台負荷（含 PM 停機）約 LOAD。
- 急件 HOT_FRACTION，交期 = 到達 + 流程係數 × 純加工時間（一般 FLOW_FACTOR、急件 HOT_FLOW_FACTOR）。
- PM：每做 PM_EVERY 批（任一站）停機 PM_MINUTES 分，PM 期間不派工。
"""
import argparse
import heapq
import math
import random
import sys
from dataclasses import dataclass, field
from functools import partial
from pathlib import Path

import numpy as np
import pandas as pd

from rules import HOT_PRIORITY, RULES, Candidate, rank

STEPS = (("1100-MAIN-ETCH", 30.0), ("1200-OVER-ETCH", 15.0))
RAW_MINUTES = sum(m for _, m in STEPS)
PROCESS_JITTER = 0.10
LOAD = 0.85
HOT_FRACTION = 0.10
FLOW_FACTOR = 8.0
HOT_FLOW_FACTOR = 2.5
PM_EVERY = 20
PM_MINUTES = 60.0
OUTPUT_DIR = Path(__file__).resolve().parents[2] / "output"


@dataclass
class SimLot:
    lot_id: str
    arrival: float
    priority: int
    due: float
    times: list  # 每一站的加工時間（分）
    step: int = 0
    waiting_since: float = 0.0
    done: float | None = None
    waits: list = field(default_factory=list)


@dataclass(frozen=True)
class DisruptionScenario:
    fault_probability: float = 0.05
    repair_minutes: float = 45.0
    hold_probability: float = 0.08
    hold_minutes: float = 90.0

    def plan(self, lots, seed):
        """每批每站固定故障修復與 hold 時間，獨立於到達與實際選批順序。"""
        rng = random.Random(f"wafer-disruptions:{seed}")
        return {
            (lot.lot_id, step): (
                self.repair_minutes if rng.random() < self.fault_probability else 0.0,
                self.hold_minutes if rng.random() < self.hold_probability else 0.0,
            )
            for lot in lots
            for step in range(len(lot.times))
        }


def make_lots(n, seed, load=LOAD, hot_fraction=HOT_FRACTION):
    """產生到達時間、優先順序、交期與加工時間。同一個 seed 給每個規則同一組批次。"""
    rng = random.Random(seed)
    # 每批平均佔用機台 RAW_MINUTES，PM 每 PM_EVERY 批（兩站各算一批）佔 PM_MINUTES
    busy_per_lot = RAW_MINUTES + PM_MINUTES * len(STEPS) / PM_EVERY
    interarrival = busy_per_lot / load
    lots, t = [], 0.0
    for i in range(n):
        t += rng.expovariate(1 / interarrival)
        hot = rng.random() < hot_fraction
        times = [m * rng.uniform(1 - PROCESS_JITTER, 1 + PROCESS_JITTER) for _, m in STEPS]
        due = t + (HOT_FLOW_FACTOR if hot else FLOW_FACTOR) * RAW_MINUTES
        lots.append(SimLot(f"LOT-{i:04d}", t, HOT_PRIORITY if hot else 3, due, times, waiting_since=t))
    return lots


def simulate(lots, rule, pm_every=PM_EVERY, pm_minutes=PM_MINUTES, *, scheduler=None, disruptions=None):
    """單機事件模擬。回傳完成的批次（含每站等待時間）與機台 PM 次數。時間單位：分。"""
    lots = [SimLot(l.lot_id, l.arrival, l.priority, l.due, list(l.times), waiting_since=l.arrival) for l in lots]
    arrivals = sorted(lots, key=lambda l: l.arrival)
    queue, done, finishing, held = [], [], [], []
    disruptions = {} if disruptions is None else disruptions
    now, busy_until, i, since_pm, pms = 0.0, 0.0, 0, 0, 0
    step_minutes = tuple(minutes for _, minutes in STEPS)
    while len(done) < len(lots):
        # 1. 處理現在這個時間點的事件：到達、加工完成
        while i < len(arrivals) and arrivals[i].arrival <= now:
            queue.append(arrivals[i])
            i += 1
        while finishing and finishing[0][0] <= now:
            _, _, lot = heapq.heappop(finishing)
            _, hold_minutes = disruptions.get((lot.lot_id, lot.step), (0.0, 0.0))
            lot.step += 1
            heapq.heappush(held, (now + hold_minutes, lot.lot_id, lot))
        while held and held[0][0] <= now:
            _, _, lot = heapq.heappop(held)
            if lot.step >= len(STEPS):
                lot.done = now
                done.append(lot)
            else:
                lot.waiting_since = now
                queue.append(lot)
        # 2. 機台空著：到 PM 次數就先 PM，否則依規則挑一批
        if now >= busy_until and queue:
            if pm_every and since_pm >= pm_every:
                busy_until, since_pm, pms = now + pm_minutes, 0, pms + 1
            else:
                ranked = rank([Candidate(l.lot_id, STEPS[l.step][0], len(STEPS) - l.step, l.waiting_since, l.priority, l.due)
                               for l in queue], now, rule, step_seconds=RAW_MINUTES / len(STEPS))
                by_id = {lot.lot_id: lot for lot in queue}
                if scheduler is None:
                    chosen = by_id[ranked[0].candidate.lot_id]
                else:
                    ordered = [by_id[row.candidate.lot_id] for row in ranked]
                    chosen = scheduler.choose(ordered, now, step_minutes, since_pm, pm_every, pm_minutes)
                queue.remove(chosen)
                chosen.waits.append(now - chosen.waiting_since)
                repair_minutes, _ = disruptions.get((chosen.lot_id, chosen.step), (0.0, 0.0))
                busy_until = now + chosen.times[chosen.step] + repair_minutes
                heapq.heappush(finishing, (busy_until, chosen.lot_id, chosen))
                since_pm += 1
        # 3. 前進到下一個事件
        next_events = [busy_until]
        if i < len(arrivals):
            next_events.append(arrivals[i].arrival)
        for events in (finishing, held):
            if events:
                next_events.append(events[0][0])
        upcoming = [t for t in next_events if t > now]
        if not upcoming:
            break
        now = min(upcoming)
    return done, pms


def metrics(done, warmup=0.1):
    """忽略前 warmup 比例的批次（系統剛開始是空的）。"""
    lots = sorted(done, key=lambda l: l.arrival)[int(len(done) * warmup):]
    cycle = np.array([l.done - l.arrival for l in lots])
    hot = np.array([l.priority == HOT_PRIORITY for l in lots])
    late = np.array([max(0.0, l.done - l.due) for l in lots])
    on_time = late == 0
    return {
        "cycleMean": cycle.mean(), "cycleP95": np.percentile(cycle, 95),
        "hotCycleMean": cycle[hot].mean() if hot.any() else np.nan,
        "normalCycleMean": cycle[~hot].mean(),
        "onTime": on_time.mean(), "hotOnTime": on_time[hot].mean() if hot.any() else np.nan,
        "normalOnTime": on_time[~hot].mean(),
        "tardinessMean": late.mean(),
    }


def compare(runs=50, n_lots=300, load=LOAD, rules=RULES, *, scheduler_factory=None, scenario=None, **sim_args):
    rows = []
    for seed in range(runs):
        lots = make_lots(n_lots, seed, load)
        options = {**sim_args, "disruptions": scenario.plan(lots, seed)} if scenario is not None else sim_args
        for rule in rules:
            done, pms = simulate(lots, rule, **options)
            rows.append({"seed": seed, "rule": rule, "pms": pms, **metrics(done)})
        if scheduler_factory is not None:
            scheduler = scheduler_factory()
            done, pms = simulate(lots, "CR", scheduler=scheduler, **options)
            times_ms = np.array(scheduler.solve_times) * 1000
            rows.append({
                "seed": seed, "rule": "CP-SAT", "pms": pms, **metrics(done),
                "solves": len(times_ms), "fallbacks": scheduler.fallbacks,
                "feasibleOnly": scheduler.feasible_only,
                "solveP95Ms": np.percentile(times_ms, 95) if times_ms.size else np.nan,
            })
    table = pd.DataFrame(rows)
    return table, table.groupby("rule", sort=False).mean(numeric_only=True).drop(columns="seed")


def main(argv=None):
    parser = argparse.ArgumentParser(description="比較派工規則（單機、兩站、急件、交期、PM）")
    parser.add_argument("--runs", type=int, default=50)
    parser.add_argument("--lots", type=int, default=300)
    parser.add_argument("--load", type=float, default=LOAD)
    parser.add_argument("--aps", action="store_true", help="加入 CP-SAT 滾動排程")
    parser.add_argument("--disruptions", action="store_true", help="同一組批次各跑基準與故障／hold 情境")
    parser.add_argument("--fault-rate", type=float, default=0.05)
    parser.add_argument("--repair-minutes", type=float, default=45.0)
    parser.add_argument("--hold-rate", type=float, default=0.08)
    parser.add_argument("--hold-minutes", type=float, default=90.0)
    parser.add_argument("--aps-window", type=int, default=4, help="每次求解納入的最大批數")
    parser.add_argument("--aps-time-ms", type=int, default=50, help="每次求解的時間上限（毫秒）")
    args = parser.parse_args(argv)
    if args.runs < 1 or args.lots < 1 or not 0 < args.load <= 1:
        parser.error("--runs、--lots 必須為正整數，--load 必須在 (0, 1] 內")
    if not (0 <= args.fault_rate <= 1 and 0 <= args.hold_rate <= 1
            and all(math.isfinite(value) and value >= 0 for value in (args.repair_minutes, args.hold_minutes))):
        parser.error("故障與 hold 機率需在 [0, 1]，時間需為有限非負值")
    scheduler_factory = None
    if args.aps:
        if args.aps_window < 2 or args.aps_time_ms < 1:
            parser.error("--aps-window 至少為 2，--aps-time-ms 必須大於 0")
        try:
            from aps import RollingScheduler
        except ModuleNotFoundError as error:
            if error.name != "ortools":
                raise
            parser.error("請先安裝 services/dispatch/requirements-aps.txt")
        scheduler_factory = partial(RollingScheduler, args.aps_window, args.aps_time_ms / 1000)
    filename = ("dispatch-disruptions.csv" if args.disruptions else
                "dispatch-aps.csv" if args.aps else "dispatch-rules.csv")
    scenarios = [("baseline", None)]
    if args.disruptions:
        scenarios.append(("disruptions", DisruptionScenario(
            args.fault_rate, args.repair_minutes, args.hold_rate, args.hold_minutes)))
    for load in sorted({0.70, args.load, 0.95}):
        summaries = []
        for name, scenario in scenarios:
            _, summary = compare(args.runs, args.lots, load, scheduler_factory=scheduler_factory, scenario=scenario)
            label = "｜基準" if args.disruptions and scenario is None else "｜故障與 hold" if scenario else ""
            print(f"\n機台負荷 {load:.0%}{label}（{args.runs} 次 × {args.lots} 批，時間單位：分）")
            print(f"{'規則':10s}{'平均週期':>8s}{'P95':>8s}{'急件週期':>8s}{'一般週期':>8s}{'準交率':>8s}{'急件準交':>8s}{'一般準交':>8s}{'平均延遲':>8s}")
            for rule, r in summary.iterrows():
                print(f"{rule:10s}{r.cycleMean:10.0f}{r.cycleP95:10.0f}{r.hotCycleMean:10.0f}{r.normalCycleMean:10.0f}"
                      f"{r.onTime:10.1%}{r.hotOnTime:10.1%}{r.normalOnTime:10.1%}{r.tardinessMean:10.0f}")
            if args.aps:
                aps = summary.loc["CP-SAT"]
                print(f"CP-SAT 每次模擬平均求解 {aps.solves:.1f} 次、"
                      f"可行解 {aps.feasibleOnly:.1f} 次、CR 回退 {aps.fallbacks:.1f} 次；"
                      f"各次模擬的求解耗時 P95 平均 {aps.solveP95Ms:.1f} ms")
            summaries.append((name, summary))
        if load == args.load:
            OUTPUT_DIR.mkdir(exist_ok=True)
            combined = pd.concat(dict(summaries), names=["scenario"]) if args.disruptions else summaries[0][1]
            combined.to_csv(OUTPUT_DIR / filename)
    print(f"\n已存成 {OUTPUT_DIR / filename}（負荷 {args.load:.0%}）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
