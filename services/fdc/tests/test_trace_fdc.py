import json

import numpy as np
import pytest

import bosch_data
import trace_fdc


@pytest.fixture(scope="module")
def data(tmp_path_factory):
    directory = tmp_path_factory.mktemp("bosch")
    bosch_data.write_synthetic(directory)
    manifest, traces = bosch_data.load_replay(directory)
    return manifest, traces, json.loads((directory / "fdc-limits.json").read_text(encoding="utf-8"))


def messages(manifest, trace, wafer="W1", drop=()):
    for n in range(0, len(trace), 25):
        if n // 25 not in drop:
            yield {"kind": "TRACE", "equipmentId": "E", "epoch": "e", "lotId": "L", "waferId": wafer, "sensors": manifest["sensors"],
                   "periodS": 0.2, "t": [round((n + i) * 0.2, 2) for i in range(len(trace[n:n + 25]))], "values": trace[n:n + 25].tolist()}
    yield {"kind": "TRACE_END", "traceId": f"end-{wafer}", "equipmentId": "E", "epoch": "e", "lotId": "L", "waferId": wafer,
           "chamber": "PM1", "slot": 1, "ppid": "BOSCH-DSIE"}


def run(engine, items):
    return [out for message in items for out in engine.handle(message)]


def test_features_use_only_the_settled_main_etch(data):
    manifest, traces, _ = data
    trace = traces[1, 1].copy()
    result = trace_fdc.features(manifest["sensors"], trace)
    assert result["mainEtchSeconds"] == pytest.approx(120)
    trace[:200, manifest["sensors"].index("Pressure")] = 99  # 開頭 10 秒無電漿 + 30 秒暖機
    assert trace_fdc.features(manifest["sensors"], trace)["Pressure"] == pytest.approx(result["Pressure"])


def test_normal_wafer_is_info_without_action(data):
    manifest, traces, limits = data
    [out] = run(trace_fdc.TraceEngine(limits), messages(manifest, traces[1, 1]))
    assert (out["kind"], out["severity"], out["samples"]) == ("FDC_WAFER", "INFO", {"received": 700, "missing": 0})
    assert "action" not in out


def test_shifted_sensor_raises_alarm_with_hold(data):
    manifest, traces, limits = data
    trace = traces[1, 2].copy()
    trace[:, manifest["sensors"].index("Pressure")] *= 1.05
    [out] = run(trace_fdc.TraceEngine(limits), messages(manifest, trace))
    assert (out["kind"], out["parameter"], out["action"], out["chamber"]) == ("FDC_ALARM", "Pressure", "HOLD_LOT", "PM1")
    assert out["value"] > out["limits"]["ucl"]


def test_extra_ignition_before_the_main_etch_raises_alarm(data):
    manifest, traces, limits = data
    trace = traces[1, 1].copy()
    trace[10:20, manifest["sensors"].index("SourceRFLoadPower")] = 1000
    [out] = run(trace_fdc.TraceEngine(limits), messages(manifest, trace))
    assert (out["severity"], out["parameter"], out["value"], out["action"]) == ("ALARM", "ignitionsBeforeEtch", 2, "HOLD_LOT")


def test_missing_data_is_reported_as_not_judged_instead_of_normal(data):
    manifest, traces, limits = data
    engine = trace_fdc.TraceEngine(limits)
    [out] = run(engine, messages(manifest, traces[1, 1], drop=(3, 4)))
    assert (out["severity"], out["parameter"], out["samples"]["missing"]) == ("WARNING", "trace", 50)
    [lost] = run(engine, list(messages(manifest, traces[1, 1], wafer="W2"))[-1:])  # 只收到結束標記
    assert lost["parameter"] == "trace"


def test_redelivered_messages_do_not_change_the_result(data):
    manifest, traces, limits = data
    items = list(messages(manifest, traces[1, 1]))
    outs = run(trace_fdc.TraceEngine(limits), [items[0], *items, items[-1]])
    assert len(outs) == 1 and outs[0]["samples"] == {"received": 700, "missing": 0}


def test_wafer_without_plasma_has_no_features(data):
    manifest, traces, _ = data
    assert trace_fdc.features(manifest["sensors"], np.zeros_like(traces[1, 1])) is None


def test_lots_are_numbered_by_date_and_common_sensors_kept(tmp_path):
    first = ("2024-07-02", 1, ["A", "Extra", "B"], np.array([[1, 9, 2]]))
    second = ("2024-08-01", 1, ["A", "B"], np.array([[3, 4]]))
    manifest = bosch_data.write_replay(tmp_path, [first, second], {(2, 1): 44.0})
    assert manifest["sensors"] == ["A", "B"]
    assert [(w["lot"], w["depthUm"]) for w in manifest["wafers"]] == [(1, None), (2, 44.0)]
    assert bosch_data.load_replay(tmp_path)[1][2, 1].tolist() == [[3, 4]]
