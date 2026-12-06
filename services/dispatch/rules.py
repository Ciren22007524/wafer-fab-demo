"""派工規則：機台空出來時，等待中的批次哪一批先做。即時派工（dispatcher.py）和離線模擬（simulate.py）共用。

- FIFO：先到先做（在這一站等最久的先做）。
- PRIORITY：優先順序小的先做（1 是急件），同順序先到先做。
- CR：急件先做，其餘依 critical ratio =（交期 − 現在）／剩餘加工時間，越小越急；沒有交期的排在最後，同分先到先做。
  CR < 1 表示就算後面每一站都不用等，也趕不上交期。
"""
import math
from dataclasses import dataclass

RULES = ("FIFO", "PRIORITY", "CR")
DEFAULT_RULE = "CR"
HOT_PRIORITY = 1
DEFAULT_PRIORITY = 3


@dataclass(frozen=True)
class Candidate:
    lot_id: str
    operation: str
    remaining_steps: int  # 包含這一站
    waiting_since: float  # epoch 秒：開始在這一站等待的時間
    priority: int = DEFAULT_PRIORITY
    due_at: float | None = None  # epoch 秒
    carrier_id: str = ""
    wafer_count: int = 25
    on_hold: bool = False


@dataclass(frozen=True)
class Ranked:
    candidate: Candidate
    key: tuple
    critical_ratio: float | None
    reason: str


def critical_ratio(candidate, now, step_seconds):
    """交期剩下的時間 ÷ 剩下的加工時間。沒有交期時回傳 None。"""
    if candidate.due_at is None:
        return None
    remaining = max(candidate.remaining_steps, 1) * step_seconds
    return (candidate.due_at - now) / remaining


def _waited(candidate, now):
    return max(0.0, now - candidate.waiting_since)


def _reason(candidate, rule, cr, now):
    parts = []
    if candidate.priority == HOT_PRIORITY and rule != "FIFO":
        parts.append("急件")
    elif rule == "PRIORITY":
        parts.append(f"優先 {candidate.priority}")
    if rule == "CR":
        if cr is None:
            parts.append("無交期")
        else:
            parts.append(f"CR {cr:.2f}" + ("（趕不上交期）" if cr < 1 else "（交期緊）" if cr < 1.5 else ""))
    parts.append(f"已等 {_waited(candidate, now) / 60:.1f} 分")
    return "、".join(parts)


def rank(candidates, now, rule=DEFAULT_RULE, step_seconds=60.0):
    """回傳可以開工的批次排序（hold 中的不列入），每筆附排序依據與說明。"""
    if rule not in RULES:
        raise ValueError(f"unknown rule {rule}; use one of {', '.join(RULES)}")
    ranked = []
    for c in candidates:
        if c.on_hold:
            continue
        cr = critical_ratio(c, now, step_seconds)
        fifo = (c.waiting_since, c.lot_id)
        if rule == "FIFO":
            key = fifo
        elif rule == "PRIORITY":
            key = (c.priority, *fifo)
        else:
            key = (0 if c.priority == HOT_PRIORITY else 1, math.inf if cr is None else cr, *fifo)
        ranked.append(Ranked(c, key, cr, _reason(c, rule, cr, now)))
    return sorted(ranked, key=lambda r: r.key)
