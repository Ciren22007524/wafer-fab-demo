"""模擬晶圓廠儀表板：服務狀態、機台、批次與 hold、FDC 管制圖、晶圓圖與良率警報，加上開工、注入故障、解除 hold。

    poetry run streamlit run services/dashboard/app.py
（scripts/fab.py 會一起啟動。）所有機台、批號、片號與數值都是展示資料。
"""
import os
import sys
from datetime import datetime
from pathlib import Path

import altair as alt
import numpy as np
import pandas as pd
import streamlit as st
from PIL import Image

sys.path.insert(0, str(Path(__file__).parent))
from fab_ops import FAULTS, FabClient, FabError  # noqa: E402
from fab_state import FabState, FabSubscriber, JsonlTail  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
BROKER = os.environ.get("FAB_BROKER", "127.0.0.1:1883")
YIELD_LOG = os.environ.get("FAB_YIELD_LOG", str(ROOT / "output" / "fab" / "yield-events.jsonl"))
REFRESH = float(os.environ.get("FAB_REFRESH_SECONDS", "2"))

# 圖表顏色：單一系列用藍色，管制界限用灰色，FDC 判異用狀態色（一定搭配形狀與文字，不只靠顏色）
SERIES = "#257de0"
LIMIT = "#8a8a8a"
CRITICAL = "#dc3c3d"
WARNING = "#fbb315"
DIE_COLORS = np.array([[255, 255, 255], [214, 214, 214], [236, 70, 71]], dtype=np.uint8)  # 晶圓外、良品、缺陷

st.set_page_config(page_title="模擬晶圓廠", page_icon="🏭", layout="wide")


@st.cache_resource
def live():
    host, port = BROKER.split(":")
    state = FabState()
    return state, FabSubscriber(state, host, int(port)), JsonlTail(YIELD_LOG)


def client():
    return FabClient(token=os.environ.get("MES_SERVICE_TOKEN", ""))


state, subscriber, classifications = live()
fab = client()


def short_time(value):
    if not value:
        return ""
    try:
        return datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone().strftime("%H:%M:%S")
    except ValueError:
        return value


def wafer_image(grid, die_pixels=4):
    image = DIE_COLORS[np.asarray(grid, dtype=np.uint8)]
    return Image.fromarray(np.kron(image, np.ones((die_pixels, die_pixels, 1), dtype=np.uint8)))


def suggested_lot():
    """下一個沒用過的批號：MES 裡 LOT-1001 起最大的號碼加一。"""
    try:
        numbers = [int(lot["lotId"][4:]) for lot in fab.lots() if lot["lotId"][:4] == "LOT-" and lot["lotId"][4:].isdigit()]
    except FabError:
        numbers = []
    return f"LOT-{max([1000, *numbers]) + 1}"


# ---------- 側邊欄：操作 ----------

with st.sidebar:
    st.header("操作")
    st.caption("所有批號與數值都是展示資料")

    def start(lot_id, carrier_id=None):
        with st.status(f"{lot_id} 開工中…", expanded=True) as box:
            try:
                lot = fab.run_lot(lot_id, carrier_id, progress=st.write)
                box.update(label=f"{lot_id} track-in {lot['operation']}", state="complete")
                return True
            except FabError as error:
                box.update(label=f"{lot_id} 沒有開工", state="error")
                st.error(str(error))
                return False

    with st.form("new-lot"):
        st.subheader("新批次")
        # 每開一批換一個 key，欄位才會換成下一個批號（同一個 key 的欄位會保留使用者上次的輸入）
        lot_id = st.text_input("批號", value=suggested_lot(), key=f"lot-{st.session_state.get('started', 0)}")
        carrier_id = st.text_input("FOUP", value=lot_id.replace("LOT", "FOUP", 1), key=f"foup-{st.session_state.get('started', 0)}")
        submitted = st.form_submit_button("建立並開工", type="primary", width="stretch")
    if submitted and start(lot_id.strip(), carrier_id.strip()):
        st.session_state["started"] = st.session_state.get("started", 0) + 1

    @st.fragment(run_every=REFRESH)
    def next_steps():
        st.subheader("下一站")
        try:
            waiting = [lot for lot in fab.lots() if lot["state"] == "WAITING" and lot["stepIndex"] > 0]
        except FabError:
            waiting = []
        if not waiting:
            st.caption("沒有等待下一站的批次")
        for lot in waiting:
            label = f"{lot['lotId']} → {lot['operation']}" + ("（hold 中）" if lot["onHold"] else "")
            if st.button(label, key=f"next-{lot['lotId']}", width="stretch", disabled=lot["onHold"]):
                start(lot["lotId"])

    next_steps()

    st.subheader("故障注入")
    fault = st.selectbox("故障", list(FAULTS), format_func=lambda k: f"{k}：{FAULTS[k]}")
    if st.button("送出", width="stretch"):
        try:
            fab.fault(fault)
            st.success(f"已送出 {fault}")
        except FabError as error:
            st.error(str(error))


# ---------- 主畫面（每幾秒自動更新） ----------

def service_row(snapshot, health):
    status = snapshot["status"]
    services = [
        ("MQTT broker", subscriber.connected),
        ("模擬機台", health["equipment"]),
        ("EAP", health["eap"]),
        ("FDC", status.get("fdc", {}).get("state") == "ONLINE"),
        ("良率監控", status.get("yield", {}).get("state") == "ONLINE"),
        ("MES", health["mes"]),
    ]
    for column, (name, ok) in zip(st.columns(len(services)), services):
        column.markdown(f"**{name}**  \n{':green[● 在線]' if ok else ':red[○ 離線]'}")


def equipment_panel(equipment):
    if equipment is None:
        st.info("模擬機台連不上")
        return
    wafers = equipment.get("wafers") or []
    done = sum(w["processingState"] == "PROCESSED" for w in wafers)
    carrier = equipment["loadPort"]["carrier"]
    lot_id = equipment.get("lotId")
    cols = st.columns([1, 1, 0.7, 1.6, 1])
    cols[0].metric("機台狀態", equipment["processState"])
    cols[1].metric("批次", lot_id or "—")
    cols[2].metric("進度", f"{done} / {len(wafers)}" if wafers else "—")
    cols[3].metric("Load port", equipment["loadPort"]["transferState"])
    cols[4].metric("故障", equipment.get("fault") or "無")
    details = []
    if lot_id and equipment.get("ppid"):
        details.append(f"配方 {equipment['ppid']}")
    if carrier:
        details.append(f"FOUP {carrier['id']}（{carrier['accessStatus']}）")
    in_chamber = {w["chamber"]: w["id"] for w in wafers if w.get("stage") == "InChamber" and w.get("chamber")}
    details += [f"{c} 加工 {w}" for c, w in sorted(in_chamber.items())]
    if details:
        st.caption("・".join(details))


def holds_panel(lots):
    st.subheader("批次")
    if lots is None:
        st.info("MES 連不上（或 MES_SERVICE_TOKEN 不對）")
        return
    if not lots:
        st.caption("還沒有批次：從左邊開工")
        return
    table = pd.DataFrame([{
        "批號": lot["lotId"], "FOUP": lot["carrierId"], "狀態": lot["state"], "站點": lot.get("operation") or "完成",
        "配方": lot.get("ppid") or "", "hold": len(lot["activeHolds"]), "更新": short_time(lot["updatedAt"]),
    } for lot in sorted(lots, key=lambda l: l["updatedAt"], reverse=True)])
    st.dataframe(table, hide_index=True, width="stretch")

    holds = [(lot["lotId"], hold) for lot in lots for hold in lot["activeHolds"]]
    st.subheader(f"未解除的 hold（{len(holds)}）")
    if not holds:
        st.caption("沒有")
    for lot_id, hold in holds:
        with st.container(border=True):
            st.markdown(f"**#{hold['holdId']} {hold['reasonCode']}**　{lot_id} {hold.get('waferId') or ''}　"
                        f"來源 {hold['source']}　{short_time(hold.get('createdAt'))}")
            st.caption(hold.get("comment") or "")
            left, right = st.columns([3, 1])
            comment = left.text_input("處置", key=f"comment-{hold['holdId']}", label_visibility="collapsed",
                                      placeholder="處置說明（例如：focus ring 已更換）")
            if right.button("解除", key=f"release-{hold['holdId']}", width="stretch"):
                try:
                    fab.release(lot_id, hold["holdId"], comment or "released from dashboard")
                    st.toast(f"hold #{hold['holdId']} 已解除")
                except FabError as error:
                    st.error(str(error))


def control_charts(measurements):
    st.subheader("FDC 管制圖：chamber 壓力")
    if not measurements:
        st.caption("還沒有量測：機台加工後每片一點")
        return
    frames = []
    for (equipment, chamber), points in sorted(measurements.items(), key=lambda item: str(item[0])):
        frames.append(pd.DataFrame(points))
    data = pd.concat(frames, ignore_index=True)
    data["判斷"] = data["fdc"].map({"ALARM": "ALARM", "WARNING": "WARNING"}).fillna("正常")
    data["時間"] = data["at"].map(short_time)
    for column, chamber in zip(st.columns(data["chamber"].nunique()), sorted(data["chamber"].unique())):
        frame = data[data["chamber"] == chamber].copy()
        # 換配方就是另一張管制圖：界限線按「連續同配方的一段」分開畫，不跨段連線
        frame["segment"] = (frame["ppid"] != frame["ppid"].shift()).cumsum()
        base = alt.Chart(frame).encode(x=alt.X("n:Q", title=f"{chamber} 第幾片", axis=alt.Axis(tickMinStep=1)))
        y = alt.Y("value:Q", title="壓力 (mTorr)", scale=alt.Scale(zero=False))
        line = base.mark_line(color=SERIES, strokeWidth=2).encode(y=y)
        limits = [base.mark_line(color=LIMIT, strokeDash=[4, 3], strokeWidth=1).encode(y=f"{name}:Q", detail="segment:N")
                  for name in ("ucl", "lcl")]
        center = base.mark_line(color=LIMIT, strokeWidth=1).encode(y="center:Q", detail="segment:N")
        points = base.mark_point(filled=True, size=70, stroke="white", strokeWidth=1).encode(
            y=y,
            color=alt.Color("判斷:N", scale=alt.Scale(domain=["正常", "WARNING", "ALARM"],
                                                      range=[SERIES, WARNING, CRITICAL]), legend=alt.Legend(orient="bottom", title=None)),
            shape=alt.Shape("判斷:N", scale=alt.Scale(domain=["正常", "WARNING", "ALARM"],
                                                      range=["circle", "triangle-up", "diamond"])),
            tooltip=[alt.Tooltip("waferId:N", title="晶圓"), alt.Tooltip("ppid:N", title="配方"),
                     alt.Tooltip("value:Q", title="壓力", format=".3f"), alt.Tooltip("ucl:Q", title="UCL", format=".3f"),
                     alt.Tooltip("lcl:Q", title="LCL", format=".3f"), alt.Tooltip("判斷:N"),
                     alt.Tooltip("rules:N", title="規則"), alt.Tooltip("時間:N")],
        )
        column.altair_chart(alt.layer(line, center, *limits, points).properties(height=260), width="stretch")
    st.caption("◆ ALARM：超出 3σ；▲ WARNING：趨勢規則（Western Electric）。灰色虛線是 FDC 用 Phase I 算出的 3σ 界限（第一次判異後才知道，FDC 只在事件裡帶界限）；每個配方一組界限。")


def wafer_maps(maps):
    st.subheader("晶圓圖（EAP Stream 12）與 CNN 分類")
    if not maps:
        st.caption("晶圓放回 FOUP 後 EAP 才取回晶圓圖")
        return
    recent = list(reversed(maps))[:16]
    for row in range(0, len(recent), 8):
        for column, wafer in zip(st.columns(8), recent[row:row + 8]):
            pattern = wafer.get("pattern")
            label = pattern if pattern is not None else "分類中"
            if pattern == "none":
                label = "無形狀"
            flag = "⚠ " if wafer.get("alarm") else ""
            column.image(wafer_image(wafer["map"]), width="stretch")
            confidence = f" {wafer['confidence']:.2f}" if isinstance(wafer.get("confidence"), (int, float)) else ""
            column.caption(f"{flag}**{wafer['waferId'].removeprefix('LOT-')}** {wafer['chamber']}  \n{label}{confidence}・缺陷 {wafer.get('defectDies')}")
    st.caption("⚠：觸發良率警報的晶圓（同一個 chamber 最近 5 片有 3 片同形狀）。紅色是缺陷 die。")


def alarm_feed(alarms, feed):
    st.subheader("FDC／良率警報")
    if alarms:
        table = pd.DataFrame([{
            "時間": short_time(a["at"]), "來源": a["source"],
            "嚴重度": ("🔴 " if a["severity"] == "ALARM" else "🟡 ") + a["severity"],
            "chamber": a.get("chamber"), "晶圓": a.get("waferId"), "內容": a["detail"], "要求": a.get("action") or "",
        } for a in reversed(alarms)])
        st.dataframe(table, hide_index=True, width="stretch", height=260)
    else:
        st.caption("沒有警報")
    with st.expander("機台事件"):
        if feed:
            st.dataframe(pd.DataFrame([{
                "時間": short_time(f["at"]), "事件": f["kind"], "批號": f.get("lotId") or "", "內容": f["detail"],
            } for f in reversed(feed)]), hide_index=True, width="stretch", height=260)


def lot_history(lots):
    if not lots:
        return
    with st.expander("批次履歷（MES）"):
        choice = st.selectbox("批號", [lot["lotId"] for lot in sorted(lots, key=lambda l: l["updatedAt"], reverse=True)])
        try:
            rows = fab.history(choice)
        except FabError as error:
            st.error(str(error))
            return
        st.dataframe(pd.DataFrame([{
            "時間": short_time(h["at"]), "動作": h["action"], "站點": h.get("operation") or "", "來源": h.get("source") or "",
            "內容": h.get("detail") or "",
        } for h in reversed(rows)]), hide_index=True, width="stretch", height=300)


@st.fragment(run_every=REFRESH)
def dashboard():
    for record in classifications.read():
        state.classified(record)
    snapshot = state.snapshot()
    health = fab.health()
    try:
        equipment = fab.equipment_state()
    except FabError:
        equipment = None
    try:
        lots = fab.lots()
    except FabError:
        lots = None

    service_row(snapshot, health)
    st.divider()
    equipment_panel(equipment)
    left, right = st.columns([3, 2])
    with left:
        control_charts(snapshot["measurements"])
        wafer_maps(snapshot["maps"])
    with right:
        holds_panel(lots)
        lot_history(lots)
    alarm_feed(snapshot["alarms"], snapshot["feed"])


st.title("模擬晶圓廠")
st.caption("機台 → EAP → FDC／良率監控 → MES hold → EAP 暫停機台。全部是展示資料。")
dashboard()
