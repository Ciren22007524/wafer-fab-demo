"""一鍵啟動整座模擬晶圓廠：broker、模擬機台、EAP、FDC、良率監控、R2R、MES、派工、儀表板（9 個服務）。

    poetry run python scripts/fab.py [--fresh] [--no-dashboard] [--tick-ms 300] [--baseline 8] [--rabbitmq auto]

RabbitMQ（docs/adr/0001-rabbitmq-message-bus.md）搬遷中：--rabbitmq 決定要不要一起啟動 RabbitMQ
（auto：有 Docker 就用 Docker 啟動；docker：一定要；external：連到已經載入 infra/rabbitmq/definitions.json 的 broker；off：不用）。
有 RabbitMQ 時：EAP 把機台事件發到 fab.events，FDC、良率、R2R、MES 從各自的 queue 收，各服務結果也發到 fab.events，
儀表板從 RabbitMQ 看，就緒判斷改看 fab.status 心跳；批次訊號與服務間指令也走 RabbitMQ。MQTT 保留到階段 5。
--rabbitmq off 時和以前一樣全部走 MQTT。

依序啟動，每個服務就緒（HTTP health、MQTT 上線狀態）才啟動下一個；任何一個沒起來或中途結束就全部停掉。
Ctrl+C 依相反順序停止。各服務的輸出寫到 output/fab/logs/{服務}.log。

只給本機展示用：服務都只綁 127.0.0.1，service token 用 README 裡的展示值（環境變數有設就用環境變數）。
"""
import argparse
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path

import paho.mqtt.client as mqtt

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "output" / "fab"
LOGS = OUT / "logs"
BROKER_PORT = 1883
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


class StatusWatcher:
    """訂閱各服務的 retained 上線狀態（fab/fdc/status、fab/yield/status、fab/+/+/status）。"""

    def __init__(self, port):
        self.states = {}
        self._client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"fab-launcher-{os.getpid()}")
        self._client.on_connect = lambda c, *_: c.subscribe([("fab/+/status", 1), ("fab/+/+/status", 1)])
        self._client.on_message = self._on_message
        self._client.reconnect_delay_set(0.5, 2)  # broker 還沒起來時一直重試
        self._client.connect_async("127.0.0.1", port)
        self._client.loop_start()

    def _on_message(self, client, userdata, message):
        try:
            self.states[message.topic] = json.loads(message.payload).get("state")
        except ValueError:
            pass

    def online(self, topic):
        return self.states.get(topic) == "ONLINE"

    def stop(self):
        self._client.loop_stop()
        self._client.disconnect()


def amqp_url(user):
    """展示用帳號（密碼規則見 infra/rabbitmq/build_definitions.py）。"""
    return f"amqp://{user}:{user}-demo-password@127.0.0.1:{AMQP_PORT}/%2Ffab"


class Readiness:
    """服務上線判斷：有 RabbitMQ 看 fab.status 心跳（launcher 帳號），沒有就看 MQTT retained 狀態。"""

    def __init__(self, amqp):
        self.mqtt = StatusWatcher(BROKER_PORT)
        self.board = None
        if amqp:
            sys.path.insert(0, str(ROOT / "services" / "common"))
            import fabbus
            # broker 可能還沒起來：Consumer 會自己重試
            self.board = fabbus.StatusBoard(amqp_url("launcher"), "launcher", log=lambda *_: None).start()

    def online(self, topic, name):
        return self.board.online(name) if self.board else self.mqtt.online(topic)

    def stop(self):
        self.mqtt.stop()
        if self.board:
            self.board.stop()


# ---------- 啟動與停止 ----------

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


def rabbitmq_service():
    """前景執行 `docker run --rm`：launcher 停止時 docker 把訊號轉給容器，容器結束後自動刪除。
    資料不保留（每次啟動都是乾淨的 broker，拓樸由 definitions.json 重建）。"""
    mounts = [(RABBITMQ_DIR / "rabbitmq.conf", "/etc/rabbitmq/conf.d/20-fab.conf"),
              (RABBITMQ_DIR / "docker.conf", "/etc/rabbitmq/conf.d/30-definitions.conf"),
              (RABBITMQ_DIR / "definitions.json", "/etc/rabbitmq/definitions.json")]
    command = ["docker", "run", "--rm", "--name", RABBITMQ_CONTAINER,
               "-p", f"127.0.0.1:{AMQP_PORT}:5672", "-p", f"127.0.0.1:{AMQP_MANAGEMENT_PORT}:15672"]
    for source, target in mounts:
        command += ["-v", f"{source}:{target}:ro"]
    return Service("rabbitmq", command + [RABBITMQ_IMAGE], amqp_ready, ports=[AMQP_PORT, AMQP_MANAGEMENT_PORT],
                   url=f"http://127.0.0.1:{AMQP_MANAGEMENT_PORT}（fab-admin / fab-admin-demo-password）", timeout=120)


def resolve_rabbitmq(mode):
    """回傳實際的模式：docker、external 或 off。"""
    if mode == "auto":
        if docker_available():
            return "docker"
        print("  沒有可用的 Docker，不啟動 RabbitMQ，服務之間全部走 MQTT（要用請見 infra/rabbitmq/README.md）")
        return "off"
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
    # 上次沒有正常結束留下的容器（例如 launcher 被強制結束）
    subprocess.run(["docker", "rm", "-f", RABBITMQ_CONTAINER], capture_output=True)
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


def services(args, status):
    py = sys.executable
    dotnet = ["dotnet", "run", "--no-build", "--project"]
    broker = f"localhost:{BROKER_PORT}"
    eap_url = f"http://127.0.0.1:{args.eap_port}"
    model = ROOT / "output" / "wafer_cnn.pt"
    rabbitmq = [rabbitmq_service()] if args.rabbitmq == "docker" else []

    def amqp(user):
        return ["--amqp", amqp_url(user)] if args.rabbitmq != "off" else []

    def ready_http(port, *, equipment_online=False):
        health = http_json(f"http://127.0.0.1:{port}/health")
        return bool(health is not None and (not equipment_online or health.get("online") is True)
                    and (args.rabbitmq == "off" or health.get("rpc") is True))

    secondary_control = "http://127.0.0.1:8096"
    secondary_eap = "http://127.0.0.1:8097"
    second_tool = []
    if args.dual_tools:
        second_tool = [
            Service("equipment-02", dotnet + ["services/eap/src/Equipment.Simulator", "--", "--port", "5001",
                    "--control", secondary_control, "--equipment-id", "ETCH-DEMO-02", "--tick-ms", str(args.tick_ms)],
                    lambda: http_json(f"{secondary_control}/state") is not None,
                    ports=[5001, 8096], url=f"{secondary_control}/state"),
            Service("eap-02", dotnet + ["services/eap/src/Eap.Host", "--", "--port", "5001", "--mqtt", broker,
                    "--command-url", secondary_eap, "--equipment-id", "ETCH-DEMO-02",
                    "--wafer-map-dir", str(OUT / "wafer-maps-02")] + amqp("eap"),
                    lambda: ready_http(8097, equipment_online=True)
                    and status.online("fab/etch/ETCH-DEMO-02/status", "eap.ETCH-DEMO-02"),
                    ports=[8097], url=f"{secondary_eap}/health"),
        ]

    listed = rabbitmq + [
        Service("broker", [py, "services/fdc/dev_broker.py", "--port", str(BROKER_PORT)],
                lambda: port_open(BROKER_PORT), ports=[BROKER_PORT], url=f"mqtt://127.0.0.1:{BROKER_PORT}"),
        Service("equipment", dotnet + ["services/eap/src/Equipment.Simulator", "--", "--tick-ms", str(args.tick_ms)],
                lambda: http_json("http://127.0.0.1:8084/state") is not None, ports=[5000, 8084], url="http://127.0.0.1:8084/state"),
        Service("eap", dotnet + ["services/eap/src/Eap.Host", "--", "--mqtt", broker,
                                 "--command-url", eap_url, "--wafer-map-dir", str(OUT / "wafer-maps")] + amqp("eap"),
                lambda: ready_http(args.eap_port, equipment_online=True)
                and status.online("fab/etch/ETCH-DEMO-01/status", "eap.ETCH-DEMO-01"),
                ports=[args.eap_port], url=f"{eap_url}/health"),
        *second_tool,
        Service("fdc", [py, "services/fdc/fdc_service.py", "--broker", broker, "--baseline", str(args.baseline),
                        "--log", str(OUT / "fdc-events.jsonl")] + amqp("fdc"),
                lambda: status.online("fab/fdc/status", "fdc")),
        Service("yield", [py, "services/analytics/yield_service.py", "--broker", broker, "--log", str(OUT / "yield-events.jsonl")]
                + amqp("yield"),
                lambda: status.online("fab/yield/status", "yield"), timeout=120),
        Service("r2r", [py, "services/r2r/r2r_service.py", "--broker", broker, "--http", "127.0.0.1:8087",
                        "--state", str(OUT / "r2r-state.json"), "--log", str(OUT / "r2r-events.jsonl")] + amqp("r2r"),
                lambda: ready_http(8087) and status.online("fab/r2r/status", "r2r"),
                ports=[8087], url="http://127.0.0.1:8087/health"),
        Service("mes", dotnet + ["services/mes/src/Mes.Api", "--", "--mqtt", broker, "--db", str(OUT / "mes.db"),
                                 "--r2r-url", "http://127.0.0.1:8087", "--eap-url", eap_url] + amqp("mes")
                                 + (["--dual-tools"] if args.dual_tools else []),
                lambda: ready_http(8086), ports=[8086], url="http://127.0.0.1:8086/health"),
        Service("dispatch", [py, "services/dispatch/dispatch_service.py", "--broker", broker, "--http", "127.0.0.1:8088",
                             "--pm-every", str(args.pm_every), "--pm-seconds", str(args.pm_seconds),
                             "--log", str(OUT / "dispatch-events.jsonl")] + (["--enabled"] if args.dispatch else [])
                + amqp("dispatch") + (["--secondary-equipment-api", secondary_control] if args.dual_tools else [])
                + (["--aps-shadow"] if args.aps_shadow else []),
                lambda: http_json("http://127.0.0.1:8088/health") is not None
                and status.online("fab/dispatch/status", "dispatch"),
                ports=[8088], url="http://127.0.0.1:8088/health"),
    ]
    if not model.exists():
        print(f"  找不到 {model.relative_to(ROOT)}，不啟動良率監控（先依 defect-inspection README 訓練 CNN）")
        listed = [s for s in listed if s.name != "yield"]
    if args.dashboard:
        listed.append(Service(
            "dashboard", [py, "-m", "streamlit", "run", "services/dashboard/app.py", "--server.headless", "true",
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
    parser.add_argument("--skip-build", action="store_true", help="不先建置 .NET 專案")
    parser.add_argument("--dual-tools", action="store_true", help="啟動兩台蝕刻機共用派工佇列（需要 RabbitMQ）")
    parser.add_argument("--aps-shadow", action="store_true", help="顯示 APS 建議，實際選批由 CR 執行")
    parser.add_argument("--dispatch", action="store_true", help="啟動時就打開自動派工（預設關閉，可在儀表板打開）")
    parser.add_argument("--pm-every", type=int, default=6, help="自動派工時每幾批做一次 PM，0 = 不排")
    parser.add_argument("--pm-seconds", type=float, default=30, help="PM 停機秒數")
    parser.add_argument("--rabbitmq", choices=["auto", "docker", "external", "off"], default="auto",
                        help="RabbitMQ：auto＝有 Docker 就用 Docker 啟動；external＝連到已經在跑的 broker；off＝不用")
    args = parser.parse_args(argv)
    if args.fresh and args.output_dir.resolve() != OUT:
        parser.error("--fresh 僅用於預設展示目錄；測試可指定新的 --output-dir")
    OUT = args.output_dir.resolve()
    LOGS = OUT / "logs"
    sys.stdout.reconfigure(line_buffering=True, errors="replace")  # 導到檔案時即時輸出；主控台編碼不支援的符號不讓它當掉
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

    env = {**os.environ, "PYTHONIOENCODING": "utf-8", "PYTHONUNBUFFERED": "1",
           "FAB_YIELD_LOG": str(OUT / "yield-events.jsonl"), "FAB_EAP_URL": f"http://127.0.0.1:{args.eap_port}"}
    env.pop("FAB_AMQP_URL", None)
    for name, value in DEMO_TOKENS.items():
        env.setdefault(name, value)

    print("建置")
    args.rabbitmq = resolve_rabbitmq(args.rabbitmq)
    if args.dual_tools and args.rabbitmq == "off":
        parser.error("--dual-tools 需要 RabbitMQ")
    prepare_rabbitmq(args.rabbitmq)
    if args.rabbitmq != "off":
        env["FAB_AMQP_URL"] = amqp_url("dashboard")  # 儀表板改從 RabbitMQ 看
    if not args.skip_build:
        build_dotnet()

    status = None
    started = []
    try:
        status = Readiness(args.rabbitmq != "off")
        planned = services(args, status)
        ports = [port for service in planned for port in service.ports]
        if len(ports) != len(set(ports)):
            parser.error("服務連接埠重複")
        busy = [f"{s.name}:{p}" for s in planned for p in s.ports if port_open(p)]
        if busy:
            raise SystemExit(f"連接埠已被占用：{', '.join(busy)}（上次的服務還在跑？）")

        print("啟動")
        for service in planned:
            started_at = time.monotonic()
            start(service, env)
            started.append(service)
            problem = wait_ready(service)
            if problem:
                print(f"  ✗ {service.name}: {problem}\n--- {service.log.name} ---\n{tail(Path(service.log.name))}")
                raise SystemExit(1)
            print(f"  ✓ {service.name:<10} {time.monotonic() - started_at:5.1f} s  {service.url}")

        print(f"\n全部就緒。紀錄在 {LOGS}，Ctrl+C 停止。")
        if args.dashboard:
            print(f"儀表板：http://127.0.0.1:{args.dashboard_port}")
        while True:
            for service in started:
                if service.process.poll() is not None:
                    print(f"\n✗ {service.name} 結束了（exit {service.process.returncode}）\n{tail(Path(service.log.name))}")
                    raise SystemExit(1)
            time.sleep(1)
    except KeyboardInterrupt:
        pass
    finally:
        if started:
            print("\n停止")
        for service in reversed(started):
            stop(service)
            service.log.close()
            print(f"  · {service.name}")
        if status:
            status.stop()


if __name__ == "__main__":
    main()
