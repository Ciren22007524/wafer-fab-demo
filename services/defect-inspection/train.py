"""訓練一個 CNN 認晶圓缺陷形狀，並用測試集打分數。

先執行 prepare_data.py 產生 output/wafer_data.npz，再執行：
    poetry run python services/defect-inspection/train.py

產出（output/ 底下）：
    wafer_cnn.pt          訓練好的模型
    confusion_matrix.png  混淆矩陣（哪一類常被認成哪一類）
"""
import numpy as np
import torch
import torch.nn as nn
import matplotlib.pyplot as plt
from sklearn.metrics import classification_report, confusion_matrix

from lswmd import OUTPUT_DIR
from model import WaferCNN

MODEL_FILE = OUTPUT_DIR / "wafer_cnn.pt"

EPOCHS = 15        # 整份訓練資料要看幾輪
BATCH_SIZE = 256   # 每次一起算幾張
LEARNING_RATE = 1e-3

torch.manual_seed(0)
np.random.seed(0)

# 有 NVIDIA 顯卡就用 GPU，沒有就用 CPU
device = "cuda" if torch.cuda.is_available() else "cpu"
print("使用裝置：", device)


# ---------- 讀資料 ----------
data = np.load(OUTPUT_DIR / "wafer_data.npz")
classes = list(data["classes"])
images = data["images"].astype(np.float32) / 2.0   # 0/1/2 -> 0/0.5/1
images = images[:, None, :, :]                     # 加一個「通道」維度 -> (N, 1, 64, 64)
labels = data["labels"]
is_training = data["is_training"]

# 原本的訓練集再切 10% 出來當「驗證集」，用來挑最好的那一輪
train_index = np.flatnonzero(is_training)
np.random.shuffle(train_index)
n_valid = len(train_index) // 10
valid_index, train_index = train_index[:n_valid], train_index[n_valid:]
test_index = np.flatnonzero(~is_training)

print(f"訓練 {len(train_index):,} 張、驗證 {len(valid_index):,} 張、測試 {len(test_index):,} 張")


# ---------- 處理類別不平衡 ----------
# none 有幾萬張、Near-full 只有幾十張。給少的類別比較大的權重，
# 模型猜錯少數類時會被罰得比較重，才不會全部都猜 none。
# 用開根號是為了不要讓權重差太多倍，訓練才穩定。
counts = np.bincount(labels[train_index], minlength=len(classes))
class_weights = 1.0 / np.sqrt(counts)
class_weights = class_weights / class_weights.mean()
print("各類別權重：", {str(c): round(float(w), 2) for c, w in zip(classes, class_weights)})


# ---------- 模型（定義在 model.py） ----------
model = WaferCNN(len(classes)).to(device)
loss_function = nn.CrossEntropyLoss(weight=torch.tensor(class_weights, dtype=torch.float32, device=device))
optimizer = torch.optim.Adam(model.parameters(), lr=LEARNING_RATE)

all_images = torch.tensor(images)
all_labels = torch.tensor(labels)


def random_rotate_flip(batch):
    """資料擴增：隨機旋轉 90 度的倍數、隨機左右翻轉。

    晶圓轉個方向，缺陷類型不會變（Center 轉了還是 Center），
    這樣等於多了好幾倍的訓練圖，對張數很少的類別特別有幫助。
    """
    batch = torch.rot90(batch, k=np.random.randint(4), dims=(2, 3))
    if np.random.rand() < 0.5:
        batch = torch.flip(batch, dims=(3,))
    return batch


def predict(index):
    """對一組資料預測，回傳每張的類別編號。"""
    model.eval()
    results = []
    with torch.no_grad():
        for start in range(0, len(index), 1024):
            batch = all_images[index[start:start + 1024]].to(device)
            results.append(model(batch).argmax(dim=1).cpu())
    return torch.cat(results).numpy()


def balanced_accuracy(index):
    """每一類各自的正確率再平均。比整體正確率更能看出少數類有沒有認好。"""
    predicted = predict(index)
    truth = labels[index]
    per_class = [(predicted[truth == c] == c).mean() for c in range(len(classes)) if (truth == c).any()]
    return np.mean(per_class)


# ---------- 訓練 ----------
best_score = 0.0
for epoch in range(1, EPOCHS + 1):
    model.train()
    np.random.shuffle(train_index)
    total_loss = 0.0

    for start in range(0, len(train_index), BATCH_SIZE):
        batch_index = train_index[start:start + BATCH_SIZE]
        batch = random_rotate_flip(all_images[batch_index]).to(device)
        target = all_labels[batch_index].to(device)

        optimizer.zero_grad()
        loss = loss_function(model(batch), target)
        loss.backward()
        optimizer.step()
        total_loss += loss.item() * len(batch_index)

    score = balanced_accuracy(valid_index)
    note = ""
    if score > best_score:
        best_score = score
        torch.save(model.state_dict(), MODEL_FILE)
        note = "  <- 目前最好，已存檔"
    print(f"第 {epoch:2d} 輪  loss {total_loss / len(train_index):.3f}  驗證集平均各類正確率 {score:.1%}{note}")


# ---------- 用測試集打分數 ----------
model.load_state_dict(torch.load(MODEL_FILE))
predicted = predict(test_index)
truth = labels[test_index]

print("\n===== 測試集成績 =====")
print(f"整體正確率：{(predicted == truth).mean():.1%}")
print(f"各類平均正確率：{balanced_accuracy(test_index):.1%}\n")
print(classification_report(truth, predicted, target_names=classes, digits=3))

# 混淆矩陣：每一列是真正的類別，每一格是「被猜成哪一類」的比例
matrix = confusion_matrix(truth, predicted, normalize="true")
plt.rcParams["font.family"] = "Microsoft JhengHei"
fig, ax = plt.subplots(figsize=(8, 7))
ax.imshow(matrix, cmap="Blues", vmin=0, vmax=1)
ax.set_xticks(range(len(classes)), classes, rotation=45, ha="right")
ax.set_yticks(range(len(classes)), classes)
ax.set_xlabel("模型猜的")
ax.set_ylabel("真正的")
ax.set_title("混淆矩陣（測試集，每列加起來 = 100%）")
for row in range(len(classes)):
    for col in range(len(classes)):
        value = matrix[row, col]
        ax.text(col, row, f"{value:.0%}", ha="center", va="center",
                color="white" if value > 0.5 else "black", fontsize=8)
fig.tight_layout()
fig.savefig(OUTPUT_DIR / "confusion_matrix.png", dpi=200)
print("混淆矩陣已存成 output/confusion_matrix.png")
