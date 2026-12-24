"""一鍵啟動蝕刻站展示：重播 BOSCH 真實感測訊號，EAP 收集、FDC 判斷、R2R 逐片調整。

    poetry run python scripts/etch.py            # 第一次會下載資料（約 9 MB）
    poetry run python scripts/etch.py --speed 30 # 重播倍率，預設 60 倍（一片約 11 秒）

其他參數和 scripts/fab.py 相同（例如 --fresh、--no-dashboard、--rabbitmq）。
"""
import sys
from pathlib import Path

import fab

sys.path.insert(0, str(fab.ROOT / "services" / "fdc"))
import bosch_data  # noqa: E402


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if "--bosch" not in argv:
        directory = bosch_data.DEFAULT_DIR
        if not all((directory / name).exists() for name in ("replay.bin", "replay.json", "fdc-limits.json")):
            bosch_data.main([])
        argv += ["--bosch", str(directory)]
    if "--tick-ms" not in argv:
        argv += ["--tick-ms", "200"]
    if "--output-dir" not in argv:
        fab.OUT = fab.ROOT / "output" / "etch"  # 和舊展示的 MES 資料庫分開
    fab.main(argv)


if __name__ == "__main__":
    main()
