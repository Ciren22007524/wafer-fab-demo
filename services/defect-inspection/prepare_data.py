"""訓練前準備：把有標籤的晶圓圖整理成模型可以吃的格式，存成 output/wafer_data.npz。

做的事：
  1. 讀 data/LSWMD.pkl
  2. 只留下有標籤的 172,950 張
  3. 每張縮放成 64x64（原本大小不一）
  4. 存成一個小檔案，之後訓練就不用每次讀 2 GB

執行：poetry run python services/defect-inspection/prepare_data.py
"""
import numpy as np
from PIL import Image

from lswmd import load_lswmd, CLASSES, OUTPUT_DIR

IMAGE_SIZE = 64


def resize(wafer_map):
    """把晶圓圖縮放成 64x64。

    用 NEAREST（最近鄰）方式縮放，數字只會是 0、1、2，不會出現 1.5 這種中間值。
    """
    picture = Image.fromarray(wafer_map.astype(np.uint8))
    picture = picture.resize((IMAGE_SIZE, IMAGE_SIZE), Image.NEAREST)
    return np.array(picture)


print("讀取資料集 ...")
df = load_lswmd()
labeled = df[df["failureType"].notna()]
print(f"有標籤的晶圓：{len(labeled):,} 張")

print(f"縮放成 {IMAGE_SIZE}x{IMAGE_SIZE} ...")
images = np.stack([resize(m) for m in labeled["waferMap"]])
labels = np.array([CLASSES.index(t) for t in labeled["failureType"]])
is_training = (labeled["trianTestLabel"] == "Training").to_numpy()

OUTPUT_DIR.mkdir(exist_ok=True)
np.savez_compressed(
    OUTPUT_DIR / "wafer_data.npz",
    images=images,            # (172950, 64, 64)，數字 0/1/2
    labels=labels,            # (172950,)，0~8 對應 CLASSES
    is_training=is_training,  # True = 訓練集，False = 測試集
    classes=np.array(CLASSES),
)
print(f"已存成 output/wafer_data.npz：訓練 {is_training.sum():,} 張、測試 {(~is_training).sum():,} 張")
