"""模擬晶圓廠儀表板：服務狀態、機台、派工、批次與 hold、FDC 管制圖、R2R、晶圓圖與良率警報，
加上開工（或交給自動派工）、注入故障、PM 清潔、解除 hold。

    poetry run streamlit run services/dashboard/app.py
（scripts/fab.py 會一起啟動。）所有機台、批號、片號與數值都是展示資料。
"""
import os
import re
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from uuid import uuid4

import altair as alt
import numpy as np
import pandas as pd
import streamlit as st
from PIL import Image

sys.path.insert(0, str(Path(__file__).parent))
from fab_ops import FAULTS, FabClient, FabError  # noqa: E402
from fab_state import AmqpSubscriber, FabState, JsonlTail  # noqa: E402
from qualification_ui import qualification_panel  # noqa: E402
from rework_ui import rework_panel  # noqa: E402
from lot_trace import timeline  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
AMQP_URL = os.environ.get("FAB_AMQP_URL", "amqp://dashboard:dashboard-demo-password@127.0.0.1:5672/%2Ffab")
YIELD_LOG = os.environ.get("FAB_YIELD_LOG", str(ROOT / "output" / "fab" / "yield-events.jsonl"))
REFRESH = float(os.environ.get("FAB_REFRESH_SECONDS", "2"))

# 圖表顏色：單一系列用藍色，管制界限用灰色，FDC 判異用狀態色（一定搭配形狀與文字，不只靠顏色）
SERIES = "#257de0"
SERIES_2 = "#f47230"  # 第二個類別色：R2R 圖上「沒有 R2R」的估計值
LIMIT = "#8a8a8a"
CRITICAL = "#dc3c3d"
WARNING = "#fbb315"
DIE_COLORS = np.array([[255, 255, 255], [214, 214, 214], [236, 70, 71]], dtype=np.uint8)  # 晶圓外、良品、缺陷

st.set_page_config(page_title="模擬晶圓廠", page_icon="🏭", layout="wide")


@st.cache_resource
def live():
    state = FabState(stale=15.0)
    return state, AmqpSubscriber(state, AMQP_URL), JsonlTail(YIELD_LOG)


def client():
    return FabClient(eap=os.environ.get("FAB_EAP_URL", "http://127.0.0.1:8085"), token=os.environ.get("MES_SERVICE_TOKEN", ""), r2r_token=os.environ.get("R2R_SERVICE_TOKEN", ""),
                     dispatch_token=os.environ.get("DISPATCH_SERVICE_TOKEN", ""))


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


def suggested_lot(offset=0):
    """下一個沒用過的批號：MES 裡 LOT-1001 起最大的號碼加一。"""
    try:
        numbers = [int(lot["lotId"][4:]) for lot in fab.lots() if lot["lotId"][:4] == "LOT-" and lot["lotId"][4:].isdigit()]
    except FabError:
        numbers = []
    return f"LOT-{max([1000, *numbers]) + 1 + offset}"


def dispatch_config():
    try:
        return fab.dispatch_call("GET", "config")
    except FabError:
        return None


def due_in(hours):
    """交期：現在起幾小時（0 = 不設）。"""
    if not hours:
        return None
    return (datetime.now(timezone.utc) + timedelta(hours=hours)).strftime("%Y-%m-%dT%H:%M:%SZ")


PRIORITIES = {1: "1 急件", 2: "2", 3: "3 一般", 4: "4", 5: "5"}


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

    config = dispatch_config()
    auto = bool(config and config["enabled"])
    with st.form("new-lot"):
        st.subheader("新批次")
        # 每開一批換一個 key，欄位才會換成下一個批號（同一個 key 的欄位會保留使用者上次的輸入）
        lot_id = st.text_input("批號", value=suggested_lot(), key=f"lot-{st.session_state.get('started', 0)}")
        carrier_id = st.text_input("FOUP", value=lot_id.replace("LOT", "FOUP", 1), key=f"foup-{st.session_state.get('started', 0)}")
        left, right = st.columns(2)
        priority = left.selectbox("優先順序", list(PRIORITIES), index=2, format_func=PRIORITIES.get)
        due_hours = right.number_input("交期（小時後，0 = 不設）", min_value=0.0, max_value=240.0, value=0.0, step=0.5)
        submitted = st.form_submit_button("建立（交給派工）" if auto else "建立並開工", type="primary", width="stretch")
    if submitted:
        if auto:
            try:
                fab.create_lot(lot_id.strip(), carrier_id.strip(), priority, due_in(due_hours))
                st.success(f"{lot_id} 已建立，等派工")
                st.session_state["started"] = st.session_state.get("started", 0) + 1
            except FabError as error:
                st.error(str(error))
        elif start(lot_id.strip(), carrier_id.strip()):
            st.session_state["started"] = st.session_state.get("started", 0) + 1

    st.subheader("派工")
    if config is None:
        st.caption("派工服務連不上")
    else:
        with st.form("dispatch"):
            enabled = st.toggle("自動派工", value=config["enabled"])
            rule = st.selectbox("規則", ["CR", "PRIORITY", "FIFO"], index=["CR", "PRIORITY", "FIFO"].index(config["rule"]),
                                format_func={"CR": "CR：急件 → 交期最緊", "PRIORITY": "PRIORITY：優先順序 → 先到",
                                             "FIFO": "FIFO：先到先做"}.get)
            pm_every = st.number_input("每幾批 PM（0 = 不排）", min_value=0, max_value=50, value=int(config["pmEvery"]))
            if st.form_submit_button("套用", width="stretch"):
                try:
                    fab.configure_dispatch(enabled=enabled, rule=rule, pmEvery=int(pm_every))
                    st.rerun()
                except FabError as error:
                    st.error(str(error))
        with st.form("batch"):
            count = st.number_input("一次投入幾批（最後一批是急件）", min_value=1, max_value=10, value=4)
            st.caption("交期依序縮短：第 1 批最晚、越後面越緊，急件 5 分鐘。CR 會先做交期緊的，FIFO 照投入順序。")
            if st.form_submit_button("投入", width="stretch"):
                try:
                    for i in range(int(count)):
                        new_id = suggested_lot()
                        hot = i == count - 1 and count > 1
                        minutes = 5 if hot else (count - i) * 10
                        fab.create_lot(new_id, new_id.replace("LOT", "FOUP", 1), 1 if hot else 3, due_in(minutes / 60))
                    st.success(f"已投入 {count} 批" + ("（最後一批急件）" if count > 1 else ""))
                    st.session_state["started"] = st.session_state.get("started", 0) + 1
                except FabError as error:
                    st.error(str(error))

    @st.fragment(run_every=REFRESH)
    def next_steps():
        st.subheader("下一站")
        try:
            waiting = [lot for lot in fab.lots() if lot["state"] == "WAITING" and (lot["stepIndex"] > 0 or lot.get("reworkCount", 0) > 0)
                       and not lot.get("isQualification")]
        except FabError:
            waiting = []
        auto_now = bool((dispatch_config() or {}).get("enabled"))
        if auto_now:
            st.caption("自動派工中：下一站由派工決定")
        elif not waiting:
            st.caption("沒有等待下一站的批次")
        for lot in waiting:
            label = f"{lot['lotId']} → {lot['operation']}" + ("（hold 中）" if lot["onHold"] else "")
            if st.button(label, key=f"next-{lot['lotId']}", width="stretch", disabled=lot["onHold"] or auto_now):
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

    st.subheader("PM 清潔")
    chamber = st.selectbox("Chamber", ["PM1", "PM2"])
    st.caption("chamber 蝕刻速率回到基準，同時重設 R2R 控制器（下一批用配方的標稱蝕刻時間）")
    if st.button("清潔並重設 R2R", width="stretch"):
        try:
            fab.maintenance(chamber)
            st.success(f"{chamber} 已清潔，R2R 已重設")
        except FabError as error:
            st.error(str(error))


# ---------- 主畫面（每幾秒自動更新） ----------

def service_row(snapshot, health):
    status = snapshot["status"]
    services = [
        ("RabbitMQ", subscriber.connected),
        ("模擬機台", health["equipment"]),
        ("EAP", health["eap"]),
        ("FDC", status.get("fdc", {}).get("state") == "ONLINE"),
        ("良率監控", status.get("yield", {}).get("state") == "ONLINE"),
        ("R2R", health.get("r2r") and status.get("r2r", {}).get("state") == "ONLINE"),
        ("MES", health["mes"]),
        ("派工", health.get("dispatch") and status.get("dispatch", {}).get("state") == "ONLINE"),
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


def lots_panel(lots):
    st.subheader("批次")
    if lots is None:
        st.info("MES 連不上（或 MES_SERVICE_TOKEN 不對）")
        return
    if not lots:
        st.caption("還沒有批次：從左邊開工")
        return
    table = pd.DataFrame([{
        "批號": lot["lotId"], "優先": PRIORITIES.get(lot.get("priority"), lot.get("priority")),
        "FOUP": lot["carrierId"], "狀態": lot["state"], "站點": lot.get("operation") or "完成",
        "配方": lot.get("ppid") or "", "hold": len(lot["activeHolds"]), "更新": short_time(lot["updatedAt"]),
    } for lot in sorted(lots, key=lambda l: l["updatedAt"], reverse=True)])
    st.dataframe(table, hide_index=True, width="stretch")


def hold_age(created_at, now):
    age = max(0, int((now - datetime.fromisoformat(created_at)).total_seconds()))
    hours, remaining = divmod(age, 3600)
    minutes, seconds = divmod(remaining, 60)
    return f"{hours:02d}:{minutes:02d}:{seconds:02d}"


def maintenance_table(records):
    rows = []
    for row in records:
        report = row["report"]
        rows.append({
            "機台": row["equipmentId"], "腔體": report["chamber"], "工單": report["workOrderId"],
            "開始（UTC）": report["startedAt"], "完成（UTC）": report["completedAt"], "處置": report["action"],
            "更換零件": report.get("partsReplaced"), "結果": report["result"], "紀錄編號": report["recordId"],
        })
    st.dataframe(pd.DataFrame(rows), hide_index=True, width="stretch")


def maintenance_panel():
    with st.expander("設備維修履歷"):
        with st.form("maintenance-search"):
            tool, module, start, end, page = st.columns([2, 1, 2, 2, 1])
            equipment = tool.text_input("機台", placeholder="ETCH-DEMO-01").strip()
            chamber = module.text_input("腔體", placeholder="PM2").strip()
            from_date = start.date_input("完成日起（UTC）", value=None)
            to_date = end.date_input("完成日迄（UTC）", value=None)
            page_number = page.number_input("頁次", min_value=1, step=1)
            submitted = st.form_submit_button("查詢維修")
        if submitted:
            st.session_state.pop("maintenance_results", None)
            try:
                st.session_state["maintenance_results"] = fab.maintenance_history(
                    equipmentId=equipment or None, chamber=chamber or None, offset=(page_number - 1) * 50,
                    **{"from": from_date, "to": to_date},
                )
            except FabError as error:
                st.error(str(error))
        if "maintenance_results" in st.session_state:
            records = st.session_state["maintenance_results"]
            if records:
                maintenance_table(records)
            else:
                st.caption("這一頁沒有符合條件的維修紀錄。")


def fdc_chamber(event):
    if chamber := event.get("chamber"):
        return chamber
    # 舊履歷只有摘要文字，例如「#1 FDC_OOC: PM2 chamberPressure …」。
    if match := re.search(r"\b(PM[0-9]+) chamberPressure\b", event.get("detail") or ""):
        return match[1]
    return None


def related_maintenance(hold, trigger, history):
    equipment = trigger.get("equipmentId")
    chamber = fdc_chamber(trigger)
    if not equipment or not chamber:
        st.caption("這筆 FDC hold 缺少機台或腔體，無法比對維修履歷。")
        return
    with st.expander(f"{equipment} · {chamber} 維修與警報"):
        st.caption("異常發生前最近的維修")
        try:
            records = fab.maintenance_history(equipmentId=equipment, chamber=chamber, before=trigger.get("sourceAt") or hold["createdAt"], limit=5)
            if records:
                maintenance_table(records)
            else:
                st.caption("沒有查到同腔體的維修紀錄。")
        except FabError as error:
            st.error(str(error))
        st.caption("這批次的同腔體 FDC 警報與警告")
        alarms = [event for event in history if event.get("source") == "FDC"
                  and event.get("equipmentId") == equipment and fdc_chamber(event) == chamber]
        if alarms:
            history_table(timeline(alarms, []))


def hold_workbench(lots):
    st.subheader("異常處置工作台")
    if feedback := st.session_state.pop("hold_workbench_feedback", None):
        st.toast(feedback)
    if lots is None:
        st.warning("目前無法讀取 MES 的異常清單。")
        return

    cases = {hold["holdId"]: (lot, hold) for lot in lots for hold in lot["activeHolds"]}
    if not cases:
        st.caption("目前沒有待處置的 hold。")
        return
    cases = dict(sorted(cases.items(), key=lambda item: (item[1][1]["createdAt"], item[0])))
    now = datetime.now(timezone.utc)
    st.dataframe(pd.DataFrame([{
        "Hold": hold_id, "批號": lot["lotId"], "原因": hold["reasonCode"], "來源": hold["source"],
        "觸發站點": hold.get("operation"), "批次狀態": lot["state"], "已留置": hold_age(hold["createdAt"], now),
    } for hold_id, (lot, hold) in cases.items()]), hide_index=True, width="stretch")

    def label(hold_id):
        lot, hold = cases[hold_id]
        return f"#{hold_id} · {lot['lotId']} · {hold['reasonCode']}"

    hold_id = st.selectbox("待處置異常", list(cases), index=None, placeholder="選擇要查看的 hold", format_func=label,
                           key="workbench_hold")
    if hold_id is None:
        return
    lot, hold = cases[hold_id]
    lot_id = lot["lotId"]
    try:
        history = fab.history(lot_id)
    except FabError as error:
        st.error(f"目前無法讀取批次履歷。{error}")
        return

    prefix = f"#{hold_id} "
    trigger = next((event for event in history if event["action"] == "HOLD"
                    and (event.get("detail") or "").startswith(prefix)), {})
    case_details = [
        ("觸發時間", trigger.get("sourceAt") or hold["createdAt"]), ("機台", trigger.get("equipmentId")), ("配方", trigger.get("ppid")),
        ("晶圓", hold.get("waferId")), ("來源事件", hold.get("refId")), ("觸發說明", hold.get("comment")),
    ]
    for name, value in case_details:
        if value:
            st.text(f"{name}　{value}")
    for event in reversed(history):
        if event["action"] == "HOLD_RETAINED" and (event.get("detail") or "").startswith(prefix):
            st.text(f"上次留置待查　{event['at']}　{event['detail']}")
            break

    if hold["source"] == "FDC":
        related_maintenance(hold, trigger, history)
    with st.expander("相關批次紀錄"):
        history_table(timeline(history, []))

    revision = st.session_state.get(f"hold_review_revision_{hold_id}", "")
    with st.form(f"hold-review-{hold_id}-{revision}", enter_to_submit=False):
        actor = st.text_input("處置人員", max_chars=64, placeholder="工程師帳號，例如 engineer.lin").strip()
        comment = st.text_area("處置原因", max_chars=1000, placeholder="說明判斷依據或待確認事項").strip()
        left, right = st.columns(2)
        retain = left.form_submit_button("留置待查", width="stretch")
        release = right.form_submit_button("確認放行", width="stretch")
    if not (retain or release):
        return
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,63}", actor) or not comment:
        st.error("請填入處置原因與人員帳號。帳號可使用英數字、點、底線及連字號，並以英數字開頭。")
        return

    pending = (hold_id, actor, comment)
    previous, request_id = st.session_state.get("hold_review_pending", (None, None))
    if pending != previous:
        request_id = str(uuid4())
    try:
        if retain:
            st.session_state["hold_review_pending"] = (pending, request_id)
            fab.retain_hold(lot_id, hold_id, actor, comment, request_id)
            message = f"{lot_id} 的 hold #{hold_id} 已記錄留置待查。"
        else:
            released = fab.release(lot_id, hold_id, comment, released_by=actor)
            message = f"{lot_id} 的 hold #{hold_id} 已由 {released['releasedBy']} 放行。"
    except FabError as error:
        st.error(str(error))
        return
    st.session_state.pop("hold_review_pending", None)
    st.session_state["hold_workbench_feedback"] = message
    st.session_state[f"hold_review_revision_{hold_id}"] = request_id
    st.rerun()


def q_time_label(row):
    status = row.get("qTimeStatus")
    if status == "EXPIRED":
        return "已逾時"
    if status == "RELEASED":
        return "逾時已放行"
    remaining = row.get("qTimeRemainingSeconds")
    if remaining is None:
        return "—"
    minutes, seconds = divmod(remaining, 60)
    warning = "快到限 " if status == "DUE_SOON" else ""
    return f"{warning}{minutes:02d}:{seconds:02d}"


def dispatch_panel(dispatches):
    st.subheader("派工")
    try:
        data = fab.dispatch_queue()
    except FabError:
        st.caption("派工服務連不上")
        return
    pm = (f"PM 中，還有 {data['pmRemainingSeconds']:.0f} 秒" if data["inPm"]
          else f"每 {data['pmEvery']} 批 PM，已做 {data['sincePm']} 批" if data["pmEvery"] else "不排 PM")
    st.markdown(f"**自動派工{'開' if data['enabled'] else '關'}**　規則 {data['rule']}　{pm}")
    if tools := data.get("tools"):
        st.dataframe(pd.DataFrame([{
            "機台": tool["equipmentId"],
            "狀態": "PM" if tool["inPm"] else tool["state"] or "—",
            "已加工": tool["sincePm"],
            "PM 剩餘秒數": round(tool["pmRemainingSeconds"]),
        } for tool in tools]), hide_index=True, width="stretch")
    queue = data["queue"]
    if queue:
        show_q_time = any(row.get("qTimeDueAt") for row in queue)
        st.dataframe(pd.DataFrame([{
            "順位": row["rank"] or "—", "批號": row["lotId"], "站點": row["operation"],
            "優先": PRIORITIES.get(row["priority"], row["priority"]), "交期": short_time(row.get("dueAt")),
            **({"Q-time": q_time_label(row)} if show_q_time else {}),
            "CR": row["criticalRatio"], "原因": row["reason"],
        } for row in queue]), hide_index=True, width="stretch")
    else:
        st.caption("沒有等待派工的批次")
    recent = [d for d in reversed(dispatches) if d["kind"] != "CONFIG_CHANGED"][:5]
    if recent:
        st.caption("最近的派工：" + "；".join(
            f"{short_time(d['at'])} {d.get('equipmentId', '')} {d['lotId']} {d['operation']}（{d['reason']}）" if d["kind"] == "DISPATCHED"
            else f"{short_time(d['at'])} {d.get('equipmentId', '')} {d['kind']} {d.get('lotId') or ''} {d['reason']}" for d in recent))
    if data.get("apsShadow"):
        samples = [d for d in reversed(dispatches) if "apsShadow" in d][:10]
        if samples:
            st.markdown("**APS 影子決策**")
            st.dataframe(pd.DataFrame([{
                "機台": d["equipmentId"], "實際選批": d["lotId"],
                "APS 建議": d["apsShadow"].get("suggestedLotId", "—"),
                "不同批": d["apsShadow"].get("different"), "求解毫秒": d["apsShadow"].get("solveMs"),
                "結果": d["apsShadow"]["status"],
            } for d in samples]), hide_index=True, width="stretch")
    st.caption("CR =（交期 − 現在）÷ 剩餘加工時間，小於 1 表示趕不上交期。剩餘加工時間用實際觀察到的每站時間估。")


def control_charts(measurements):
    st.subheader("FDC 管制圖：chamber 壓力")
    if not measurements:
        st.caption("還沒有量測：機台加工後每片一點")
        return
    for column, ((equipment, chamber), points_for_chamber) in zip(
            st.columns(len(measurements)), sorted(measurements.items(), key=lambda item: str(item[0]))):
        frame = pd.DataFrame(points_for_chamber)
        frame["判斷"] = frame["fdc"].map({"ALARM": "ALARM", "WARNING": "WARNING"}).fillna("正常")
        frame["時間"] = frame["at"].map(short_time)
        # 換配方就是另一張管制圖：界限線按「連續同配方的一段」分開畫，不跨段連線
        frame["segment"] = (frame["ppid"] != frame["ppid"].shift()).cumsum()
        base = alt.Chart(frame).encode(x=alt.X("n:Q", title=f"{equipment} · {chamber} 第幾片", axis=alt.Axis(tickMinStep=1)))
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


def r2r_panel(series, resets, recommendations):
    st.subheader("R2R：主蝕刻深度（ET-DEMO-A）")
    threads = {key: points for key, points in series.items() if points}
    if not threads:
        st.caption("還沒有量測：主蝕刻（1100-MAIN-ETCH）每片量一次深度")
        return
    labels = ["有 R2R", "無 R2R（估計）", "超規"]
    for column, (key, points) in zip(st.columns(len(threads)), sorted(threads.items(), key=lambda item: str(item[0]))):
        equipment, chamber = key[:2]
        frame = pd.DataFrame(points)
        frame["時間"] = frame["at"].map(short_time)
        long = pd.concat([
            frame.assign(系列=lambda f: f["oos"].map({True: labels[2], False: labels[0]}), 深度=frame["value"], 線=labels[0]),
            frame.assign(系列=labels[1], 深度=frame["openLoop"], 線=labels[1]),
        ], ignore_index=True)
        x = alt.X("n:Q", title=f"{equipment} · {chamber} 第幾片", axis=alt.Axis(tickMinStep=1))
        y = alt.Y("深度:Q", title="蝕刻深度 (nm)", scale=alt.Scale(zero=False))
        # 線用固定顏色各畫一條，不和點共用顏色 scale（共用的話圖例會混在一起）
        lines = [alt.Chart(long[long["線"] == name]).mark_line(strokeWidth=2, color=color).encode(x=x, y=y)
                 for name, color in ((labels[0], SERIES), (labels[1], SERIES_2))]
        marks = alt.Chart(long).mark_point(filled=True, size=60, stroke="white", strokeWidth=1).encode(
            x=x, y=y,
            color=alt.Color("系列:N", scale=alt.Scale(domain=labels, range=[SERIES, SERIES_2, CRITICAL]),
                            legend=alt.Legend(orient="bottom", title=None)),
            shape=alt.Shape("系列:N", scale=alt.Scale(domain=labels, range=["circle", "square", "diamond"]),
                            legend=alt.Legend(orient="bottom", title=None)),
            tooltip=[alt.Tooltip("waferId:N", title="晶圓"), alt.Tooltip("系列:N"), alt.Tooltip("深度:Q", format=".1f"),
                     alt.Tooltip("etchTimeS:Q", title="蝕刻時間 (s)", format=".2f"),
                     alt.Tooltip("nextEtchTimeS:Q", title="下一批建議 (s)", format=".2f"),
                     alt.Tooltip("bias:Q", title="估計偏差 (nm)", format=".1f"), alt.Tooltip("時間:N")])
        spec = frame.iloc[-1]
        rules = alt.Chart(pd.DataFrame([{"y": spec["target"], "名稱": "目標"}, {"y": spec["lsl"], "名稱": "LSL"},
                                        {"y": spec["usl"], "名稱": "USL"}])).mark_rule(color=LIMIT, strokeWidth=1).encode(
            y="y:Q", strokeDash=alt.StrokeDash("名稱:N", scale=alt.Scale(domain=["目標", "LSL", "USL"], range=[[1, 0], [4, 3], [4, 3]]),
                                               legend=None), tooltip=["名稱:N", alt.Tooltip("y:Q", title="nm")])
        layers = [rules, *lines, marks]
        reset_marks = pd.DataFrame(resets.get(key, []))
        if not reset_marks.empty:
            reset_marks["x"] = reset_marks["after"] + 0.5
            layers.append(alt.Chart(reset_marks).mark_rule(color=LIMIT, strokeDash=[2, 2]).encode(
                x="x:Q", tooltip=[alt.Tooltip("reason:N", title="重設")]))
        column.altair_chart(alt.layer(*layers).properties(height=240), width="stretch")
        etch = alt.Chart(frame).mark_line(color=SERIES, strokeWidth=2, interpolate="step-after").encode(
            x=alt.X("n:Q", title=None, axis=alt.Axis(tickMinStep=1)),
            y=alt.Y("etchTimeS:Q", title="蝕刻時間 (s)", scale=alt.Scale(zero=False, padding=8),
                    axis=alt.Axis(format=".1f", tickCount=3)),
            tooltip=[alt.Tooltip("lotId:N", title="批號"), alt.Tooltip("etchTimeS:Q", title="蝕刻時間 (s)", format=".2f")])
        column.altair_chart(etch.properties(height=110), width="stretch")
    st.caption("灰色實線是目標 500 nm，虛線是規格 480–520 nm；◆ 超出規格（R2R 要求 hold）。橘色是同一片在標稱蝕刻時間下的估計深度"
               "（用模型增益換算，不是量測），看得出 chamber 老化讓深度慢慢變淺。下方是每片實際用的蝕刻時間，每批 track-in 時由 R2R 決定；"
               "灰色點線是 PM 清潔後重設控制器的位置。")
    if recommendations:
        with st.expander("R2R 給的配方參數（最近 5 次 track-in）"):
            st.dataframe(pd.DataFrame([{
                "時間": short_time(r["at"]), "批號": r["lotId"], "站點": r.get("operation") or "",
                **{name: value for name, value in r["parameters"].items()},
                "碰到上下限": "、".join(t["chamber"] for t in r["threads"] if t.get("saturated")) or "",
            } for r in reversed(recommendations[-5:])]), hide_index=True, width="stretch")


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
    st.subheader("FDC／良率／R2R 警報")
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


def history_table(rows):
    st.dataframe(pd.DataFrame([{
        "時間": row["at"], "來源": row["source"], "動作": row["action"], "站點": row["operation"],
        "機台": row["equipmentId"], "配方": row["ppid"], "內容": row["detail"],
    } for row in rows]), hide_index=True, width="stretch", height=330)


def lot_history():
    with st.expander("批次追溯"):
        with st.form("lot-trace"):
            lot_id = st.text_input("批號", placeholder="LOT-1001").strip()
            submitted = st.form_submit_button("查詢")
        if submitted and lot_id:
            try:
                history = fab.history(lot_id)
            except FabError as error:
                st.session_state.pop("lot_trace_result", None)
                st.error(str(error))
                return
            try:
                decisions = fab.dispatch_decisions(lot_id)
                dispatch_available = True
            except FabError:
                decisions = []
                dispatch_available = False
            st.session_state["lot_trace_result"] = (lot_id, timeline(history, decisions), dispatch_available)
        if result := st.session_state.get("lot_trace_result"):
            selected, rows, dispatch_available = result
            st.caption(selected)
            if not dispatch_available:
                st.warning("派工紀錄目前無法讀取。")
            history_table(rows)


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
    hold_workbench(lots)
    maintenance_panel()
    qualification_panel(fab, lots)
    rework_panel(fab, lots)
    left, right = st.columns([3, 2])
    with left:
        control_charts(snapshot["measurements"])
        r2r_panel(snapshot["r2r"], snapshot["r2rResets"], snapshot["recommendations"])
        wafer_maps(snapshot["maps"])
    with right:
        dispatch_panel(snapshot["dispatches"])
        lots_panel(lots)
        lot_history()
    alarm_feed(snapshot["alarms"], snapshot["feed"])


st.title("模擬晶圓廠")
st.caption("機台 → EAP → FDC／良率監控／R2R → MES hold → EAP 暫停機台；派工決定下一批與 PM，track-in 時 R2R 調整蝕刻時間。全部是展示資料。")
dashboard()
