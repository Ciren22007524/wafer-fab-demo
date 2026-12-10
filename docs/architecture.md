# 架構與新增服務指南

這份文件畫出目前整座模擬廠的架構，並整理「以後要加一個新服務時，要動哪些地方」。
各介面的欄位細節以 [`contracts/`](../contracts) 為準，這裡只講結構與串接方式。

> **搬遷中**：服務之間的訊息正從 MQTT／HTTP 改成 RabbitMQ，見 [ADR 0001](adr/0001-rabbitmq-message-bus.md)。
> 階段 2、3 完成：有 RabbitMQ 時機台事件走 `fab.events`（各服務自己的 queue）；要 MES hold 的服務改送通用格式的
> [批次訊號](../contracts/lot-signals.md)，MES 不再訂閱 `fdc`／`yield`／`r2r` topic。本文的圖還是搬遷前的樣子，階段 5 一起更新；
> 新增「事件分析型」服務時，hold 請照批次訊號的做法送。
> 這份文件描述的是**目前**的實作，搬完後會一起更新。

## 1. 整體架構

所有服務都只綁 `127.0.0.1`，由 [`scripts/fab.py`](../scripts/fab.py) 依序啟動。
通訊只有兩種：**MQTT 事件**（非同步、一對多、廣播結果）與 **HTTP 指令**（同步、要馬上知道成敗）。

```mermaid
flowchart TB
  subgraph EQ["機台層（C# / .NET）"]
    TOOL["Equipment.Simulator<br/>模擬蝕刻機<br/>HSMS :5000 · 控制 API :8084"]
  end

  subgraph COMM["通訊層（C# / .NET）"]
    EAP["Eap.Host<br/>SECS/GEM · E87 · E90 · E40/E94 · S12<br/>指令 API :8085"]
  end

  BUS{{"MQTT broker :1883<br/>fab/{area}/{equipmentId}/{events|fdc|yield|r2r|dispatch}<br/>fab/{service}/status（retained）"}}

  subgraph ANA["判斷層（Python）"]
    FDC["fdc<br/>SPC 管制圖"]
    YLD["yield（analytics）<br/>CNN 晶圓圖 · chamber 連續同形狀"]
    R2R["r2r<br/>EWMA 蝕刻時間 · :8087"]
  end

  subgraph BIZ["生產管理層"]
    MES["Mes.Api（C#）<br/>批次 · 路線 · hold/release · outbox<br/>SQLite · :8086"]
    RTD["dispatch（Python）<br/>FIFO / 優先 / CR · PM · :8088"]
  end

  DASH["dashboard（Streamlit :8501）<br/>只看不判斷：訂閱 fab/# ＋ 呼叫各服務 HTTP"]

  TOOL <-- "HSMS（SECS-II）" --> EAP
  EAP -- "publish events / status" --> BUS
  BUS -- "fab/+/+/events" --> FDC & YLD & R2R & MES
  FDC -- "fab/…/fdc" --> BUS
  YLD -- "fab/…/yield" --> BUS
  R2R -- "fab/…/r2r" --> BUS
  RTD -- "fab/…/dispatch" --> BUS
  BUS -- "fdc / yield / r2r（HOLD_LOT）" --> MES
  BUS -- "fab/#" --> DASH

  MES -- "HTTP POST /lots · /commands/start|pause|resume" --> EAP
  MES -- "HTTP POST /recommendations（track-in 前）" --> R2R
  RTD -- "HTTP GET /lots · POST /lots/{id}/track-in" --> MES
  DASH -. "HTTP（開工、解除 hold、注入故障…）" .-> MES & RTD & TOOL
```

### 服務一覽

| 服務 | 語言 | 連接埠 | 訂閱（MQTT） | 發布（MQTT） | 提供 HTTP | 呼叫 HTTP |
| --- | --- | --- | --- | --- | --- | --- |
| equipment | C# | 5000 HSMS、8084 | – | – | 狀態、注入故障、PM | – |
| eap | C# | 8085 | – | `…/events`、`…/status` | 登記批次、start/pause/resume | – |
| fdc | Python | – | `fab/+/+/events` | `…/fdc`、`fab/fdc/status` | – | – |
| yield | Python | – | `fab/+/+/events` | `…/yield`、`fab/yield/status` | – | – |
| r2r | Python | 8087 | `fab/+/+/events` | `…/r2r`、`fab/r2r/status` | `/recommendations`、`/threads` | – |
| mes | C# | 8086 | `events`、`fdc`、`yield`、`r2r` | – | 批次、hold、track-in | EAP、R2R |
| dispatch | Python | 8088 | – | `…/dispatch`、`fab/dispatch/status` | `/config`、`/queue` | MES、equipment、R2R |
| dashboard | Python | 8501 | `fab/#` | – | 網頁 | MES、dispatch、equipment… |

### 分層原則（新增服務時也要遵守）

1. **EAP 只翻譯不判斷**：SECS/GEM → JSON。要不要 hold 由下游決定。
2. **判斷服務不直接動 MES**：只發布帶 `action: "HOLD_LOT"` 的事件，MES 自己決定是否建 hold。
   所以判斷服務掛了不會讓 MES 出錯，MES 掛了事件也會留在 broker（QoS 1 ＋ `clean_session=False`）。
3. **只有 MES 能控制機台**（透過 EAP 指令 API ＋ outbox）。其他服務要動機台，要經過 MES。
4. **儀表板只看不判斷**：界限、分類都來自事件內容，自己不重算。

## 2. 一批的流程（時序）

```mermaid
sequenceDiagram
  autonumber
  participant RTD as dispatch
  participant MES
  participant R2R
  participant EAP
  participant TOOL as 機台
  participant BUS as MQTT
  participant FDC as fdc / yield

  RTD->>MES: POST /lots/{id}/track-in
  MES->>R2R: POST /recommendations
  R2R-->>MES: {PM1.EtchTimeS, PM2.EtchTimeS}
  MES->>EAP: POST /lots（recipeParameters）＋ start（outbox）
  EAP->>TOOL: S16F11 / S2F41 START
  TOOL-->>EAP: S6F11 事件、S12 晶圓圖
  EAP->>BUS: fab/etch/ETCH-DEMO-01/events
  BUS->>FDC: events
  BUS->>R2R: events（METROLOGY）
  BUS->>MES: events（PROCESS_STARTED → track-in 紀錄）
  FDC->>BUS: …/fdc {action: HOLD_LOT}
  BUS->>MES: …/fdc
  MES->>EAP: POST /commands/pause（outbox）
  EAP->>TOOL: S2F41 PAUSE
  Note over MES: 工程師 release 全部 hold 後 → RESUME
```

## 3. 新增服務：先決定它是哪一種角色

```mermaid
flowchart TD
  Q{"新服務要做什麼？"}
  Q -->|"看機台資料、做判斷<br/>（例：薄膜厚度 SPC、顆粒監控）"| A["A. 事件分析型<br/>（照 fdc / yield）"]
  Q -->|"MES 在某個時間點要問它答案<br/>（例：配方推薦、Q-time 檢查）"| B["B. 被 MES 呼叫型<br/>（照 r2r 的 /recommendations）"]
  Q -->|"主動去操作 MES<br/>（例：自動 release、排程最佳化）"| C["C. 驅動型<br/>（照 dispatch）"]
  Q -->|"接一台新機台／新廠區"| D["D. 新機台<br/>（EAP 側）"]
```

一個服務可以同時是好幾種（R2R 就是 A ＋ B）。

### A. 事件分析型（最常見）

訂閱 EAP 事件，判斷後發布自己的事件，需要時帶 `HOLD_LOT` 讓 MES hold。

**MQTT 規範（照著做，launcher、儀表板、MES 才看得懂）：**

| 項目 | 規定 | 參考 |
| --- | --- | --- |
| 訂閱 | `fab/+/+/events`，QoS 1 | `services/fdc/fdc_service.py` |
| client id | 固定（例如 `"thickness"`），`clean_session=False`：停機期間的事件 broker 會保留 | 同上 |
| 結果 topic | `fab/{area}/{equipmentId}/{你的服務名}`，`{area}`／`{equipmentId}` 沿用來源事件 | `contracts/fdc-events.md` |
| 上線狀態 | `fab/{你的服務名}/status`，retained，`{"state":"ONLINE"｜"OFFLINE","service":…,"at":…}`；用 Last Will 代發 OFFLINE | `fdc_service.py` 的 `will_set` |
| 事件 id | 每筆事件帶唯一的 `{服務名}EventId`（MES 用它去重，重送不會重複 hold） | `fdcEventId`、`yieldEventId` |
| 共同欄位 | `kind`、`action`（`HOLD_LOT` 或省略）、`lotId`、`waferId`、`equipmentId`、`chamber` | `contracts/yield-events.md` |

**要改的檔案（以新服務 `thickness` 為例）：**

| # | 位置 | 改什麼 | 必要？ |
| --- | --- | --- | --- |
| 1 | `services/thickness/` | `thickness_service.py`（複製 `fdc_service.py` 的 MQTT 骨架）、判斷邏輯、`tests/`、`README.md` | 必要 |
| 2 | `contracts/thickness-events.md` | topic、事件格式、判斷規則、收訊方式 | 必要 |
| 3 | `services/mes/src/Mes.Api/EventIntake.cs` | 加 `ThicknessTopic = "fab/+/+/thickness"`、加進 `SubscribeAsync`、`Apply()` 加一段轉成 `HoldSignal` | 要 hold 才需要 |
| 4 | `services/mes/src/Mes.Api/LotService.cs` | 加 hold 原因常數，例如 `ThicknessHoldReason = "THK_OOS"` | 要 hold 才需要 |
| 5 | `services/mes/tests/` | 測 `Apply()`：HOLD_LOT 會建 hold、重送不重複 | 要 hold 才需要 |
| 6 | `contracts/mes-api.md` | 整合表加一列「thickness → MES」 | 要 hold 才需要 |
| 7 | `scripts/fab.py` 的 `services()` | 加 `Service("thickness", [...], lambda: status.online("fab/thickness/status"))`，放在 broker／EAP 之後、MES 之前 | 要一鍵啟動才需要 |
| 8 | `services/dashboard/fab_state.py` | `SERVICE_TOPICS` 加 `"fab/thickness/status": "thickness"`；要畫圖再處理 `…/thickness` 事件 | 要上儀表板才需要 |
| 9 | `pyproject.toml` | `testpaths`、`pythonpath` 加 `services/thickness`（CI 跑的是 `pytest`，不加就不會測） | 必要 |
| 10 | `README.md` | 現況表、架構圖加一列 | 建議 |

> MES 目前是「每種來源寫死一個 topic」。如果之後服務越來越多，可以考慮把 `Apply()` 改成通用格式：
> 任何 `fab/+/+/{source}` 只要帶 `{source}EventId`、`action`、`reasonCode` 就照同一規則處理，新增服務就不必改 MES。

### B. 被 MES 呼叫型

MES 在某個步驟（目前只有 track-in 前）同步問它。照 R2R：

1. 服務用標準函式庫 HTTP 伺服器（`r2r_service.py`）綁 `127.0.0.1:<新連接埠>`，提供 `GET /health`。
2. 用 `{NAME}_SERVICE_TOKEN`（至少 32 字元）保護寫入的 API；在 `scripts/fab.py` 的 `DEMO_TOKENS` 加展示值。
3. MES 加一個 client（照 `R2rClient.cs`），用啟動參數 `--xxx-url` 開關：**沒給就不呼叫**，MES 的測試與舊流程不受影響。
4. 在 `LotService` 的 track-in 流程決定呼叫失敗時要擋下（回 502）還是略過。
5. 契約寫在 `contracts/xxx.md`，`contracts/mes-api.md` 整合表加一列。

### C. 驅動型

服務主動呼叫 MES 的 HTTP API（`GET /lots`、`POST /lots/{id}/track-in`、`/holds/{id}/release`），照 dispatch：

- 用 `MES_SERVICE_TOKEN` 呼叫 MES；自己的設定 API 用自己的 token。
- 動作結果發布到 `fab/{area}/{equipmentId}/{服務名}`，狀態發 `fab/{服務名}/status`，儀表板才看得到。
- **不要直接呼叫 EAP 或機台**改變生產狀態，一律經過 MES（PM 這類機台維護動作例外，dispatch 是呼叫機台控制 API）。

### D. 新機台／新廠區

- 新機台在 EAP 設定新的 `equipmentId`（與 `area`），事件就會發到 `fab/{area}/{equipmentId}/events`。
- 下游都訂閱 `fab/+/+/events`，**不用改就收得到**；但各服務的判斷邏輯可能只認蝕刻機的欄位（例如 chamber 壓力、蝕刻深度），要確認是否略過不認得的機台。
- 新的事件種類（`kind`）要寫進 `contracts/eap-events.md`。

## 4. 新增服務檢查清單

- [ ] 決定角色（A／B／C／D）與服務名（同時是 topic 名、status topic 名、log 檔名）
- [ ] 契約先寫：`contracts/{name}.md`
- [ ] MQTT：固定 client id、`clean_session=False`、QoS 1、retained status ＋ Last Will、事件帶唯一 id
- [ ] HTTP（若有）：只綁 127.0.0.1、`/health`、token 從環境變數讀
- [ ] 測試放 `services/{name}/tests/`，加進 `pyproject.toml` 的 `testpaths`／`pythonpath`（C# 則加進 `ci.yml`）
- [ ] 要 hold → 改 MES `EventIntake` ＋ 原因碼 ＋ 測試
- [ ] 要一鍵啟動 → `scripts/fab.py`（注意啟動順序與就緒條件）
- [ ] 要上畫面 → `services/dashboard/fab_state.py`、`app.py`
- [ ] 更新 `README.md` 現況表與架構圖
