"""晶圓檢視 app：選一個批號 (lot)，看這批的每一片晶圓，缺陷晶粒用紅色標出來。

執行（在專案根目錄）：poetry run streamlit run services/defect-inspection/viewer.py
"""
import io
import base64

import altair as alt
import numpy as np
import pandas as pd
import streamlit as st
from PIL import Image

from lswmd import load_lswmd, UNLABELED

st.set_page_config(page_title="晶圓檢視", layout="wide")


# ---------- 讀資料（只在第一次開啟時讀，之後都用記憶體裡的） ----------
@st.cache_resource(show_spinner="第一次讀取資料中，大約要 1 分鐘…")
def load_data():
    df = load_lswmd()
    # 畫面上沒標籤的顯示成「未標註」
    df["failureType"] = df["failureType"].fillna(UNLABELED)
    return df


def lot_number(lot_name):
    # 'lot123' -> 123，讓批號照數字順序排（不然 lot10 會排在 lot2 前面）
    digits = "".join(ch for ch in lot_name if ch.isdigit())
    return int(digits) if digits else 0


# 晶圓圖的數字：0 = 晶圓外、1 = 正常 die、2 = 缺陷 die
COLORS = {
    0: (255, 255, 255),  # 白
    1: (210, 210, 210),  # 淺灰
    2: (230, 30, 30),    # 紅
}
STATUS_NAMES = {0: "晶圓外", 1: "正常", 2: "缺陷"}


def wafer_to_image(wafer_map, die_pixels=6):
    """把 0/1/2 的陣列轉成彩色圖片（每個 die 放大成 die_pixels x die_pixels 像素）。"""
    image = np.zeros((*wafer_map.shape, 3), dtype=np.uint8)
    for value, color in COLORS.items():
        image[wafer_map == value] = color
    return np.kron(image, np.ones((die_pixels, die_pixels, 1), dtype=np.uint8))


def wafer_chart(wafer_map):
    """畫可以用滑鼠看座標的晶圓圖。x 是第幾欄、y 是第幾列，左上角是 (0, 0)。"""
    rows, cols = np.nonzero(wafer_map >= 0)  # 每一格的列、欄
    points = pd.DataFrame({
        "x": cols,
        "y": rows,
        "狀態": [STATUS_NAMES[v] for v in wafer_map[rows, cols]],
    })
    points = points[points["狀態"] != "晶圓外"]

    return (
        alt.Chart(points)
        .mark_rect()
        .encode(
            x=alt.X("x:O", title="x（欄）", axis=alt.Axis(labelAngle=0, values=list(range(0, cols.max() + 1, 5)))),
            y=alt.Y("y:O", title="y（列）", axis=alt.Axis(values=list(range(0, rows.max() + 1, 5)))),
            color=alt.Color(
                "狀態:N",
                scale=alt.Scale(domain=["正常", "缺陷"], range=["#d2d2d2", "#e61e1e"]),
            ),
            tooltip=["x", "y", "狀態"],
        )
        # 每個 die 畫成 10x10 像素的正方形，晶圓才不會變形
        .properties(width=wafer_map.shape[1] * 10, height=wafer_map.shape[0] * 10)
    )


df = load_data()

# ---------- 側邊欄：選批號 ----------
st.sidebar.title("晶圓檢視")

# 目前選的批號、晶圓編號記在網址裡（例如 ?lot=lot1&wafer=20），
# 點縮圖時就是換網址，重新整理後從這裡讀回來
url_lot = st.query_params.get("lot")
url_wafer = st.query_params.get("wafer")
url_show_all = st.query_params.get("all") == "1"

show_all_lots = st.sidebar.checkbox("也列出沒有缺陷的批", value=url_show_all)
if show_all_lots:
    lot_choices = df["lotName"].unique()
else:
    has_defect = ~df["failureType"].isin(["none", "未標註"])
    lot_choices = df.loc[has_defect, "lotName"].unique()
lot_choices = sorted(lot_choices, key=lot_number)

st.sidebar.write(f"共 {len(lot_choices):,} 批")
start = lot_choices.index(url_lot) if url_lot in lot_choices else 0
lot = st.sidebar.selectbox("批號 (lotName)", lot_choices, index=start)

lot_wafers = df[df["lotName"] == lot].sort_values("waferIndex")
wafer_numbers = lot_wafers["waferIndex"].tolist()

# 網址裡的晶圓編號不屬於這批（例如剛換批號），就選這批的第一片
if url_wafer is not None and url_wafer.isdigit() and int(url_wafer) in wafer_numbers:
    wafer_index = int(url_wafer)
else:
    wafer_index = wafer_numbers[0]

# 把目前的選擇寫回網址
st.query_params["lot"] = lot
st.query_params["wafer"] = str(wafer_index)
st.query_params["all"] = "1" if show_all_lots else "0"


def image_to_base64(image):
    """把圖片轉成網頁可以直接嵌入的文字格式。"""
    buffer = io.BytesIO()
    Image.fromarray(image).save(buffer, format="PNG")
    return base64.b64encode(buffer.getvalue()).decode()


# ---------- 主畫面 1：放大看選到的那一片，顯示點位座標 ----------
wafer = lot_wafers[lot_wafers["waferIndex"] == wafer_index].iloc[0]
wafer_map = wafer["waferMap"]

defect_rows, defect_cols = np.nonzero(wafer_map == 2)
total_dies = int((wafer_map > 0).sum())

st.subheader(f"{lot} #{wafer_index}：{wafer['failureType']}")
st.metric("缺陷 die / 全部 die", f"{len(defect_rows)} / {total_dies}")
st.caption("滑鼠移到 die 上可以看座標 (x, y)，左上角是 (0, 0)。")
st.altair_chart(wafer_chart(wafer_map), width="content")

st.write("缺陷 die 座標：")
st.dataframe(
    pd.DataFrame({"x": defect_cols, "y": defect_rows}),
    hide_index=True,
    height=250,
    width=300,
)

# ---------- 主畫面 2：這一批的所有晶圓，點圖片就換成放大那一片 ----------
st.divider()
st.header(f"批號 {lot}：{len(lot_wafers)} 片晶圓")
st.caption("點圖片可以放大看那一片（頁面會回到上方）。紅色 = 缺陷 die，藍框 = 目前選的那片。")

all_flag = "1" if show_all_lots else "0"
columns_per_row = 7
grid = st.columns(columns_per_row)
for i, (_, row) in enumerate(lot_wafers.iterrows()):
    number = row["waferIndex"]
    label = row["failureType"]
    picture = image_to_base64(wafer_to_image(row["waferMap"]))
    border = "#1f6feb" if number == wafer_index else "transparent"
    label_color = "#555" if label in ("none", "未標註") else "#e61e1e"

    with grid[i % columns_per_row]:
        # 用 <a> 連結包住圖片：點了就換到 ?lot=...&wafer=編號
        st.markdown(
            f'<a href="?lot={lot}&wafer={number}&all={all_flag}" target="_self">'
            f'<img src="data:image/png;base64,{picture}" '
            f'style="width:100%; border:3px solid {border}; border-radius:6px;">'
            f"</a>"
            f'<div style="font-size:0.8rem; color:{label_color}; margin-bottom:0.6rem;">'
            f"#{number}　{label}</div>",
            unsafe_allow_html=True,
        )
