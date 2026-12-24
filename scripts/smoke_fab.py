"""整廠驗收：用暫存資料啟動服務，驗證 FDC hold 與復機。"""

import argparse
import os
import signal
import subprocess
import sys
from datetime import datetime, timedelta, timezone
import tempfile
from pathlib import Path
from uuid import uuid4

from fab import DEMO_TOKENS, ROOT, port_open

sys.path.insert(0, str(ROOT / "services" / "dashboard"))
from fab_ops import FabClient, FabError  # noqa: E402
from lot_trace import timeline  # noqa: E402


def upload_maintenance(client):
    yesterday = datetime.now(timezone.utc) - timedelta(days=1)
    pm2 = {"recordId": "MAINT-DEMO-PM2", "workOrderId": "WO-DEMO-PM2", "chamber": "PM2",
           "startedAt": (yesterday - timedelta(hours=1)).isoformat(), "completedAt": yesterday.isoformat(),
           "action": "更換聚焦環", "result": "壓力校驗通過", "partsReplaced": "聚焦環"}
    pm1 = {**pm2, "recordId": "MAINT-DEMO-PM1", "workOrderId": "WO-DEMO-PM1", "chamber": "PM1"}
    client.sim_call("POST", "maintenance/records", pm2)
    client.sim_call("POST", "maintenance/records", pm2)
    client.sim_call("POST", "maintenance/records", pm1)
    client.wait("設備維修紀錄匯入", lambda: len(client.maintenance_history()) >= 2)
    rows = client.maintenance_history(equipmentId="ETCH-DEMO-01", chamber="PM2",
                                      **{"from": yesterday.date(), "to": yesterday.date()})
    if len(rows) != 1 or rows[0]["report"]["partsReplaced"] != "聚焦環":
        raise RuntimeError(f"維修紀錄重送或日期查詢結果不符：{rows}")


def trigger_fdc_hold(client, lot):
    started = client.run_lot(lot, "FOUP-E2E-HOLD")
    if started["state"] != "RUNNING":
        raise RuntimeError(f"批次未開工：{started}")
    client.wait("FDC 建立基準", lambda: sum(
        chamber["wafersSinceClean"] for chamber in client.equipment_state()["chambers"].values()
    ) >= 12, seconds=40, interval=0.15)
    client.fault("measurement")
    client.wait("FDC hold 與機台 PAUSE", lambda: any(
        hold["reasonCode"] == "FDC_OOC" for hold in client.lot(lot)["activeHolds"]
    ) and client.equipment_state()["processState"] == "PAUSED", interval=0.15)
    return next(hold for hold in client.lot(lot)["activeHolds"] if hold["reasonCode"] == "FDC_OOC")


def exercise(client):
    upload_maintenance(client)
    lot = "LOT-E2E-HOLD"
    hold = trigger_fdc_hold(client, lot)
    trigger = next(event for event in client.history(lot) if event["action"] == "HOLD" and event["refId"] == hold["refId"])
    chamber = trigger["chamber"]
    if not trigger.get("sourceAt"):
        raise RuntimeError("FDC 履歷缺少警報觸發時間")
    records = client.maintenance_history(equipmentId=trigger["equipmentId"], chamber=chamber, before=trigger["sourceAt"])
    if len(records) != 1 or records[0]["report"]["workOrderId"] != f"WO-DEMO-{chamber}":
        raise RuntimeError(f"FDC hold 查詢同腔體維修履歷失敗：{records}")
    client.retain_hold(lot, hold["holdId"], "engineer.smoke", "待確認壓力量測", str(uuid4()))
    if (not client.lot(lot)["onHold"] or client.equipment_state()["processState"] != "PAUSED"
            or any(item["action"] == "RESUME_REQUESTED" for item in client.history(lot))):
        raise RuntimeError("FDC 留置待查後，批次和設備應維持 hold 與 PAUSE")
    client.fault("clear")
    client.release(lot, hold["holdId"], "整廠驗收：已清除量測故障")
    client.wait("機台 RESUME", lambda: "EAP_RESUME" in {item["action"] for item in client.history(lot)},
                interval=0.15)
    rows = timeline(client.history(lot), [])
    actions = {item["action"] for item in rows}
    if not any(row["action"] == "HOLD" and row["source"] == "FDC" and row["equipmentId"] == "ETCH-DEMO-01" for row in rows):
        raise RuntimeError("追溯未記錄 FDC hold 的來源機台")
    expected = {"R2R_SETTINGS", "TRACK_IN", "HOLD", "EAP_PAUSE", "HOLD_RETAINED", "RELEASE", "EAP_RESUME"}
    if missing := expected - actions:
        raise RuntimeError(f"MES 履歷缺少：{sorted(missing)}")


def exercise_qualification(client):
    previous = "LOT-E2E-HOLD"
    client.wait("前批次加工完成", lambda: client.lot(previous)["stepIndex"] == 1
                and client.equipment_state()["processState"] == "IDLE")
    client.mes_call("POST", f"lots/{previous}/holds", {"reasonCode": "ENGINEER_HOLD"})
    equipment = "ETCH-DEMO-01"
    qualification = client.mes_call("POST", "equipment/qualifications", {
        "equipmentId": equipment, "recordId": "MAINT-DEMO-PM2", "operator": "worker.smoke",
    })
    prefix = f"equipment/qualifications/{qualification['id']}"
    production = "LOT-E2E-PROD"
    client.create_lot(production, "FOUP-E2E-PROD", wafer_count=2)
    client.configure_dispatch(enabled=True)

    def blocked(path, body=None, error="equipment_not_eligible"):
        try:
            client.mes_call("POST", path, body)
        except FabError as exc:
            # MES returns a human-readable reason with the status.
            if "409" in str(exc):
                return
            raise
        raise RuntimeError(f"{path} 應拒絕操作（{error}）")

    blocked(f"lots/{production}/track-in")
    release = {"operator": "engineer.smoke", "note": "確認粒子數達規格"}
    for n, limit in enumerate((0, 10), start=1):
        lot = f"LOT-E2E-QA-{n}"
        client.configure_dispatch(enabled=False)
        planned = client.mes_call("POST", f"{prefix}/lots", {
            "lotId": lot, "carrierId": f"FOUP-E2E-QA-{n}", "ppid": "ET-DEMO-B",
            "operator": "worker.smoke", "waferCount": 2, "particleUpperLimit": limit,
        })
        if planned["state"] != "WAITING" or not planned["automaticQualification"]:
            raise RuntimeError(f"驗證批應等待已啟用的自動派工：{planned}")
        blocked(f"{prefix}/release", release, "qualification_not_passed")

        client.configure_dispatch(enabled=True)
        client.wait("驗證批由派工開工", lambda: any(event["kind"] == "QUALIFICATION_DISPATCHED"
                    for event in client.dispatch_decisions(lot)), seconds=40)
        client.wait("設備回傳粒子結果", lambda: client.lot(lot)["state"] == "COMPLETED")
        saved = next(case for case in client.mes_call("GET", "equipment/qualifications") if case["id"] == qualification["id"])
        result = saved["attempts"][-1]["result"]
        if (not result or result["parameter"] != "particle" or result["passed"] != (n == 2)
                or not result["sourceEventId"] or "PM2" not in result["note"]):
            raise RuntimeError(f"粒子驗證結果不符：{saved}")
        if client.lot(production)["state"] != "WAITING":
            raise RuntimeError("簽核前不得派出任何生產批")
    released = client.mes_call("POST", f"{prefix}/release", release)
    if released["releasedBy"] != "engineer.smoke" or len(released["attempts"]) != 2:
        raise RuntimeError(f"復機簽核履歷不符：{released}")
    client.wait("復機後恢復派工", lambda: any(event["kind"] == "DISPATCHED"
                for event in client.dispatch_decisions(production)))
    print("復機驗收通過：人工安排 → 自動開工和回填 PM2 粒子量測 → 首次失敗、再驗通過 → 簽核恢復派工")


def exercise_rework(client):
    client.configure_dispatch(enabled=False)
    client.wait("復機後批次已離開機台", lambda: client.lot("LOT-E2E-PROD")["state"] != "RUNNING"
                and client.equipment_state()["processState"] == "IDLE")
    lot = "LOT-E2E-HOLD"
    before = client.lot(lot)
    request = {"operation": "1100-MAIN-ETCH", "operator": "engineer.smoke", "reason": "複驗後重做主蝕刻",
               "requestId": str(uuid4()), "expectedStepIndex": before["stepIndex"],
               "expectedReworkCount": before["reworkCount"]}
    moved = client.mes_call("POST", f"lots/{lot}/rework", request)
    retried = client.mes_call("POST", f"lots/{lot}/rework", request)
    if moved["stepIndex"] != 0 or not moved["onHold"] or retried["reworkCount"] != 1:
        raise RuntimeError(f"重工退站、保留 hold 或重送結果不符：{moved}")
    hold = next(hold for hold in moved["activeHolds"] if hold["reasonCode"] == "ENGINEER_HOLD")
    client.release(lot, hold["holdId"], "確認可重工")
    client.run_lot(lot)
    client.wait("重工後完成原站點", lambda: client.lot(lot)["stepIndex"] == 1)
    history = client.history(lot)
    if (sum(event["action"] == "REWORK" for event in history) != 1
            or sum(event["action"] == "TRACK_OUT" and event["operation"] == request["operation"] for event in history) != 2):
        raise RuntimeError(f"重工履歷不完整：{history}")
    print("重工驗收通過：退回原站、保留 hold、重送去重、重走製程與保留履歷")


def exercise_dual(client, verify_shadow, verify_q_time=False):
    lot = "LOT-E2E-DUAL"
    client.create_lot(lot, "FOUP-E2E-DUAL", priority=3 if verify_q_time else 1, wafer_count=3)
    client.configure_dispatch(enabled=True)
    if verify_shadow or verify_q_time:
        client.wait("主機台開工", lambda: client.lot(lot)["state"] == "RUNNING")
        client.configure_dispatch(enabled=False)
        client.create_lot("LOT-E2E-PEER", "FOUP-E2E-PEER", priority=1 if verify_q_time else 3, wafer_count=3)
        client.wait("首批等待下一站", lambda: client.lot(lot)["state"] == "WAITING" and client.lot(lot)["stepIndex"] == 1)
        if verify_q_time and client.lot(lot)["qTimeStatus"] != "DUE_SOON":
            raise RuntimeError("等待下一站的批次沒有 Q-time 倒數")
        client.configure_dispatch(enabled=True)
    client.wait("批次完成兩站", lambda: client.lot(lot)["state"] == "COMPLETED", seconds=90)
    events = list(reversed(client.dispatch_decisions()))
    first_pm = next(i for i, event in enumerate(events)
                    if event["kind"] == "PM_STARTED" and event["equipmentId"] == "ETCH-DEMO-01")
    dispatched = [(i, event["equipmentId"]) for i, event in enumerate(events)
                  if event["kind"] == "DISPATCHED" and event["lotId"] == lot]
    if [tool for _, tool in dispatched] != ["ETCH-DEMO-01", "ETCH-DEMO-02"] or not dispatched[0][0] < first_pm < dispatched[1][0]:
        raise RuntimeError(f"批次未在主機台 PM 時改派：{events}")
    trace = timeline(client.history(lot), client.dispatch_decisions(lot))
    starts = [(row["equipmentId"], row["ppid"]) for row in trace if row["action"] == "TRACK_IN"]
    if starts != [("ETCH-DEMO-01", "ET-DEMO-A"), ("ETCH-DEMO-02", "ET-DEMO-B")]:
        raise RuntimeError(f"追溯未記錄完整的機台與配方：{starts}")
    if not any(row["action"] == "DISPATCHED" and row["equipmentId"] == "ETCH-DEMO-02"
               and "ETCH-DEMO-01 保養中" in row["detail"] for row in trace):
        raise RuntimeError("追溯未記錄改派時的 PM 狀態")
    if verify_q_time:
        decision = events[dispatched[1][0]]
        if "Q-time" not in decision["reason"] or not any(row["action"] == "QTIME_WINDOW" for row in trace):
            raise RuntimeError("未看到 Q-time 優先派工或履歷")
        if client.dispatch_decisions("LOT-E2E-EXPIRED"):
            raise RuntimeError("Q-time 逾時批次不應進入派工")
    if verify_shadow:
        shadow = events[dispatched[1][0]].get("apsShadow", {})
        if not shadow.get("suggestedLotId") or not shadow.get("solveMs", 0) > 0:
            raise RuntimeError(f"第二台未記錄 APS 求解：{shadow}")


def exercise_q_time_expiry(client):
    lot = "LOT-E2E-EXPIRED"
    client.create_lot(lot, "FOUP-E2E-EXPIRED", wafer_count=3)
    client.run_lot(lot)
    client.wait("Q-time 逾時 hold", lambda: any(
        hold["reasonCode"] == "QTIME_EXPIRED" for hold in client.lot(lot)["activeHolds"]), seconds=45)
    batch = client.lot(lot)
    if batch["state"] != "WAITING" or batch["stepIndex"] != 1 or batch["qTimeStatus"] != "EXPIRED":
        raise RuntimeError(f"逾時批次未停在下一站：{batch}")


def release_expired_lot(client):
    lot = "LOT-E2E-EXPIRED"
    client.configure_dispatch(enabled=False)
    hold = next(hold for hold in client.lot(lot)["activeHolds"] if hold["reasonCode"] == "QTIME_EXPIRED")
    released = client.release(lot, hold["holdId"], "已確認逾時影響", released_by="engineer.smoke")
    batch = client.lot(lot)
    if (released["releasedBy"] != "engineer.smoke" or released["releaseComment"] != "已確認逾時影響"
            or batch["onHold"] or batch["qTimeStatus"] != "RELEASED"):
        raise RuntimeError(f"Q-time 放行結果不符：{batch}")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rabbitmq", choices=("docker", "external"), default="docker")
    parser.add_argument("--dual-tools", action="store_true")
    parser.add_argument("--aps-shadow", action="store_true")
    parser.add_argument("--q-time", action="store_true", help="驗證 Q-time 優先改派與逾時 hold")
    parser.add_argument("--skip-build", action="store_true")
    args = parser.parse_args(argv)
    if (args.aps_shadow or args.q_time) and not args.dual_tools:
        parser.error("--aps-shadow 或 --q-time 需搭配 --dual-tools 驗收")
    eap_port = 8095
    ports = [5000, 8084, 8086, 8087, 8088, eap_port]
    if args.dual_tools:
        ports.extend((5001, 8096, 8097))
    for port in ports:
        if port_open(port):
            parser.error(f"port {port} 已占用，請使用獨立的測試環境")
    env = {**os.environ, **DEMO_TOKENS}
    with tempfile.TemporaryDirectory(prefix="wafer-smoke-") as temporary:
        output = Path(temporary)
        command = [
            sys.executable, "scripts/fab.py", "--no-dashboard", "--output-dir", str(output),
            "--eap-port", str(eap_port), "--rabbitmq", args.rabbitmq, "--tick-ms", "220", "--baseline", "5",
        ]
        if args.dual_tools:
            command.extend(("--dual-tools", "--pm-every", "1", "--pm-seconds", "30"))
        if args.aps_shadow:
            command.append("--aps-shadow")
        if args.q_time:
            command.extend(("--q-time-seconds", "16"))
        if args.skip_build:
            command.append("--skip-build")
        log_file = output / "launcher.log"
        with log_file.open("w", encoding="utf-8") as log:
            launcher = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT,
                                        creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0)
            client = FabClient(eap=f"http://127.0.0.1:{eap_port}", timeout=8, token=env["MES_SERVICE_TOKEN"],
                               dispatch_token=env["DISPATCH_SERVICE_TOKEN"])
            try:
                def ready():
                    if launcher.poll() is not None:
                        raise RuntimeError(f"模擬廠提前結束：{launcher.returncode}")
                    return "全部就緒" in log_file.read_text(encoding="utf-8")

                client.wait("模擬廠就緒", ready, seconds=180)
                if args.dual_tools:
                    if args.q_time:
                        exercise_q_time_expiry(client)
                    exercise_dual(client, args.aps_shadow, args.q_time)
                    if args.q_time:
                        release_expired_lot(client)
                else:
                    exercise(client)
                    exercise_qualification(client)
                    exercise_rework(client)
            except Exception:
                print(log_file.read_text(encoding="utf-8"), file=sys.stderr)
                for name in ("mes", "eap", "fdc", "dispatch", "eap-02", "equipment-02"):
                    path = output / "logs" / f"{name}.log"
                    if path.exists():
                        print(f"--- {name} ---", *path.read_text(encoding="utf-8").splitlines()[-15:],
                              sep="\n", file=sys.stderr)
                raise
            finally:
                if launcher.poll() is None:
                    if os.name == "nt":
                        launcher.send_signal(signal.CTRL_BREAK_EVENT)
                    else:
                        launcher.terminate()
                try:
                    launcher.wait(timeout=60)
                except subprocess.TimeoutExpired:
                    launcher.kill()
                    launcher.wait()
                    raise
    if args.q_time:
        print("Q-time 驗收通過：逾時 hold 與放行、接近到限的批次優先改派與追溯")
    if args.aps_shadow:
        print("APS 影子驗收通過：派工事件含 CP-SAT 建議與求解時間")
    print("雙機台驗收通過：主機台開始加工 → PM → 第二台加工 → 批次完成"
          if args.dual_tools else "整廠驗收通過：設備匯入維修履歷，FDC hold 可查同腔體紀錄、留置與放行")


if __name__ == "__main__":
    main()
