"""蝕刻站儀表板：感測訊號、FDC 警報、蝕刻深度與 R2R，加上開工、注入故障、解除 hold。

    poetry run python scripts/etch.py     # 會一起啟動

感測訊號與「資料集實測」深度來自 BOSCH 資料；故障是注入的，R2R 調整後的深度是推算的。
"""
import json
import os
import re
import sys
from pathlib import Path

import altair as alt
import pandas as pd
import streamlit as st

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "common"))
import fabbus  # noqa: E402
from etch_state import EtchState  # noqa: E402
from fab_ops import ETCH_FAULTS, FabClient, FabError  # noqa: E402
from fab_state import AmqpSubscriber  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
DATA = Path(os.environ.get("FAB_BOSCH_DIR", ROOT / "data" / "bosch"))
AMQP_URL = os.environ.get("FAB_AMQP_URL", "amqp://dashboard:dashboard-demo-password@127.0.0.1:5672/%2Ffab")
SERIES, SERIES_2, LIMIT = "#257de0", "#f47230", "#8a8a8a"
SHOWN = ["SourceRFLoadPower", "SourceRFReflectedPower", "Pressure", "HeliumBPFlow"]
MAX_POINTS = 700

st.set_page_config(page_title="蝕刻站 EAP／EES", page_icon="🏭", layout="wide")


@st.cache_resource
def live():
    state = EtchState(stale=15.0)
    return state, AmqpSubscriber(state, AMQP_URL, exchanges=(fabbus.EVENTS, fabbus.STATUS, fabbus.TRACE))


@st.cache_data
def dataset():
    manifest = json.loads((DATA / "replay.json").read_text(encoding="utf-8"))
    limits = json.loads((DATA / "fdc-limits.json").read_text(encoding="utf-8"))
    lots = {}
    for wafer in manifest["wafers"]:
        lots.setdefault(wafer["lot"], []).append(wafer)
    return manifest, limits, lots


state, subscriber = live()
manifest, limits, lots = dataset()
fab = FabClient(eap=os.environ.get("FAB_EAP_URL", "http://127.0.0.1:8085"), token=os.environ.get("MES_SERVICE_TOKEN", ""),
                r2r_token=os.environ.get("R2R_SERVICE_TOKEN", ""))


def dataset_lot(lot_id):
    match = re.match(r"BOSCH-L(\d\d)", lot_id or "")
    return lots.get(int(match[1]), []) if match else []


def new_lot_id(number):
    """同一批資料可以重跑：第二次起加上 -R2、-R3。"""
    used = {lot["lotId"] for lot in fab.lots()}
    base, n = f"BOSCH-L{number:02}", 1
    while (name := base if n == 1 else f"{base}-R{n}") in used:
        n += 1
    return name


def attempt(action, done):
    try:
        action()
        st.toast(done)
    except FabError as error:
        st.error(str(error))


with st.sidebar:
    st.header("操作")
    number = st.selectbox("重播哪一批", list(lots), format_func=lambda n: f"第 {n} 批（{lots[n][0]['date']}，{len(lots[n])} 片）")
    if st.button("開工", type="primary", width="stretch"):
        with st.status("開工中…", expanded=True) as box:
            try:
                name = new_lot_id(number)
                fab.create_lot(name, f"FOUP-{name[6:]}", wafer_count=len(lots[number]), route_id="BOSCH-ETCH")
                fab.run_lot(name, progress=st.write)
                box.update(label=f"{name} 加工中", state="complete")
            except FabError as error:
                box.update(label="沒有開工", state="error")
                st.error(str(error))
    st.divider()
    fault = st.selectbox("注入故障（從下一片開始）", [k for k in ETCH_FAULTS if k != "clear"], format_func=ETCH_FAULTS.get)
    left, right = st.columns(2)
    if left.button("注入", width="stretch"):
        attempt(lambda: fab.fault(fault), f"已注入：{ETCH_FAULTS[fault]}")
    if right.button("清除", width="stretch"):
        attempt(lambda: fab.fault("clear"), "已清除故障")
    if manifest["source"].get("doi"):
        st.caption(f"感測訊號：{manifest['source']['title']}（{manifest['source']['tool']}），"
                   f"DOI {manifest['source']['doi']}，{manifest['source']['license']}")


def status_row(snapshot):
    names = {"eap": "EAP", "fdc": "FDC", "r2r": "R2R"}
    up = {label: (snapshot["status"].get(name) or {}).get("state") == "ONLINE" for name, label in names.items()}
    st.caption("　".join(f"{'🟢' if ok else '🔴'} {label}" for label, ok in {"RabbitMQ": subscriber.connected, **up}.items()))


def equipment_panel(equipment):
    wafers = equipment.get("wafers") or []
    inside = next((w for w in wafers if w["stage"] == "InChamber"), None)
    names = {"IDLE": "閒置", "EXECUTING": "加工中", "PAUSED": "暫停", "ALARM": "警報"}
    a, b, c, d = st.columns(4)
    a.metric("機台", names.get(equipment["processState"], equipment["processState"]))
    b.metric("批次", equipment.get("lotId") or "—")
    c.metric("腔體內", f"第 {inside['slot']} 片" if inside else "—")
    d.metric("這片的蝕刻時間", f"{inside['etchTimeS']:.1f} 秒" if inside and inside.get("etchTimeS") else "—")
    if equipment.get("fault"):
        st.warning(f"已注入故障：{ETCH_FAULTS.get(equipment['fault'], equipment['fault'])}", icon="⚠️")


def hold_text(hold, judged):
    """FDC 的 hold 寫出是哪個訊號、偏離多少；其他來源照 MES 的註解。"""
    event = judged.get(hold.get("waferId")) or {}
    if hold["reasonCode"] != "FDC_OOC" or not event.get("rules") or event.get("severity") != "ALARM":
        return hold.get("comment") or hold["reasonCode"]
    low, high = event["limits"]["lcl"], event["limits"]["ucl"]
    normal = f"{low:.4g}" if low == high else f"{low:.4g}–{high:.4g}"
    return f"{event['rules'][0]['description']}。{event['parameter']} = {event['value']:.4g}，正常是 {normal}"


def holds_panel(judged):
    held = [(lot, hold) for lot in fab.lots() if lot.get("onHold") for hold in fab.lot(lot["lotId"])["activeHolds"]]
    for lot, hold in held:
        with st.container(border=True):
            st.markdown(f"**{lot['lotId']} 已 hold**：{hold.get('waferId') or ''}　{hold_text(hold, judged)}")
            note, button = st.columns([4, 1], vertical_alignment="bottom")
            comment = note.text_input("處理說明", key=f"note-{hold['holdId']}", placeholder="例如：已檢查 RF 匹配器")
            if button.button("解除 hold", key=f"release-{hold['holdId']}", disabled=not comment.strip(), width="stretch"):
                attempt(lambda: fab.release(lot["lotId"], hold["holdId"], comment.strip()), "已解除，機台繼續加工")


def signal_chart(sensors, times, values, name):
    index, step = sensors.index(name), max(1, len(times) // MAX_POINTS)
    frame = pd.DataFrame({"秒": times[::step], "值": [row[index] for row in values[::step]]})
    limit = limits["parameters"].get(name)
    unit = f" ({limit['unit']})" if limit and limit["unit"] else ""
    return alt.Chart(frame, title=name).mark_line(color=SERIES, strokeWidth=1).encode(
        x=alt.X("秒:Q", title="製程時間 (秒)"), y=alt.Y("值:Q", title=f"原始值{unit}"),
        tooltip=[alt.Tooltip("秒:Q"), alt.Tooltip("值:Q", format=".4g")]).properties(height=190)


def signals_panel(etch):
    st.subheader("感測訊號")
    wafers = [w for w, _ in etch["wafers"]][::-1]
    if not wafers:
        st.info("還沒有訊號。從左邊選一批開工。")
        return
    a, b = st.columns([1, 3])
    picked = a.selectbox("晶圓", ["最新一片", *wafers], key="trace-wafer")
    wafer = wafers[0] if picked == "最新一片" else picked
    sensors, times, values = state.trace(wafer)
    chosen = b.multiselect("感測器（共 31 個）", sensors, default=[s for s in SHOWN if s in sensors], key="trace-sensors")
    st.caption(f"{wafer}：{len(times)} 點、每 0.2 秒一點")
    columns = st.columns(2)
    for n, name in enumerate(chosen):
        columns[n % 2].altair_chart(signal_chart(sensors, times, values, name), width="stretch")


def fdc_panel(etch, lot_id):
    st.subheader("FDC：每片的主蝕刻平均")
    events = [e for w, e in sorted(etch["judged"].items()) if e.get("lotId") == lot_id]
    if not events:
        st.caption("這一批還沒有判斷結果")
        return
    names = {"INFO": "正常", "WARNING": "警告", "ALARM": "警報"}
    st.dataframe(pd.DataFrame([{
        "片": e.get("slot"), "判斷": names[e["severity"]], "偏離最多": e.get("parameter"),
        "值": e.get("value"), "偏離 (σ)": e.get("z"),
        "上下限": f"{e['limits']['lcl']:.4g}–{e['limits']['ucl']:.4g}" if e.get("limits") else e.get("reason"),
        "缺點數": e["samples"]["missing"],
    } for e in events]), hide_index=True, width="stretch")
    base = limits.get("baseline") or {}
    st.caption(f"界限：第 {min(base['lots'])}–{max(base['lots'])} 批共 {base['wafers']} 片的平均 ±{limits['alarmSigma']:g}σ，超過就 hold；主蝕刻前點火次數和基準不同也會 hold")


def depth_panel(snapshot, lot_id):
    st.subheader("蝕刻深度與 R2R")
    updates = {p["waferId"]: p for series in snapshot["r2r"].values() for p in series if p["lotId"] == lot_id}
    source = dataset_lot(lot_id)
    if not source:
        st.caption("還沒有批次")
        return
    actual, adjusted = "資料集實測（600 秒）", "R2R 調整後（推算）"
    points, missing = [], []
    for wafer in source:
        done = updates.get(f"{lot_id}-{wafer['wafer']:02}")
        if wafer["depthUm"] is None:
            missing.append(wafer["wafer"])
        elif done:
            points += [{"片": wafer["wafer"], "系列": actual, "深度": wafer["depthUm"], "時間": 600.0},
                       {"片": wafer["wafer"], "系列": adjusted, "深度": done["value"], "時間": done["etchTimeS"]}]
    if points:
        frame, spec = pd.DataFrame(points), next(iter(updates.values()))
        x = alt.X("片:Q", title="第幾片", axis=alt.Axis(tickMinStep=1), scale=alt.Scale(domain=[1, len(source)]))
        y = alt.Y("深度:Q", title="平均深度 (µm)", scale=alt.Scale(zero=False))
        color = alt.Color("系列:N", scale=alt.Scale(domain=[actual, adjusted], range=[SERIES_2, SERIES]),
                          legend=alt.Legend(orient="bottom", title=None, labelLimit=0))
        lines = alt.Chart(frame).mark_line(strokeWidth=2).encode(x=x, y=y, color=color)
        marks = alt.Chart(frame).mark_point(filled=True, size=60).encode(
            x=x, y=y, color=color, shape=alt.Shape("系列:N", scale=alt.Scale(domain=[actual, adjusted], range=["square", "circle"]),
                                                   legend=alt.Legend(orient="bottom", title=None, labelLimit=0)),
            tooltip=["片:Q", "系列:N", alt.Tooltip("深度:Q", format=".3f"), alt.Tooltip("時間:Q", title="蝕刻時間 (秒)", format=".1f")])
        target = alt.Chart(pd.DataFrame({"y": [spec["target"]]})).mark_rule(color=LIMIT, strokeDash=[4, 3]).encode(y="y:Q")
        st.altair_chart(alt.layer(target, lines, marks).properties(height=260), width="stretch")
        st.caption(f"虛線是目標 {spec['target']} µm。調整後的深度＝實測深度 × 蝕刻時間 ÷ 600，是推算值，不是量測。")
        st.dataframe(frame.pivot(index="片", columns="系列", values="深度").assign(
            **{"蝕刻時間 (秒)": frame[frame["系列"] == adjusted].set_index("片")["時間"]}).reset_index(), hide_index=True, width="stretch")
    if missing:
        st.caption(f"未量測：第 {'、'.join(map(str, missing))} 片（資料集沒有深度），R2R 沿用前一次的時間")


def alarms_panel(snapshot):
    st.subheader("警報")
    rows = [{"來源": a["source"], "等級": a["severity"], "批次": a["lotId"], "晶圓": a["waferId"], "內容": a["detail"],
             "動作": "hold" if a.get("action") == "HOLD_LOT" else ""} for a in reversed(snapshot["alarms"])]
    if rows:
        st.dataframe(pd.DataFrame(rows), hide_index=True, width="stretch")
    else:
        st.caption("沒有警報")


@st.fragment(run_every=2)
def dashboard():
    snapshot, etch = state.snapshot(), state.etch()
    status_row(snapshot)
    try:
        equipment = fab.equipment_state()
        equipment_panel(equipment)
        holds_panel(etch["judged"])
    except FabError as error:
        st.error(f"讀不到機台或 MES：{error}")
        equipment = {}
    lot_id = equipment.get("lotId") or (etch["wafers"][-1][1] if etch["wafers"] else None)
    signals_panel(etch)
    left, right = st.columns(2)
    with left:
        fdc_panel(etch, lot_id)
        alarms_panel(snapshot)
    with right:
        depth_panel(snapshot, lot_id)


st.title("蝕刻站 EAP／EES")
dashboard()
