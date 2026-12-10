# 排程與派工（Python）

機台空出來時，等待中的批次哪一批先做？派工服務（RTD，real-time dispatcher）從 MES 讀等待的批次，
依規則排序、把第一名送上機台（模擬機台的控制介面代替 AMHS 放 FOUP，MES track-in），並依批數排 PM。
所有批號、交期與數值都是展示資料，模擬的參數不代表任何真實產線。

```text
MES（WAITING 批次、優先順序、交期）──GET /lots──▶ 派工：rules.rank()
                                                    │ 機台 IDLE、沒有 RUNNING 批次
                                                    ▼
                         AMHS 放 FOUP（模擬機台）→ EAP 比對 → MES track-in → R2R 給蝕刻時間 → 機台加工
每做 N 批 ──▶ PM：PM1、PM2 清潔、R2R 重設，停機期間不派工
```

介面與事件見 [contracts/dispatch.md](../../contracts/dispatch.md)。

| 程式 | 內容 |
| --- | --- |
| `rules.py` | 派工規則（FIFO、PRIORITY、CR），即時派工和離線模擬共用 |
| `simulate.py` | 離線比較規則：單機、兩站、急件、交期、PM 的事件模擬 |
| `aps.py` | 離線 CP-SAT 滾動排程，用於同一組模擬資料上的對照實驗 |
| `dispatcher.py` | 即時派工的決策：什麼時候派、派誰、什麼時候 PM、失敗怎麼辦 |
| `dispatch_service.py` | 服務：每 2 秒檢查一次，RabbitMQ 發布派工事件、HTTP 查排隊與調整設定 |
| `fab_client.py` | 呼叫 MES、模擬機台、R2R 的 HTTP API |

MES 為了派工多了三個欄位：`priority`（1 急件～5，預設 3）、`dueAt`（交期）、`waitingSince`（開始在這一站等待的時間），
以及 `POST /lots/{lotId}/priority`（例如升成急件，記在履歷），見 [contracts/mes-api.md](../../contracts/mes-api.md)。

## 派工規則

| 規則 | 排序 | 適合 |
| --- | --- | --- |
| `FIFO` | 在這一站等最久的先做 | 沒有交期資訊時的基準 |
| `PRIORITY` | 優先順序（1 最先），同順序 FIFO | 只在乎急件 |
| `CR`（預設） | 急件先；其餘依 critical ratio =（交期 − 現在）÷ 剩餘加工時間，越小越先；沒有交期的排最後 | 有交期時 |

CR < 1 表示後面每一站都不用等也趕不上交期。剩餘加工時間 = 剩下的站數 × 每站時間；
每站時間用實際觀察到的「派工 → 離開這一站」更新（EWMA），一開始用 90 秒。

即時派工的規則：

- **不派工**：自動派工關閉、PM 中、機台不是 `IDLE`、MES 有批次在這台機台 `RUNNING`、load port 上的 FOUP 還在加工。
- **hold 中的批次不派**，排隊表上列出原因。
- **派工失敗**（例如 EAP 拒絕、FOUP 比對逾時）：這批 60 秒內不再派，先派下一批，不會整台機台卡在同一批。
- **PM**：做滿 N 批、機台空出來時先 PM（不管有沒有批次在等，機台空著正是做 PM 的時候），PM 期間不派工，結束後重新計數。
  PM 同時清潔兩個 chamber 並重設 R2R，和儀表板的「清潔並重設 R2R」相同（見 [R2R README](../r2r/README.md)）。
- **預設關閉**：手動開工和自動派工同時進行會搶同一台機台。儀表板打開自動派工後，「新批次」只建立批次、「下一站」按鈕停用。

## 執行

用 [scripts/fab.py](../../scripts/fab.py) 一起啟動（`--dispatch` 啟動時就打開自動派工，`--pm-every`、`--pm-seconds` 設定 PM），
在儀表板左邊的「派工」打開自動派工、選規則、設定 PM。單獨啟動：

```powershell
$env:DISPATCH_SERVICE_TOKEN = "dispatch-demo-token-at-least-32-chars"
$env:MES_SERVICE_TOKEN = "mes-demo-token-at-least-32-characters"
$env:R2R_SERVICE_TOKEN = "r2r-demo-token-at-least-32-characters"
poetry run python services/dispatch/dispatch_service.py --amqp amqp://dispatch:dispatch-demo-password@127.0.0.1:5672/%2Ffab --http 127.0.0.1:8088 --enabled --pm-every 6
```

## 離線比較規則

```powershell
poetry run python services/dispatch/simulate.py   # 約 5 秒
```

一台機台、兩站路線（主蝕刻 30 分 → 過蝕刻 15 分，同一台機台，各 ±10%）。Poisson 到達，10% 是急件。
交期 = 到達 + 流程係數 × 純加工時間 45 分：一般 8 倍（6 小時）、急件 2.5 倍（約 1.9 小時）。每做 20 批 PM 60 分。
每個規則用同一組到達與加工時間（共同隨機數），差異只來自派工順序。每種負荷 50 次 × 300 批，扣掉前 10% 暖機：

| 負荷 | 規則 | 平均週期（分） | P95 | 急件週期 | 一般週期 | 準交率 | 急件準交 | 一般準交 | 平均延遲（分） |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 70% | FIFO | 151 | 368 | 148 | 151 | 89.8% | 46.9% | 94.6% | 10.3 |
| 70% | PRIORITY | 150 | 385 | 66 | 159 | 93.0% | 92.5% | 93.0% | 6.8 |
| 70% | CR | 154 | 330 | 65 | 163 | **96.6%** | 93.3% | 96.9% | 1.9 |
| 85% | FIFO | 281 | 655 | 279 | 282 | 68.1% | 25.4% | 72.9% | 74.0 |
| 85% | PRIORITY | 279 | 712 | 67 | 304 | 71.9% | 93.0% | 69.6% | 69.8 |
| 85% | CR | **244** | **512** | 66 | 264 | **81.2%** | 93.2% | 79.8% | **28.7** |
| 95% | FIFO | 547 | 1039 | 538 | 548 | 41.1% | 11.4% | 44.4% | 280.7 |
| 95% | PRIORITY | 545 | 1134 | 69 | 599 | 46.5% | 91.3% | 41.5% | 278.0 |
| 95% | CR | **413** | **806** | 69 | 451 | **55.9%** | 91.5% | 51.9% | **143.7** |

看到的事：

- **急件只要排在前面就夠了。** PRIORITY 和 CR 的急件週期都約 66 分，接近純加工時間 45 分加上等目前那一批做完；
  FIFO 下急件和一般批一樣等，準交率只有 25%（負荷 85%）。
- **急件的代價由一般批吸收。** PRIORITY 的一般批週期比 FIFO 長（304 對 282 分），P95 也更差：急件插隊把一般批往後推。
  急件比例越高越明顯，實務上急件要控制數量。
- **負荷越高，規則差越多。** 負荷 70% 時三個規則的平均週期差不多（隊伍短，順序不太重要）；95% 時 CR 比 FIFO 短 25%，準交率高 15 個百分點。
- **CR 比 FIFO 快，主要原因是路線會回到同一台機台。** 兩站都在同一台機台上：做完第一站的批次回來排第二站，
  FIFO 看的是「在這一站等多久」，它會排到剛投入的新批次後面，又等一輪。另外試了「依投料順序的 FIFO」：
  平均週期 221 分、準交率 77.6%（負荷 85%、30 次；同一組資料 FIFO 309 分、CR 261 分、78.1%），平均週期比 CR 還短、準交率差不多。
  CR 的優勢在急件與交期緊的批次。
  所以 FIFO 的「先到」要定義成投料順序，不是到這一站的順序。

這個模型只有一台機台、加工時間穩定、沒有故障與 hold，數字只拿來比較規則的相對好壞。

## APS 離線排程

```powershell
poetry run python -m pip install -r services/dispatch/requirements-aps.txt
poetry run python services/dispatch/simulate.py --aps --runs 10 --lots 300
```

每次機台可開工時，從已到站且在等待的批次中取 CR 排名前四批，用 CP-SAT 安排它們剩下的工序。
模型限制同一批的工序先後、機台一次只做一道工序，以及每完成指定工序數就先做 PM。
每次只執行計畫的第一道工序，下次開工時重新規劃。模型用 30／15 分鐘的工序估計，
實際加工時間由同一個事件模擬器套用，四種策略共享到達、交期、加工時間和 PM 設定。

逾期批數和延遲時間都以急件權重 3、一般批次權重 1 計算。模型優先減少加權逾期批數，再降低加權延遲和完成時間總和。
`--aps-window` 控制待排批數，`--aps-time-ms` 控制求解時間上限（預設 50 ms），
期限內若只有可行解就採用，若尚無解就回退到 CR。基準比較會印出三種負荷，並將
`--load` 指定負荷（預設 85%）的彙總寫入 `output/dispatch-aps.csv`。
同一個種子會產生相同的輸入，但接近求解期限時，機器負載可能影響求解結果。

實測使用上面的指令，每種負荷各跑 10 個種子、每個種子 300 批，扣除前 10% 暖機批次。

| 機台負荷 | FIFO 準交率 | PRIORITY 準交率 | CR 準交率 | CP-SAT 準交率 | 急件準交率（CR → CP-SAT） | 週期 P95（CR → CP-SAT，分） |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 70% | 87.9% | 91.4% | 96.0% | **97.5%** | 92.8% → 93.2% | 350 → 326 |
| 85% | 62.6% | 67.4% | 77.1% | **85.6%** | 93.6% → 93.0% | 561 → 520 |
| 95% | 40.5% | 46.1% | 55.6% | **64.7%** | 91.3% → 88.9% | 851 → 837 |

各次模擬的求解耗時 P95 平均約 12–13 ms，本次沒有回退到 CR。85% 負荷下平均逾期由 45.9 分增至 46.3 分。
95% 負荷下整體準交率提高 9.1 個百分點，急件準交率下降 2.4 個百分點。
若要將 APS 用於即時派工，急件準交率的最低要求應先由業務定義。

## 實測

`scripts/fab.py --fresh --tick-ms 100 --pm-every 4 --pm-seconds 20` 啟動，在儀表板打開自動派工（CR），
用「一次投入」放 4 批（最後一批急件）。每站約 12 秒（tick 100 ms）。派工紀錄（`output/fab/dispatch-events.jsonl`）：

```text
03:13:33 DISPATCHED LOT-1004 1100-MAIN-ETCH  急件、CR 39.99、已等 0.0 分      ← 最後投入的急件先做
03:13:45 DISPATCHED LOT-1004 1200-OVER-ETCH  急件、CR 570.58
03:13:58 DISPATCHED LOT-1001 1100-MAIN-ETCH  CR 1140.12、已等 0.4 分
03:14:10 DISPATCHED LOT-1002 1100-MAIN-ETCH  CR 1139.82、已等 0.7 分
03:14:23 PM_STARTED  已做 4 批，PM 20 秒（PM1、PM2 清潔、R2R 重設）
03:14:43 PM_COMPLETED
03:14:43 DISPATCHED LOT-1003 1100-MAIN-ETCH  CR 1138.04、已等 1.2 分
03:14:56 DISPATCHED LOT-1001 1200-OVER-ETCH  CR 2274.89
…
```

第一批的交期是 8 小時，對每站 12 秒的展示來說太鬆，CR 都很大，排序幾乎就是 FIFO。
而且鬆的時候 CR 會偏好剩下站數多的批次（同樣的寬裕分給兩站，比率較小），所以 LOT-1003 的第一站排在 LOT-1001 的第二站前面。
儀表板的「一次投入」因此改成交期依序縮短（第 1 批 40 分、第 2 批 30 分、第 3 批 20 分，急件 5 分），再投入一次：

```text
03:16:18 DISPATCHED LOT-1008 1100-MAIN-ETCH  急件、CR 11.89
03:16:30 DISPATCHED LOT-1008 1200-OVER-ETCH  急件、CR 22.79
03:16:43 DISPATCHED LOT-1007 1100-MAIN-ETCH  CR 46.69   ← 交期最緊（20 分），雖然是 LOT-1005～1007 裡最後投入的
03:16:56 DISPATCHED LOT-1006 1100-MAIN-ETCH  CR 70.08
03:17:08 PM_STARTED
03:17:28 DISPATCHED LOT-1007 1200-OVER-ETCH  CR 89.76
03:17:41 DISPATCHED LOT-1005 1100-MAIN-ETCH  CR 92.16
03:17:54 DISPATCHED LOT-1006 1200-OVER-ETCH  CR 135.45
03:18:06 DISPATCHED LOT-1005 1200-OVER-ETCH  CR 182.09
```

8 批 16 站全部完成，每做 4 批 PM 一次（共 4 次）。各服務 log 沒有錯誤，瀏覽器 console 沒有錯誤。

## 測試

```powershell
poetry run pytest services/dispatch/tests
```

派工測試涵蓋下列行為。安裝 APS 依賴後會另外驗證 CP-SAT 的交期排序、PM 影響、求解超時回退與模擬完整性。

- 規則：FIFO、PRIORITY、CR 的順序與說明文字、hold 不列入、CR 的計算、不認得的規則。
- 模擬：每批都完成、PM 次數、不會比純加工時間快、共同隨機數、急件保護、CR 平均週期短於 FIFO。
- 即時派工（假的 MES 與機台）：關閉時不動作、派第一名並附排隊表、機台忙（有 RUNNING 批次、不是 IDLE、FOUP 加工中）時等待、
  派工失敗冷卻後重試、PM 擋住派工直到結束、從觀察更新每站時間、設定檢查。
- 服務測試：token、`/queue`、`/config`、事件發布到 RabbitMQ 與 JSONL。

另外 MES 8 個（優先順序與交期、等待起點、改優先順序、舊資料庫補欄位、API）、儀表板 2 個。

## 之後

- 批量（batch）機台、換配方的 setup 時間：同配方的批次連著做可以少換一次。
- 比較不同的 PM 排程與保養門檻。


## 雙機台與 APS 影子模式

```sh
poetry run python -m pip install -r services/dispatch/requirements-aps.txt
poetry run python scripts/fab.py --dual-tools --dispatch --pm-every 1 --aps-shadow
```

`--dual-tools` 使用 RabbitMQ。ETCH-DEMO-01 與 ETCH-DEMO-02 共用 MES 等待佇列，各自計算 PM 和重試冷卻。
目前兩道蝕刻工序都可由兩台加工。等候中的批次可被派給任一台可用機台，開工後 MES 會記住實際機台，
PAUSE／RESUME 都送往該台。儀表板顯示兩台機台各自的狀態、PM 倒數，以及最近的派工。

`--aps-shadow` 搭配 CR 使用。實際選批沿用 CR，事件額外記錄 CP-SAT 建議批號、是否不同、求解毫秒數和回退狀態。
CP-SAT 以當下這台機台為範圍、最多看 CR 前四批，求解期限 50 ms；雙機台仍各自產生影子建議。

## 故障與 hold 模擬比較

```sh
poetry run python services/dispatch/simulate.py --aps --disruptions --runs 10 --lots 150
```

相同種子的到達、交期、加工時間與擾動計畫跨策略共用。預設每批每站有 5% 機率故障，
當前機台加工延後 45 分鐘；有 8% 機率在站後 hold 90 分鐘，機台可先做其他批。
最後一站的 hold 也算入完成時間。可用 `--fault-rate`、`--repair-minutes`、`--hold-rate`、
`--hold-minutes` 調整。求解器不預知故障和 hold。CSV
`output/dispatch-disruptions.csv` 保存指定負荷下基準與擾動的 P95 週期、急件準交率等比較資料。

## Q-time 派工

使用 launcher 的 `--q-time-seconds` 設定新過站批次的 Q-time。站間剩餘 60 秒內的批次
優先依到限時間派工，且仍遵守機台選擇、保養、hold 和派工冷卻規則。其他批次依目前選定的
FIFO／PRIORITY／CR 排序。Q-time 逾時與放行由 MES 管理。APS 影子模式依交期演算，實際派工遵守 Q-time。
