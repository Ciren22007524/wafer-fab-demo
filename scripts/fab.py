"""一鍵啟動模擬廠與 RabbitMQ，等待每個服務的健康檢查和心跳。"""
import argparse
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "output" / "fab"
LOGS = OUT / "logs"
AMQP_PORT, AMQP_MANAGEMENT_PORT = 5672, 15672
RABBITMQ_IMAGE = "rabbitmq:4-management"
RABBITMQ_CONTAINER = "fab-rabbitmq"
RABBITMQ_DIR = ROOT / "infra" / "rabbitmq"
DEMO_TOKENS = {
    "EAP_SERVICE_TOKEN": "demo-token-at-least-32-characters-long",
    "MES_SERVICE_TOKEN": "mes-demo-token-at-least-32-characters",
    "R2R_SERVICE_TOKEN": "r2r-demo-token-at-least-32-characters",
    "DISPATCH_SERVICE_TOKEN": "dispatch-demo-token-at-least-32-chars",
}
WINDOWS = os.name == "nt"
STATUS_PREFIX = "FAB_STATUS "


def status_reporter(enabled):
    def emit(name, state, **details):
        if enabled:
            print(STATUS_PREFIX + json.dumps({"name": name, "state": state, **details}), flush=True)
    return emit


@dataclass
class Service:
    name: str
    command: list
    ready: callable          # () -> bool
    ports: list = field(default_factory=list)
    url: str = ""
    timeout: float = 60
    process: subprocess.Popen = None
    log: object = None
    container_id_file: Path | None = None


# ---------- 就緒檢查 ----------

def port_open(port, host="127.0.0.1"):
    with socket.socket() as s:
        s.settimeout(0.5)
        return s.connect_ex((host, port)) == 0


def http_json(url):
    try:
        with urllib.request.urlopen(url, timeout=2) as response:
            body = response.read()
            return json.loads(body) if body.strip().startswith(b"{") else {}
    except (OSError, ValueError):
        return None


def amqp_url(user):
    """展示用帳號（密碼規則見 infra/rabbitmq/build_definitions.py）。"""
    return f"amqp://{user}:{user}-demo-password@127.0.0.1:{AMQP_PORT}/%2Ffab"


class Readiness:
    def __init__(self):
        sys.path.insert(0, str(ROOT / "services" / "common"))
        import fabbus

        self.board = fabbus.StatusBoard(amqp_url("launcher"), "launcher", log=lambda *_: None).start()

    def online(self, name):
        return self.board.online(name)

    def stop(self):
        self.board.stop()


def kill_children_with_me():
    """Windows：把 launcher 自己放進一個 job object（KILL_ON_JOB_CLOSE），之後啟動的服務（含 dotnet run 再開的程式）
    都會繼承這個 job。launcher 不論怎麼結束（Ctrl+C、關視窗、被強制結束），系統都會一併結束所有服務，不會留下佔著連接埠的行程。
    Linux／macOS 不處理：Ctrl+C 走正常的停止流程。"""
    if not WINDOWS:
        return None
    import ctypes
    from ctypes import wintypes

    class Basic(ctypes.Structure):
        _fields_ = [("PerProcessUserTimeLimit", ctypes.c_int64), ("PerJobUserTimeLimit", ctypes.c_int64),
                    ("LimitFlags", wintypes.DWORD), ("MinimumWorkingSetSize", ctypes.c_size_t),
                    ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", wintypes.DWORD),
                    ("Affinity", ctypes.c_size_t), ("PriorityClass", wintypes.DWORD), ("SchedulingClass", wintypes.DWORD)]

    class Extended(ctypes.Structure):
        _fields_ = [("BasicLimitInformation", Basic), ("IoInfo", ctypes.c_ulonglong * 6),
                    ("ProcessMemoryLimit", ctypes.c_size_t), ("JobMemoryLimit", ctypes.c_size_t),
                    ("PeakProcessMemoryUsed", ctypes.c_size_t), ("PeakJobMemoryUsed", ctypes.c_size_t)]

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateJobObjectW.restype = wintypes.HANDLE
    kernel32.GetCurrentProcess.restype = wintypes.HANDLE
    kernel32.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    kernel32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    job = kernel32.CreateJobObjectW(None, None)
    info = Extended()
    info.BasicLimitInformation.LimitFlags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    ok = job and kernel32.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info)) \
        and kernel32.AssignProcessToJobObject(job, kernel32.GetCurrentProcess())
    if not ok:
        print(f"  （無法建立 job object，錯誤 {ctypes.get_last_error()}：launcher 被強制結束時服務可能留著）")
    return job  # 保留 handle：launcher 結束時 handle 關閉，job 裡的行程一起結束


def start(service, env):
    LOGS.mkdir(parents=True, exist_ok=True)
    service.log = (LOGS / f"{service.name}.log").open("w", encoding="utf-8")
    flags = subprocess.CREATE_NEW_PROCESS_GROUP if WINDOWS else 0
    service.process = subprocess.Popen(
        service.command, cwd=ROOT, env=env, stdout=service.log, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
        creationflags=flags, start_new_session=not WINDOWS)


def wait_ready(service):
    deadline = time.monotonic() + service.timeout
    while time.monotonic() < deadline:
        if service.process.poll() is not None:
            return f"程式結束（exit {service.process.returncode}）"
        if service.ready():
            return None
        time.sleep(0.3)
    return f"{service.timeout:.0f} 秒內沒有就緒"


def stop(service, grace=5):
    """先送 Ctrl+Break／SIGINT 讓服務正常結束（發布 OFFLINE、關資料庫），逾時再強制結束整個行程樹。"""
    process = service.process
    if service.container_id_file and service.container_id_file.is_file():
        try:
            container_id = service.container_id_file.read_text(encoding="ascii").strip()
            if container_id:
                subprocess.run(["docker", "stop", "--time", str(grace), container_id], capture_output=True, timeout=grace + 5)
        except (OSError, subprocess.TimeoutExpired) as error:
            print(f"  {service.name}：Docker 停止失敗（{error}）")
    if process is None or process.poll() is not None:
        return
    try:
        if WINDOWS:
            process.send_signal(signal.CTRL_BREAK_EVENT)
        else:
            os.killpg(process.pid, signal.SIGINT)
        process.wait(grace)
    except (subprocess.TimeoutExpired, OSError):
        if WINDOWS:
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True)
        else:
            os.killpg(process.pid, signal.SIGKILL)
        process.wait(5)


def tail(path, lines=15):
    try:
        return "\n".join(path.read_text(encoding="utf-8", errors="replace").splitlines()[-lines:])
    except OSError:
        return ""


# ---------- RabbitMQ ----------

def docker_available():
    if shutil.which("docker") is None:
        return False
    return subprocess.run(["docker", "info"], capture_output=True).returncode == 0


def amqp_ready():
    """用只看的帳號登入 /fab：連得上表示 broker 起來了、definitions.json 也載入了（帳號存在）。"""
    if not port_open(AMQP_PORT):
        return False
    sys.path.insert(0, str(RABBITMQ_DIR))
    from wait_ready import ready
    return ready("127.0.0.1", AMQP_PORT)


def rabbitmq_service(config_dir):
    """前景執行 `docker run --rm`：launcher 停止時 docker 把訊號轉給容器，容器結束後自動刪除。
    資料不保留（每次啟動都是乾淨的 broker，拓樸由 definitions.json 重建）。"""
    mounts = [(config_dir / "rabbitmq.conf", "/etc/rabbitmq/conf.d/20-fab.conf"),
              (config_dir / "docker.conf", "/etc/rabbitmq/conf.d/30-definitions.conf"),
              (config_dir / "definitions.json", "/etc/rabbitmq/definitions.json")]
    container_id_file = config_dir / "container.cid"
    command = ["docker", "run", "--rm", "--name", RABBITMQ_CONTAINER, "--cidfile", str(container_id_file),
               "-p", f"127.0.0.1:{AMQP_PORT}:5672", "-p", f"127.0.0.1:{AMQP_MANAGEMENT_PORT}:15672"]
    for source, target in mounts:
        command += ["-v", f"{source}:{target}:ro"]
    return Service("rabbitmq", command + [RABBITMQ_IMAGE], amqp_ready, ports=[AMQP_PORT, AMQP_MANAGEMENT_PORT],
                   url=f"http://127.0.0.1:{AMQP_MANAGEMENT_PORT}（fab-admin / fab-admin-demo-password）", timeout=120,
                   container_id_file=container_id_file)


def resolve_rabbitmq(mode):
    if mode == "auto":
        return "external" if amqp_ready() or not docker_available() else "docker"
    if mode == "docker" and not docker_available():
        raise SystemExit("--rabbitmq docker：找不到 docker 或 Docker 沒有在執行")
    return mode


def prepare_rabbitmq(mode):
    if mode == "external":
        if not amqp_ready():
            raise SystemExit(f"--rabbitmq external：127.0.0.1:{AMQP_PORT} 的 /fab 登入不了"
                             "（broker 沒在跑，或還沒匯入 infra/rabbitmq/definitions.json）")
        print(f"  使用外部 RabbitMQ：amqp://127.0.0.1:{AMQP_PORT}/%2Ffab")
    if mode != "docker":
        return
    if subprocess.run(["docker", "image", "inspect", RABBITMQ_IMAGE], capture_output=True).returncode != 0:
        print(f"  docker pull {RABBITMQ_IMAGE}")
        if subprocess.run(["docker", "pull", RABBITMQ_IMAGE]).returncode != 0:
            raise SystemExit(f"無法下載 {RABBITMQ_IMAGE}")


def build_dotnet():
    for project in ("services/eap/Eap.sln", "services/mes/Mes.slnx"):
        print(f"  dotnet build {project}")
        result = subprocess.run(["dotnet", "build", project, "-v", "q", "-nologo"], cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if result.returncode != 0:
            print(result.stdout[-3000:], result.stderr[-2000:])
            raise SystemExit(f"{project} 建置失敗")


def services(args, status, rabbitmq_dir):
    py = sys.executable
    dotnet = ["dotnet", "run", "--no-build", "--project"]
    eap_url = f"http://127.0.0.1:{args.eap_port}"
    model = ROOT / "output" / "wafer_cnn.pt"
    rabbitmq = [rabbitmq_service(rabbitmq_dir)] if args.rabbitmq == "docker" else []

    def amqp(user):
        return ["--amqp", amqp_url(user)]

    def ready_http(port, *, equipment_online=False):
        health = http_json(f"http://127.0.0.1:{port}/health")
        return bool(health is not None and (not equipment_online or health.get("online") is True)
                    and health.get("rpc") is True)

    secondary_control = "http://127.0.0.1:8096"
    secondary_eap = "http://127.0.0.1:8097"
    second_tool = []
    if args.dual_tools:
        second_tool = [
            Service("equipment-02", dotnet + ["services/eap/src/Equipment.Simulator", "--", "--port", "5001",
                    "--control", secondary_control, "--equipment-id", "ETCH-DEMO-02", "--tick-ms", str(args.tick_ms)],
                    lambda: http_json(f"{secondary_control}/state") is not None,
                    ports=[5001, 8096], url=f"{secondary_control}/state"),
            Service("eap-02", dotnet + ["services/eap/src/Eap.Host", "--", "--port", "5001",
                    "--command-url", secondary_eap, "--equipment-id", "ETCH-DEMO-02",
                    "--wafer-map-dir", str(OUT / "wafer-maps-02")] + amqp("eap"),
                    lambda: ready_http(8097, equipment_online=True)
                    and status.online("eap.ETCH-DEMO-02"),
                    ports=[8097], url=f"{secondary_eap}/health"),
        ]

    listed = rabbitmq + [
        Service("equipment", dotnet + ["services/eap/src/Equipment.Simulator", "--", "--tick-ms", str(args.tick_ms)]
                + (["--replay", str(args.bosch), "--speed", str(args.speed)] if args.bosch else []),
                lambda: http_json("http://127.0.0.1:8084/state") is not None, ports=[5000, 8084], url="http://127.0.0.1:8084/state"),
        Service("eap", dotnet + ["services/eap/src/Eap.Host", "--",
                                 "--command-url", eap_url, "--wafer-map-dir", str(OUT / "wafer-maps")] + amqp("eap")
                + (["--trace"] if args.bosch else []),
                lambda: ready_http(args.eap_port, equipment_online=True)
                and status.online("eap.ETCH-DEMO-01"),
                ports=[args.eap_port], url=f"{eap_url}/health"),
        *second_tool,
        Service("fdc", [py, "services/fdc/fdc_service.py", "--baseline", str(args.baseline),
                        "--log", str(OUT / "fdc-events.jsonl")] + amqp("fdc")
                + (["--trace-limits", str(args.bosch / "fdc-limits.json")] if args.bosch else []),
                lambda: status.online("fdc")),
        Service("yield", [py, "services/analytics/yield_service.py", "--log", str(OUT / "yield-events.jsonl")]
                + amqp("yield"),
                lambda: status.online("yield"), timeout=120),
        Service("r2r", [py, "services/r2r/r2r_service.py", "--http", "127.0.0.1:8087",
                        "--state", str(OUT / "r2r-state.json"), "--log", str(OUT / "r2r-events.jsonl")] + amqp("r2r"),
                lambda: ready_http(8087) and status.online("r2r"),
                ports=[8087], url="http://127.0.0.1:8087/health"),
        Service("mes", dotnet + ["services/mes/src/Mes.Api", "--", "--db", str(OUT / "mes.db"),
                                 "--r2r", "--q-time-seconds", str(args.q_time_seconds)] + amqp("mes")
                                 + (["--dual-tools"] if args.dual_tools else []),
                lambda: ready_http(8086), ports=[8086], url="http://127.0.0.1:8086/health"),
        Service("dispatch", [py, "services/dispatch/dispatch_service.py", "--http", "127.0.0.1:8088",
                             "--pm-every", str(args.pm_every), "--pm-seconds", str(args.pm_seconds),
                             "--log", str(OUT / "dispatch-events.jsonl")] + (["--enabled"] if args.dispatch else [])
                + amqp("dispatch") + (["--secondary-equipment-api", secondary_control] if args.dual_tools else [])
                + (["--aps-shadow"] if args.aps_shadow else []),
                lambda: http_json("http://127.0.0.1:8088/health") is not None
                and status.online("dispatch"),
                ports=[8088], url="http://127.0.0.1:8088/health"),
    ]
    if args.bosch:  # 蝕刻展示只用感測訊號與深度：沒有晶圓圖、沒有派工
        listed = [s for s in listed if s.name not in ("yield", "dispatch")]
    elif not model.exists():
        print(f"  找不到 {model.relative_to(ROOT)}，不啟動良率監控（先依 defect-inspection README 訓練 CNN）")
        listed = [s for s in listed if s.name != "yield"]
    if args.dashboard:
        listed.append(Service(
            "dashboard", [py, "-m", "streamlit", "run", "services/dashboard/etch_app.py" if args.bosch else "services/dashboard/app.py", "--server.headless", "true",
                          "--server.port", str(args.dashboard_port), "--server.address", "127.0.0.1",
                          "--browser.gatherUsageStats", "false"],
            lambda: http_json(f"http://127.0.0.1:{args.dashboard_port}/_stcore/health") is not None,
            ports=[args.dashboard_port], url=f"http://127.0.0.1:{args.dashboard_port}"))
    return listed


def main(argv=None):
    global OUT, LOGS
    parser = argparse.ArgumentParser(description="一鍵啟動模擬晶圓廠（本機展示用）")
    parser.add_argument("--fresh", action="store_true", help="先刪掉上次的 MES 資料庫與事件紀錄（output/fab）")
    parser.add_argument("--no-dashboard", dest="dashboard", action="store_false", help="不啟動儀表板")
    parser.add_argument("--output-dir", type=Path, default=OUT, help="MES 資料庫與展示紀錄的目錄")
    parser.add_argument("--eap-port", type=int, default=8085)
    parser.add_argument("--dashboard-port", type=int, default=8501)
    parser.add_argument("--tick-ms", type=int, default=300, help="模擬機台每個動作的間隔")
    parser.add_argument("--baseline", type=int, default=8, help="FDC Phase I 的筆數")
    parser.add_argument("--launcher-events", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--skip-build", action="store_true", help="不先建置 .NET 專案")
    parser.add_argument("--dual-tools", action="store_true", help="啟動兩台蝕刻機共用派工佇列（需要 RabbitMQ）")
    parser.add_argument("--aps-shadow", action="store_true", help="顯示 APS 建議，實際選批沿用 Q-time 與 CR")
    parser.add_argument("--dispatch", action="store_true", help="啟動時就打開自動派工（預設關閉，可在儀表板打開）")
    parser.add_argument("--q-time-seconds", type=int, default=0, help="批次站間等待上限，0 = 不啟用")
    parser.add_argument("--pm-every", type=int, default=6, help="自動派工時每幾批做一次 PM，0 = 不排")
    parser.add_argument("--pm-seconds", type=float, default=30, help="PM 停機秒數")
    parser.add_argument("--rabbitmq", choices=["auto", "docker", "external"], default="auto",
                        help="RabbitMQ：auto＝優先使用已就緒的 broker，否則啟動 Docker；external＝使用現有 broker")
    parser.add_argument("--bosch", type=Path, metavar="DIR", help="重播 BOSCH 蝕刻資料（請用 scripts/etch.py，會先準備資料）")
    parser.add_argument("--speed", type=float, default=60, help="--bosch 的重播倍率")
    args = parser.parse_args(argv)
    if args.bosch:
        args.bosch = args.bosch.resolve()
    if args.q_time_seconds < 0:
        parser.error("--q-time-seconds 必須為非負整數")
    if args.fresh and args.output_dir.resolve() != OUT:
        parser.error("--fresh 僅用於預設展示目錄；測試可指定新的 --output-dir")
    OUT = args.output_dir.resolve()
    LOGS = OUT / "logs"
    sys.stdout.reconfigure(line_buffering=True, errors="replace")  # 導到檔案時即時輸出；主控台編碼不支援的符號不讓它當掉
    emit = status_reporter(args.launcher_events)
    job = kill_children_with_me()  # noqa: F841（handle 要活到 launcher 結束）
    # Ctrl+Break、SIGTERM 也當成 Ctrl+C：走正常停止流程
    def interrupt(signum, frame):
        raise KeyboardInterrupt

    for name in ("SIGBREAK", "SIGTERM"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), interrupt)

    if args.fresh and OUT.exists():
        shutil.rmtree(OUT)
        print(f"已刪除 {OUT}")
    OUT.mkdir(parents=True, exist_ok=True)

    env = {**os.environ, "PYTHONIOENCODING": "utf-8", "PYTHONUNBUFFERED": "1", **({"FAB_BOSCH_DIR": str(args.bosch)} if args.bosch else {}),
           "FAB_YIELD_LOG": str(OUT / "yield-events.jsonl"), "FAB_EAP_URL": f"http://127.0.0.1:{args.eap_port}"}
    env.pop("FAB_AMQP_URL", None)
    for name, value in DEMO_TOKENS.items():
        env.setdefault(name, value)

    status = None
    rabbitmq_files = None
    started = []
    observed = {}
    try:
        print("建置")
        emit("rabbitmq", "starting", detail="檢查 RabbitMQ")
        try:
            args.rabbitmq = resolve_rabbitmq(args.rabbitmq)
            prepare_rabbitmq(args.rabbitmq)
        except SystemExit as error:
            emit("rabbitmq", "failed", detail=str(error))
            raise
        if args.rabbitmq == "external":
            emit("rabbitmq", "external", detail="使用既有 RabbitMQ，不隨啟動器停止")
        else:
            emit("rabbitmq", "waiting", detail="Docker 已就緒")
        env["FAB_AMQP_URL"] = amqp_url("dashboard")
        if not args.skip_build:
            emit("build", "starting", detail="建置 .NET")
            build_dotnet()

        config_dir = RABBITMQ_DIR
        if args.rabbitmq == "docker":
            # Container 的 rabbitmq 帳號須能讀取 bind mount，即使工作區檔案是 0600。
            rabbitmq_files = tempfile.TemporaryDirectory(prefix="rabbitmq-", dir=OUT)
            config_dir = Path(rabbitmq_files.name)
            for name in ("rabbitmq.conf", "docker.conf", "definitions.json"):
                target = config_dir / name
                shutil.copyfile(RABBITMQ_DIR / name, target)
                target.chmod(0o644)
        status = Readiness()
        planned = services(args, status, config_dir)
        if all(service.name != "yield" for service in planned):
            emit("yield", "skipped", detail="未找到 CNN 模型")
        ports = [port for service in planned for port in service.ports]
        if len(ports) != len(set(ports)):
            parser.error("服務連接埠重複")
        busy = [(s, p) for s in planned for p in s.ports if port_open(p)]
        if busy:
            for service, port in busy:
                emit(service.name, "failed", detail=f"連接埠 {port} 已被占用")
            raise SystemExit(f"連接埠已被占用：{', '.join(f'{s.name}:{p}' for s, p in busy)}（上次的服務還在跑？）")

        print("啟動")
        for service in planned:
            started_at = time.monotonic()
            emit(service.name, "starting")
            started.append(service)
            try:
                start(service, env)
            except OSError as error:
                emit(service.name, "failed", detail=str(error))
                observed[service.name] = "failed"
                raise SystemExit(f"{service.name} 無法啟動：{error}") from error
            problem = wait_ready(service)
            if problem:
                emit(service.name, "failed", detail=problem)
                observed[service.name] = "failed"
                print(f"  ✗ {service.name}: {problem}\n--- {service.log.name} ---\n{tail(Path(service.log.name))}")
                raise SystemExit(1)
            emit(service.name, "ready", detail=f"{time.monotonic() - started_at:.1f} 秒")
            observed[service.name] = "ready"
            print(f"  ✓ {service.name:<10} {time.monotonic() - started_at:5.1f} s  {service.url}")

        print(f"\n全部就緒。紀錄在 {LOGS}，Ctrl+C 停止。")
        dashboard_url = f"http://127.0.0.1:{args.dashboard_port}" if args.dashboard else None
        if dashboard_url:
            print(f"儀表板：{dashboard_url}")
        emit("launcher", "ready", url=dashboard_url)
        monitored = [(s.name, s.ready, "ready") for s in started]
        if args.rabbitmq == "external":
            monitored.insert(0, ("rabbitmq", amqp_ready, "external"))
            observed["rabbitmq"] = "external"
        next_probe = time.monotonic() + 3
        while True:
            for service in started:
                if service.process.poll() is not None:
                    detail = f"程式結束（exit {service.process.returncode}）"
                    emit(service.name, "failed", detail=detail)
                    observed[service.name] = "failed"
                    print(f"\n✗ {service.name} 結束了（exit {service.process.returncode}）\n{tail(Path(service.log.name))}")
                    raise SystemExit(1)
            if args.launcher_events and time.monotonic() >= next_probe:
                for name, probe, healthy in monitored:
                    current = healthy if probe() else "unhealthy"
                    if current != observed[name]:
                        observed[name] = current
                        detail = "健康檢查未通過" if current == "unhealthy" else "健康檢查通過"
                        emit(name, current, detail=detail)
                next_probe = time.monotonic() + 3
            time.sleep(1)
    except KeyboardInterrupt:
        pass
    finally:
        if started:
            emit("launcher", "stopping")
            print("\n停止")
        for service in reversed(started):
            stop(service)
            if service.log:
                service.log.close()
            if observed.get(service.name) != "failed":
                emit(service.name, "stopped")
            print(f"  · {service.name}")
        if status:
            status.stop()
        if rabbitmq_files:
            rabbitmq_files.cleanup()


if __name__ == "__main__":
    main()
