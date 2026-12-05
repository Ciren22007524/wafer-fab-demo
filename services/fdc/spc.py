"""SPC 管制圖：個別值（I chart）加上 Western Electric 判異規則。

每個管制圖對應一個「機台 × chamber × 配方 × 參數」。前 baseline 筆量測當成 Phase I，算出中心線與 σ，
之後界限固定（Phase II），新的點只拿來判斷、不再改變界限。

如果 Phase I 期間剛好混進幾個異常點，平均與標準差會被拉偏，所以先用中位數與 MAD（中位數絕對離差）
把明顯的異常點排除，再算平均與標準差（見 estimate_limits）。
"""
from collections import deque
from dataclasses import dataclass
from statistics import mean, median, stdev

# 常態分布下 σ ≈ 1.4826 × MAD
MAD_TO_SIGMA = 1.4826

ALARM = "ALARM"
WARNING = "WARNING"

# 規則名稱、嚴重度、說明。只有超出 3σ 是 ALARM（要求 hold）；其他規則是 WARNING，表示製程開始偏移、值得注意。
RULES = {
    "BEYOND_3_SIGMA": (ALARM, "1 點超出 3σ 管制界限"),
    "TWO_OF_THREE_BEYOND_2_SIGMA": (WARNING, "連續 3 點中有 2 點在同一側 2σ 外"),
    "FOUR_OF_FIVE_BEYOND_1_SIGMA": (WARNING, "連續 5 點中有 4 點在同一側 1σ 外"),
    "EIGHT_ON_ONE_SIDE": (WARNING, "連續 8 點在中心線同一側"),
    "SIX_TRENDING": (WARNING, "連續 6 點持續上升或下降"),
}


@dataclass(frozen=True)
class Limits:
    center: float
    sigma: float

    @property
    def ucl(self):
        return self.center + 3 * self.sigma

    @property
    def lcl(self):
        return self.center - 3 * self.sigma

    def zone(self, value):
        """點落在中心線的哪一側、距離幾個 σ（帶正負號）。"""
        return (value - self.center) / self.sigma

    def as_dict(self):
        return {"center": round(self.center, 4), "sigma": round(self.sigma, 4),
                "ucl": round(self.ucl, 4), "lcl": round(self.lcl, 4)}


@dataclass(frozen=True)
class Verdict:
    """一個點的判斷結果。limits 為 None 表示還在 Phase I（收集基準資料）。"""
    value: float
    limits: Limits | None
    rules: tuple[str, ...] = ()

    @property
    def severity(self):
        if not self.rules:
            return None
        return ALARM if any(RULES[r][0] == ALARM for r in self.rules) else WARNING


def estimate_limits(values, min_sigma, screen=3.5, max_screened=0.2):
    """估計中心線與 σ。

    1. 先用中位數與 MAD 找出明顯的異常點（離中位數超過 screen 個穩健 σ）並排除。
    2. 剩下的點用平均與樣本標準差：MAD 對異常點穩健，但點數少時估計的變異很大，
       直接拿來當界限會常常估得太窄、誤判變多；排除異常點後改用標準差比較準。
    3. 異常點應該是少數：要排除的超過 max_screened（20%）時，表示 MAD 估得太小（點數少時常見，
       例如 5 點裡剛好 3 點很接近），這時不排除，全部的點都用。
    σ 太小（量測解析度不夠）時用 min_sigma，避免界限窄到每點都判異。
    """
    center = median(values)
    robust_sigma = median(abs(v - center) for v in values) * MAD_TO_SIGMA
    kept = [v for v in values if robust_sigma == 0 or abs(v - center) <= screen * robust_sigma]
    if len(values) - len(kept) > max_screened * len(values):
        kept = list(values)
    return Limits(mean(kept), max(stdev(kept), min_sigma))


class ControlChart:
    def __init__(self, baseline=20, min_sigma=0.01):
        if baseline < 5:
            raise ValueError("baseline 至少要 5 筆")
        self.baseline = baseline
        self.min_sigma = min_sigma
        self.limits: Limits | None = None
        self._phase1: list[float] = []
        # 判異規則最多看最近 8 點
        self._recent: deque[float] = deque(maxlen=8)

    def add(self, value):
        value = float(value)
        if self.limits is None:
            self._phase1.append(value)
            if len(self._phase1) == self.baseline:
                self.limits = estimate_limits(self._phase1, self.min_sigma)
            return Verdict(value, None)
        self._recent.append(value)
        return Verdict(value, self.limits, tuple(check_rules(list(self._recent), self.limits)))


def check_rules(points, limits):
    """依 Western Electric 規則判斷最後一點；points 是 Phase II 的最近幾點（舊到新）。

    只回報「以最後一點為結尾」的違規，同一段偏移不會因為之前的點被重複回報。
    """
    z = [limits.zone(p) for p in points]
    last = z[-1]
    found = []
    if abs(last) > 3:
        found.append("BEYOND_3_SIGMA")
    side = 1 if last > 0 else -1

    def same_side_beyond(window, threshold, needed):
        # Phase II 剛開始點數不足 window 時，用現有的點判斷（例如前 2 點都在 2σ 外就算 2 of 3）
        recent = z[-window:]
        # 最後一點本身要在那一區，才算這次觸發
        return side * last > threshold and sum(1 for v in recent if side * v > threshold) >= needed

    if same_side_beyond(3, 2, 2):
        found.append("TWO_OF_THREE_BEYOND_2_SIGMA")
    if same_side_beyond(5, 1, 4):
        found.append("FOUR_OF_FIVE_BEYOND_1_SIGMA")
    if len(z) >= 8 and all(side * v > 0 for v in z[-8:]):
        found.append("EIGHT_ON_ONE_SIDE")
    if len(points) >= 6:
        steps = [b - a for a, b in zip(points[-6:], points[-5:])]
        if all(s > 0 for s in steps) or all(s < 0 for s in steps):
            found.append("SIX_TRENDING")
    return found
