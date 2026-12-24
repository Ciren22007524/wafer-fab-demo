"""蝕刻展示頁的即時資料：在 FabState 之外，多收 fab.trace 的感測訊號，並記下每片的 FDC 判斷。"""
from collections import OrderedDict

from fab_state import FabState, fabbus

TRACES_KEPT = 12


class EtchState(FabState):
    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.traces = OrderedDict()  # waferId → {lotId, sensors, t, values}
        self.judged = {}             # waferId → 最近一次 FDC 判斷

    def apply_amqp(self, exchange, routing_key, event):
        if exchange != fabbus.TRACE:
            return super().apply_amqp(exchange, routing_key, event)
        if not isinstance(event, dict) or event.get("kind") != "TRACE" or not event.get("waferId"):
            return
        with self._lock:
            wafer = event["waferId"]
            trace = self.traces.get(wafer)
            if trace is None or event["t"][0] <= trace["t"][0]:  # 同一片重新開始
                trace = self.traces[wafer] = {"lotId": event.get("lotId"), "sensors": event["sensors"], "t": [], "values": []}
                self.traces.move_to_end(wafer)
                while len(self.traces) > TRACES_KEPT:
                    self.traces.popitem(last=False)
            trace["t"].extend(event["t"])
            trace["values"].extend(event["values"])

    def _fdc(self, event):
        super()._fdc(event)
        if event.get("waferId"):
            self.judged[event["waferId"]] = event
        if event.get("severity") == "INFO" and self.alarms and self.alarms[-1]["kind"] == event.get("kind"):
            self.alarms.pop()  # 正常片不列進警報

    def trace(self, wafer):
        """一片的訊號：(感測器名稱, 秒數, 各點的值)；沒有時為 None。"""
        with self._lock:
            trace = self.traces.get(wafer)
            return None if trace is None else (trace["sensors"], list(trace["t"]), list(trace["values"]))

    def etch(self):
        with self._lock:
            return {"wafers": [(w, t["lotId"]) for w, t in self.traces.items()], "judged": dict(self.judged)}
