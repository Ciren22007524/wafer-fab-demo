"""派工服務呼叫的 HTTP API：MES（批次、track-in）、模擬機台（AMHS 放／取 FOUP、PM）、R2R（PM 後重設控制器）。

開工步驟和儀表板、services/mes/demo.ps1 相同：AMHS 放上 FOUP → EAP 比對 FOUP 和批次 → MES track-in。
模擬機台的控制介面在這裡代替 AMHS 搬運 FOUP。

給了 `rpc`（fabbus.RpcClient，dispatch 帳號）時，呼叫 MES 與 R2R 改走 RabbitMQ 的 RPC（ADR 0001 階段 4）：
mes.rpc 的 lot.list、route.list、outbox.list、lot.track-in，r2r.rpc 的 thread.reset。模擬機台照舊用 HTTP。
"""
import json
import time
import urllib.error
import urllib.request


class FabError(Exception):
    pass


MES_RPC = "mes.rpc"
R2R_RPC = "r2r.rpc"
TRACK_IN_TIMEOUT = 30.0  # track-in 要等 R2R 與機台開工

class FabClient:
    def __init__(self, mes="http://127.0.0.1:8086", equipment="http://127.0.0.1:8084", r2r="http://127.0.0.1:8087",
                 mes_token="", r2r_token="", timeout=5, sleep=time.sleep, clock=time.monotonic, rpc=None, equipment_id=None):
        self.mes, self.equipment, self.r2r = mes, equipment, r2r
        self.rpc = rpc
        self.equipment_id = equipment_id
        self._routes = None
        self.mes_token, self.r2r_token = mes_token, r2r_token
        self.timeout = timeout
        self._sleep, self._clock = sleep, clock

    def _call(self, method, url, body=None, token=None):
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(url, data=data, method=method)
        request.add_header("Content-Type", "application/json")
        if token:
            request.add_header("Authorization", f"Bearer {token}")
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

    def _rpc(self, target, operation, args=None, timeout=None):
        import pika
        import fabbus  # 只有 RPC 模式才需要（pika）
        try:
            return self.rpc.call(target, operation, args or {}, timeout=timeout)
        except fabbus.RpcError as error:
            raise FabError(f"{target} {operation} → {error.error} {error.detail or ''}".rstrip()) from None
        except (fabbus.BusError, OSError, pika.exceptions.AMQPError) as error:
            raise FabError(f"{target} {operation} 連不上（{error}）") from None

    def mes_call(self, method, path, body=None):
        return self._call(method, f"{self.mes}/{path}", body, self.mes_token)

    def sim_call(self, method, path, body=None):
        return self._call(method, f"{self.equipment}/{path}", body)

    # ---------- 查詢 ----------

    def lots(self):
        return self._rpc(MES_RPC, "lot.list") if self.rpc else self.mes_call("GET", "lots")

    def route_definitions(self):
        if self._routes is None:
            self._routes = self._rpc(MES_RPC, "route.list") if self.rpc else self.mes_call("GET", "routes")
        return self._routes

    def routes(self):
        return {r["routeId"]: len(r["steps"]) for r in self.route_definitions()}

    def pending_outbox(self):
        if self.rpc:
            return self._rpc(MES_RPC, "outbox.list", {"status": "PENDING"})
        return self.mes_call("GET", "outbox?status=PENDING")

    def track_in(self, lot_id):
        if self.rpc:
            args = {"lotId": lot_id}
            if self.equipment_id is not None:
                args["equipmentId"] = self.equipment_id
            return self._rpc(MES_RPC, "lot.track-in", args, timeout=TRACK_IN_TIMEOUT)
        return self.mes_call("POST", f"lots/{lot_id}/track-in")

    def equipment_state(self):
        return self.sim_call("GET", "state")

    # ---------- 操作 ----------

    def wait(self, what, condition, seconds=30, interval=0.4):
        deadline = self._clock() + seconds
        while not condition():
            if self._clock() > deadline:
                raise FabError(f"等不到：{what}")
            self._sleep(interval)

    def maintenance(self, chamber, equipment_id):
        """PM：chamber 清潔，接著重設 R2R 控制器（沒有設定 R2R 時略過）。"""
        self.sim_call("POST", "maintenance", {"chamber": chamber})
        body = {"equipmentId": equipment_id, "chamber": chamber, "reason": "scheduled PM"}
        if self.rpc:
            self._rpc(R2R_RPC, "thread.reset", body)
        elif self.r2r and self.r2r_token:
            self._call("POST", f"{self.r2r}/threads/reset", body, self.r2r_token)

    def run_lot(self, lot, progress=lambda _: None):
        """把 WAITING 的批次送上機台：取下 load port 上的 FOUP → 放上這批的 FOUP → 等 EAP 比對 → MES track-in。"""
        lot_id = lot["lotId"]
        self.wait("MES 把批次登記給 EAP",
                  lambda: not [o for o in self.pending_outbox() if o["lotId"] == lot_id
                               and (self.equipment_id is None or o.get("equipmentId") in (None, self.equipment_id))])
        if self.equipment_id is not None:
            self._rpc(MES_RPC, "lot.prepare", {"lotId": lot_id, "equipmentId": self.equipment_id})
        carrier = self.equipment_state()["loadPort"]["carrier"]
        if carrier:
            if carrier["accessStatus"] == "IN_ACCESS":
                raise FabError(f"load port 上的 {carrier['id']} 還在加工")
            self.sim_call("DELETE", "carriers")
            progress(f"取下 {carrier['id']}")
            self.wait("load port 空出來", lambda: self.equipment_state()["loadPort"]["transferState"] == "READY_TO_LOAD")
        self.sim_call("POST", "carriers", {"carrierId": lot["carrierId"], "slots": list(range(1, len(lot["waferIds"]) + 1))})
        progress(f"放上 {lot['carrierId']}")
        self.wait("EAP 比對 FOUP 和批次", lambda: ((self.equipment_state()["loadPort"]["carrier"] or {})
                                                   .get("slotMapStatus") == "VERIFICATION_OK"))
        return self.track_in(lot_id)
