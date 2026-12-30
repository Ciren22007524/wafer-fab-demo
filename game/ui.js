// 畫面與操作。遊戲規則在 process.js、factory.js。
{
  const P = Process, F = Factory, D = Draw, SAVE = 'kiln-fab-v1';
  const $ = id => document.getElementById(id);
  const color = op => (F.TYPES[P.OPS[op].tool] || { color: '#8a94ad' }).color;
  const toolName = op => P.OPS[op].tool ? F.TYPES[P.OPS[op].tool].name : '介電層蝕刻機';

  let S, tab = 'trial', speed = 1, paused = false;
  let fail = null, line = '', peek = null;             // 試做畫面
  let tool = { k: 'select' }, sel = null, ghost = null, cur = null, lastDir = 0, drag = null;   // 量產畫面

  const pack = () => ({ S, tab, speed });
  function save() { try { localStorage.setItem(SAVE, JSON.stringify(pack())); } catch { /* 私密模式存不了，照玩 */ } }
  function load() { try { return JSON.parse(localStorage.getItem(SAVE)); } catch { return null; } }

  // ================= 試做 =================
  const quiz = () => S.quiz;
  const pos = () => quiz() ? S.quiz.i : S.step;
  const levelOf = i => P.LEVELS.findIndex(L => i < L.to);
  const trialDone = () => !quiz() && S.step >= P.LEVELS[S.level].to;

  function intro() {
    if (quiz()) return '這次不給提示。從空白晶圓開始，把整套流程默一遍。';
    if (trialDone()) return '做成了！這套流程已經記下來，去量產那邊蓋產線吧。';
    if (S.step === 0) return '夜裡一道雷，你們整間廠落在我這窯鎮。聽說能做「會算數的瓷片」？先做一片給我看，第一步要做什麼？';
    if (S.step === 9) return '溝填好了，地基有了。接下來做那個能開能關的「閘」吧。';
    return '下一步要做什麼？';
  }

  function choose(op) {
    const i = pos(), r = P.attempt(i, op);
    peek = null;
    if (r.ok) {
      fail = null; line = '對了。' + r.text;
      if (quiz()) {
        if (++S.quiz.i >= S.quiz.to) { const e = S.quiz.err, n = S.quiz.to; S.quiz = null; line = ''; renderTrial(); return quizEnd(e, n); }
      } else if (++S.step >= P.LEVELS[S.level].to) {
        S.learned = S.step; S.shipped = 0; renderTrial(); save(); return trialEnd();
      }
    } else {
      if (quiz()) S.quiz.err++; else S.err++;
      line = r.text; fail = r.spoiled ? r : null;
    }
    renderTrial(); save();
    // 手機上製程卡在下方，選完要捲回去才看得到剖面和說明
    if ($('speech').getBoundingClientRect().top < 0) document.querySelector('.scene').scrollIntoView();
  }

  function drawWafer() {
    const box = $('wafer'), w = box.clientWidth; if (!w) return;
    const wafer = peek != null ? P.waferAt(peek + 1) : fail ? fail.wafer : P.waferAt(pos());
    box.className = 'wafer' + (fail && peek == null ? ' bad' : '');
    box.innerHTML = D.section(wafer, w, w < 500 ? 210 : 300, true);
  }

  function renderTrial() {
    const i = pos(), L = P.LEVELS[quiz() ? Math.min(levelOf(i), 1) : S.level], done = trialDone();
    $('trial-title').textContent = quiz() ? '默寫流程' : `第${'一二'[S.level]}關：${L.name}`;
    $('trial-goal').textContent = quiz() ? `錯 ${S.quiz.err} 次` : L.goal;
    $('speech').textContent = line || intro();
    drawWafer();
    const say = peek != null ? `<p>這是做完「${P.ROUTE[peek].name}」的樣子。</p><button type="button" data-a="back">回到現在</button>`
      : fail ? '<button type="button" class="go" data-a="redo">這片報廢，換一片重做這步</button>'
      : done ? '<button type="button" class="go" data-a="fab">去量產</button><button type="button" data-a="quiz">不看提示默寫一次</button>'
      : quiz() ? `<p>第 ${i + 1} 步，共 ${S.quiz.to} 步</p><button type="button" data-a="endquiz">結束默寫</button>`
      : `<p>第 ${i - L.from + 1} 步，共 ${L.to - L.from} 步。選一張製程卡：</p><button type="button" data-a="hint">給我提示</button>`;
    $('act').innerHTML = say;
    const ops = quiz() ? Object.keys(P.OPS).filter(o => P.LEVELS.some(l => l.from < S.quiz.to && l.cards.includes(o))) : L.cards;
    $('cards').hidden = done;
    $('cards').innerHTML = ops.map(o => `<button type="button" data-op="${o}" style="--c:${color(o)}" ${fail || peek != null ? 'disabled' : ''}>
      <b>${P.OPS[o].name}</b><small>${P.OPS[o].note}</small><small>機台：${toolName(o)}</small></button>`).join('');
    const end = quiz() ? S.quiz.to : L.to;
    $('steps').innerHTML = P.ROUTE.slice(0, end).map((r, n) => n < i
      ? `<li><button type="button" data-peek="${n}" class="${peek === n ? 'now' : ''}" style="--c:${color(r.op)}"><span class="n">${n + 1}</span><span>${r.name}</span></button></li>`
      : `<li><button type="button" disabled class="${n === i ? 'now' : ''}"><span class="n">${n + 1}</span><span>？</span></button></li>`).join('');
  }

  $('cards').addEventListener('click', e => { const b = e.target.closest('[data-op]'); if (b) choose(b.dataset.op); });
  $('steps').addEventListener('click', e => { const b = e.target.closest('[data-peek]'); if (b) { peek = +b.dataset.peek; line = P.ROUTE[peek].why; renderTrial(); } });
  $('act').addEventListener('click', e => {
    const a = e.target.closest('button')?.dataset.a;
    if (a === 'redo') { fail = null; line = '換了一片，前面的步驟都做好了。這一步要選什麼？'; }
    if (a === 'back') { peek = null; line = ''; }
    if (a === 'hint') line = P.ROUTE[pos()].hint;
    if (a === 'quiz') startQuiz();
    if (a === 'endquiz') { S.quiz = null; fail = null; line = ''; }
    if (a === 'fab') return show('fab');
    if (a) renderTrial();
  });
  function startQuiz() { S.quiz = { i: 0, err: 0, to: S.learned }; fail = null; peek = null; line = ''; show('trial'); }

  // ================= 量產 =================
  const cv = $('map'), ctx = cv.getContext('2d');
  let s = 40;
  function fit() {
    const w = cv.clientWidth; if (!w) return;
    const r = devicePixelRatio || 1; s = w / F.COLS;
    cv.width = Math.round(w * r); cv.height = Math.round(s * F.ROWS * r); cv.style.height = s * F.ROWS + 'px';
    ctx.setTransform(r, 0, 0, r, 0, 0);
  }
  const toast = t => { $('toast').textContent = t; };
  const TIP = {
    select: '點機台、輸送帶上的批次或下方的製程步驟，可以看詳細內容。',
    belt: '按住拖曳來鋪輸送帶，方向跟著拖曳走。點一下現有的輸送帶可以轉向。',
    erase: '點或拖過要拆掉的輸送帶。上面的批次會退回投料口。'
  };

  const available = () => Object.keys(F.TYPES).filter(t => !F.TYPES[t].from || S.learned > F.TYPES[t].from);
  function renderTools() {
    const basic = [['select', '選取'], ['belt', '鋪輸送帶'], ['erase', '拆輸送帶']];
    $('tools').innerHTML = basic.map(([k, n]) => `<button type="button" data-k="${k}" aria-pressed="${tool.k === k}">${n}</button>`).join('')
      + available().map(t => `<button type="button" data-t="${t}" aria-pressed="${tool.type === t}"><canvas width="88" height="88"></canvas><span>${F.TYPES[t].name}<small>${F.TYPES[t].cost} 貫</small></span></button>`).join('');
    document.querySelectorAll('#tools [data-t] canvas').forEach((c, i) => D.machine(c.getContext('2d'), available()[i], 0, 0, 44));
  }
  function setTool(t) {
    tool = t; ghost = null; cv.style.touchAction = t.k === 'belt' || t.k === 'erase' ? 'none' : 'pan-x pan-y';
    renderTools();
    toast(t.k === 'build' ? F.TYPES[t.type].about + '（放在輸送帶旁邊，會自動取放）' : t.k === 'move' ? '點選新的位置。' : TIP[t.k]);
  }
  $('tools').addEventListener('click', e => {
    const b = e.target.closest('button'); if (!b) return;
    setTool(b.dataset.t ? (tool.type === b.dataset.t ? { k: 'select' } : { k: 'build', type: b.dataset.t }) : { k: b.dataset.k });
  });

  const cell = e => { const r = cv.getBoundingClientRect(); return [Math.floor((e.clientX - r.left) / s), Math.floor((e.clientY - r.top) / s)]; };
  const corner = ([x, y]) => [Math.max(0, Math.min(F.COLS - 2, x)), Math.max(0, Math.min(F.ROWS - 2, y))];
  const selected = () => sel?.m ? S.machines.find(m => m.id === sel.m) : null;

  function hover(c) {
    if (tool.k === 'build' || tool.k === 'move') {
      const [x, y] = corner(c), m = selected();
      if (tool.k === 'move' && !m) return;
      ghost = { x, y, type: tool.type || m.type, ok: F.canPlace(S, x, y, tool.k === 'move' ? m.id : null) };
    } else ghost = { x: c[0], y: c[1] };
  }
  function act(c) {
    const [x, y] = c;
    if (tool.k === 'build') {
      const r = F.build(S, tool.type, ...corner(c));
      if (r.error) return toast(r.error);
      sel = { m: r.machine.id };
      const missing = !F.touching(S, r.machine).length;
      const again = tool.type; setTool({ k: 'select' });
      toast(missing ? `${F.TYPES[again].name}蓋好了，但旁邊沒有輸送帶，收不到晶圓。` : `${F.TYPES[again].name}蓋好了。`);
    } else if (tool.k === 'move') {
      const m = selected();
      if (m && !F.move(S, m, ...corner(c))) return toast('這裡放不下，機台需要 2×2 的空地。');
      setTool({ k: 'select' });
    } else if (tool.k === 'erase') F.eraseBelt(S, x, y);
    else if (tool.k === 'belt') {
      const b = S.belts[F.key(x, y)];
      if (!F.setBelt(S, x, y, b ? (b.d + 1) % 4 : lastDir)) toast('這裡有建築，不能鋪輸送帶。');
    } else {
      const m = F.machineAt(S, x, y), b = S.belts[F.key(x, y)];
      sel = m ? { m: m.id } : b?.lot ? { lot: b.lot.id } : null;
    }
    renderInfo(); save();
  }
  cv.addEventListener('pointerdown', e => {
    if (e.button) return;
    const c = cell(e); cur = null;
    if (tool.k === 'belt' || tool.k === 'erase') { drag = { c, moved: false }; cv.setPointerCapture(e.pointerId); if (tool.k === 'erase') act(c); }
  });
  cv.addEventListener('pointermove', e => {
    const c = cell(e); if (e.pointerType === 'mouse' || drag) hover(c);
    if (!drag) return;
    // 手移動太快會跳格，一格一格補上
    while (drag.c[0] !== c[0] || drag.c[1] !== c[1]) {
      const dx = c[0] - drag.c[0], dy = c[1] - drag.c[1];
      const d = Math.abs(dx) >= Math.abs(dy) ? (dx > 0 ? 0 : 2) : (dy > 0 ? 1 : 3), n = [drag.c[0] + F.DIRS[d][0], drag.c[1] + F.DIRS[d][1]];
      if (tool.k === 'belt') { if (!drag.moved) F.setBelt(S, ...drag.c, d); else if (S.belts[F.key(...drag.c)]) F.setBelt(S, ...drag.c, d); F.setBelt(S, ...n, d); lastDir = d; }
      else F.eraseBelt(S, ...n);
      drag.c = n; drag.moved = true;
    }
  });
  const drop = e => { if (drag && !drag.moved && tool.k === 'belt' && e.type === 'pointerup') act(drag.c); if (drag) save(); drag = null; };
  cv.addEventListener('pointerup', drop); cv.addEventListener('pointercancel', drop);
  cv.addEventListener('click', e => { if (tool.k !== 'belt' && tool.k !== 'erase') act(cell(e)); });
  cv.addEventListener('pointerleave', () => { if (!drag) ghost = null; });
  cv.addEventListener('keydown', e => {
    const d = { ArrowRight: 0, ArrowDown: 1, ArrowLeft: 2, ArrowUp: 3 }[e.key];
    if (d != null) {
      e.preventDefault(); cur = cur || [3, 3];
      cur = [Math.max(0, Math.min(F.COLS - 1, cur[0] + F.DIRS[d][0])), Math.max(0, Math.min(F.ROWS - 1, cur[1] + F.DIRS[d][1]))]; lastDir = d; hover(cur);
    } else if ((e.key === 'Enter' || e.key === ' ') && cur) { e.preventDefault(); act(cur); }
  });
  addEventListener('keydown', e => { if (e.key === 'Escape' && !$('dlg').open && tab === 'fab') setTool({ k: 'select' }); });

  const STATUS = { run: '加工中', idle: '閒置，沒有晶圓可做', wait: '等湊滿一爐', block: '做完了，但輸送帶沒有空位', cut: '旁邊沒有輸送帶', down: '換用途後驗證中' };
  const findLot = id => F.lots(S).find(l => l.id === id);

  function miniWafer(step) { return `<div class="wafer">${D.section(P.waferAt(step), Math.max(240, $('info').clientWidth - 30), 130, false)}</div>`; }
  function renderInfo() {
    const m = selected(), lot = sel?.lot ? findLot(sel.lot) : null, box = $('info');
    if (m) {
      const T = F.TYPES[m.type], steps = P.ROUTE.slice(0, S.learned).map((r, i) => [r, i]).filter(([r]) => F.toolOf(r) === m.type);
      const opts = (o, v) => Object.entries(o).map(([k, n]) => `<option value="${k}" ${String(v) === k ? 'selected' : ''}>${n}</option>`).join('');
      box.innerHTML = `<h3>${T.name}　等級 ${m.lv}</h3><p id="m-live"></p><p class="fine" style="margin:0">${T.about}</p>
        <p>負責：${steps.map(([r, i]) => `${i + 1} ${r.name}${(r.lv || 1) > m.lv ? '<span class="warn">（要等級 2）</span>' : ''}`).join('、') || '目前流程用不到'}</p>
        ${T.batch > 1 ? `<label for="m-wait">湊滿幾批才開爐<select id="m-wait">${opts({ 1: '1 批', 2: '2 批', 3: '3 批', 4: '4 批' }, m.wait)}</select></label>` : ''}
        ${steps.length > 1 ? `<label for="m-pol">派工<select id="m-pol">${opts(F.POLICIES, m.policy)}</select></label>` : ''}
        <div class="row">${m.lv < 3 ? `<button type="button" data-m="up">升級 ${F.upgradeCost(m)} 貫</button>` : ''}
        ${T.to && available().includes(T.to) ? `<button type="button" data-m="conv">改成${F.TYPES[T.to].name}（${F.CONVERT.cost} 貫，停 ${F.CONVERT.time} 秒）</button>` : ''}
        <button type="button" data-m="move">搬移</button><button type="button" data-m="sell">賣掉，退 ${m.spent} 貫</button></div>`;
    } else if (lot) {
      const st = F.stepOf(S, lot);
      box.innerHTML = `<h3>第 ${lot.id} 批</h3>${miniWafer(lot.step)}<p>${st ? `下一站：${lot.step + 1} ${st.name}，要去${F.TYPES[F.toolOf(st)].name}。` : '全部做完，等出貨。'}</p>`;
    } else if (sel?.step != null) {
      const r = P.ROUTE[sel.step];
      box.innerHTML = `<h3>${sel.step + 1} ${r.name}</h3>${miniWafer(sel.step + 1)}<p>${r.why}</p><p>機台：${toolName(r.op)}${r.lv ? '，等級 2 以上' : ''}</p>`;
    } else box.innerHTML = '<h3>產線狀況</h3><div id="diag"></div>';
    live();
  }
  $('info').addEventListener('click', e => {
    const a = e.target.closest('[data-m]')?.dataset.m, m = selected(); if (!a || !m) return;
    if (a === 'up' && !F.upgrade(S, m)) toast('錢不夠升級。');
    if (a === 'conv') toast(F.convert(S, m) ? '換管清潔，跑測試片驗證合格才能復工。' : '錢不夠換用途。');
    if (a === 'sell') { F.sell(S, m); sel = null; toast('已全額退款，裡面的批次退回投料口。'); }
    if (a === 'move') return setTool({ k: 'move' });
    renderInfo(); save();
  });
  $('info').addEventListener('change', e => {
    const m = selected(); if (!m) return;
    if (e.target.id === 'm-wait') m.wait = +e.target.value;
    if (e.target.id === 'm-pol') m.policy = e.target.value;
    save();
  });

  function renderFlow() {
    $('flow').innerHTML = P.ROUTE.slice(0, S.learned).map((r, i) =>
      `<li><button type="button" data-step="${i}" style="--c:${color(r.op)}"><span class="n">${i + 1}</span><span>${r.name}</span><b></b><span class="bar2"></span></button></li>`).join('');
  }
  $('flow').addEventListener('click', e => { const b = e.target.closest('[data-step]'); if (b) { sel = { step: +b.dataset.step }; renderInfo(); } });

  function diagnose() {
    const miss = F.missing(S);
    if (miss.length) {
      const names = [...new Set(miss.map(x => x.low ? `${F.TYPES[F.toolOf(x.step)].name}要升到等級 2（給「${x.step.name}」用）` : F.TYPES[F.toolOf(x.step)].name))];
      return `<p class="warn">還缺：</p><p>${names.join('、')}</p>`;
    }
    const busy = S.machines.filter(m => m.util > .8).sort((a, b) => b.util - a.util)[0];
    const c = F.counts(S), n = Math.max(...c.slice(0, S.learned)), i = c.indexOf(n);
    if (busy) return `<p>最忙的是<b>${F.TYPES[busy.type].name}</b>，使用率 ${Math.round(busy.util * 100)}%。整條線的速度由它決定，可以升級或多蓋一台。</p>`;
    if (n >= 4) return `<p>「${P.ROUTE[i].name}」前面排了 ${n} 批。</p>`;
    return '<p>沒有明顯瓶頸。提高在製品上限，產出可能還會增加。</p>';
  }
  function live() {            // 每秒更新幾次的數字
    const L = P.LEVELS[S.level], made = S.learned === L.to;
    $('stats').textContent = `${S.money} 貫　累計出貨 ${S.total} 批`;
    if (tab !== 'fab') return;
    const ct = S.cts.length ? Math.round(S.cts.reduce((a, b) => a + b, 0) / S.cts.length) : null;
    $('kpi').textContent = `在製品 ${F.lots(S).length} 批　每分鐘出貨 ${S.ships.length} 批　平均每批花 ${ct == null ? '—' : ct + ' 秒'}`;
    const g = !made ? `<p>第二關的新流程還沒試做。產線目前照第一關的流程跑。</p>`
      : S.won[S.level] ? `<b>已達標</b><p>共出貨 ${S.shipped} 批，可以繼續改善產線。${S.level ? '' : '按上方「試做」就能開始第二關。'}</p>`
      : `<p>交貨目標：做完「${L.name}」的晶圓</p><b>${S.shipped} / ${L.ship} 批</b><progress max="${L.ship}" value="${S.shipped}"></progress>`;
    if ($('goal').dataset.h !== g) { $('goal').innerHTML = g; $('goal').dataset.h = g; }
    const c = F.counts(S), mx = Math.max(4, ...c);
    [...$('flow').children].forEach((li, i) => { li.querySelector('b').textContent = c[i] ? c[i] + ' 批' : ''; li.querySelector('.bar2').style.transform = `scaleX(${c[i] / mx})`; });
    if ($('diag')) $('diag').innerHTML = diagnose();
    const m = selected();
    if (m && $('m-live')) $('m-live').textContent = `${STATUS[F.status(S, m)]}　排隊 ${m.queue.length} 批　使用率 ${Math.round(m.util * 100)}%`;
  }

  function renderSpeeds() {
    $('speeds').innerHTML = [[0, '暫停'], [1, '1×'], [2, '2×'], [4, '4×']].map(([v, n]) => `<button type="button" data-v="${v}" aria-pressed="${paused ? v === 0 : v === speed}">${n}</button>`).join('');
  }
  $('speeds').addEventListener('click', e => { const v = e.target.closest('button')?.dataset.v; if (v == null) return; paused = v === '0'; if (!paused) speed = +v; renderSpeeds(); });
  $('wip').addEventListener('input', e => { S.wip = +e.target.value; $('wipv').textContent = S.wip; save(); });

  // ================= 對話框 =================
  function dialog(html, on = {}) {
    $('dlg-body').innerHTML = html;
    $('dlg-body').onclick = e => { const b = e.target.closest('button'); if (!b) return; $('dlg').close(); on[b.dataset.d]?.(); };
    if (!$('dlg').open) $('dlg').showModal();
  }
  const btn = (d, t, go) => `<button type="button" data-d="${d}" class="${go ? 'go' : ''}">${t}</button>`;
  const trialEnd = () => dialog(`<h2>${P.LEVELS[S.level].name}試做成功</h2><p>${S.level ? '產線要再加上閘極的 6 步。你需要多晶矽沉積爐和閘極氧化爐管，微影機也要有一台升到等級 2。' : '這 9 步已經存成製程流程。現在擺機台，讓產線照這個順序自己跑。'}</p>
    <ul>${S.level ? '<li>微影、蝕刻、清洗都會被兩段流程共用，注意排隊。</li><li>閘極氧化不能用一般氧化爐管代替。</li>' : '<li>機台放在輸送帶旁邊，會自動拿走它能做的批次。</li><li>同一台清洗台會用到 3 次，所以輸送帶要能繞回來。</li><li>爐管慢，但一次能做 4 批。</li>'}</ul><div class="row">${btn('go', '去蓋產線', 1)}</div>`, { go: () => show('fab') });
  const quizEnd = (e, n) => dialog(`<h2>${e ? `錯了 ${e} 次` : '全對'}</h2><p>${e ? '每次選錯的原因，可以在流程清單點開那一步再看一次。' : `${n} 步全部記住了。`}</p><div class="row">${btn('again', '再默一次')}${btn('ok', '好', 1)}</div>`, { again: startQuiz, ok: () => renderTrial() });
  function winEnd() {
    if (S.level === 0) dialog(`<h2>第一批貨交出去了</h2><p>窯主收下 ${S.shipped} 批隔離好的晶圓，多給了 ${P.LEVELS[0].bonus} 貫。下一關要在上面做出閘極。</p><div class="row">${btn('next', '開始第二關', 1)}${btn('stay', '先留在產線')}</div>`,
      { next: nextLevel, stay: () => { sel = null; renderInfo(); } });
    else dialog(`<h2>閘極量產完成</h2><p>你走完了 15 步，微影和蝕刻各繞回來做了兩次。真實晶圓廠也是這樣，只是要繞幾十次。</p><p>接下來的源汲極、接觸窗和金屬線還沒做進遊戲。現在可以默寫一次，看記住多少。</p><div class="row">${btn('quiz', '默寫 15 步', 1)}${btn('stay', '繼續改善產線')}</div>`, { quiz: startQuiz });
  }
  function nextLevel() { S.level = 1; S.step = 9; S.err = 0; fail = null; peek = null; line = ''; show('trial'); }
  $('help').addEventListener('click', () => dialog(`<h2>怎麼玩</h2><ul>
    <li><b>試做</b>：選下一張製程卡，看晶圓剖面怎麼變。做錯會看到後果，換一片就能重來。</li>
    <li><b>量產</b>：鋪輸送帶、擺機台。盒子上的數字是下一步的編號，顏色對應機台。</li>
    <li>機台是專用的：種類決定能做哪幾步，等級決定多快、多細。</li>
    <li>投入太多批不會更快，只會讓每批等更久。</li></ul>
    <p class="fine">製程順序與選錯的後果依教科書原理簡化。加工秒數、價格、等級與在製品數量是遊戲設定，不是真實數據。進度存在這個瀏覽器。</p>
    <div class="row">${btn('ok', '知道了', 1)}${btn('reset', '全部重來')}</div>`,
    { reset: () => dialog(`<h2>要全部重來嗎？</h2><p>目前的產線和進度會清掉，不能復原。</p><div class="row">${btn('no', '先不要', 1)}${btn('yes', '清掉重來')}</div>`, { yes: () => begin(null) }) }));

  // ================= 切換與主迴圈 =================
  function show(t) {
    if (t === 'fab' && !S.learned) t = 'trial';
    tab = t; $('trial').hidden = t !== 'trial'; $('fab').hidden = t !== 'fab';
    $('tab-fab').disabled = !S.learned; $('tab-fab').title = S.learned ? '' : '先完成第一關試做';
    for (const k of ['trial', 'fab']) { if (k === t) $('tab-' + k).setAttribute('aria-current', 'page'); else $('tab-' + k).removeAttribute('aria-current'); }
    if (t === 'trial') renderTrial();
    else { fit(); renderSpeeds(); $('wip').value = S.wip; $('wipv').textContent = S.wip; renderFlow(); setTool({ k: 'select' }); sel = null; renderInfo(); }
    live(); save(); scrollTo(0, 0);
  }
  $('tab-trial').addEventListener('click', () => { if (S.level === 0 && S.won[0]) nextLevel(); else show('trial'); });
  $('tab-fab').addEventListener('click', () => show('fab'));

  function begin(d) {
    S = d?.S?.v === 1 ? d.S : F.create();
    speed = d?.speed || 1; paused = false; fail = null; peek = null; line = ''; sel = null;
    show(d?.tab || 'trial');
  }
  const sizer = new ResizeObserver(() => { if (!S) return; if (tab === 'trial') drawWafer(); else fit(); });
  sizer.observe($('wafer')); sizer.observe($('mapbox'));

  let last = 0, acc = 0, beat = 0, saved = 0;
  function frame(ms) {
    const now = ms / 1000, dt = Math.min(.1, now - last); last = now;
    if (S && tab === 'fab') {
      if (!paused && !$('dlg').open) {
        const before = S.won[S.level]; acc += dt * speed;
        while (acc >= F.DT) { F.tick(S); acc -= F.DT; }
        if (!before && S.won[S.level]) { save(); live(); winEnd(); }
      }
      D.map(ctx, S, s, paused ? 0 : now, { sel: sel?.m, ghost });
      if (now - beat > .25) { beat = now; live(); }
      if (now - saved > 5) { saved = now; save(); }
    }
    requestAnimationFrame(frame);
  }
  $('town').innerHTML = D.town();
  const start = d => { begin(d?.S ? d : load()); requestAnimationFrame(frame); };
  const hot = window.claude?.hot;
  hot?.snapshot?.(() => pack());
  if (hot?.ready) hot.ready(start); else start(hot?.data);
}
