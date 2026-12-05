"""用和 SECOM 同格式的合成資料測試 secom.py（不需要下載真實資料）。"""
from datetime import datetime, timedelta

import numpy as np

import secom


def write_fake_secom(folder, rows=400, features=30, fail_every=10, seed=0):
    rng = np.random.default_rng(seed)
    # 有相關性的正常資料：5 個潛在因子驅動 30 個感測器
    loadings = rng.normal(size=(5, features))
    data = rng.normal(size=(rows, 5)) @ loadings + rng.normal(scale=0.3, size=(rows, features))
    fail = np.zeros(rows, dtype=bool)
    fail[fail_every - 1::fail_every] = True
    data[fail, 3] += 15  # 不良品：某個感測器明顯偏離正常的相關結構
    data[:, 7] = np.nan  # 整欄缺值，應該被排除
    data[::5, 11] = np.nan  # 部分缺值，用中位數補
    data[:, 12] = 1.0  # 固定不變，應該被排除
    lines = [" ".join("NaN" if np.isnan(v) else f"{v:.4f}" for v in row) for row in data]
    (folder / "secom.data").write_text("\n".join(lines) + "\n")
    start = datetime(2008, 7, 19, 11, 55)
    labels = [f'{1 if f else -1} "{(start + timedelta(hours=i)).strftime("%d/%m/%Y %H:%M:%S")}"' for i, f in enumerate(fail)]
    (folder / "secom_labels.data").write_text("\n".join(labels) + "\n")


def test_load_sorts_by_time_and_parses_labels(tmp_path):
    write_fake_secom(tmp_path)
    frame = secom.load(tmp_path)
    assert len(frame) == 400 and frame["fail"].sum() == 40
    assert frame["timestamp"].is_monotonic_increasing
    assert frame["sensor_7"].isna().all()
    # 標籤與時間不能被當成特徵
    assert len(secom.feature_columns(frame)) == 30


def test_pca_monitor_detects_broken_correlation(tmp_path):
    write_fake_secom(tmp_path)
    monitor, test, summary = secom.evaluate(secom.load(tmp_path))
    assert summary["features"] == 30
    assert "sensor_7" not in monitor.columns and "sensor_12" not in monitor.columns
    assert summary["test"] == 160
    assert summary["detectionRate"] > 0.9
    assert summary["falseAlarmRate"] < 0.1
    assert set(test.columns) >= {"t2", "spe", "flagged"}
