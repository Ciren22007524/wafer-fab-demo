// 執行：node --test game/tests/
const test = require('node:test');
const assert = require('node:assert');
const P = require('../process.js');
const F = require('../factory.js');

const at = (w, x) => w.cols[x].map(l => l[0]);
const run = (S, sec) => { for (let i = 0; i < sec / F.DT; i++) F.tick(S); };
function line(types, learned, wip = 6) {
  const S = F.create();
  Object.assign(S, { money: 99999, learned, level: learned > 9 ? 1 : 0, wip });
  const spots = [[4, 1], [6, 1], [8, 1], [10, 1], [12, 1], [14, 1], [14, 9], [12, 9], [10, 9], [8, 9], [6, 9], [4, 9]];
  types.forEach((t, i) => assert.ok(F.build(S, t, ...spots[i]).machine));
  return S;
}
const ISO = ['wet', 'ox', 'nit', 'litho', 'etch', 'oxd', 'cmp'];
const conserve = S => {
  const all = F.lots(S);
  assert.equal(new Set(all.map(l => l.id)).size, all.length, '批次重複');
  assert.equal(all.length + S.total, S.nextLot - 1, '批次遺失');
};

test('照流程做完，剖面是隔離溝加閘極', () => {
  assert.deepEqual(at(P.waferAt(9), 5), ['si', 'ox']);
  assert.deepEqual(at(P.waferAt(15), 5), ['si', 'ox']);
  assert.deepEqual(at(P.waferAt(15), 60), ['si', 'gox', 'poly']);
  assert.deepEqual(at(P.waferAt(15), 35), ['si', 'gox']);
});

test('每一步正確的卡都在手牌裡，選錯都有說明', () => {
  for (const L of P.LEVELS) for (let i = L.from; i < L.to; i++) {
    assert.ok(L.cards.includes(P.ROUTE[i].op));
    for (const op of Object.keys(P.OPS)) {
      const r = P.attempt(i, op);
      assert.equal(r.ok, op === P.ROUTE[i].op);
      assert.ok(r.text.length > 8);
      assert.notEqual(r.text, '現在還不是做這一步的時候。', `${i} ${op}`);
    }
  }
});

test('流程用到的機台都存在，而且各有各的用途', () => {
  for (const s of P.ROUTE) assert.ok(F.TYPES[F.toolOf(s)], s.name);
  assert.ok(!F.can({ type: 'ox', lv: 3 }, P.ROUTE[10]), '一般氧化爐管不能做閘極氧化');
  assert.ok(!F.can({ type: 'litho', lv: 1 }, P.ROUTE[12]), '等級 1 微影機不能做閘極');
  assert.ok(F.can({ type: 'litho', lv: 2 }, P.ROUTE[12]));
});

test('起始資金買得起第一關全部機台，第一關獎勵夠蓋第二關', () => {
  const cost = t => F.TYPES[t].cost, sum = ISO.reduce((s, t) => s + cost(t), 0);
  assert.ok(sum <= F.create().money);
  const after = F.create().money - sum + P.LEVELS[0].ship * 60 + P.LEVELS[0].bonus;
  assert.ok(after >= cost('gox') + cost('poly') + F.upgradeCost({ type: 'litho' }));
});

test('第一關產線會出貨並過關，批次不遺失', () => {
  const S = line(ISO, 9);
  for (let i = 0; i < 30; i++) { run(S, 10); conserve(S); }
  assert.ok(S.won[0], `只出貨 ${S.shipped}`);
});

test('第二關全流程會出貨並過關', () => {
  const S = line([...ISO, 'gox', 'poly'], 15);
  S.machines.find(m => m.type === 'litho').lv = 2;
  run(S, 420); conserve(S);
  assert.ok(S.won[1], `只出貨 ${S.shipped}`);
});

test('在製品塞滿整條線也不會永遠卡死', () => {
  const S = line([...ISO, 'gox', 'poly'], 15, 60);
  S.machines.find(m => m.type === 'litho').lv = 2;
  run(S, 900); const a = S.total; run(S, 400); conserve(S);
  assert.ok(S.total > a, '停止出貨');
});

test('缺機台、等級不足會被診斷出來', () => {
  const S = line([...ISO, 'gox', 'poly'], 15);
  assert.deepEqual(F.missing(S).map(x => [x.i, x.low]), [[12, true]]);
  S.machines = S.machines.filter(m => m.type !== 'etch');
  assert.deepEqual(F.missing(S).map(x => x.i), [4, 12, 13]);
});

test('拆除、搬移、換用途都保留批次；賣出全額退款', () => {
  const S = line(ISO, 9); run(S, 60);
  const m = S.machines.find(o => o.type === 'ox'), money = S.money;
  assert.ok(F.convert(S, m)); assert.equal(m.type, 'gox'); assert.equal(m.down, F.CONVERT.time); conserve(S);
  F.sell(S, S.machines[0]); conserve(S);
  assert.equal(S.money, money - F.CONVERT.cost + F.TYPES.wet.cost);
  F.eraseBelt(S, 5, 3); conserve(S);
});

test('存檔再讀回來，結果一樣', () => {
  const a = line(ISO, 9); run(a, 50);
  const b = JSON.parse(JSON.stringify(a)); run(a, 80); run(b, 80);
  assert.deepEqual(b, JSON.parse(JSON.stringify(a)));
});
