"""缺陷分類模型：3 層卷積的 CNN。訓練（train.py）和預測都用這一個。"""
import torch.nn as nn

IMAGE_SIZE = 64


class WaferCNN(nn.Module):
    """輸入 (N, 1, 64, 64) 的晶圓圖，輸出 N 張各 9 類的分數。"""

    def __init__(self, n_classes):
        super().__init__()

        def block(in_channels, out_channels):
            # 卷積找局部圖形 -> 正規化讓訓練穩定 -> ReLU -> 縮小一半
            return nn.Sequential(
                nn.Conv2d(in_channels, out_channels, kernel_size=3, padding=1),
                nn.BatchNorm2d(out_channels),
                nn.ReLU(),
                nn.MaxPool2d(2),
            )

        self.features = nn.Sequential(
            block(1, 32),    # 64x64 -> 32x32
            block(32, 64),   # 32x32 -> 16x16
            block(64, 128),  # 16x16 -> 8x8
        )
        self.classifier = nn.Sequential(
            nn.AdaptiveAvgPool2d(1),  # 每個特徵取平均 -> 128 個數字
            nn.Flatten(),
            nn.Dropout(0.3),
            nn.Linear(128, n_classes),
        )

    def forward(self, x):
        return self.classifier(self.features(x))
