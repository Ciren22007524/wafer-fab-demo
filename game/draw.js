// 畫圖：晶圓剖面（SVG）、窯鎮場景（SVG）、機台與工廠地圖（canvas）。
(function (root) {
  const P = root.Process, F = root.Factory;

  // ---- 晶圓剖面 ----
  function section(w, width, H, labels) {
    const LW = labels ? 104 : 0, sx = (width - LW) / P.W, lo = 6, hi = 86, sy = H / (hi - lo);
    const Y = v => H - (v - lo) * sy;
    let out = '', spots = {};
    for (let x = 0; x < P.W;) {
      let e = x + 1; const sig = JSON.stringify(w.cols[x]);
      while (e < P.W && JSON.stringify(w.cols[e]) === sig) e++;
      let y = 0;
      for (const [m, t] of w.cols[x]) {
        const X = (x * sx).toFixed(2), wd = ((e - x) * sx + 0.4).toFixed(2), y1 = Y(y + t);
        out += `<rect x="${X}" y="${y1.toFixed(2)}" width="${wd}" height="${(t * sy + 0.4).toFixed(2)}" fill="${P.MATERIALS[m].color}"/>`;
        // 標籤指向最靠右、夠大的一塊
        const area = (e - x) * Math.min(t, 8), s = spots[m];
        if (!s || area >= s.area * 0.5 && e > s.e || area > s.area * 2) spots[m] = { area, e, x: (Math.min(e, P.W) - Math.min(4, (e - x) / 2)) * sx, y: Y(y + t / 2) };
        y += t;
      }
      out += `<rect x="${(x * sx).toFixed(2)}" y="${Y(y).toFixed(2)}" width="${((e - x) * sx + 0.4).toFixed(2)}" height="1.5" fill="#fff" opacity=".45"/>`;
      x = e;
    }
    if (w.dirty) for (let i = 0; i < 16; i++) {
      const x = (i * 37 + 11) % P.W;
      out += `<circle cx="${x * sx}" cy="${Y(P.height(w.cols[x])) - 2.5}" r="${2 + i % 2}" fill="#3b2a22"/>`;
    }
    if (labels) {
      const L = Object.entries(spots).map(([m, s]) => ({ m, ...s, ly: s.y })).sort((a, b) => a.y - b.y);
      L.forEach((l, i) => { l.ly = Math.max(l.ly, i ? L[i - 1].ly + 21 : 14); });
      for (let i = L.length - 1; i >= 0; i--) L[i].ly = Math.min(L[i].ly, i === L.length - 1 ? H - 10 : L[i + 1].ly - 21);
      const R = width - LW;
      for (const l of L) out += `<path d="M${l.x} ${l.y}L${R + 6} ${l.ly}h6" fill="none" stroke="#101a38"/><circle cx="${l.x}" cy="${l.y}" r="2.5" fill="#101a38"/>`
        + `<text x="${R + 16}" y="${l.ly + 5}" font-size="15" fill="#101a38">${P.MATERIALS[l.m].name}</text>`;
    }
    const name = Object.keys(spots).map(m => P.MATERIALS[m].name).join('、');
    return `<svg width="${width}" height="${H}" viewBox="0 0 ${width} ${H}" role="img" aria-label="晶圓剖面，目前有：${name}">${out}</svg>`;
  }

  // ---- 窯鎮場景 ----
  function town() {
    const roof = (x, y, w, c) => `<path d="M${x - 10} ${y}q${w * .22} -4 ${w * .3} -24h${w * .4 + 8}q${w * .08} 20 ${w * .3 + 10} 24z" fill="${c}"/><rect x="${x + 4}" y="${y}" width="${w - 6}" height="60" fill="#dfe6f4"/><path d="M${x + 4} ${y}h${w - 6}v7h${-(w - 6)}z" fill="#9fb0dc"/><rect x="${x + w * .4}" y="${y + 18}" width="${w * .2}" height="42" fill="#3a56b4"/>`;
    const kiln = (x, y) => `<path d="M${x} ${y}q0 -62 48 -62t48 62z" fill="#e9eef8"/><path d="M${x + 48} ${y - 62}q48 0 48 62h-26q2 -44 -22 -62z" fill="#b4c1e2"/><path d="M${x + 32} ${y}v-20q0 -16 16 -16t16 16v20z" fill="#c92f22"/><path d="M${x + 39} ${y}v-15q0 -10 9 -10t9 10v15z" fill="#ffc46b"/><path d="M${x + 42} ${y - 62}h14v-22h-14z" fill="#b4c1e2"/><path d="M${x + 50} ${y - 90}q-14 -16 4 -28t0 -30" stroke="#8fa3dd" stroke-width="7" fill="none" stroke-linecap="round" opacity=".7"/>`;
    return `<rect width="900" height="170" fill="#1d3b9c"/><circle cx="640" cy="44" r="24" fill="#f3f6ff"/>
      <path d="M0 130q90 -70 190 -28t170 -22 170 24 180 -44 190 34v90H0z" fill="#3350b5"/><path d="M0 150q120 -48 260 -18t260 -14 380 -4v70H0z" fill="#4c68c6"/>
      ${roof(530, 112, 80, '#13245f')}${kiln(612, 170)}
      <rect x="716" y="92" width="92" height="78" fill="#fff"/><rect x="716" y="92" width="92" height="9" fill="#c92f22"/><rect x="726" y="110" width="72" height="34" fill="#ffd34d"/><path d="M750 110v34M774 110v34" stroke="#b98a00" stroke-width="2"/><rect x="734" y="78" width="14" height="14" fill="#b4c1e2"/><rect x="756" y="70" width="14" height="22" fill="#b4c1e2"/>
      <g><path d="M826 170q-2 -50 24 -50t26 50z" fill="#c92f22"/><path d="M850 120q26 0 26 50h-14q0 -36 -12 -50z" fill="#981f15"/><circle cx="850" cy="104" r="17" fill="#f3cba6"/><path d="M832 102q0 -21 18 -21t18 21q-8 -9 -18 -9t-18 9z" fill="#101a38"/><circle cx="850" cy="79" r="6" fill="#101a38"/><circle cx="844" cy="105" r="2" fill="#101a38"/><circle cx="855" cy="105" r="2" fill="#101a38"/><path d="M845 112q5 4 9 0" stroke="#101a38" stroke-width="1.6" fill="none"/><path d="M834 146h32" stroke="#ffc46b" stroke-width="5"/></g>`;
  }

  // ---- 機台：大類決定外形，種類決定顏色 ----
  const rr = (c, x, y, w, h, r, fill) => { c.fillStyle = fill; c.beginPath(); c.roundRect(x, y, w, h, r); c.fill(); };
  function machine(c, type, x, y, s, o = {}) {
    const T = F.TYPES[type], z = s * 2, u = z / 40, on = o.run, a = o.t || 0;
    c.save(); c.translate(x, y); c.scale(u, u);
    rr(c, 2, 4, 37, 36, 4, '#0c194a40');
    rr(c, 1.5, 1.5, 37, 36, 4, '#fff');
    rr(c, 1.5, 1.5, 37, 11, [4, 4, 0, 0], T.color);
    c.fillStyle = '#fff'; c.font = '700 8px "Noto Sans TC",sans-serif'; c.textAlign = 'center'; c.textBaseline = 'middle';
    c.fillText(T.short, 20, 7.4);
    if (T.fam === 'tube') {
      rr(c, 5, 15, 30, 18, 2, '#5c6a8c');
      for (let i = 0; i < 3; i++) { rr(c, 7, 16.5 + i * 5.4, 26, 4, 2, on ? (Math.sin(a * 5 + i) > 0 ? '#ff8a3c' : '#ffb04d') : '#c3cbdd'); rr(c, 29, 16.5 + i * 5.4, 4, 4, 1, T.color); }
    } else if (T.fam === 'wet') {
      rr(c, 6, 15, 28, 18, 2, '#cfd8ea'); c.fillStyle = '#57b3ea'; c.beginPath(); c.moveTo(8, 32);
      for (let i = 0; i <= 24; i++) c.lineTo(8 + i, 21 + (on ? Math.sin(i * .8 + a * 8) * 1.4 : 0)); c.lineTo(32, 32); c.fill();
      for (let i = 0; i < 4; i++) rr(c, 13 + i * 4, 18, 1.5, 12, .5, '#5c6a8c');
    } else if (T.fam === 'cvd') {
      c.fillStyle = '#8fa0c2'; c.beginPath(); c.moveTo(6, 33); c.quadraticCurveTo(6, 14, 20, 14); c.quadraticCurveTo(34, 14, 34, 33); c.fill();
      rr(c, 10, 19, 20, 12, 2, '#13245f'); rr(c, 12, 28, 16, 2, 1, '#dfe6f4'); c.fillStyle = '#8fd0ea';
      for (let i = 0; i < 6; i++) c.fillRect(12 + i * 2.8, 20 + ((on ? a * 9 : 0) + i * 3.1) % 7, 1.6, 1.6);
    } else if (T.fam === 'litho') {
      rr(c, 5, 14, 30, 19.5, 2, '#ffd34d'); rr(c, 14, 14, 12, 6, 1, '#13245f'); c.fillStyle = on ? '#8a5cff' : '#fff2b8';
      c.beginPath(); c.moveTo(16, 20); c.lineTo(24, 20); c.lineTo(21, 30); c.lineTo(19, 30); c.fill();
      const dx = on ? Math.sin(a * 4) * 4 : 0; rr(c, 11 + dx, 30, 18, 2.2, 1, '#5c6a8c');
    } else if (T.fam === 'etch') {
      rr(c, 6, 14, 28, 19.5, 3, '#5c6a8c'); c.fillStyle = on ? (Math.sin(a * 11) > 0 ? '#b98aff' : '#d2b0ff') : '#2b3552';
      c.beginPath(); c.ellipse(20, 23, 11, 6.5, 0, 0, 7); c.fill(); rr(c, 11, 29.5, 18, 2, 1, '#dfe6f4');
    } else {
      c.fillStyle = '#8fa0c2'; c.beginPath(); c.arc(20, 24, 10, 0, 7); c.fill(); c.fillStyle = '#c3cbdd'; c.beginPath(); c.arc(20, 24, 8, 0, 7); c.fill();
      const r = on ? a * 5 : .6; c.fillStyle = '#13245f'; c.beginPath(); c.arc(20 + Math.cos(r) * 4, 24 + Math.sin(r) * 4, 3.6, 0, 7); c.fill();
    }
    if (o.lv) for (let i = 0; i < o.lv; i++) rr(c, 4 + i * 4, 34.6, 3, 1.8, .5, '#c92f22');
    if (o.prog != null) { rr(c, 18, 34.6, 18, 1.8, .9, '#dfe6f4'); rr(c, 18, 34.6, 18 * o.prog, 1.8, .9, T.color); }
    if (o.badge) { c.fillStyle = o.badge[1]; c.beginPath(); c.arc(35, 5, 5.5, 0, 7); c.fill(); c.fillStyle = '#fff'; c.font = '700 8px sans-serif'; c.fillText(o.badge[0], 35, 5.5); }
    c.restore();
  }

  function lotBox(c, S, lot, x, y, s) {
    const st = F.stepOf(S, lot), col = st ? F.TYPES[F.toolOf(st)].color : '#c92f22';
    rr(c, x - s * .31, y - s * .27, s * .66, s * .62, s * .1, '#0c194a55');
    rr(c, x - s * .33, y - s * .31, s * .66, s * .62, s * .1, col);
    rr(c, x - s * .15, y - s * .4, s * .3, s * .1, s * .04, col);
    c.fillStyle = '#fff'; c.font = `700 ${Math.round(s * .38)}px "Noto Sans TC",sans-serif`; c.textAlign = 'center'; c.textBaseline = 'middle';
    c.fillText(st ? lot.step + 1 : '✓', x, y + s * .03);
  }

  function port(c, p, s, label, color) {
    const x = p.x * s, y = p.y * s;
    rr(c, x + 3, y + 5, s * 2 - 4, s * 2 - 5, 6, '#0c194a40'); rr(c, x + 2, y + 2, s * 2 - 4, s * 2 - 4, 6, color);
    rr(c, x + s * .35, y + s * .95, s * 1.3, s * .7, 4, '#ffffff30');
    c.fillStyle = '#fff'; c.font = `700 ${Math.round(s * .46)}px "Noto Sans TC",sans-serif`; c.textAlign = 'center'; c.textBaseline = 'middle';
    c.fillText(label, x + s, y + s * .55);
  }

  function map(c, S, s, now, view) {
    const { COLS, ROWS, DIRS } = F;
    c.clearRect(0, 0, COLS * s, ROWS * s);
    for (let y = 0; y < ROWS; y++) for (let x = 0; x < COLS; x++) {
      c.fillStyle = (x + y) % 2 ? '#e6ebf3' : '#f1f4f8'; c.fillRect(x * s, y * s, s, s);
    }
    for (const [k, b] of Object.entries(S.belts)) {
      const [x, y] = k.split(',').map(Number), d = DIRS[b.d];
      c.fillStyle = '#7f90bd'; c.fillRect(x * s, y * s, s, s);
      c.fillStyle = '#a9b6d6'; c.fillRect(x * s + 2, y * s + 2, s - 4, s - 4);
      c.save(); c.translate((x + .5) * s, (y + .5) * s); c.rotate(Math.atan2(d[1], d[0]));
      c.strokeStyle = '#fff'; c.lineWidth = s * .09; c.beginPath(); c.moveTo(-s * .12, -s * .2); c.lineTo(s * .12, 0); c.lineTo(-s * .12, s * .2); c.stroke(); c.restore();
    }
    port(c, S.ports.in, s, '投料', '#1d3b9c'); port(c, S.ports.out, s, '出貨', '#c92f22');
    for (const m of S.machines) {
      const st = F.status(S, m), T = F.TYPES[m.type];
      const badge = { down: ['驗', '#7a4fb5'], cut: ['!', '#c92f22'], block: ['滿', '#c92f22'] }[st];
      if (m.id === view.sel) rr(c, m.x * s - 2, m.y * s - 2, s * 2 + 4, s * 2 + 4, 8, '#c92f22');
      machine(c, m.type, m.x * s, m.y * s, s, { run: st === 'run', t: now, lv: m.lv, badge,
        prog: m.run ? 1 - m.run.t / T.time : m.down > 0 ? 1 - m.down / F.CONVERT.time : 0 });
      const n = m.queue.length + m.out.length;
      for (let i = 0; i < n; i++) rr(c, (m.x + .15 + i * .3) * s, (m.y + 1.86) * s, s * .24, s * .2, 2, i < m.queue.length ? '#13245f' : '#c92f22');
    }
    for (const [k, b] of Object.entries(S.belts)) if (b.lot) {
      const [x, y] = k.split(',').map(Number), l = b.lot, f = l.from || [x, y];
      lotBox(c, S, l, (f[0] + (x - f[0]) * l.p + .5) * s, (f[1] + (y - f[1]) * l.p + .5) * s, s);
    }
    const g = view.ghost;
    if (g) {
      if (g.type) { c.globalAlpha = g.ok ? .75 : .3; machine(c, g.type, g.x * s, g.y * s, s); c.globalAlpha = 1; }
      c.strokeStyle = g.ok === false ? '#c92f22' : '#13245f'; c.lineWidth = 2; const z = g.type ? 2 : 1;
      c.strokeRect(g.x * s + 1, g.y * s + 1, z * s - 2, z * s - 2);
    }
  }
  root.Draw = { section, town, machine, map };
})(this);
