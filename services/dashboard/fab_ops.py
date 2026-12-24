"""儀表板的操作：呼叫 MES、模擬機台、EAP 的 HTTP API。

批次開工的步驟和 services/mes/demo.ps1 相同：MES 建立批次（登記給 EAP）→ AMHS 放上 FOUP →
EAP 比對 FOUP 和批次 → MES track-in。下一站時先把上一站的 FOUP 取下再放上。
"""
import json
import time
import urllib.error
import urllib.parse
import urllib.request

FAULTS = {
    "drift": "壓力慢慢偏移（FDC 會抓到）",
    "measurement": "壓力量測突跳（FDC 會抓到）",
    "focus-ring": "PM2 focus ring 磨耗：晶圓 Edge-Ring、壓力正常（只有良率監控抓得到）",
    "etch-rate": "PM1 蝕刻速率掉 7%：深度超出規格（R2R 抓到並補償，壓力正常）",
    "jam": "機械手臂卡住（機台警報）",
    "clear": "清除故障",
}
# 重播 BOSCH 資料時的故障：主蝕刻期間把真實訊號乘上倍率，從下一片開始生效
ETCH_FAULTS = {
    "pressure-high": "腔體壓力偏高 5%",
    "rf-reflected": "RF 反射功率增加 10%",
    "he-leak": "晶圓背面氦氣流量加倍（洩漏）",
    "gas-low": "蝕刻氣體 Gas5 流量少 3%",
    "clear": "清除故障",
}


class FabError(Exception):
    pass


class FabClient:
    def __init__(self, mes="http://127.0.0.1:8086", equipment="http://127.0.0.1:8084", eap="http://127.0.0.1:8085",
                 token="", timeout=3, sleep=time.sleep, clock=time.monotonic, r2r="http://127.0.0.1:8087", r2r_token="",
                 dispatch="http://127.0.0.1:8088", dispatch_token=""):
        self.mes, self.equipment, self.eap, self.r2r, self.dispatch = mes, equipment, eap, r2r, dispatch
        self.token, self.r2r_token, self.dispatch_token = token, r2r_token, dispatch_token
        self.timeout = timeout
        self._sleep, self._clock = sleep, clock

    # ---------- HTTP ----------

    def _call(self, method, url, body=None, auth=False):
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(url, data=data, method=method)
        request.add_header("Content-Type", "application/json")
        if auth:
            request.add_header("Authorization", f"Bearer {auth if isinstance(auth, str) else self.token}")
        try:
            with urllib.request.urlopen(request, timeout=self.timeout) as response:
                text = response.read()
        except urllib.error.HTTPError as error:
            text = error.read()
            try:
                detail = json.loads(text)
            except ValueError:
                detail = {"error": text.decode(errors="replace")}
            raise FabError(f"{method} {url} → {error.code} {detail.get('reason') or detail.get('error')}") from None
        except OSError as error:
            raise FabError(f"{method} {url} 連不上（{error}）") from None
        return json.loads(text) if text.strip() else None

    def mes_call(self, method, path, body=None):
        return self._call(method, f"{self.mes}/{path}", body, auth=True)

    def sim_call(self, method, path, body=None):
        return self._call(method, f"{self.equipment}/{path}", body)

    def r2r_call(self, method, path, body=None):
        return self._call(method, f"{self.r2r}/{path}", body, auth=self.r2r_token)

    def dispatch_call(self, method, path, body=None):
        return self._call(method, f"{self.dispatch}/{path}", body, auth=self.dispatch_token)

    def probe(self, url):
        try:
            return self._call("GET", url)
        except FabError:
            return None

    def health(self):
        """HTTP 服務的狀態；FDC、良率監控沒有 HTTP，看 RabbitMQ 心跳 上的上線狀態。"""
        equipment = self.probe(f"{self.equipment}/state")
        eap = self.probe(f"{self.eap}/health")
        mes = self.probe(f"{self.mes}/health")
        r2r = self.probe(f"{self.r2r}/health")
        dispatch = self.probe(f"{self.dispatch}/health")
        return {
            "dispatch": bool(dispatch and dispatch.get("amqp")),
            "equipment": equipment is not None,
            "eap": bool(eap and eap.get("online")),
            "mes": mes is not None,
            "r2r": bool(r2r and r2r.get("amqp")),
        }

    # ---------- 查詢 ----------

    def equipment_state(self):
        return self.sim_call("GET", "state")

    def lots(self):
        return self.mes_call("GET", "lots")

    def lot(self, lot_id):
        return self.mes_call("GET", f"lots/{lot_id}")

    def history(self, lot_id):
        return self.mes_call("GET", f"lots/{lot_id}/history")

    def maintenance_history(self, **filters):
        query = urllib.parse.urlencode({name: value for name, value in filters.items() if value is not None})
        return self.mes_call("GET", "maintenance/records" + (f"?{query}" if query else ""))

    def outbox(self, status=None):
        return self.mes_call("GET", "outbox" + (f"?status={status}" if status else ""))

    # ---------- 操作 ----------

    def fault(self, kind):
        if kind not in FAULTS and kind not in ETCH_FAULTS:
            raise FabError(f"不支援的故障：{kind}")
        return self.sim_call("POST", "faults", {"type": kind})

    def maintenance(self, chamber, equipment_id="ETCH-DEMO-01"):
        """PM 清潔：機台的 chamber 回到基準速率，接著重設 R2R 控制器（不然下一批會依舊的偏差過蝕刻）。"""
        self.sim_call("POST", "maintenance", {"chamber": chamber})
        return self.r2r_call("POST", "threads/reset", {"equipmentId": equipment_id, "chamber": chamber, "reason": "PM clean"})

    def r2r_threads(self):
        return self.r2r_call("GET", "threads")

    def create_lot(self, lot_id, carrier_id, priority=3, due_at=None, wafer_count=25, route_id=None):
        body = {"lotId": lot_id, "carrierId": carrier_id, "waferCount": wafer_count, "priority": priority}
        if route_id:
            body["routeId"] = route_id
        if due_at:
            body["dueAt"] = due_at
        return self.mes_call("POST", "lots", body)

    def dispatch_queue(self):
        return self.dispatch_call("GET", "queue")

    def dispatch_decisions(self, lot_id=None):
        query = f"?{urllib.parse.urlencode({'lotId': lot_id})}" if lot_id is not None else ""
        return self.dispatch_call("GET", f"decisions{query}")

    def configure_dispatch(self, **config):
        return self.dispatch_call("POST", "config", {k: v for k, v in config.items() if v is not None})

    def release(self, lot_id, hold_id, comment, released_by="engineer.dashboard"):
        return self.mes_call("POST", f"lots/{lot_id}/holds/{hold_id}/release", {"releasedBy": released_by, "comment": comment})

    def retain_hold(self, lot_id, hold_id, reviewed_by, comment, request_id):
        return self.mes_call("POST", f"lots/{lot_id}/holds/{hold_id}/retain",
                             {"reviewedBy": reviewed_by, "comment": comment, "requestId": request_id})

    def wait(self, what, condition, seconds=30, interval=0.4):
        deadline = self._clock() + seconds
        while not condition():
            if self._clock() > deadline:
                raise FabError(f"等不到：{what}")
            self._sleep(interval)

    def run_lot(self, lot_id, carrier_id=None, progress=print, priority=3, due_at=None, equipment_id=None):
        """建立批次（如果還沒有）→ 放上 FOUP → track-in。批次是 WAITING 才能開工（也就是下一站）。"""
        try:
            lot = self.lot(lot_id)
        except FabError:
            lot = None
        if lot is None:
            if not carrier_id:
                raise FabError("新批次要給 FOUP 編號")
            lot = self.create_lot(lot_id, carrier_id, priority, due_at)
            progress(f"MES 建立 {lot_id}（{carrier_id}，25 片）")
        if lot["state"] != "WAITING":
            raise FabError(f"{lot_id} 是 {lot['state']}，不能開工")
        if lot.get("onHold"):
            raise FabError(f"{lot_id} 有未解除的 hold")
        carrier_id = lot["carrierId"]
        self.wait("MES 把批次登記給 EAP", lambda: not self.outbox("PENDING"))

        state = self.equipment_state()
        target = equipment_id or state.get("equipmentId")
        if target and target not in lot.get("eligibleEquipmentIds", [target]):
            raise FabError(f"{target} 目前不能加工 {lot_id}")
        if state["processState"] not in ("IDLE",):
            raise FabError(f"機台 {state['processState']}，等目前的批次做完再開工")
        carrier = state["loadPort"]["carrier"]
        if carrier:
            if carrier["accessStatus"] == "IN_ACCESS":
                raise FabError(f"load port 上的 {carrier['id']} 還在加工")
            self.sim_call("DELETE", "carriers")
            progress(f"取下 {carrier['id']}")
            self.wait("load port 空出來", lambda: self.equipment_state()["loadPort"]["transferState"] == "READY_TO_LOAD")
        self.sim_call("POST", "carriers", {"carrierId": carrier_id, "slots": list(range(1, len(lot["waferIds"]) + 1))})
        progress(f"放上 {carrier_id}")
        self.wait("EAP 比對 FOUP 和批次", lambda: ((self.equipment_state()["loadPort"]["carrier"] or {})
                                                   .get("slotMapStatus") == "VERIFICATION_OK"))
        progress("EAP 比對 FOUP ID 與 slot map：通過")
        query = "?" + urllib.parse.urlencode({"equipmentId": equipment_id}) if equipment_id else ""
        lot = self.mes_call("POST", f"lots/{lot_id}/track-in{query}")
        progress(f"track-in {lot['operation']}（{lot['ppid']}）")
        return lot
