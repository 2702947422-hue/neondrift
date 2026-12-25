'use strict';

/* 对运行中的 API 做核心链路冒烟测试：
   BASE_URL=http://127.0.0.1:8787 node smoke-test.js */

const BASE = process.env.BASE_URL || 'http://127.0.0.1:8787';
let failures = 0;

async function call(payload) {
  const res = await fetch(BASE + '/lbapi', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  });
  const json = await res.json();
  return { status: res.status, json };
}

function ok(cond, label, extra) {
  if (cond) {
    console.log('PASS', label);
  } else {
    failures++;
    console.error('FAIL', label, extra || '');
  }
}

(async () => {
  const stamp = Date.now().toString(36);
  const u1 = '车手A' + stamp.slice(-5);
  const u2 = '车手B' + stamp.slice(-5);
  const pid1 = 'pid-a-' + stamp;
  const pid2 = 'pid-b-' + stamp;

  let r = await call({ op: 'list', track: 'neon' });
  ok(r.status === 200 && Array.isArray(r.json.scores), '空榜单读取', r.json);

  r = await call({ op: 'authregister', username: u1, password: 'secret123', secq: '我的车？', seca: '911' });
  ok(r.status === 200 && r.json.ok && r.json.token, 'A 注册并返回 token', r.json);
  const token1 = r.json.token;

  r = await call({ op: 'authsave', token: token1, data: { v: 1, ts: Date.now(), keys: { nd_name: u1 } } });
  ok(r.json.ok, 'A 云存档上传', r.json);

  r = await call({ op: 'authload', token: token1 });
  ok(r.json.ok && r.json.save && r.json.save.keys.nd_name === u1, 'A 云存档恢复', r.json);

  r = await call({ op: 'authregister', username: u2, password: 'secret123', secq: '城市？', seca: '长治' });
  ok(r.json.ok && r.json.token, 'B 注册', r.json);
  const token2 = r.json.token;

  r = await call({ op: 'authlogin', username: u1, password: 'secret123' });
  ok(r.json.ok && r.json.token, 'A 密码登录', r.json);

  r = await call({ op: 'authsecq', username: u1 });
  ok(r.json.ok && r.json.q === '我的车？', '密保问题读取', r.json);

  r = await call({ op: 'authreset', username: u1, seca: '911', password: 'newpass123' });
  ok(r.json.ok, '密保重置密码', r.json);
  r = await call({ op: 'authlogin', username: u1, password: 'newpass123' });
  ok(r.json.ok, '新密码登录', r.json);

  r = await call({ op: 'social', pid: pid1, name: 'A' });
  ok(r.json.ok && /^[A-Z0-9]{6}$/.test(r.json.code), 'A 社交初始化与好友码', r.json);
  const code1 = r.json.code;

  r = await call({ op: 'social', pid: pid2, name: 'B' });
  const code2 = r.json.code;
  ok(r.json.ok && code2, 'B 社交初始化', r.json);

  r = await call({ op: 'friendadd', pid: pid1, target: code2 });
  ok(r.json.ok && Array.isArray(r.json.friends) && r.json.friends.some((f) => f.pid === pid2), 'A 添加 B 好友', r.json);

  r = await call({ op: 'social', pid: pid2, name: 'B' });
  ok(r.json.friends.some((f) => f.pid === pid1), 'B 好友列表出现 A（双向关系）', r.json);

  r = await call({ op: 'roomcreate', pid: pid1, name: 'A', track: 'neon', laps: 3 });
  ok(r.json.ok && r.json.room && r.json.room.code, 'A 创建房间', r.json);
  const room = r.json.room.code;

  r = await call({ op: 'roomjoin', pid: pid2, name: 'B', code: room });
  ok(r.json.ok && r.json.players && r.json.players.length === 2, 'B 加入房间', r.json);

  r = await call({ op: 'roompoll', pid: pid2, code: room, prog: 0.42, lap: 2 });
  ok(r.json.ok && r.json.players.some((p) => p.pid === pid2 && Math.abs(p.prog - 0.42) < 1e-6 && p.lap === 2),
    'B 心跳进度更新', r.json);

  r = await call({ op: 'roomlist', pid: pid1 });
  ok(r.json.ok && r.json.rooms.some((x) => x.code === room && x.players === 2), '公共房间列表', r.json);

  r = await call({ op: 'invite', pid: pid1, name: 'A', code: room, to: [pid2] });
  ok(r.json.ok && r.json.sent === 1, 'A 邀请 B', r.json);

  r = await call({ op: 'social', pid: pid2, name: 'B' });
  ok(r.json.invites && r.json.invites.some((i) => i.code === room), 'B 收到邀请', r.json);

  r = await call({ op: 'inviteack', pid: pid2 });
  ok(r.json.ok, '邀请全部已读', r.json);

  const scoreTs = Date.now();
  r = await call({ op: 'submit', track: 'neon', name: u1, total: 82000, best: 40100, drift: 1200, ts: scoreTs });
  ok(r.status === 200 && Array.isArray(r.json.scores) &&
    r.json.scores.some((s) => s.name === u1 && s.ts === scoreTs),
    '成绩上报并返回榜单', r.json);

  const dupTs = Date.now() + 1;
  await call({ op: 'submit', track: 'neon', name: u1, total: 83000, ts: dupTs });
  r = await call({ op: 'submit', track: 'neon', name: u1, total: 83000, ts: dupTs });
  const list = await call({ op: 'list', track: 'neon', limit: 50 });
  const dupRows = list.json.scores.filter((s) => s.name === u1 && s.ts === dupTs);
  ok(r.status === 200 && dupRows.length === 1, '重复成绩幂等处理', { submit: r.json, dupRows });

  r = await call({ op: 'roomleave', pid: pid2, code: room });
  ok(r.json.ok, 'B 离开房间', r.json);
  r = await call({ op: 'roomleave', pid: pid1, code: room });
  ok(r.json.ok && r.json.closed, 'A 离开后空房关闭', r.json);

  if (failures) {
    console.error(`\n${failures} 项失败`);
    process.exit(1);
  }
  console.log('\n全部冒烟测试通过');
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
