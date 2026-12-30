// 工廠模擬：格子地圖、輸送帶、專用機台、排隊與批次。沒有用到 DOM。
// 狀態 S 是純 JSON，可以直接存檔。
(function (root) {
  const P = typeof module !== 'undefined' ? require('./process.js') : root.Process;
  const COLS = 20, ROWS = 12, DT = 0.05, BELT_TIME = 0.35;
  const DIRS = [[1, 0], [0, 1], [-1, 0], [0, -1]];   // 右、下、左、上
  const CONVERT = { time: 30, cost: 60 };
  const BATCH_TIMEOUT = 15;                          // 湊不滿時最多等幾秒
  const SPEED = [1, 1.4, 1.8];

  // 大類決定外形，種類決定能做什麼。time 是每次加工秒數（遊戲設定），batch 是一次幾批。
  const TYPES = {
    wet: { fam: 'wet', name: '濕式清洗台', short: '清洗', cost: 100, time: 2.5, batch: 1, color: '#2f8fd0', about: '清洗、去光阻、去氮化矽都在這裡做，靠換藥液切換。實際工廠會分成好幾台。' },
    ox: { fam: 'tube', name: '一般氧化爐管', short: '氧化', cost: 120, time: 16, batch: 4, color: '#4f86c6', to: 'gox', about: '一次可以烤 4 批，但很慢。只長一般氧化層。' },
    gox: { fam: 'tube', name: '閘極氧化爐管', short: '閘氧', cost: 140, time: 18, batch: 4, color: '#d8392b', to: 'ox', from: 9, about: '只給閘極氧化層用。和別的製程共用會帶進污染。' },
    nit: { fam: 'tube', name: '氮化矽沉積爐', short: '氮化', cost: 150, time: 18, batch: 4, color: '#2f7a69', to: 'poly', about: '低壓爐管，一次 4 批。氣體和管壁沉積物都是氮化矽專用。' },
    poly: { fam: 'tube', name: '多晶矽沉積爐', short: '多晶', cost: 150, time: 16, batch: 4, color: '#b3741a', to: 'nit', from: 9, about: '低壓爐管，一次 4 批。只長多晶矽。' },
    oxd: { fam: 'cvd', name: '氧化層沉積機', short: '填溝', cost: 160, time: 7, batch: 1, color: '#3c9dc4', about: '電漿沉積，一片一片做，擅長填溝。和爐管氧化不同：它是蓋上去，不是讓矽變成氧化層。' },
    litho: { fam: 'litho', name: '微影機', short: '微影', cost: 300, time: 8, batch: 1, color: '#d99a00', about: '換光罩就能做不同層，是最接近萬用的機台，也最貴。閘極太細，需要等級 2。' },
    etch: { fam: 'etch', name: '矽／多晶矽蝕刻機', short: '蝕刻', cost: 180, time: 5, batch: 1, color: '#7a4fb5', about: '挖溝和刻閘極用不同配方、同一種機台。它不能拿來開氧化層的洞。' },
    cmp: { fam: 'cmp', name: '氧化層研磨機', short: '研磨', cost: 140, time: 6, batch: 1, color: '#5a6b86', about: '研磨液和研磨墊只適合氧化層。磨金屬要另一種。' }
  };
  const POLICIES = { fifo: '先到先做', late: '快做完的優先', early: '剛開始的優先' };

  const key = (x, y) => x + ',' + y;
  const upgradeCost = m => Math.round(TYPES[m.type].cost * 0.6 / 10) * 10;

  function create() {
    const S = {
      v: 1, t: 0, money: 1300, learned: 0, level: 0, step: 0, err: 0, quiz: null,
      wip: 8, nextId: 1, nextLot: 1, relAt: 0, shipped: 0, total: 0, ships: [], cts: [], won: [false, false],
      belts: {}, machines: [], pending: [],
      ports: { in: { x: 1, y: 5 }, out: { x: 17, y: 5 } }
    };
    // 起始產線：一圈順時針的輸送帶，玩家可以改
    for (let x = 3; x < 16; x++) S.belts[key(x, 3)] = { d: 0, lot: null };
    for (let y = 3; y < 8; y++) S.belts[key(16, y)] = { d: 1, lot: null };
    for (let x = 16; x > 3; x--) S.belts[key(x, 8)] = { d: 2, lot: null };
    for (let y = 8; y > 3; y--) S.belts[key(3, y)] = { d: 3, lot: null };
    return S;
  }

  const inside = (b, x, y) => x >= b.x && x < b.x + 2 && y >= b.y && y < b.y + 2;
  const machineAt = (S, x, y) => S.machines.find(m => inside(m, x, y));
  const portAt = (S, x, y) => inside(S.ports.in, x, y) ? 'in' : inside(S.ports.out, x, y) ? 'out' : null;
  function around(b) {           // 2x2 建築四周的 8 格
    const r = [];
    for (let i = 0; i < 2; i++) r.push([b.x + i, b.y - 1], [b.x + 2, b.y + i], [b.x + i, b.y + 2], [b.x - 1, b.y + i]);
    return r.map(([x, y]) => key(x, y));
  }
  const touching = (S, b) => around(b).filter(k => S.belts[k]);

  function canPlace(S, x, y, ignore) {
    if (x < 0 || y < 0 || x > COLS - 2 || y > ROWS - 2) return false;
    for (let i = 0; i < 2; i++) for (let j = 0; j < 2; j++) {
      if (S.belts[key(x + i, y + j)] || portAt(S, x + i, y + j)) return false;
      const m = machineAt(S, x + i, y + j);
      if (m && m.id !== ignore) return false;
    }
    return true;
  }
  function build(S, type, x, y) {
    const T = TYPES[type];
    if (S.money < T.cost) return { error: '錢不夠，先出貨賺錢，或賣掉用不到的機台。' };
    if (!canPlace(S, x, y)) return { error: '這裡放不下，機台需要 2×2 的空地。' };
    S.money -= T.cost;
    const m = { id: S.nextId++, type, x, y, lv: 1, spent: T.cost, queue: [], run: null, out: [], down: 0,
      util: 0, wait: T.batch > 1 ? 2 : 1, waited: 0, policy: 'fifo' };
    S.machines.push(m);
    return { machine: m };
  }
  const eject = (S, m) => {       // 機台裡的批次退回投料口，進度保留
    S.pending.push(...m.queue, ...(m.run ? m.run.lots : []), ...m.out);
    m.queue = []; m.out = []; m.run = null;
  };
  function sell(S, m) { eject(S, m); S.money += m.spent; S.machines = S.machines.filter(o => o !== m); }
  function move(S, m, x, y) {
    if (!canPlace(S, x, y, m.id)) return false;
    m.x = x; m.y = y; return true;
  }
  function upgrade(S, m) {
    const c = upgradeCost(m);
    if (m.lv >= 3 || S.money < c) return false;
    S.money -= c; m.spent += c; m.lv++; return true;
  }
  function convert(S, m) {
    const to = TYPES[m.type].to;
    if (!to || S.money < CONVERT.cost) return false;
    S.money -= CONVERT.cost; eject(S, m); m.type = to; m.down = CONVERT.time; m.util = 0; return true;
  }
  function setBelt(S, x, y, d) {
    if (x < 0 || y < 0 || x >= COLS || y >= ROWS || machineAt(S, x, y) || portAt(S, x, y)) return false;
    const b = S.belts[key(x, y)];
    if (b) b.d = d; else S.belts[key(x, y)] = { d, lot: null };
    return true;
  }
  function eraseBelt(S, x, y) {
    const b = S.belts[key(x, y)];
    if (!b) return false;
    if (b.lot) S.pending.push(b.lot);
    delete S.belts[key(x, y)];
    return true;
  }

  // ---- 批次要去哪裡 ----
  const stepOf = (S, lot) => lot.step < S.learned ? P.ROUTE[lot.step] : null;
  const toolOf = step => P.OPS[step.op].tool;
  const can = (m, step) => !!step && toolOf(step) === m.type && m.lv >= (step.lv || 1);
  const room = m => m.queue.length < Math.max(3, TYPES[m.type].batch);
  const lots = S => [
    ...S.pending, ...Object.values(S.belts).filter(b => b.lot).map(b => b.lot),
    ...S.machines.flatMap(m => [...m.queue, ...(m.run ? m.run.lots : []), ...m.out])
  ];

  function pick(m) {
    const q = m.queue;
    if (m.policy === 'late') return q.reduce((a, b) => b.step > a.step ? b : a);
    if (m.policy === 'early') return q.reduce((a, b) => b.step < a.step ? b : a);
    return q[0];
  }

  function tickMachine(S, m) {
    const T = TYPES[m.type];
    if (m.down > 0) { m.down = Math.max(0, m.down - DT); return; }
    const near = touching(S, m), ready = k => S.belts[k].lot && S.belts[k].lot.p >= 1;
    // 出貨：旁邊有空格就放；沒有空格時，和正要進來的批次交換，避免互相卡死
    if (m.out.length) {
      const free = near.find(k => !S.belts[k].lot);
      const swap = free ? null : near.find(k => ready(k) && can(m, stepOf(S, S.belts[k].lot)));
      if (free || swap) {
        const b = S.belts[free || swap], lot = m.out.shift();
        if (swap) m.queue.push(b.lot);
        lot.p = 0; lot.from = [m.x + 0.5, m.y + 0.5]; b.lot = lot;
      }
    }
    for (const k of near) if (room(m) && ready(k) && can(m, stepOf(S, S.belts[k].lot))) {
      m.queue.push(S.belts[k].lot); S.belts[k].lot = null;
    }
    if (m.run) {
      m.run.t -= DT * SPEED[m.lv - 1];
      if (m.run.t <= 0) {
        for (const lot of m.run.lots) {
          lot.step++;
          // 下一步也是這台就留著繼續做
          if (can(m, stepOf(S, lot))) m.queue.unshift(lot); else m.out.push(lot);
        }
        m.run = null;
      }
    }
    if (!m.run && !m.out.length && m.queue.length) {
      const lead = pick(m), same = m.queue.filter(l => l.step === lead.step && l !== lead);
      const group = [lead, ...same].slice(0, T.batch);
      m.waited += DT;
      if (group.length >= Math.min(m.wait, T.batch) || m.waited >= BATCH_TIMEOUT) {
        m.queue = m.queue.filter(l => !group.includes(l));
        m.run = { lots: group, t: T.time }; m.waited = 0;
      }
    } else m.waited = 0;
    m.util += ((m.run ? 1 : 0) - m.util) * DT / 45;
  }

  function tickBelts(S) {
    const claimed = {}, moving = {}, trying = {};
    const next = k => { const [x, y] = k.split(',').map(Number), d = DIRS[S.belts[k].d]; return key(x + d[0], y + d[1]); };
    // 前面是空的，或前面那批同時也會往前走，才能前進。整圈塞滿時可以一起轉。
    function go(k) {
      if (moving[k] || trying[k]) return true;
      const lot = S.belts[k].lot, n = next(k), b = S.belts[n];
      if (!lot || lot.p < 1 || !b || claimed[n]) return false;
      if ((S.belts[k].d + 2) % 4 === b.d) return false;       // 對頭的輸送帶不能進
      claimed[n] = k; trying[k] = true;
      const ok = !b.lot || go(n);
      delete trying[k];
      if (ok) moving[k] = n; else delete claimed[n];
      return ok;
    }
    const keys = Object.keys(S.belts);
    for (const k of keys) if (S.belts[k].lot) go(k);
    const moved = Object.keys(moving).map(k => [k, moving[k], S.belts[k].lot]);
    for (const [k] of moved) S.belts[k].lot = null;
    for (const [k, n, lot] of moved) { lot.from = k.split(',').map(Number); lot.p = 0; S.belts[n].lot = lot; }
  }

  function tick(S) {
    if (!S.learned) return;
    S.t += DT;
    // 先抵達格子，機台和出貨口取放，剩下的才繼續往前走
    for (const b of Object.values(S.belts)) if (b.lot && b.lot.p < 1) b.lot.p = Math.min(1, b.lot.p + DT / BELT_TIME);
    // 輪流先處理不同機台，避免同種機台永遠是同一台先搶到
    const n = S.machines.length, off = n ? Math.floor(S.t / DT) % n : 0;
    for (let i = 0; i < n; i++) tickMachine(S, S.machines[(i + off) % n]);
    for (const k of touching(S, S.ports.out)) {
      const b = S.belts[k];
      if (b.lot && b.lot.p >= 1 && b.lot.step >= S.learned) {
        S.cts.push(S.t - b.lot.born); if (S.cts.length > 10) S.cts.shift();
        S.ships.push(S.t); b.lot = null; S.shipped++; S.total++;
        S.money += S.learned > 9 ? 80 : 60;
        const L = P.LEVELS[S.level];
        if (S.learned === L.to && !S.won[S.level] && S.shipped >= L.ship) { S.won[S.level] = true; S.money += L.bonus; }
      }
    }
    tickBelts(S);
    while (S.ships.length && S.ships[0] < S.t - 60) S.ships.shift();
    if (S.t >= S.relAt) {
      const free = touching(S, S.ports.in).find(k => !S.belts[k].lot);
      if (free && (S.pending.length || lots(S).length < S.wip) && S.machines.length) {
        const lot = S.pending.shift() || { id: S.nextLot++, step: 0, born: S.t };
        lot.p = 0; lot.from = [S.ports.in.x + 0.5, S.ports.in.y + 0.5];
        S.belts[free].lot = lot; S.relAt = S.t + 1.2;
      }
    }
  }

  // ---- 給畫面用的診斷 ----
  function status(S, m) {
    if (m.down > 0) return 'down';
    if (!touching(S, m).length) return 'cut';
    if (m.run) return 'run';
    if (m.out.length) return 'block';
    if (m.queue.length) return 'wait';
    return 'idle';
  }
  function missing(S) {          // 流程裡有哪幾步沒有機台能做
    const r = [];
    for (let i = 0; i < S.learned; i++) {
      const st = P.ROUTE[i];
      if (!S.machines.some(m => can(m, st))) r.push({ i, step: st, low: S.machines.some(m => m.type === toolOf(st)) });
    }
    return r;
  }
  const counts = S => { const c = Array(P.ROUTE.length + 1).fill(0); for (const l of lots(S)) c[Math.min(l.step, S.learned)]++; return c; };

  const api = { COLS, ROWS, DT, DIRS, TYPES, POLICIES, CONVERT, SPEED, key, create, tick, build, sell, move, upgrade, upgradeCost,
    convert, setBelt, eraseBelt, canPlace, machineAt, portAt, touching, stepOf, toolOf, can, lots, status, missing, counts };
  if (typeof module !== 'undefined') module.exports = api; else root.Factory = api;
})(this);
