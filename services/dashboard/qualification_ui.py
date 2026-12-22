"""作業員安排驗證批，並記錄量測與復機簽核。"""

import streamlit as st

from fab_ops import FabClient, FabError


def _submit(action):
    try:
        action()
    except FabError as error:
        st.error(str(error))
    else:
        st.rerun()


def qualification_panel(fab, lots):
    with st.expander("設備驗證與復機"):
        try:
            cases = fab.mes_call("GET", "equipment/qualifications")
            maintenance = fab.maintenance_history(limit=50)
        except FabError as error:
            st.warning(str(error))
            return

        used = {(case["equipmentId"], case["recordId"]) for case in cases}
        available = {(row["equipmentId"], row["report"]["recordId"]): row["report"] for row in maintenance
                     if (row["equipmentId"], row["report"]["recordId"]) not in used}
        if available:
            with st.form("qualification-open", enter_to_submit=False):
                record = st.selectbox("維修工單", list(available), index=None,
                                      format_func=lambda key: f"{key[0]} · {available[key]['chamber']} · {available[key]['workOrderId']}")
                operator = st.text_input("登錄人員")
                opened = st.form_submit_button("登錄待驗證")
            if opened and record:
                _submit(lambda: fab.mes_call("POST", "equipment/qualifications",
                                             {"equipmentId": record[0], "recordId": record[1], "operator": operator}))
            elif opened:
                st.error("請先選擇維修工單。")

        if not cases:
            st.caption("目前沒有設備驗證紀錄。")
            return
        by_id = {case["id"]: case for case in cases}

        def label(case_id):
            case = by_id[case_id]
            state = "已復機" if case["releasedAt"] else "待驗證／復機"
            return f"{case['equipmentId']} · {case['workOrderId']} · {state}"

        case_id = st.selectbox("驗證工單", list(by_id), format_func=label)
        case = by_id[case_id]
        prefix = f"equipment/qualifications/{case_id}"
        latest = case["attempts"][-1] if case["attempts"] else None
        if case["attempts"]:
            st.dataframe([_attempt_row(attempt) for attempt in case["attempts"]], hide_index=True, width="stretch")
        if case["releasedAt"]:
            st.text(f"復機　{case['releasedAt']}　{case['releasedBy']}　{case['releaseNote']}")
            return
        if latest is None or latest["result"] is not None:
            _plan(fab, prefix)
        if latest and latest["result"] is None:
            _manual_attempt(fab, lots, case, latest, prefix)
        if latest and latest["result"] and latest["result"]["passed"]:
            with st.form(f"qualification-release-{case_id}", enter_to_submit=False):
                operator = st.text_input("簽核人員")
                note = st.text_area("復機依據")
                released = st.form_submit_button("簽核復機")
            if released:
                _submit(lambda: fab.mes_call("POST", f"{prefix}/release", {"operator": operator, "note": note}))


def _attempt_row(attempt):
    result = attempt["result"] or {}
    return {"驗證批": attempt["lotId"], "配方": attempt["ppid"], "安排人員": attempt["plannedBy"],
            "批次狀態": attempt["lotState"], "量測": result.get("parameter"), "量測值": result.get("value"),
            "下限": result.get("lower"), "上限": result.get("upper"), "單位": result.get("unit"),
            "判定": ("通過" if result["passed"] else "失敗") if result else "待登錄",
            "粒子規格上限": attempt.get("particleUpperLimit"), "來源事件": result.get("sourceEventId"),
            "結果說明": result.get("note"), "記錄人": result.get("operator")}


def _plan(fab, prefix):
    with st.form(f"plan-{prefix}", enter_to_submit=False):
        a, b, c = st.columns(3)
        operator = a.text_input("安排人員")
        lot_id = b.text_input("驗證批號")
        carrier = c.text_input("驗證 FOUP")
        a, b = st.columns(2)
        ppid = a.selectbox("驗證配方", ["ET-DEMO-A", "ET-DEMO-B"])
        count = b.number_input("測試片數", min_value=1, max_value=25, value=3)
        automatic = st.checkbox("自動派送並回填粒子量測")
        particle_limit = st.number_input("每片最大粒子數上限", min_value=0, max_value=100000, value=10, step=1)
        st.caption("勾選後，派工在指定機台空閒且自動派工開啟時送入驗證批。")
        submitted = st.form_submit_button("登錄驗證批")
    if submitted:
        _submit(lambda: fab.mes_call("POST", f"{prefix}/lots", {
            "operator": operator, "lotId": lot_id.strip(), "carrierId": carrier.strip(), "ppid": ppid, "waferCount": count,
            "particleUpperLimit": particle_limit if automatic else None,
        }))


def _manual_attempt(fab, lots, case, attempt, prefix):
    lot_id = attempt["lotId"]
    if attempt.get("particleUpperLimit") is not None:
        st.caption("等待自動派工與設備回報粒子量測。")
        return
    if attempt["lotState"] == "WAITING":
        lot = next((lot for lot in lots or [] if lot["lotId"] == lot_id), None)
        if st.button("手動開工驗證批", key=f"run-{lot_id}", disabled=lot is None or lot["onHold"]):
            equipment = case["equipmentId"]
            if equipment == "ETCH-DEMO-02":
                tool_client = FabClient(mes=fab.mes, equipment="http://127.0.0.1:8096", token=fab.token)
            else:
                tool_client = fab
            _submit(lambda: tool_client.run_lot(lot_id, progress=st.write, equipment_id=equipment))
        return
    if attempt["lotState"] != "COMPLETED":
        return
    with st.form(f"result-{lot_id}", enter_to_submit=False):
        a, b, c = st.columns(3)
        operator = a.text_input("記錄人員")
        parameter = b.text_input("量測項目")
        unit = c.text_input("量測單位")
        a, b, c = st.columns(3)
        value = a.number_input("量測值", value=None)
        lower = b.number_input("規格下限", value=None)
        upper = c.number_input("規格上限", value=None)
        note = st.text_area("量測結果說明")
        submitted = st.form_submit_button("登錄量測結果")
    if submitted:
        _submit(lambda: fab.mes_call("POST", f"{prefix}/lots/{lot_id}/result", {
            "operator": operator, "parameter": parameter, "unit": unit, "value": value,
            "lower": lower, "upper": upper, "note": note,
        }))
