"""整廠驗收：用暫存資料啟動服務，驗證 FDC hold 與復機。"""

import argparse
import os
import subprocess
import sys
import tempfile
from pathlib import Path

from fab import DEMO_TOKENS, ROOT, port_open

sys.path.insert(0, str(ROOT / "services" / "dashboard"))
from fab_ops import FabClient  # noqa: E402


def exercise(client):
    lot = "LOT-E2E-HOLD"
    started = client.run_lot(lot, "FOUP-E2E-HOLD")
    if started["state"] != "RUNNING":
        raise RuntimeError(f"批次未開工：{started}")
    client.wait("FDC 建立基準", lambda: sum(
        chamber["wafersSinceClean"] for chamber in client.equipment_state()["chambers"].values()
    ) >= 12, seconds=40, interval=0.15)
    client.fault("measurement")
    client.wait("FDC hold 與機台 PAUSE", lambda: client.lot(lot)["onHold"]
                and client.equipment_state()["processState"] == "PAUSED", interval=0.15)
    hold = next(hold for hold in client.lot(lot)["activeHolds"] if hold["reasonCode"] == "FDC_OOC")
    client.fault("clear")
    client.release(lot, hold["holdId"], "整廠驗收：已清除量測故障")
    client.wait("機台 RESUME", lambda: "EAP_RESUME" in {item["action"] for item in client.history(lot)},
                interval=0.15)
    actions = {item["action"] for item in client.history(lot)}
    expected = {"R2R_SETTINGS", "TRACK_IN", "HOLD", "EAP_PAUSE", "RELEASE", "EAP_RESUME"}
    if missing := expected - actions:
        raise RuntimeError(f"MES 履歷缺少：{sorted(missing)}")


def exercise_dual(client):
    lot = "LOT-E2E-DUAL"
    client.create_lot(lot, "FOUP-E2E-DUAL", wafer_count=3)
    client.configure_dispatch(enabled=True)
    client.wait("批次完成兩站", lambda: client.lot(lot)["state"] == "COMPLETED", seconds=90)
    events = list(reversed(client.dispatch_decisions()))
    first_pm = next(i for i, event in enumerate(events)
                    if event["kind"] == "PM_STARTED" and event["equipmentId"] == "ETCH-DEMO-01")
    dispatched = [(i, event["equipmentId"]) for i, event in enumerate(events)
                  if event["kind"] == "DISPATCHED" and event["lotId"] == lot]
    if [tool for _, tool in dispatched] != ["ETCH-DEMO-01", "ETCH-DEMO-02"] or not dispatched[0][0] < first_pm < dispatched[1][0]:
        raise RuntimeError(f"批次未在主機台 PM 時改派：{events}")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rabbitmq", choices=("docker", "external", "off"), default="docker")
    parser.add_argument("--dual-tools", action="store_true")
    parser.add_argument("--skip-build", action="store_true")
    args = parser.parse_args(argv)
    if args.dual_tools and args.rabbitmq == "off":
        parser.error("--dual-tools 需要 RabbitMQ")
    eap_port = 8095
    ports = [1883, 5000, 8084, 8086, 8087, 8088, eap_port]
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
        if args.skip_build:
            command.append("--skip-build")
        log_file = output / "launcher.log"
        with log_file.open("w", encoding="utf-8") as log:
            launcher = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT)
            client = FabClient(eap=f"http://127.0.0.1:{eap_port}", timeout=8, token=env["MES_SERVICE_TOKEN"],
                               dispatch_token=env["DISPATCH_SERVICE_TOKEN"])
            try:
                def ready():
                    if launcher.poll() is not None:
                        raise RuntimeError(f"模擬廠提前結束：{launcher.returncode}")
                    return "全部就緒" in log_file.read_text(encoding="utf-8")

                client.wait("模擬廠就緒", ready, seconds=180)
                (exercise_dual if args.dual_tools else exercise)(client)
            except Exception:
                print(log_file.read_text(encoding="utf-8"), file=sys.stderr)
                for name in ("mes", "eap", "fdc"):
                    path = output / "logs" / f"{name}.log"
                    if path.exists():
                        print(f"--- {name} ---", *path.read_text(encoding="utf-8").splitlines()[-15:],
                              sep="\n", file=sys.stderr)
                raise
            finally:
                if launcher.poll() is None:
                    launcher.terminate()
                launcher.wait(timeout=60)
    print("雙機台驗收通過：主機台開始加工 → PM → 第二台加工 → 批次完成"
          if args.dual_tools else "整廠驗收通過：開工 → FDC hold → PAUSE → 解除 hold → RESUME")


if __name__ == "__main__":
    main()
