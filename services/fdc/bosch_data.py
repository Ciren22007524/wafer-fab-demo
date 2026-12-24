"""BOSCH 電漿蝕刻資料 → 模擬機台重播用的檔案。

    poetry run python services/fdc/bosch_data.py          # 下載、檢查 MD5、轉檔、建 FDC 界限

資料：Sayyed et al., "A Multi-Model Dataset for BOSCH Plasma-Etching"（Zenodo 17122442，CC BY 4.0）。
只下載感測訊號（9 MB）與 89 點量測，不下載光譜（每天約 830 MB）。輸出在 data/bosch/：

- replay.bin：每片 samples × 31 個 float32（little-endian），依序接在一起
- replay.json：感測器名稱、取樣週期，每片的批號、片號、在 replay.bin 的位置、平均蝕刻深度（沒量測的是 null）
- fdc-limits.json：用第 1–5 批（7 月）算的 FDC 界限
"""
import argparse
import csv
import hashlib
import json
import re
import urllib.request
from collections import defaultdict
from pathlib import Path

import numpy as np

import trace_fdc

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_DIR = ROOT / "data" / "bosch"
RECORD = "https://zenodo.org/api/records/17122442/files/{}/content"
SOURCE = {"title": "A Multi-Model Dataset for BOSCH Plasma-Etching", "doi": "10.5281/zenodo.17122442",
          "license": "CC BY 4.0", "tool": "SPTS Omega i2L DSi Rapier"}
FILES = {
    "Process_data.nc": "4567d24ec2125102a2e5129203ba31fa",
    "Dictionary_process.nc": "0dde5a3a913eb1fa8512ef2f8748fb34",
    "Si_Oxide_etch_89_points.csv": "446e75b040eea37b634eeb8f763a62fc",
}
PREFIX = "Stat3_Etch_MV_"
PERIOD_S = 0.2
BASELINE_LOTS = (1, 2, 3, 4, 5)


def md5(path):
    return hashlib.md5(path.read_bytes()).hexdigest()


def download(directory):
    directory.mkdir(parents=True, exist_ok=True)
    for name, expected in FILES.items():
        path = directory / name
        if path.exists() and md5(path) == expected:
            continue
        print(f"下載 {name}")
        partial = path.with_suffix(".part")
        with urllib.request.urlopen(RECORD.format(name), timeout=120) as response:
            partial.write_bytes(response.read())
        if md5(partial) != expected:
            partial.unlink()
            raise SystemExit(f"{name} 的 MD5 不符，請重新下載")
        partial.replace(path)


def read_depths(path):
    """每片 89 點矽蝕刻深度的平均（µm）：{(批, 片): 深度}。"""
    points = defaultdict(list)
    with path.open(encoding="utf-8", newline="") as file:
        for row in csv.DictReader(file):
            points[int(row["lot_number"]), int(row["wafer_number"])].append(float(row["si_etch"]))
    return {key: sum(values) / len(values) for key, values in points.items()}


def read_wafers(process, dictionary):
    """[(日期, 片號, 感測器名稱, samples × sensors 的陣列)]，依日期與片號排序。"""
    import h5py  # 只有轉檔需要

    with h5py.File(dictionary) as file:
        decoder = file["data"][:]
    wafers = []
    with h5py.File(process) as file:
        for name, group in file.items():
            year, month, day, wafer = re.fullmatch(r"Day_(\d{4})_(\d\d)_(\d\d)_Wafer_(\d\d)", name).groups()
            features = [f.decode() if isinstance(f, bytes) else f for f in group["feature"][:]]
            wafers.append((f"{year}-{month}-{day}", int(wafer), [f.removeprefix(PREFIX) for f in features],
                           decoder[group["data"][:]]))
    return sorted(wafers, key=lambda w: w[:2])


def write_replay(directory, wafers, depths, source=SOURCE):
    """第一天是第 1 批，依日期往後排。各批欄位數不同（第 1 批 44 個、其他 31 個），只留每片都有的。"""
    directory.mkdir(parents=True, exist_ok=True)
    sensors = [s for s in wafers[0][2] if all(s in w[2] for w in wafers)]
    lots = {date: n for n, date in enumerate(sorted({w[0] for w in wafers}), start=1)}
    entries, offset = [], 0
    with (directory / "replay.bin").open("wb") as output:
        for date, wafer, names, data in wafers:
            values = data[:, [names.index(s) for s in sensors]].astype("<f4")
            if not np.isfinite(values).all():
                raise ValueError(f"{date} wafer {wafer} 有缺值")
            output.write(values.tobytes())
            depth = depths.get((lots[date], wafer))
            entries.append({"lot": lots[date], "wafer": wafer, "date": date, "offset": offset, "samples": len(values),
                            "depthUm": None if depth is None else round(depth, 4)})
            offset += len(values)
    manifest = {"source": source, "periodS": PERIOD_S, "sensors": sensors, "wafers": entries}
    (directory / "replay.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=1), encoding="utf-8")
    return manifest


def load_replay(directory):
    """回傳 (manifest, {(批, 片): samples × sensors})。"""
    directory = Path(directory)
    manifest = json.loads((directory / "replay.json").read_text(encoding="utf-8"))
    data = np.fromfile(directory / "replay.bin", dtype="<f4").reshape(-1, len(manifest["sensors"]))
    return manifest, {(w["lot"], w["wafer"]): data[w["offset"]:w["offset"] + w["samples"]] for w in manifest["wafers"]}


def build_limits(directory, lots=BASELINE_LOTS):
    manifest, traces = load_replay(directory)
    rows = [trace_fdc.features(manifest["sensors"], trace) for (lot, _), trace in traces.items() if lot in lots]
    limits = trace_fdc.fit_limits(rows)
    limits["baseline"] = {"lots": list(lots), "wafers": len(rows)}
    (Path(directory) / "fdc-limits.json").write_text(json.dumps(limits, ensure_ascii=False, indent=1), encoding="utf-8")
    return limits


def write_synthetic(directory, lots=2, wafers=6, seconds=140):
    """測試用的假資料（不是 BOSCH 資料）：格式相同、每片較短，深度逐片變淺，每批最後一片沒有量測。CI 不必下載原始資料。"""
    from datetime import date, timedelta

    rng = np.random.default_rng(0)
    base = {**{name: 10.0 for name in trace_fdc.SENSORS}, "Pressure": 0.042, "Gas5Flow": 440, "SourceRFLoadPower": 2800,
            "SourceRFReflectedPower": 143, "EpdIntensity": 1.0}
    names, count = list(base), round(seconds / PERIOD_S)
    result, depths = [], {}
    for lot in range(1, lots + 1):
        for wafer in range(1, wafers + 1):
            data = np.array(list(base.values())) * rng.normal(1, 0.001, size=(count, len(names)))
            data[:50, names.index("SourceRFLoadPower")] = 0  # 開頭、結尾各 10 秒沒有電漿
            data[-50:, names.index("SourceRFLoadPower")] = 0
            result.append((str(date(2000, 1, 1) + timedelta(days=lot)), wafer, names, data))
            if wafer < wafers:
                depths[lot, wafer] = 44.2 - 0.12 * (wafer - 1)
    write_replay(directory, result, depths, source={"title": "synthetic test data, not BOSCH"})
    build_limits(directory, lots=range(1, lots + 1))


def main(argv=None):
    parser = argparse.ArgumentParser(description="下載 BOSCH 蝕刻資料並轉成重播檔")
    parser.add_argument("--dir", type=Path, default=DEFAULT_DIR)
    args = parser.parse_args(argv)
    download(args.dir)
    wafers = read_wafers(args.dir / "Process_data.nc", args.dir / "Dictionary_process.nc")
    manifest = write_replay(args.dir, wafers, read_depths(args.dir / "Si_Oxide_etch_89_points.csv"))
    build_limits(args.dir)
    measured = sum(w["depthUm"] is not None for w in manifest["wafers"])
    print(f"{args.dir}：{manifest['wafers'][-1]['lot']} 批 {len(manifest['wafers'])} 片（{measured} 片有深度）、"
          f"{len(manifest['sensors'])} 個感測器")


if __name__ == "__main__":
    main()
