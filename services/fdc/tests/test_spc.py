import random

import pytest

from spc import ALARM, WARNING, ControlChart, Limits, check_rules, estimate_limits

LIMITS = Limits(center=30.0, sigma=0.1)


def rules(*values):
    return check_rules(list(values), LIMITS)


def test_baseline_then_fixed_limits():
    chart = ControlChart(baseline=5)
    verdicts = [chart.add(v) for v in [30.0, 30.1, 29.9, 30.2, 29.8]]
    assert all(v.limits is None and v.severity is None for v in verdicts[:4])
    assert chart.limits is not None
    assert chart.limits.center == pytest.approx(30.0)
    # Phase II 的點不改變界限
    before = chart.limits
    chart.add(35.0)
    assert chart.limits == before


def test_limits_ignore_a_few_outliers_in_baseline():
    rng = random.Random(1)
    values = [30.4 + rng.gauss(0, 0.12) for _ in range(20)]
    values[3] = values[11] = 45.0  # Phase I 期間混進兩個異常點
    limits = estimate_limits(values, 0.01)
    assert limits.center == pytest.approx(30.4, abs=0.1)
    assert limits.sigma < 0.25


def test_small_baseline_with_a_tight_cluster_is_not_over_screened():
    """實跑時遇到的：5 點裡 3 點幾乎一樣，MAD 很小，另外 2 個正常點被當成異常排除，σ 被壓到下限，之後大量誤報。"""
    values = [30.378, 30.380, 30.377, 30.52, 30.21]
    limits = estimate_limits(values, 0.01)
    assert limits.sigma > 0.05
    assert limits.lcl < 30.21 < 30.52 < limits.ucl


def test_min_sigma_when_all_values_equal():
    assert estimate_limits([30.0] * 10, 0.05).sigma == 0.05


def test_baseline_must_be_reasonable():
    with pytest.raises(ValueError):
        ControlChart(baseline=2)


def test_beyond_three_sigma_is_alarm():
    assert rules(30.0, 30.31) == ["BEYOND_3_SIGMA"]
    assert rules(29.69) == ["BEYOND_3_SIGMA"]
    assert rules(30.29) == []


@pytest.mark.parametrize("values, expected", [
    ((30.25, 30.0, 30.22), ["TWO_OF_THREE_BEYOND_2_SIGMA"]),
    ((30.25, 30.22, 30.0), []),                      # 最後一點沒在 2σ 外，不算這次觸發
    ((30.25, 30.0, 29.78), []),                      # 不同側
    ((30.15, 30.12, 30.0, 30.11, 30.14), ["FOUR_OF_FIVE_BEYOND_1_SIGMA"]),
    ((30.15, 30.0, 30.0, 30.11, 30.14), []),
    ((30.01, 30.02, 30.05, 30.01, 30.03, 30.02, 30.04, 30.01), ["EIGHT_ON_ONE_SIDE"]),
    ((30.01, 30.02, 30.05, 29.99, 30.03, 30.02, 30.04, 30.01), []),  # 中間有一點在另一側
    ((29.9, 29.95, 29.97, 30.0, 30.02, 30.05), ["SIX_TRENDING"]),
    ((30.05, 30.02, 30.0, 29.97, 29.95, 29.9), ["SIX_TRENDING"]),
    ((29.9, 29.95, 29.97, 29.96, 30.02, 30.05), []),
])
def test_western_electric_rules(values, expected):
    assert rules(*values) == expected


def test_severity():
    chart = ControlChart(baseline=5)
    for v in [30.0, 30.1, 29.9, 30.05, 29.95]:
        chart.add(v)
    assert chart.add(30.0).severity is None
    assert chart.add(45.0).severity == ALARM
    sigma = chart.limits.sigma
    chart2 = ControlChart(baseline=5)
    for v in [30.0, 30.1, 29.9, 30.05, 29.95]:
        chart2.add(v)
    chart2.add(30.0 + 2.5 * sigma)
    assert chart2.add(30.0 + 2.5 * sigma).severity == WARNING


def false_alarms(baseline, runs=40, points=500):
    total = 0
    for seed in range(runs):
        rng = random.Random(seed)
        chart = ControlChart(baseline=baseline)
        total += sum(chart.add(30.4 + rng.gauss(0, 0.12)).severity == ALARM for _ in range(baseline + points))
    return total / runs


def test_false_alarms_on_stable_process_shrink_with_bigger_baseline():
    """真實界限下，500 點的 3σ 誤報期望值是 1.35；界限是估計出來的，基準越少估得越不準、誤報越多。"""
    small, large = false_alarms(20), false_alarms(100)
    assert large < small
    assert large < 2.5


def test_drift_is_warned_before_it_alarms():
    """每點偏 0.05σ…：緩慢偏移時，WARNING 規則應該比 3σ 早觸發。"""
    rng = random.Random(3)
    chart = ControlChart(baseline=20)
    for _ in range(20):
        chart.add(30.4 + rng.gauss(0, 0.12))
    first_warning = first_alarm = None
    for i in range(60):
        verdict = chart.add(30.4 + rng.gauss(0, 0.12) + 0.03 * i)
        if verdict.severity == WARNING and first_warning is None:
            first_warning = i
        if verdict.severity == ALARM and first_alarm is None:
            first_alarm = i
    assert first_warning is not None and first_alarm is not None
    assert first_warning < first_alarm
