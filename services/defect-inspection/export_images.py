"""把資料集畫成圖片檔，方便直接用檔案總管瀏覽。

產出（都在 output/ 底下）：
    defect_counts.png     各缺陷類型的晶圓數量
    defect_examples.png   每種缺陷各一張範例
    wafers/類型/編號.png   每一張有缺陷的晶圓圖（約 2.5 萬張、52 MB）

執行：poetry run python services/defect-inspection/export_images.py
"""
import numpy as np
import matplotlib.pyplot as plt
from matplotlib.colors import ListedColormap

from lswmd import load_lswmd, OUTPUT_DIR

# 讓圖上的中文能正常顯示（Windows 內建的微軟正黑體）
plt.rcParams["font.family"] = "Microsoft JhengHei"

# 晶圓圖的數字：0 = 晶圓外（白）、1 = 正常晶粒（淺灰）、2 = 缺陷晶粒（紅）
WAFER_COLORS = ListedColormap(["white", "lightgray", "red"])

print("讀取資料集 ...")
df = load_lswmd()
print(f"共 {len(df):,} 片晶圓")

# 只留下有缺陷標籤的晶圓（去掉沒標籤的 None 和沒缺陷的 none）
defects = df[df["failureType"].notna() & (df["failureType"] != "none")]
OUTPUT_DIR.mkdir(exist_ok=True)


# ---------- 圖 1：各缺陷類型有幾張 ----------
counts = defects["failureType"].value_counts()

plt.figure(figsize=(8, 4))
plt.bar(counts.index, counts.values)
plt.title("各缺陷類型的晶圓數量")
plt.xlabel("缺陷類型")
plt.ylabel("晶圓數")
plt.xticks(rotation=30)
plt.tight_layout()
plt.savefig(OUTPUT_DIR / "defect_counts.png", dpi=300)


# ---------- 圖 2：每種缺陷各挑一張（該類型的第一張） ----------
fig, axes = plt.subplots(2, 4, figsize=(12, 6))
for ax, defect_type in zip(axes.flat, counts.index):
    first_wafer = defects[defects["failureType"] == defect_type]["waferMap"].iloc[0]
    ax.imshow(first_wafer, cmap=WAFER_COLORS, vmin=0, vmax=2)
    ax.set_title(defect_type)
    ax.axis("off")
fig.suptitle("每種缺陷的範例晶圓圖")
fig.tight_layout()
fig.savefig(OUTPUT_DIR / "defect_examples.png", dpi=300)
plt.close("all")


# ---------- 圖 3：每一張有缺陷的晶圓圖 ----------
# 存到 output/wafers/缺陷類型/編號.png，編號就是這張在資料集裡的列號
print("輸出每一張缺陷晶圓圖 ...")
for row_number, row in defects.iterrows():
    folder = OUTPUT_DIR / "wafers" / row["failureType"]
    folder.mkdir(parents=True, exist_ok=True)

    # 一個晶粒原本只有 1 個像素太小，放大成 8x8 像素
    big_wafer = np.kron(row["waferMap"], np.ones((8, 8)))
    plt.imsave(folder / f"{row_number}.png", big_wafer, cmap=WAFER_COLORS, vmin=0, vmax=2)

print(f"完成，圖片都在 {OUTPUT_DIR}")
