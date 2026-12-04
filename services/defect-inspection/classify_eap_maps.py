"""用訓練好的 CNN 分類 EAP 從機台取回的晶圓圖。

EAP（services/eap）收到機台的 WAFER_MAP_READY 後，用 SECS Stream 12（S12F3／S12F15）取回晶圓圖，
加上 --wafer-map-dir 參數時會存成 {waferId}.json，格式和 WM-811K 一樣：0 晶圓外、1 良品、2 缺陷。

先執行 train.py 產生 output/wafer_cnn.pt，再執行：
    poetry run python services/defect-inspection/classify_eap_maps.py [晶圓圖資料夾]

資料夾預設為 output/eap-wafer-maps。結果印成表格，並存成 output/eap-wafer-maps.csv。
"""
import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd
import torch
from PIL import Image

from lswmd import CLASSES, OUTPUT_DIR
from model import IMAGE_SIZE, WaferCNN

MODEL_FILE = OUTPUT_DIR / "wafer_cnn.pt"
DEFAULT_DIR = OUTPUT_DIR / "eap-wafer-maps"


def to_model_input(wafer_map):
    """和 prepare_data.py、train.py 相同的前處理：最近鄰縮放成 64x64，再把 0/1/2 變成 0/0.5/1。"""
    picture = Image.fromarray(np.array(wafer_map, dtype=np.uint8))
    picture = picture.resize((IMAGE_SIZE, IMAGE_SIZE), Image.NEAREST)
    return np.array(picture, dtype=np.float32) / 2.0


def main():
    folder = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_DIR
    files = sorted(folder.glob("*.json"))
    if not files:
        print(f"{folder} 裡沒有晶圓圖。先啟動機台模擬器與 EAP（加 --wafer-map-dir {folder}）。")
        return

    maps = [json.loads(f.read_text(encoding="utf-8")) for f in files]
    batch = torch.tensor(np.stack([to_model_input(m["waferMap"]) for m in maps]))[:, None, :, :]

    model = WaferCNN(len(CLASSES))
    model.load_state_dict(torch.load(MODEL_FILE, map_location="cpu"))
    model.eval()
    with torch.no_grad():
        probabilities = torch.softmax(model(batch), dim=1).numpy()

    table = pd.DataFrame({
        "waferId": [m["waferId"] for m in maps],
        "lotId": [m.get("lotId") for m in maps],
        "chamber": [m.get("chamber") for m in maps],
        "defectDies": [m["defectDies"] for m in maps],
        "predicted": [CLASSES[i] for i in probabilities.argmax(axis=1)],
        "confidence": probabilities.max(axis=1).round(3),
    })
    print(table.to_string(index=False))
    print()
    print("各類別片數：")
    print(table["predicted"].value_counts().to_string())

    OUTPUT_DIR.mkdir(exist_ok=True)
    table.to_csv(OUTPUT_DIR / "eap-wafer-maps.csv", index=False)
    print(f"\n已存成 {OUTPUT_DIR / 'eap-wafer-maps.csv'}")


if __name__ == "__main__":
    main()
