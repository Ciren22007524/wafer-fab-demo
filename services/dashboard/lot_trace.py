"""將 MES 履歷與派工紀錄合成批次時間軸。"""

import re
from datetime import datetime, timezone


def _date(value):
    if not isinstance(value, str):
        return datetime.max.replace(tzinfo=timezone.utc)
    try:
        parsed = datetime.fromisoformat(value)
    except ValueError:
        return datetime.max.replace(tzinfo=timezone.utc)
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def _mes_row(event):
    detail = event.get("detail") or ""
    equipment, recipe = event.get("equipmentId"), event.get("ppid")
    # 舊版 MES 的成功開工和過站紀錄只把機台與配方寫在文字中。
    if not equipment and event.get("action") == "TRACK_IN":
        if match := re.fullmatch(r"(ETCH-DEMO-\d+) (ET-DEMO-[A-Z0-9-]+)", detail):
            equipment, recipe = match.groups()
    elif not equipment and event.get("action") == "TRACK_OUT":
        if match := re.search(r"\bon (ETCH-DEMO-\d+)$", detail):
            equipment = match.group(1)
    return {"at": event.get("at"), "source": event.get("source"), "action": event.get("action"),
            "operation": event.get("operation"), "equipmentId": equipment, "ppid": recipe, "detail": detail}


def _dispatch_row(event):
    detail = event.get("reason") or ""
    in_pm = [peer["equipmentId"] for peer in event.get("peerTools") or []
             if isinstance(peer, dict) and peer.get("inPm") and peer.get("equipmentId")]
    if in_pm:
        detail = "；".join(filter(None, (detail, f"{'、'.join(in_pm)} 保養中")))
    return {"at": event.get("at"), "source": "DISPATCH", "action": event.get("kind"),
            "operation": event.get("operation"), "equipmentId": event.get("equipmentId"),
            "ppid": None, "detail": detail}


def timeline(history, decisions):
    rows = [_mes_row(event) for event in history]
    rows.extend(_dispatch_row(event) for event in reversed(decisions))
    return sorted(rows, key=lambda row: _date(row["at"]))
