import random

import pytest

from controller import R2rEngine, ThreadConfig

EQ = "ETCH-DEMO-01"


def metrology(n, value, etch_time=50.0, chamber="PM1", ppid="ET-DEMO-A", lot="LOT-1"):
    return {"eventId": f"m{n}", "kind": "METROLOGY", "equipmentId": EQ, "location": chamber, "ppid": ppid,
            "lotId": lot, "waferId": f"{lot}-{n:02d}", "slot": n, "value": value, "unit": "nm", "etchTimeS": etch_time}


def run_plant(engine, rate, wafers, noise=0.0, seed=1, chamber="PM1", aging=0.0):
    """模擬 track-in → 一批 wafers 片：每批開始時取建議的蝕刻時間，量到的深度回饋給控制器。"""
    rng = random.Random(seed)
    depths, n = [], 0
    for lot in range(len(wafers)):
        response, _ = engine.recommend(f"LOT-{lot}", EQ, "ET-DEMO-A")
        etch_time = response["parameters"][f"{chamber}.EtchTimeS"]
        for _ in range(wafers[lot]):
            n += 1
            depth = rate * (1 - aging * n) * etch_time + rng.gauss(0, noise)
            engine.handle(metrology(n, round(depth, 1), etch_time, chamber, lot=f"LOT-{lot}"))
            depths.append(depth)
    return depths


def test_first_recommendation_is_the_nominal_recipe():
    response, events = R2rEngine().recommend("LOT-1", EQ, "ET-DEMO-A", "1100-MAIN-ETCH")
    assert response["parameters"] == {"PM1.EtchTimeS": 50.0, "PM2.EtchTimeS": 50.0}
    assert [e["kind"] for e in events] == ["R2R_RECOMMENDATION"]
    assert events[0]["r2rEventId"] == response["recommendationId"]


def test_uncontrolled_recipe_or_equipment_gets_no_parameters():
    engine = R2rEngine()
    assert engine.recommend("LOT-1", EQ, "ET-DEMO-B")[0]["parameters"] == {}
    assert engine.recommend("LOT-1", "OTHER-TOOL", "ET-DEMO-A")[0]["parameters"] == {}
    assert engine.handle(metrology(1, 40.0, 20.0, ppid="ET-DEMO-B")) == []


def test_slow_chamber_converges_to_target():
    # 速率比模型慢 3%：不調整時 485 nm，R2R 把蝕刻時間拉長到約 51.5 秒。
    engine = R2rEngine()
    depths = run_plant(engine, rate=9.7, wafers=[12] * 4)
    assert depths[0] == pytest.approx(485)
    assert depths[-1] == pytest.approx(500, abs=1)
    assert engine.recommend("LOT-X", EQ, "ET-DEMO-A")[0]["parameters"]["PM1.EtchTimeS"] == pytest.approx(51.55, abs=0.05)


def test_controller_tracks_aging_with_noise_and_beats_open_loop():
    engine = R2rEngine()
    depths = run_plant(engine, rate=10.0, wafers=[12] * 10, noise=2.5, aging=0.0004)
    open_loop = [10.0 * (1 - 0.0004 * n) * 50 for n in range(1, 121)]
    late = slice(60, None)
    controlled_error = max(abs(d - 500) for d in depths[late])
    assert controlled_error < 12
    assert min(open_loop[late]) < 478  # 不調整的話後段已經掉出規格
    updates = [e for e in engine.history if e["kind"] == "R2R_UPDATE"]
    assert updates[-1]["openLoopValue"] < 480 < updates[-1]["value"]


def test_out_of_spec_wafer_raises_a_hold_and_the_next_lot_compensates():
    engine = R2rEngine()
    out = engine.handle(metrology(1, 465.0))
    assert [o["kind"] for o in out] == ["R2R_UPDATE", "R2R_ALARM"]
    alarm = out[1]
    assert (alarm["action"], alarm["reason"], alarm["spec"]["lsl"]) == ("HOLD_LOT", "etch depth below spec", 480)
    # λ=0.3：偏差 0.3×(465−500) = −10.5 nm → 下一批 51.05 秒
    assert alarm["nextEtchTimeS"] == pytest.approx(51.05)
    # 同一批同一個 chamber 只要求一次 hold；之後超規的片只回報。另一個 chamber、下一批各自再要求。
    again = engine.handle(metrology(2, 466.0))[1]
    assert (again["kind"], "action" in again) == ("R2R_ALARM", False)
    assert engine.handle(metrology(3, 466.0, chamber="PM2"))[1]["action"] == "HOLD_LOT"
    assert engine.handle(metrology(4, 466.0, lot="LOT-2"))[1]["action"] == "HOLD_LOT"


def test_recommendation_saturates_and_warns_when_the_chamber_is_too_slow():
    engine = R2rEngine()
    run_plant(engine, rate=8.5, wafers=[12] * 3)  # 需要約 58.8 秒，超過 54 秒上限
    response, events = engine.recommend("LOT-Z", EQ, "ET-DEMO-A")
    assert response["parameters"]["PM1.EtchTimeS"] == 54.0
    assert response["threads"][0]["saturated"] is True
    warning = next(e for e in events if e["kind"] == "R2R_WARNING")
    assert (warning["chamber"], "action" in warning) == ("PM1", False)


def test_duplicates_and_implausible_values_do_not_move_the_controller():
    engine = R2rEngine()
    engine.handle(metrology(1, 490.0))
    bias = engine.state(EQ, "PM1", "ET-DEMO-A").bias
    assert engine.handle(metrology(1, 490.0)) == []
    rejected = engine.handle(metrology(2, 5.0))
    assert [o["kind"] for o in rejected] == ["R2R_WARNING"]
    assert engine.handle({**metrology(3, 490.0), "etchTimeS": None}) == []
    assert engine.state(EQ, "PM1", "ET-DEMO-A").bias == bias
    assert engine.counts["rejected"] == 2


def test_reset_returns_to_nominal_and_state_survives_restart(tmp_path):
    path = tmp_path / "r2r-state.json"
    engine = R2rEngine(state_file=path)
    run_plant(engine, rate=9.6, wafers=[12, 12])
    pm1 = engine.recommend("L", EQ, "ET-DEMO-A")[0]["parameters"]["PM1.EtchTimeS"]
    assert pm1 > 51

    restarted = R2rEngine(state_file=path)
    assert restarted.recommend("L", EQ, "ET-DEMO-A")[0]["parameters"]["PM1.EtchTimeS"] == pm1

    reset, events = restarted.reset(EQ, "PM1", reason="PM clean")
    assert reset == [f"{EQ}/PM1/ET-DEMO-A"]
    assert (events[0]["kind"], events[0]["nextEtchTimeS"]) == ("R2R_RESET", 50.0)
    assert R2rEngine(state_file=path).state(EQ, "PM1", "ET-DEMO-A").count == 0


def test_config_is_validated():
    with pytest.raises(ValueError):
        ThreadConfig("X", target=500, lsl=520, usl=480, nominal=50, gain=10, min_input=46, max_input=54)
    with pytest.raises(ValueError):
        ThreadConfig("X", target=500, lsl=480, usl=520, nominal=60, gain=10, min_input=46, max_input=54)


def bosch(n, value, etch_time, lot):
    return {**metrology(n, value, etch_time, ppid="BOSCH-DSIE", lot=lot), "unit": "um"}


def test_per_wafer_recipe_adjusts_the_next_wafer_and_restarts_each_lot():
    engine = R2rEngine()
    response, _ = engine.recommend("BOSCH-L01", EQ, "BOSCH-DSIE")
    assert response["parameters"] == {"PM1.EtchTimeS": 600}
    [update] = engine.handle(bosch(1, 43.8, 600, "BOSCH-L01"))
    assert update["nextEtchTimeS"] > 600
    assert engine.adjustment(update) == {"lotId": "BOSCH-L01", "parameters": {"PM1.EtchTimeS": update["nextEtchTimeS"]}}
    response, _ = engine.recommend("BOSCH-L02", EQ, "BOSCH-DSIE")
    assert response["parameters"] == {"PM1.EtchTimeS": 600}


def test_lot_level_recipe_is_not_adjusted_during_the_lot():
    engine = R2rEngine()
    [update] = engine.handle(metrology(1, 490))
    assert engine.adjustment(update) is None
