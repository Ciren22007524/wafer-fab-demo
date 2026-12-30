// 製程模型：晶圓剖面（每一直行是一疊材料）、製程卡、流程與「做錯會怎樣」。
// 沒有用到 DOM，瀏覽器和 Node 測試共用。
(function (root) {
  const W = 120;          // 剖面寬度（直行數）
  const SI = 40;          // 矽基板厚度（示意，不照比例）
  const TRENCH = 20;      // 溝槽深度
  const inActive = x => x >= 24 && x < 96;
  const inGate = x => x >= 51 && x < 69;

  const MATERIALS = {
    si: { name: '矽基板', color: '#8f9bb3' },
    ox: { name: '氧化層', color: '#8fd0ea' },
    gox: { name: '閘極氧化層', color: '#e8443a' },
    nit: { name: '氮化矽', color: '#3f8f7c' },
    poly: { name: '多晶矽', color: '#c98a2b' },
    pr: { name: '光阻', color: '#e58bb0' }
  };
  const isOx = m => m === 'ox' || m === 'gox';

  // ---- 晶圓 ----
  const blank = () => ({ dirty: true, cols: Array.from({ length: W }, () => [['si', SI]]) });
  const clone = w => ({ dirty: w.dirty, cols: w.cols.map(c => c.map(l => [l[0], l[1]])) });
  const height = c => c.reduce((s, l) => s + l[1], 0);
  const top = c => c.length ? c[c.length - 1][0] : null;
  const has = (w, m) => w.cols.some(c => c.some(l => l[0] === m));
  const exposed = (w, f) => w.cols.some(c => f(top(c)));
  const sameCols = (a, b) => JSON.stringify(a.cols) === JSON.stringify(b.cols);

  function add(c, m, t) {
    if (t <= 0) return;
    if (top(c) === m) c[c.length - 1][1] += t; else c.push([m, t]);
  }
  function cut(c, t) {            // 從上面削掉 t
    while (t > 0 && c.length) {
      const l = c[c.length - 1], d = Math.min(t, l[1]);
      l[1] -= d; t -= d;
      if (l[1] < 1e-6) c.pop();
    }
  }
  function deposit(w, m, t) {     // 順著表面起伏長上去，側壁也會長
    const h = w.cols.map(height);
    w.cols.forEach((c, i) => {
      let y = 0;
      for (let j = Math.max(0, i - t); j <= Math.min(W - 1, i + t); j++)
        y = Math.max(y, h[j] + Math.sqrt(t * t - (j - i) ** 2));
      add(c, m, Math.round((y - h[i]) * 2) / 2);
    });
  }
  function oxidize(w, m, t) {     // 只有露出來的矽會氧化；氮化矽和舊氧化層底下長不出來
    w.cols.forEach(c => { if (top(c) === 'si' || top(c) === 'poly') { cut(c, t / 2); add(c, m, t); } });
  }
  function burnResist(w) {
    if (!has(w, 'pr')) return;
    w.cols.forEach(c => { if (top(c) === 'pr') c.pop(); });
    w.dirty = true;
  }
  function resist(w, keep) {
    const flat = Math.max(...w.cols.map(height)) + 9;
    w.cols.forEach((c, x) => { if (keep(x)) add(c, 'pr', flat - height(c)); });
  }

  // ---- 製程卡：tool 對應量產時的專用機台 ----
  const OPS = {
    clean: { name: '清洗', tool: 'wet', note: '洗掉微粒，也洗掉很薄的氧化層', run(w) {
      w.cols.forEach(c => { if (isOx(top(c)) && c[c.length - 1][1] <= 4) c.pop(); });
      w.dirty = false;
    } },
    ox: { name: '一般氧化', tool: 'ox', note: '高溫通氧，在矽表面長氧化層', run(w) { burnResist(w); oxidize(w, 'ox', 3); } },
    gox: { name: '閘極氧化', tool: 'gox', note: '專用爐管，長一層極薄極乾淨的氧化層', run(w) { burnResist(w); oxidize(w, 'gox', 2); } },
    nit: { name: '沉積氮化矽', tool: 'nit', note: '蓋上一層很硬的薄膜', run(w) { burnResist(w); deposit(w, 'nit', 6); } },
    oxd: { name: '沉積氧化層', tool: 'oxd', note: '厚厚蓋一層，可以填溝', run(w) { burnResist(w); deposit(w, 'ox', 30); } },
    poly: { name: '沉積多晶矽', tool: 'poly', note: '蓋上會導電的閘極材料', run(w) { burnResist(w); deposit(w, 'poly', 11); } },
    lithoA: { name: '微影：主動區光罩', tool: 'litho', note: '光阻只留在要放電晶體的地方', run(w) { resist(w, inActive); } },
    lithoG: { name: '微影：閘極光罩', tool: 'litho', note: '光阻只留在閘極那一小條', run(w) { resist(w, inGate); } },
    etchT: { name: '溝槽蝕刻', tool: 'etch', note: '一路往下吃，挖進矽裡', run(w) {
      w.cols.forEach(c => {
        if (top(c) === 'pr') return;
        while (c.length > 1) c.pop();
        cut(c, Math.min(TRENCH, c[0][1] - 6));
      });
      w.dirty = true;
    } },
    etchG: { name: '閘極蝕刻', tool: 'etch', note: '吃多晶矽，碰到氧化層就慢下來', run(w) {
      w.cols.forEach(c => {
        if (top(c) === 'poly') c.pop();
        if (top(c) === 'si') cut(c, 8);
      });
      w.dirty = true;
    } },
    etchO: { name: '介電層蝕刻', tool: null, note: '吃氧化層用的另一種蝕刻機', run(w) {
      w.cols.forEach(c => { if (isOx(top(c))) c.pop(); });
    } },
    strip: { name: '去光阻', tool: 'wet', note: '把用完的光阻去掉', run(w) {
      w.cols.forEach(c => { if (top(c) === 'pr') c.pop(); });
      w.dirty = false;
    } },
    nstrip: { name: '去氮化矽', tool: 'wet', note: '用熱磷酸，只溶氮化矽', run(w) {
      w.cols.forEach(c => { if (top(c) === 'nit') c.pop(); });
      w.dirty = true;
    } },
    cmp: { name: '研磨（CMP）', tool: 'cmp', note: '把表面磨平，遇到氮化矽停下', run(w) {
      const nit = w.cols.filter(c => c.some(l => l[0] === 'nit'));
      const level = nit.length
        ? Math.max(...nit.map(c => height(c.slice(0, c.findIndex(l => l[0] === 'nit') + 1))))
        : Math.min(...w.cols.map(c => c[0][1])) - 4;
      w.cols.forEach(c => cut(c, height(c) - level));
      w.dirty = true;
    } }
  };

  // ---- 正確流程 ----
  const ROUTE = [
    { op: 'clean', name: '進爐前清洗', why: '微粒和髒污一進爐管就會烤進晶圓，所以進爐前一定先洗。', hint: '剛拿到的晶圓表面有灰塵。在進高溫爐之前，你會先做什麼？' },
    { op: 'ox', name: '墊氧化層', why: '這層薄氧化層是緩衝墊。氮化矽又硬又有應力，直接壓在矽上會讓矽產生缺陷。', hint: '等一下要蓋很硬的膜。先用爐管在矽表面長一層軟墊。' },
    { op: 'nit', name: '氮化矽', why: '氮化矽很硬，等一下磨平時，磨到它就會停。', hint: '後面會有一次磨平。先蓋上一層很硬、磨不動的膜。' },
    { op: 'lithoA', name: '微影（主動區）', why: '光阻蓋住要放電晶體的地方，露出來的地方等一下挖溝。', hint: '要挖溝，得先決定哪裡挖、哪裡不挖。' },
    { op: 'etchT', name: '蝕刻溝槽', why: '沒有光阻的地方被一路往下吃：氮化矽、氧化層，再挖進矽。', hint: '圖案已經畫好了，沒有光阻保護的地方可以動手挖了。' },
    { op: 'strip', name: '去光阻', why: '光阻是有機材料，只當一次遮罩，用完就要去掉，才能進下一台高溫機台。', hint: '粉紅色那層已經用完，留著進高溫機台會燒掉。' },
    { op: 'oxd', name: '填溝', why: '氧化層不導電。填滿溝槽後，左右電晶體的電就跑不過去。', hint: '溝挖好了，要填進不導電的材料。' },
    { op: 'cmp', name: '磨平', why: '多餘的氧化層被磨掉，磨到氮化矽停下，只有溝裡留著氧化層。', hint: '氧化層填得太多、表面也不平。' },
    { op: 'nstrip', name: '去氮化矽', why: '氮化矽的任務結束了。拿掉之後，主動區準備好放電晶體。', hint: '硬的那層擋板已經用完了。' },

    { op: 'clean', name: '閘極前清洗', why: '舊的墊氧化層和微粒一起洗掉，露出乾淨的矽。下一層是整顆電晶體最怕髒的一層。', hint: '接下來那層只有幾奈米厚，表面一點髒都不行，舊的薄氧化層也不能留。' },
    { op: 'gox', name: '閘極氧化層', why: '閘極靠這層薄氧化層隔著矽控制電流。越薄越乾淨，控制得越好，所以獨立用一管。', hint: '閘極和矽之間要隔一層極薄的絕緣層，而且不能和別的製程共用爐管。' },
    { op: 'poly', name: '多晶矽', why: '多晶矽會導電，就是閘極本身。先蓋滿整片，再刻出形狀。', hint: '絕緣層有了，上面要蓋會導電的閘極材料。' },
    { op: 'lithoG', name: '微影（閘極）', why: '閘極的寬度決定電晶體多快，是整片最細的線，所以要用等級 2 以上的微影機。', hint: '只有中間一小條要留下來，注意光罩別拿錯。', lv: 2 },
    { op: 'etchG', name: '蝕刻閘極', why: '沒有光阻的多晶矽被吃掉，碰到薄氧化層就停。和挖溝用同一種機台，但配方不同。', hint: '要吃掉多晶矽，但要停在薄氧化層上。挖溝的配方會停不住。' },
    { op: 'strip', name: '去光阻', why: '閘極完成：中間一條多晶矽，底下隔著薄氧化層。', hint: '和上次一樣，粉紅色那層用完了。' }
  ];
  const LEVELS = [
    { name: '隔離', from: 0, to: 9, ship: 8, bonus: 450,
      goal: '在電晶體之間挖溝、填進絕緣材料，讓電不會亂跑。',
      cards: ['strip', 'oxd', 'lithoA', 'clean', 'cmp', 'nit', 'etchT', 'nstrip', 'ox'] },
    { name: '閘極', from: 9, to: 15, ship: 10, bonus: 600,
      goal: '做出控制電流的開關：一條多晶矽，底下隔著極薄的氧化層。',
      cards: ['poly', 'etchT', 'gox', 'strip', 'lithoA', 'etchG', 'clean', 'ox', 'lithoG', 'etchO', 'nit'] }
  ];

  function waferAt(step) {
    const w = blank();
    for (let i = 0; i < step; i++) OPS[ROUTE[i].op].run(w);
    return w;
  }

  // ---- 選錯時的說明：依晶圓當下的樣子判斷，由重要到次要 ----
  const HOT = ['ox', 'gox', 'nit', 'oxd', 'poly'];
  function explain(op, w, want, step, changed) {
    const pr = has(w, 'pr'), poly = has(w, 'poly'), nit = has(w, 'nit');
    const trench = w.cols[0][0][1] < SI - 5;
    if (pr && HOT.includes(op)) return '光阻還在晶圓上就進高溫機台，會被燒掉，冒出的氣體還會弄髒整台機台。';
    if (pr && op.startsWith('litho')) return '光阻已經在上面了，再塗一層只會讓圖案糊掉。';
    if (pr && op === 'cmp') return '光阻是軟的，一磨就糊掉，還會塞住研磨墊。';
    if (pr && op === 'clean') return changed ? '清洗液去不掉光阻，反而把旁邊露出來的薄氧化層洗掉了。要用「去光阻」。' : '這種清洗用來去除微粒，去不掉整層光阻。如果光阻用完了，要用「去光阻」。';
    if (pr && op === 'nstrip') return !changed ? '氮化矽被光阻蓋住，藥液碰不到，而且現在還需要它。' : '熱磷酸會破壞光阻，露出來的氮化矽也會整層溶掉，等於沒有照圖案刻。';
    if (pr && op === 'strip') return '圖案才剛做好，還沒用到就把光阻去掉了，微影等於白做。';
    if (op === 'strip') return '現在晶圓上沒有光阻可以去。';
    if (['ox', 'gox', 'nit', 'poly'].includes(op) && w.dirty && !poly)
      return '表面還有微粒和殘留物。沒清洗就進爐管，髒污會烤進膜裡，連爐管都要停機清潔。';
    if (op === 'etchO') return changed
      ? '這台專門吃氧化層。露在表面的氧化層都被吃掉了，這不是現在該拿掉的東西。'
      : (want === 'etchG' || poly) ? '這台用的氣體專門吃氧化層，幾乎吃不動多晶矽。蝕刻機要看吃的是什麼材料，不能混用。'
      : '這台專門吃氧化層，現在露在表面的不是氧化層，吃不動。';
    if (op === 'etchG' && !changed) return poly || want === 'strip' ? '露出來的多晶矽已經吃完了，底下的氧化層會擋住，再蝕刻也沒有進展。'
      : '這個配方專門吃多晶矽，碰到氧化層或氮化矽就慢下來。現在沒有東西讓它吃。';
    if ((op === 'etchT' || op === 'etchG') && !pr) return '沒有光阻保護，整片都被吃掉，圖案也不見了。蝕刻前一定要先有遮罩。';
    if (op === 'etchT' && want === 'strip' && !poly) return '溝已經夠深了，再挖一次會太深，後面填不滿。';
    if (op === 'etchT') return '溝槽配方不會停：吃穿多晶矽和薄氧化層，直接挖進矽裡。機台是對的，但配方拿錯了。';
    if (op === 'etchG') return '這個配方不是用來挖溝的，深度和形狀都不對。';
    if (step < 9 && op === 'poly') return '電晶體之間還沒隔開，現在蓋閘極材料太早。';
    if (step < 9 && op === 'gox') return changed ? '閘極專用爐管要留給最怕髒的那一層。拿來做別的氧化，會增加污染風險，也長得太薄。' : '表面已經蓋住了，氧化長不出有用的東西。';
    if (want === 'lithoA' && op === 'lithoG') return '光罩拿錯了。現在要決定的是哪裡放電晶體、哪裡挖溝，還沒輪到閘極。';
    if (op === 'lithoA' && poly) return '光罩拿錯了。主動區光罩會讓多晶矽蓋滿整個電晶體，而不是中間一小條。';
    if (op.startsWith('litho')) return want === 'oxd'
      ? '溝已經挖好了，現在不需要再畫圖案。'
      : '還沒有要刻的膜，現在畫圖案太早。而且光阻留在上面，就進不了高溫機台。';
    if (op === 'cmp') return nit
      ? '現在表面沒有多出來的氧化層，沒東西可以磨。'
      : '沒有氮化矽當停止層，磨下去停不住，把矽也磨掉了。';
    if (op === 'nstrip') return !nit ? '現在晶圓上沒有氮化矽。'
      : exposed(w, m => m === 'nit') ? '氮化矽還沒用到就去掉了，等一下磨平時就沒有東西擋。'
      : '氮化矽還被氧化層蓋著，藥液碰不到。';
    if (op === 'clean') return exposed(w, m => m === 'gox') ? '清洗液把剛長好的閘極氧化層也洗掉了。這層長好後要盡快蓋上多晶矽。'
      : w.cols.some(c => top(c) === 'ox' && c[c.length - 1][1] <= 4) ? '清洗液會溶掉很薄的氧化層，剛長好的墊子被洗掉了。'
      : '多洗一次沒有壞處，但也沒有進展，只是多花時間。';
    if (op === 'ox' && want === 'oxd') return '真實流程在填溝前確實會先長一層很薄的氧化層，修復溝壁。遊戲省略了這步，但光靠它填不滿溝。';
    if (op === 'ox' && want === 'gox') return '一般氧化爐管長得太厚，也不夠乾淨。閘極隔著這麼厚的氧化層，控制不了電流。';
    if (op === 'gox' || op === 'ox') return poly ? '現在進爐，會把多晶矽的表面也氧化掉。' : '表面已經蓋住了，氧化長不出有用的東西。';
    if (op === 'nit' && want === 'ox') return '氮化矽直接壓在矽上，應力會讓矽產生缺陷。中間需要一層緩衝。';
    if (op === 'nit') return nit ? '已經有一層氮化矽了，再蓋一層只會讓溝更難挖、更難填。' : '這一段不需要磨平，用不到氮化矽當停止層。';
    if (op === 'poly') return poly ? '已經有一層多晶矽了，再蓋一層會太厚。' : '底下沒有薄氧化層，多晶矽直接碰到矽，閘極和矽就短路了。';
    if (op === 'oxd') return trench ? '溝已經填過了，再蓋一層只會更難磨平。' : '還沒有挖溝，氧化層只是平平蓋在上面，隔不開任何東西。';
    return '現在還不是做這一步的時候。';
  }

  // 在第 step 步選了 op。回傳做完的晶圓、對不對、說明；spoiled 表示這片壞了要重來。
  function attempt(step, op) {
    const before = waferAt(step), want = ROUTE[step].op, after = clone(before);
    OPS[op].run(after);
    if (op === want) return { ok: true, spoiled: false, wafer: after, text: ROUTE[step].why };
    const dirtyFurnace = before.dirty && ['ox', 'gox', 'nit', 'poly'].includes(op);
    return { ok: false, spoiled: dirtyFurnace || !sameCols(before, after), wafer: after, text: explain(op, before, want, step, !sameCols(before, after)) };
  }

  const api = { W, MATERIALS, OPS, ROUTE, LEVELS, waferAt, attempt, height, has };
  if (typeof module !== 'undefined') module.exports = api; else root.Process = api;
})(this);
