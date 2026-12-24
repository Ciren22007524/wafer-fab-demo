"""蝕刻站驗收：重播 → SECS trace → RabbitMQ → FDC hold → 解除，加上 R2R 逐片調整。

    python scripts/smoke_etch.py                      # 用合成的短資料（CI 用，不必下載）
    python scripts/smoke_etch.py --bosch data/bosch   # 用真實資料
"""
import argparse
import json
import os
import signal
import subprocess
import sys
import tempfile
from pathlib import Path

from fab import DEMO_TOKENS, ROOT, port_open

sys.path.insert(0, str(ROOT / "services" / "dashboard"))
sys.path.insert(0, str(ROOT / "services" / "fdc"))
import bosch_data  # noqa: E402
from fab_ops import FabClient  # noqa: E402

LOT = "BOSCH-L01"
FAULTY = 3  # 這一片注入故障


def rows(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()] if path.exists() else []


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def exercise(client, output, manifest):
    wafers = [w for w in manifest["wafers"] if w["lot"] == 1]
    client.create_lot(LOT, "FOUP-ETCH-01", wafer_count=len(wafers), route_id="BOSCH-ETCH")
    check(client.run_lot(LOT)["state"] == "RUNNING", "批次未開工")

    def wafer(n):
        return (client.equipment_state()["wafers"] or [])[n - 1]

    client.wait(f"第 {FAULTY - 1} 片進 chamber", lambda: wafer(FAULTY - 1)["stage"] == "InChamber", seconds=60, interval=0.1)
    client.fault("rf-reflected")  # 加工中注入：這一片不受影響，下一片開始才生效
    client.wait("FDC hold 與機台 PAUSE", lambda: client.lot(LOT)["onHold"]
                and client.equipment_state()["processState"] == "PAUSED", seconds=60, interval=0.1)
    client.wait("故障片做完放回", lambda: wafer(FAULTY)["stage"] == "Returned", seconds=30, interval=0.1)
    client._sleep(3)
    check(wafer(FAULTY + 1)["stage"] == "InCarrier", "hold 之後不應該再拿下一片")
    holds = client.lot(LOT)["activeHolds"]
    check([h["reasonCode"] for h in holds] == ["FDC_OOC"] and holds[0]["waferId"] == f"{LOT}-{FAULTY:02}", f"hold 不符：{holds}")

    client.fault("clear")
    client.release(LOT, holds[0]["holdId"], "驗收：已排除 RF 反射功率異常")
    client.wait("整批完成", lambda: client.lot(LOT)["state"] == "COMPLETED", seconds=30 + 16 * len(wafers))

    fdc = [e for e in rows(output / "fdc-events.jsonl") if e.get("lotId") == LOT]  # 共用 broker 時可能有其他測試留下的事件
    check([e["waferId"] for e in fdc] == [f"{LOT}-{w['wafer']:02}" for w in wafers], "每片都要有一筆 FDC 判斷，而且依順序")
    for event, source in zip(fdc, wafers):
        check(event["samples"] == {"received": source["samples"], "missing": 0}, f"trace 不完整：{event['waferId']} {event['samples']}")
    alarms = [(e["waferId"], e["parameter"]) for e in fdc if e["severity"] == "ALARM"]
    check(alarms == [(f"{LOT}-{FAULTY:02}", "SourceRFReflectedPower")], f"只有注入故障的那片要警報：{alarms}")

    updates = {e["waferId"]: e for e in rows(output / "r2r-events.jsonl") if e["kind"] == "R2R_UPDATE" and e["lotId"] == LOT}
    measured = [w for w in wafers if w["depthUm"] is not None]
    check(sorted(updates) == [f"{LOT}-{w['wafer']:02}" for w in measured], f"沒量測的片不應該有深度：{sorted(updates)}")
    expected = 600.0
    for n, source in enumerate(wafers):
        update = updates.get(f"{LOT}-{source['wafer']:02}")
        if update is None:
            continue
        check(abs(update["etchTimeS"] - expected) < 0.01, f"{update['waferId']} 沒有用上一片算出的時間：{update['etchTimeS']} ≠ {expected}")
        check(abs(update["value"] - source["depthUm"] * update["etchTimeS"] / 600) < 0.002, f"深度不符：{update}")
        expected = update["nextEtchTimeS"]
    check(expected > 600, "深度逐片變淺，R2R 應該把時間拉長")
    print(f"蝕刻站驗收通過：{len(wafers)} 片訊號完整；第 {FAULTY} 片故障 → hold → 解除；蝕刻時間 600 → {expected:.1f} 秒")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--bosch", type=Path, help="真實資料的資料夾；不給就用合成資料")
    parser.add_argument("--rabbitmq", choices=("docker", "external"), default="docker")
    parser.add_argument("--skip-build", action="store_true")
    args = parser.parse_args(argv)
    if busy := [port for port in (5000, 8084, 8086, 8087, 8095) if port_open(port)]:
        parser.error(f"port {busy} 已占用")
    env = {**os.environ, **DEMO_TOKENS}
    with tempfile.TemporaryDirectory(prefix="etch-smoke-") as temporary:
        output = Path(temporary) / "out"
        data = args.bosch or Path(temporary) / "bosch"
        if args.bosch is None:
            bosch_data.write_synthetic(data)
        manifest, _ = bosch_data.load_replay(data)
        command = [sys.executable, "scripts/etch.py", "--bosch", str(data.resolve()), "--no-dashboard", "--output-dir", str(output),
                   "--eap-port", "8095", "--rabbitmq", args.rabbitmq] + (["--skip-build"] if args.skip_build else [])
        output.mkdir()
        log_file = output / "launcher.log"
        with log_file.open("w", encoding="utf-8") as log:
            launcher = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT,
                                        creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0)
            client = FabClient(eap="http://127.0.0.1:8095", timeout=8, token=env["MES_SERVICE_TOKEN"])
            try:
                def ready():
                    check(launcher.poll() is None, f"提前結束：{launcher.returncode}")
                    return "全部就緒" in log_file.read_text(encoding="utf-8")

                client.wait("蝕刻站就緒", ready, seconds=180)
                exercise(client, output, manifest)
            except Exception:
                print(log_file.read_text(encoding="utf-8"), file=sys.stderr)
                for path in sorted((output / "logs").glob("*.log")):
                    print(f"--- {path.stem} ---", *[line[:400] for line in path.read_text(encoding="utf-8").splitlines()[-12:]],
                          sep="\n", file=sys.stderr)
                raise
            finally:
                if launcher.poll() is None:
                    launcher.send_signal(signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGTERM)
                launcher.wait(timeout=60)


if __name__ == "__main__":
    main()
