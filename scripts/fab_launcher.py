"""Desktop controls for the existing fab supervisor."""

import importlib.util
import json
import os
import queue
import shutil
import signal
import subprocess
import sys
import threading
import tkinter as tk
import webbrowser
from tkinter import font, ttk
from tkinter.scrolledtext import ScrolledText

from fab import ROOT, STATUS_PREFIX, WINDOWS, port_open

SERVICES = {
    "rabbitmq": "RabbitMQ",
    "equipment": "模擬機台 01",
    "eap": "EAP 01",
    "equipment-02": "模擬機台 02",
    "eap-02": "EAP 02",
    "fdc": "FDC 製程監控",
    "yield": "良率監控",
    "r2r": "R2R 製程控制",
    "mes": "MES",
    "dispatch": "派工",
    "dashboard": "儀表板",
}
STATES = {
    "waiting": ("等待啟動", "#526477"),
    "starting": ("啟動中", "#865000"),
    "ready": ("就緒", "#087346"),
    "external": ("外部服務", "#175397"),
    "skipped": ("略過", "#526477"),
    "unhealthy": ("未通過檢查", "#9e2219"),
    "failed": ("失敗", "#9e2219"),
    "stopped": ("已停止", "#526477"),
}


class Launcher:
    def __init__(self, root, options=()):
        self.root = root
        self.options = options
        self.messages = queue.SimpleQueue()
        self.process = None
        self.dashboard_url = None
        self.stopping = False
        self.closing = False

        root.title("Wafer Fab Demo · 啟動器")
        root.geometry("800x720")
        root.minsize(680, 620)
        root.configure(bg="#edf2f7")
        root.protocol("WM_DELETE_WINDOW", self.close)
        ui_font = font.nametofont("TkDefaultFont")
        installed = set(font.families(root))
        cjk_font = next((family for family in ("Microsoft JhengHei UI", "Microsoft JhengHei", "PingFang TC",
                                               "Noto Sans CJK TC", "Noto Sans CJK HK", "Noto Sans CJK SC")
                         if family in installed), None)
        if cjk_font:
            ui_font.configure(family=cjk_font)
        heading_font = ui_font.copy()
        heading_font.configure(size=21, weight="bold")
        self.heading_font = heading_font
        style = ttk.Style(root)
        style.theme_use("clam")
        style.configure("TFrame", background="#edf2f7")
        style.configure("TLabel", background="#edf2f7", foreground="#172a40")
        style.configure("Heading.TLabel", font=self.heading_font)
        style.configure("TCheckbutton", background="#edf2f7", foreground="#172a40")
        style.configure("TButton", padding=(11, 6))
        style.configure("Primary.TButton", background="#235ab1", foreground="#ffffff")
        style.map("Primary.TButton", background=[("disabled", "#8499b8"), ("active", "#194686")])
        style.configure("Treeview", rowheight=26)
        style.configure("Treeview.Heading", background="#dce6f2", foreground="#172a40")

        frame = ttk.Frame(root, padding=20)
        frame.pack(fill="both", expand=True)
        ttk.Label(frame, text="模擬晶圓廠", style="Heading.TLabel").pack(anchor="w")
        self.summary = tk.StringVar(value="等待啟動")
        ttk.Label(frame, textvariable=self.summary).pack(anchor="w", pady=(3, 12))

        actions = ttk.Frame(frame)
        actions.pack(fill="x", pady=(0, 12))
        self.start_button = ttk.Button(actions, text="啟動整廠", command=self.start, style="Primary.TButton")
        self.start_button.pack(side="left", padx=(0, 6))
        self.stop_button = ttk.Button(actions, text="停止", command=self.stop, state="disabled")
        self.stop_button.pack(side="left", padx=(0, 6))
        self.dashboard_button = ttk.Button(actions, text="開啟儀表板", command=self.open_dashboard, state="disabled")
        self.dashboard_button.pack(side="left")
        self.dual = tk.BooleanVar(value="--dual-tools" in options)
        self.dual_button = ttk.Checkbutton(actions, text="啟用雙機台", variable=self.dual)
        self.dual_button.pack(side="right")

        self.table = ttk.Treeview(frame, columns=("name", "status", "detail"), show="headings", height=len(SERVICES))
        for field, title, width in (("name", "服務", 190), ("status", "狀態", 145), ("detail", "詳細資訊", 320)):
            self.table.heading(field, text=title, anchor="w")
            self.table.column(field, width=width, stretch=field == "detail")
        for key, (_, color) in STATES.items():
            self.table.tag_configure(key, foreground=color)
        self.table.pack(fill="x")
        self.reset_services()

        ttk.Label(frame, text="啟動與運行紀錄").pack(anchor="w", pady=(12, 4))
        self.log = ScrolledText(frame, height=8, bg="#172a40", fg="#eff6ff", insertbackground="#eff6ff",
                                font=ui_font, relief="flat", padx=8, pady=8)
        self.log.pack(fill="both", expand=True)
        self.log.configure(state="disabled")
        self.root.after(80, self.poll)

    def reset_services(self):
        for name, label in SERVICES.items():
            if not self.table.exists(name):
                self.table.insert("", "end", iid=name, values=(label, "", ""))
            if name.endswith("-02") and not self.dual.get():
                self.set_service(name, "skipped", "單機台模式")
            else:
                self.set_service(name, "waiting")

    def set_service(self, name, state, detail=""):
        if name in SERVICES and state in STATES:
            self.table.item(name, values=(SERVICES[name], STATES[state][0], detail), tags=(state,))

    def write_log(self, text):
        self.log.configure(state="normal")
        self.log.insert("end", text.rstrip() + "\n")
        count = int(self.log.index("end-1c").split(".")[0])
        if count > 1000:
            self.log.delete("1.0", f"{count - 1000 + 1}.0")
        self.log.see("end")
        self.log.configure(state="disabled")

    def start(self):
        if self.process is not None:
            return
        self.reset_services()
        missing = [module for module in ("streamlit", "pika") if importlib.util.find_spec(module) is None]
        dotnet = shutil.which("dotnet")
        if missing or dotnet is None:
            self.summary.set("環境尚未備妥")
            if missing:
                self.write_log(f"缺少 Python 套件：{', '.join(missing)}。在專案目錄執行 poetry install。")
            if dotnet is None:
                self.write_log("找不到 dotnet。請安裝 .NET 10 SDK 並確認已加入 PATH。")
            return
        args = [sys.executable, "-u", str(ROOT / "scripts" / "fab.py"), "--launcher-events", *self.options]
        if "--eap-port" not in self.options and port_open(8085):
            args.extend(("--eap-port", "8095"))
            self.write_log("EAP 預設連接埠 8085 已被占用，改用 8095。")
        if self.dual.get() and "--dual-tools" not in self.options:
            args.append("--dual-tools")
        self.summary.set("正在啟動模擬晶圓廠…")
        self.write_log("開始啟動")
        try:
            self.process = subprocess.Popen(
                args, cwd=ROOT, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                env={**os.environ, "PYTHONIOENCODING": "utf-8"}, encoding="utf-8", errors="replace",
                creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if WINDOWS else 0,
                start_new_session=not WINDOWS,
            )
        except OSError as error:
            self.summary.set("啟動失敗")
            self.write_log(str(error))
            return
        self.start_button.configure(state="disabled")
        self.stop_button.configure(state="normal")
        self.dual_button.configure(state="disabled")
        threading.Thread(target=self.read_output, args=(self.process,), daemon=True).start()

    def read_output(self, process):
        with process.stdout:
            for line in process.stdout:
                self.messages.put(("output", line))
        self.messages.put(("exit", process.wait()))

    def poll(self):
        while True:
            try:
                kind, value = self.messages.get_nowait()
            except queue.Empty:
                break
            if kind == "exit":
                self.finish(value)
                if self.closing:
                    return
            elif value.startswith(STATUS_PREFIX):
                self.handle_status(json.loads(value[len(STATUS_PREFIX):]))
            else:
                self.write_log(value)
        self.root.after(80, self.poll)

    def handle_status(self, event):
        name, state = event["name"], event["state"]
        if name == "launcher" and state == "ready" and not self.stopping:
            self.summary.set("全部就緒")
            self.dashboard_url = event.get("url")
            if self.dashboard_url:
                self.dashboard_button.configure(state="normal")
                self.open_dashboard()
        elif name == "launcher" and state == "stopping":
            self.summary.set("正在停止服務…")
            self.dashboard_button.configure(state="disabled")
        elif name == "build" and state == "starting" and not self.stopping:
            self.summary.set("正在建置 .NET…")
        elif name in SERVICES:
            self.set_service(name, state, event.get("detail", ""))
            if not self.dashboard_url and state == "starting" and not self.stopping:
                self.summary.set(f"正在啟動 {SERVICES[name]}…")
            elif self.dashboard_url and not self.stopping:
                degraded = any(self.table.item(item, "tags") in (("unhealthy",), ("failed",)) for item in SERVICES)
                self.summary.set("部分服務需要檢查" if degraded else "全部就緒")
                self.dashboard_button.configure(state="normal" if self.table.item("dashboard", "tags") == ("ready",) else "disabled")

    def open_dashboard(self):
        if self.dashboard_url:
            threading.Thread(target=webbrowser.open, args=(self.dashboard_url,), daemon=True).start()

    def stop(self):
        if self.process is None or self.stopping:
            return
        self.stopping = True
        self.summary.set("正在停止服務…")
        self.stop_button.configure(state="disabled")
        self.dashboard_button.configure(state="disabled")
        try:
            if WINDOWS:
                self.process.send_signal(signal.CTRL_BREAK_EVENT)
            else:
                os.killpg(self.process.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        except OSError as error:
            self.write_log(f"無法發送停止訊號：{error}")
            self.stopping = False
            self.stop_button.configure(state="normal")

    def finish(self, returncode):
        failed = returncode != 0 and not self.stopping
        for name in SERVICES:
            if self.table.item(name, "tags") in (("starting",), ("ready",), ("unhealthy",), ("waiting",)):
                self.set_service(name, "stopped")
        self.summary.set(f"啟動器結束（代碼 {returncode}），請查看紀錄" if failed else "已停止")
        self.process = None
        self.dashboard_url = None
        self.stopping = False
        self.start_button.configure(state="normal")
        self.dual_button.configure(state="normal")
        self.stop_button.configure(state="disabled")
        self.dashboard_button.configure(state="disabled")
        if self.closing:
            self.root.destroy()

    def close(self):
        if self.process is None:
            self.root.destroy()
        else:
            self.closing = True
            self.stop()


def main():
    root = tk.Tk()
    Launcher(root)
    root.mainloop()


if __name__ == "__main__":
    main()
