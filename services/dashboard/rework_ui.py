"""工程師重工操作。"""

from uuid import uuid4

import streamlit as st

from fab_ops import FabError


def rework_panel(fab, lots):
    with st.expander("批次重工"):
        candidates = {
            lot["lotId"]: lot for lot in (lots or [])
            if not lot["isQualification"] and lot["state"] in ("WAITING", "COMPLETED") and lot["stepIndex"] > 0
        }
        if not candidates:
            st.caption("目前沒有可選擇的批次。批次須至少完成一站。")
            return
        selected = st.selectbox("重工批次", list(candidates), index=None, placeholder="選擇批號")
        if selected is None:
            return
        lot = candidates[selected]
        try:
            route = next(route for route in fab.mes_call("GET", "routes") if route["routeId"] == lot["routeId"])
        except (FabError, StopIteration):
            st.error("無法讀取批次路線。")
            return

        st.caption(f"目前站點 {lot['operation'] or '已完工'} · 重工 {lot['reworkCount']} 次")
        if lot["onHold"]:
            st.warning("重工後此批仍在 hold 中。請在異常處置工作台確認後放行。")
        with st.form(f"rework-{selected}-{lot['stepIndex']}-{lot['reworkCount']}", enter_to_submit=False):
            targets = {step["operation"]: step["ppid"] for step in route["steps"][:lot["stepIndex"]]}
            target = st.selectbox("退回站點", list(targets), index=None,
                                  format_func=lambda operation: f"{operation} · {targets[operation]}")
            actor = st.text_input("重工人員")
            reason = st.text_area("重工原因", max_chars=1000)
            submitted = st.form_submit_button("確認重工")
        if not submitted:
            return
        if not (target and actor.strip() and reason.strip()):
            st.error("請填寫站點、人員及原因。")
            return
        payload = {
            "operation": target, "operator": actor.strip(), "reason": reason.strip(),
            "expectedStepIndex": lot["stepIndex"], "expectedReworkCount": lot["reworkCount"],
        }
        prior, request_id = st.session_state.get("rework_pending", (None, None))
        if prior != (selected, payload):
            request_id = str(uuid4())
            st.session_state["rework_pending"] = ((selected, payload), request_id)
        try:
            fab.mes_call("POST", f"lots/{selected}/rework", {**payload, "requestId": request_id})
        except FabError as error:
            st.error(str(error))
            return
        st.session_state.pop("rework_pending", None)
        st.toast(f"{selected} 已退回 {target}。")
        st.rerun()
