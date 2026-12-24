from simulate import DisruptionScenario, SimLot, make_lots, simulate


def test_hold_releases_a_lot_without_occupying_the_machine():
    lots = [SimLot("A", 0, 3, 100, [1, 1]), SimLot("B", 0, 3, 100, [1, 1])]
    plan = {("A", 0): (5, 10), ("A", 1): (0, 20)}
    done, pms = simulate(lots, "FIFO", pm_every=0, disruptions=plan)
    assert {lot.lot_id: lot.done for lot in done} == {"B": 8, "A": 37}
    assert pms == 0


def test_disruptions_are_repeatable_and_every_policy_finishes_all_lots():
    lots = make_lots(30, 3)
    scenario = DisruptionScenario(0.3, 10, 0.5, 25)
    plan = scenario.plan(lots, seed=3)
    assert plan == scenario.plan(lots, seed=3)
    assert plan != scenario.plan(lots, seed=4)
    for rule in ("FIFO", "PRIORITY", "CR"):
        done, _ = simulate(lots, rule, disruptions=plan)
        assert len(done) == len(lots)
        for lot in done:
            downtime = sum(sum(plan[(lot.lot_id, index)]) for index in range(len(lot.times)))
            assert lot.done - lot.arrival + 1e-9 >= sum(lot.times) + downtime
