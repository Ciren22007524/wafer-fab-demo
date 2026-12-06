"""用合成資料測試 lam_etch.py（不需要下載真實資料）。"""
import numpy as np
import pandas as pd
from scipy.io import savemat

import lam_etch

VARIABLES = ["Time", "Step Number", "Pressure", "RF Pwr", "TCP Top Pwr"]


def fake_wafer(rng, offset=0.0, step4=50, step5=55, pressure_shift=0.0):
    rows = []
    for step, length in ((4, step4), (5, step5)):
        for t in range(length):
            pressure = 1200 + offset + pressure_shift + rng.normal(0, 3)
            rows.append([len(rows), step, pressure, 26 + rng.normal(0, 0.5), 350 + rng.normal(0, 1)])
    return np.array(rows, dtype=float)


def write_fake_machine(folder, rng):
    calibration = [fake_wafer(rng) for _ in range(4)] + [fake_wafer(rng)[:3]]  # 最後一片資料不完整
    names = ["l2901.txm", "l2902.txm", "l3101.txm", "l3102.txm", "l3125.txm"]
    test = [fake_wafer(rng, pressure_shift=30)]
    struct = {
        "INFORMATION": np.array(["fake"]),
        "calibration": np.array(calibration + [None], dtype=object)[:-1],
        "calib_names": np.array(names),
        "test": np.array(test + [None], dtype=object)[:-1],
        "test_names": np.array(["l2915.txm"]),
        "fault_names": np.array(["Pr +3    "]),
        "variables": np.array([v.ljust(14) for v in VARIABLES]),
    }
    folder.mkdir(exist_ok=True)
    savemat(folder / "MACHINE_Data.mat", {"LAMDATA": struct})


def test_load_parses_names_experiments_faults_and_drops_short_wafers(tmp_path):
    write_fake_machine(tmp_path, np.random.default_rng(0))
    wafers = lam_etch.load("machine", tmp_path)
    assert [w.wafer_no for w in wafers] == ["2901", "2902", "3101", "3102", "2915"]
    assert [w.experiment for w in wafers] == ["29", "29", "31", "31", "29"]
    assert [w.fault for w in wafers] == [None] * 4 + ["Pr +3"]
    assert wafers[0].variables == VARIABLES


def test_summary_features_are_per_step_and_skip_time_and_step_columns(tmp_path):
    write_fake_machine(tmp_path, np.random.default_rng(0))
    wafer = lam_etch.load("machine", tmp_path)[0]
    features = lam_etch.summary_features(wafer)
    assert features["S4 length"] == 50 and features["S5 length"] == 55
    assert abs(features["S4 Pressure mean"] - 1200) < 3
    assert not any("Time" in k or "Step Number" in k for k in features)
    assert len(features) == 2 * (1 + 3 * 2)


def test_trajectory_features_have_a_fixed_length_whatever_the_step_duration():
    rng = np.random.default_rng(1)
    short = lam_etch.Wafer("0001", "29", None, fake_wafer(rng, step4=40, step5=45), VARIABLES)
    long = lam_etch.Wafer("0002", "29", None, fake_wafer(rng, step4=60, step5=70), VARIABLES)
    a, b = lam_etch.trajectory_features(short, points=10), lam_etch.trajectory_features(long, points=10)
    assert list(a) == list(b) and len(a) == 2 * 3 * 10


def synthetic_table(rng, per_experiment=40, features=30, offsets=(0.0, 4.0, -3.0)):
    """三次實驗，正常狀態的平均不同；3 個潛在因子驅動 30 個特徵。最後兩片是故障。"""
    loadings = rng.normal(size=(3, features))
    rows, experiments = [], []
    for e, offset in zip(("29", "31", "33"), offsets):
        x = rng.normal(size=(per_experiment, 3)) @ loadings + rng.normal(scale=0.3, size=(per_experiment, features)) + offset
        rows.append(x)
        experiments += [e] * per_experiment
    normal = np.vstack(rows)
    shift = rng.normal(size=(1, 3)) @ loadings
    broken = shift.copy()
    broken[0, 3] += 7  # 單一感測器偏離相關結構（約自己 4σ），在殘差空間裡很明顯
    mean_shift = rng.normal(size=(1, 3)) @ loadings + 6 * loadings[0]  # 沿著主要因子大幅偏移
    data = np.vstack([normal, broken + offsets[0], mean_shift + offsets[1]])
    frame = pd.DataFrame(data, columns=[f"f{i}" for i in range(features)])
    frame.insert(0, "wafer", [f"{i:04d}" for i in range(len(frame))])
    frame.insert(1, "experiment", experiments + ["29", "31"])
    frame.insert(2, "fault", [None] * len(normal) + ["broken correlation", "large shift"])
    return frame


def test_monitor_detects_faults_with_a_low_false_alarm_rate():
    frame = synthetic_table(np.random.default_rng(2))
    monitor, results, summary = lam_etch.evaluate(frame)
    faults = results[results["fault"].notna()].set_index("fault")
    assert faults.loc["broken correlation", "speFlag"]  # 相關結構被破壞：SPE 抓到
    assert faults.loc["large shift", "t2Flag"]  # 沿主要因子大幅偏移：T² 抓到
    assert summary["detection"] == 1.0
    assert summary["falseAlarm"] < 0.06
    assert summary["normal"] == 120 and summary["faults"] == 2


def test_per_experiment_centering_removes_the_shift_between_experiments():
    frame = synthetic_table(np.random.default_rng(3), offsets=(0.0, 6.0, -6.0))
    normal = frame[frame["fault"].isna()]
    per_exp = lam_etch.LamMonitor(cv_folds=0).fit(normal)
    pooled = lam_etch.LamMonitor(cv_folds=0, per_experiment=False).fit(normal)
    # 不分實驗時，實驗之間的差異佔掉主要的變異，模型被它撐大
    assert pooled.eigen[0] > 2 * per_exp.eigen[0]


def test_cross_validated_limits_are_wider_than_in_sample_limits_when_features_are_many():
    rng = np.random.default_rng(4)
    frame = synthetic_table(rng, per_experiment=15, features=40)
    normal = frame[frame["fault"].isna()]
    in_sample = lam_etch.LamMonitor(cv_folds=0).fit(normal)
    cross_validated = lam_etch.LamMonitor(cv_folds=5).fit(normal)
    assert cross_validated.spe_limit > 1.3 * in_sample.spe_limit


def test_combined_table_keeps_only_wafers_present_in_every_source():
    a = pd.DataFrame({"wafer": ["1", "2"], "experiment": ["29", "29"], "fault": [None, "x"], "v": [1.0, 2.0]})
    b = pd.DataFrame({"wafer": ["2", "3"], "experiment": ["29", "29"], "fault": ["x", None], "v": [5.0, 6.0]})
    merged = lam_etch.combined_table({"machine": a, "rfm": b})
    assert list(merged["wafer"]) == ["2"]
    assert list(lam_etch.feature_columns(merged)) == ["machine: v", "rfm: v"]
