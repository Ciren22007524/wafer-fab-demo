"""派工透過 RabbitMQ RPC 呼叫 MES、R2R；用模擬機台的 HTTP 控制介面代替 AMHS。"""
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
    def __init__(self, rpc, equipment="http://127.0.0.1:8084",
                 timeout=5, sleep=time.sleep, clock=time.monotonic, equipment_id=None):
        self.equipment = equipment
        self.rpc = rpc
        self.equipment_id = equipment_id
        self._routes = None
        self.timeout = timeout
        self._sleep, self._clock = sleep, clock

    def _call(self, method, url, body=None):
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(url, data=data, method=method)
        request.add_header("Content-Type", "application/json")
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
        import fabbus
        try:
            return self.rpc.call(target, operation, args or {}, timeout=timeout)
        except fabbus.RpcError as error:
            raise FabError(f"{target} {operation} → {error.error} {error.detail or ''}".rstrip()) from None
        except (fabbus.BusError, OSError, pika.exceptions.AMQPError) as error:
            raise FabError(f"{target} {operation} 連不上（{error}）") from None

    def sim_call(self, method, path, body=None):
        return self._call(method, f"{self.equipment}/{path}", body)

    # ---------- 查詢 ----------

    def lots(self):
        return self._rpc(MES_RPC, "lot.list")

    def route_definitions(self):
        if self._routes is None:
            self._routes = self._rpc(MES_RPC, "route.list")
        return self._routes

    def routes(self):
        return {r["routeId"]: len(r["steps"]) for r in self.route_definitions()}

    def pending_outbox(self):
        return self._rpc(MES_RPC, "outbox.list", {"status": "PENDING"})

    def track_in(self, lot_id):
        args = {"lotId": lot_id}
        if self.equipment_id is not None:
            args["equipmentId"] = self.equipment_id
        return self._rpc(MES_RPC, "lot.track-in", args, timeout=TRACK_IN_TIMEOUT)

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
        self._rpc(R2R_RPC, "thread.reset", body)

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
