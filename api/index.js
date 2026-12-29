'use strict';

/**
 * 霓虹漂移 · 在线排行榜 + 线上对战房间接口
 *
 * 部署形态：CloudBase 事件函数（Nodejs24.11）+ HTTP 网关路由 /lbapi（enableSafeDomain=false）。
 * 网关会把请求体 JSON 直接作为 event 传入，因此统一走 POST + {op:"..."} 协议。
 * 数据落在 CloudBase PostgreSQL：
 *   public.lb_scores        —— 单机排行榜
 *   public.lb_rooms         —— 对战房间（最多 5 人）
 *   public.lb_room_players  —— 房间内每位车手的进度 / 完赛时间
 */

/* MySQL / RDS 连接配置：全部走环境变量，不把数据库密码写进代码。 */
const DB = {
  host: process.env.DB_HOST || '127.0.0.1',
  port: Number(process.env.DB_PORT || 3306),
  user: process.env.DB_USER || 'neondrift',
  password: process.env.DB_PASSWORD || '',
  database: process.env.DB_NAME || 'neondrift',
  waitForConnections: true,
  connectionLimit: Number(process.env.DB_POOL || 10),
  queueLimit: 0,
  charset: 'utf8mb4',
  dateStrings: false,
};
const TABLE_URL = 'lb_scores';
const ROOM_URL = 'lb_rooms';
const PLR_URL = 'lb_room_players';
const PLY_URL = 'lb_players';
const FRD_URL = 'lb_friends';
const INV_URL = 'lb_invites';
const DM_URL = 'lb_dms';

const MAX_PLAYERS = 5;
const SEASON_MS = 7 * 86400e3; // 排行榜一周一期（每周一 0 点北京时间换期，跨期自动清空重排）
const SEASON_ANCHOR = Date.UTC(1970, 0, 4, 16, 0, 0); // 1970-01-05 00:00 CST = 周一，用来把换期对齐到每周一
const LOBBY_TTL = 25000;     // 大厅超过 25s 没心跳视为离开
const RACE_TTL = 120000;     // 比赛中 2 分钟没心跳视为掉线（保留成绩）
const ROOM_TTL = 3 * 3600e3; // 3 小时前的房间顺手清掉
const ONLINE_TTL = 40000;    // 好友"在线"判定
const INVITE_TTL = 15 * 60000; // 邀请 15 分钟内有效

const CORS_HEADERS = {
  'Access-Control-Allow-Origin': '*',
  'Access-Control-Allow-Methods': 'GET,POST,OPTIONS',
  'Access-Control-Allow-Headers': 'Content-Type,Prefer,X-Requested-With',
  'Access-Control-Max-Age': '86400',
  'Cache-Control': 'no-store',
  'Content-Type': 'application/json; charset=utf-8',
};

function reply(code, obj) {
  return {
    statusCode: code,
    headers: CORS_HEADERS,
    body: JSON.stringify(obj),
    isBase64Encoded: false,
  };
}

function pick(v, max) {
  return String(v == null ? '' : v)
    .replace(/[\u0000-\u001f]/g, '')
    .slice(0, max);
}

function clampNum(v, lo, hi, dflt) {
  const n = Number(v);
  if (!isFinite(n)) return dflt;
  return Math.min(Math.max(n, lo), hi);
}

function rowToScore(r) {
  return {
    name: r.name,
    total: Number(r.total) || 0,
    best: Number(r.best) || 0,
    drift: Number(r.drift) || 0,
    model: r.model || '',
    color: r.color || '',
    ts: Number(r.ts) || 0,
  };
}

const mysql = require('mysql2/promise');
const pool = mysql.createPool(DB);

// 只允许读写代码中明确存在的列，避免把请求体里的任意字段拼进 SQL。
const COLUMNS = {
  lb_scores: ['track', 'name', 'total', 'best', 'drift', 'model', 'color', 'ts', 'season'],
  lb_rooms: ['id', 'track', 'laps', 'state', 'host', 'start_at', 'created_at', 'updated_at'],
  lb_room_players: ['room', 'pid', 'name', 'model', 'color', 'lap', 'prog', 't_ms', 'fin', 'seen_at'],
  lb_players: ['pid', 'name', 'code', 'room', 'seen_at'],
  lb_friends: ['owner', 'friend', 'friend_name', 'ts'],
  lb_invites: ['id', 'to_pid', 'from_pid', 'from_name', 'code', 'track', 'ts', 'seen'],
  lb_dms: ['id', 'from_pid', 'to_pid', 'from_name', 'text', 'cid', 'ts', 'read'],
};
const BOOL_COLUMNS = {
  lb_room_players: new Set(['fin']),
  lb_invites: new Set(['seen']),
  lb_dms: new Set(['read']),
};
const UPSERT_SKIP = {
  lb_room_players: new Set(['id', 'room', 'pid']),
  lb_players: new Set(['pid', 'code']),
  lb_friends: new Set(['owner', 'friend']),
};
const SORTABLE = {
  lb_scores: new Set(['name', 'total', 'best', 'drift', 'model', 'color', 'ts']),
  lb_rooms: new Set(['id', 'track', 'laps', 'state', 'host', 'start_at', 'created_at', 'updated_at']),
  lb_room_players: new Set(['room', 'pid', 'name', 'lap', 'prog', 't_ms', 'fin', 'seen_at']),
  lb_players: new Set(['pid', 'name', 'code', 'room', 'seen_at']),
  lb_friends: new Set(['owner', 'friend', 'friend_name', 'ts']),
  lb_invites: new Set(['id', 'ts', 'to_pid', 'from_pid', 'code']),
  lb_dms: new Set(['id', 'ts', 'from_pid', 'to_pid', 'read']),
};

function qcol(table, col) {
  if (!COLUMNS[table].includes(col)) throw new Error('bad column: ' + table + '.' + col);
  return '`' + col + '`';
}

function castValue(table, col, value) {
  if (value === undefined) return null;
  if (BOOL_COLUMNS[table] && BOOL_COLUMNS[table].has(col)) {
    if (value === true || value === 1 || value === '1' || value === 'true') return 1;
    if (value === false || value === 0 || value === '0' || value === 'false') return 0;
  }
  return value;
}

function parseFilter(table, key, raw) {
  const col = key;
  qcol(table, col);
  let op = 'eq';
  let value = raw;
  const m = /^(eq|neq|gt|gte|lt|lte|in|is)\.([\s\S]*)$/.exec(String(raw));
  if (m) { op = m[1]; value = m[2]; }

  if (op === 'in') {
    let arr;
    if (Array.isArray(value)) arr = value;
    else {
      let s = String(value);
      if (s.startsWith('(') && s.endsWith(')')) s = s.slice(1, -1);
      arr = s ? s.split(',') : [];
    }
    arr = arr.map((v) => castValue(table, col, v)).filter((v) => v !== '' && v != null);
    if (!arr.length) return { sql: '1=0', args: [] };
    return { sql: qcol(table, col) + ' IN (' + arr.map(() => '?').join(',') + ')', args: arr };
  }

  if (op === 'is') {
    return { sql: qcol(table, col) + ' IS ' + (String(value).toLowerCase() === 'null' ? 'NULL' : 'NOT NULL'), args: [] };
  }

  const map = { eq: '=', neq: '<>', gt: '>', gte: '>=', lt: '<', lte: '<=' };
  return { sql: qcol(table, col) + map[op] + '?', args: [castValue(table, col, value)] };
}

function buildWhere(table, params) {
  const clauses = [];
  const args = [];
  for (const [key, value] of params) {
    if (['select', 'order', 'limit', 'offset'].includes(key)) continue;
    const f = parseFilter(table, key, value);
    clauses.push(f.sql);
    args.push(...f.args);
  }
  return { sql: clauses.length ? clauses.join(' AND ') : '', args };
}

function pickColumns(table, select) {
  if (!select || select === '*') return COLUMNS[table].map((c) => qcol(table, c)).join(',');
  const cols = String(select).split(',').map((s) => s.trim()).filter((c) => COLUMNS[table].includes(c));
  if (!cols.length) return COLUMNS[table].map((c) => qcol(table, c)).join(',');
  return cols.map((c) => qcol(table, c)).join(',');
}

function filterBody(table, body) {
  const out = {};
  COLUMNS[table].forEach((c) => {
    if (body && Object.prototype.hasOwnProperty.call(body, c) && body[c] !== undefined) {
      out[c] = castValue(table, c, body[c]);
    }
  });
  return out;
}

// 兼容旧 PostgREST 风格调用：返回 {status,data,text}，业务层几乎不用改。
async function pg(table, path, init) {
  init = init || {};
  const method = String(init.method || 'GET').toUpperCase();
  const pathStr = path || '';
  const qs = pathStr.includes('?') ? pathStr.slice(pathStr.indexOf('?') + 1) : '';
  const params = new URLSearchParams(qs);
  const where = buildWhere(table, params);
  const prefer = init.headers && (init.headers.Prefer || init.headers.prefer) || '';
  let payload = init.body;
  if (typeof payload === 'string') {
    try { payload = JSON.parse(payload); } catch (e) { payload = null; }
  }

  try {
    if (method === 'GET') {
      let sql = 'SELECT ' + pickColumns(table, params.get('select')) + ' FROM `' + table + '`';
      const args = [...where.args];
      if (where.sql) sql += ' WHERE ' + where.sql;
      const order = params.get('order');
      if (order) {
        const parts = order.split('.');
        const col = parts[0];
        const dir = String(parts[1] || 'asc').toLowerCase() === 'desc' ? 'DESC' : 'ASC';
        if (SORTABLE[table].has(col)) sql += ' ORDER BY ' + qcol(table, col) + ' ' + dir;
      }
      const limit = parseInt(params.get('limit'), 10);
      if (isFinite(limit) && limit > 0) {
        sql += ' LIMIT ?';
        args.push(Math.min(limit, 1000));
      }
      const [rows] = await pool.query(sql, args);
      return { status: 200, data: rows, text: '' };
    }

    if (method === 'POST') {
      const list = Array.isArray(payload) ? payload : [payload];
      const rows = list.map((r) => filterBody(table, r || {})).filter((r) => Object.keys(r).length);
      if (!rows.length) return { status: 400, data: null, text: 'empty row' };
      const cols = Object.keys(rows[0]);
      const values = rows.map((r) => cols.map((c) => (r[c] === undefined ? null : r[c])));
      let sql = 'INSERT INTO `' + table + '` (' + cols.map((c) => qcol(table, c)).join(',') + ') VALUES ?';
      if (prefer.includes('resolution=merge-duplicates')) {
        const skip = UPSERT_SKIP[table] || new Set(['id']);
        const updateCols = cols.filter((c) => !skip.has(c));
        if (updateCols.length) {
          sql += ' ON DUPLICATE KEY UPDATE ' + updateCols
            .map((c) => qcol(table, c) + '=VALUES(' + qcol(table, c) + ')')
            .join(',');
        }
      }
      await pool.query(sql, [values]);
      return { status: 201, data: null, text: '' };
    }

    if (method === 'PATCH') {
      if (!where.sql) return { status: 400, data: null, text: 'refuse update without filter' };
      const data = filterBody(table, payload || {});
      const keys = Object.keys(data);
      if (!keys.length) return { status: 200, data: [], text: '' };
      const sets = keys.map((c) => qcol(table, c) + '=?').join(',');
      await pool.query(
        'UPDATE `' + table + '` SET ' + sets + ' WHERE ' + where.sql,
        [...keys.map((c) => data[c]), ...where.args]
      );
      if (prefer.includes('return=representation')) {
        const [rows] = await pool.query(
          'SELECT ' + pickColumns(table, '*') + ' FROM `' + table + '` WHERE ' + where.sql,
          where.args
        );
        return { status: 200, data: rows, text: '' };
      }
      return { status: 204, data: null, text: '' };
    }

    if (method === 'DELETE') {
      if (!where.sql) return { status: 400, data: null, text: 'refuse delete without filter' };
      await pool.query('DELETE FROM `' + table + '` WHERE ' + where.sql, where.args);
      return { status: 204, data: null, text: '' };
    }

    return { status: 405, data: null, text: 'method not allowed' };
  } catch (e) {
    if (e && (e.code === 'ER_DUP_ENTRY' || e.errno === 1062)) {
      return { status: 409, data: null, text: String(e.message || e) };
    }
    console.error('[db]', table, method, e.code || '', e.message || e);
    return { status: 502, data: null, text: String(e.message || e).slice(0, 200) };
  }
}

const pgScores = (path, init) => pg(TABLE_URL, path, init);
const pgRooms = (path, init) => pg(ROOM_URL, path, init);
const pgPlayers = (path, init) => pg(PLR_URL, path, init);
const pgPly = (path, init) => pg(PLY_URL, path, init);
const pgFrd = (path, init) => pg(FRD_URL, path, init);
const pgInv = (path, init) => pg(INV_URL, path, init);
const pgDm = (path, init) => pg(DM_URL, path, init);

function seasonOf(now) {
  return Math.floor((now - SEASON_ANCHOR) / SEASON_MS);
}
function seasonMeta(now) {
  const idx = seasonOf(now);
  return { season: idx, seasonMs: SEASON_MS, seasonEndsAt: SEASON_ANCHOR + (idx + 1) * SEASON_MS };
}

async function top(track, limit, season) {
  const q =
    '?select=name,total,best,drift,model,color,ts' +
    `&track=eq.${encodeURIComponent(track)}` +
    (season == null ? '' : `&season=eq.${season}`) +
    '&order=total.asc&limit=' +
    limit;
  const r = await pgScores(q, { method: 'GET' });
  if (r.status >= 300) return { ok: false, status: r.status, scores: [] };
  const rows = Array.isArray(r.data) ? r.data : [];
  return { ok: true, status: 200, scores: rows.map(rowToScore) };
}

// 兼容两种入参形态：网关直接把 body 解析成 event，或标准 API 网关包装
function readPayload(event) {
  if (!event || typeof event !== 'object') return {};
  if ('op' in event || 'total' in event || 'name' in event || 'track' in event || 'code' in event) {
    if (event.body && typeof event.body === 'object') return event.body;
    return event;
  }
  let raw = event.body;
  if (event.isBase64Encoded && typeof raw === 'string') {
    try {
      raw = Buffer.from(raw, 'base64').toString('utf8');
    } catch (e) {}
  }
  if (typeof raw === 'string' && raw) {
    try {
      return JSON.parse(raw);
    } catch (e) {
      return {};
    }
  }
  if (raw && typeof raw === 'object') return raw;
  return {};
}

/* =========================================================
   房间：数据访问
   ========================================================= */
function genCode() {
  const A = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
  let s = '';
  for (let i = 0; i < 5; i++) s += A[Math.floor(Math.random() * A.length)];
  return s;
}

function normCode(v) {
  return pick(v || '', 8).toUpperCase().replace(/[^A-Z0-9]/g, '');
}

async function getRoom(code) {
  const r = await pgRooms(`?select=*&id=eq.${encodeURIComponent(code)}`, { method: 'GET' });
  if (r.status >= 300) return null;
  const rows = Array.isArray(r.data) ? r.data : [];
  return rows.length ? rows[0] : null;
}

async function getPlayers(code) {
  const r = await pgPlayers(
    `?select=*&room=eq.${encodeURIComponent(code)}&order=seen_at.asc`,
    { method: 'GET' }
  );
  if (r.status >= 300) return [];
  return Array.isArray(r.data) ? r.data : [];
}

async function patchPlayers(code, patch, pid) {
  let q = `?room=eq.${encodeURIComponent(code)}`;
  if (pid) q += `&pid=eq.${encodeURIComponent(pid)}`;
  return pgPlayers(q, {
    method: 'PATCH',
    headers: { Prefer: 'return=representation' },
    body: JSON.stringify(patch),
  });
}

async function patchRoom(code, patch) {
  return pgRooms(`?id=eq.${encodeURIComponent(code)}`, {
    method: 'PATCH',
    headers: { Prefer: 'return=representation' },
    body: JSON.stringify(patch),
  });
}

async function insertPlayer(row) {
  return pgPlayers('', {
    method: 'POST',
    headers: { Prefer: 'return=representation,resolution=merge-duplicates' },
    body: JSON.stringify(row),
  });
}

function playerDTO(r, now) {
  return {
    pid: r.pid,
    name: r.name || '车手',
    model: r.model || '',
    color: r.color || '',
    lap: Number(r.lap) || 1,
    prog: Number(r.prog) || 0,
    t: Number(r.t_ms) || 0,
    fin: !!r.fin,
    online: now - (Number(r.seen_at) || 0) < 9000,
  };
}

// 组装一份完整房间快照
async function snapshot(code, now, mePid) {
  const room = await getRoom(code);
  if (!room) return null;
  let rows = await getPlayers(code);

  // 大厅里长时间没心跳的车手直接踢掉（房间里没人在意"离线占位"）
  if (room.state === 'lobby') {
    const stale = rows.filter((r) => now - (Number(r.seen_at) || 0) > LOBBY_TTL);
    if (stale.length) {
      await Promise.all(
        stale.map((r) =>
          pgPlayers(`?room=eq.${encodeURIComponent(code)}&pid=eq.${encodeURIComponent(r.pid)}`, {
            method: 'DELETE',
          })
        )
      );
      rows = rows.filter((r) => !stale.includes(r));
      // 房主掉线 → 交给最早进来的人
      if (!rows.find((r) => r.pid === room.host) && rows.length) {
        await patchRoom(code, { host: rows[0].pid, updated_at: now });
        room.host = rows[0].pid;
      } else if (!rows.length) {
        await pgRooms(`?id=eq.${encodeURIComponent(code)}`, { method: 'DELETE' });
        return null;
      }
    }
  }

  const players = rows.map((r) => playerDTO(r, now));
  players.sort((a, b) => {
    if (a.fin !== b.fin) return a.fin ? -1 : 1;
    if (a.fin && b.fin) return a.t - b.t;
    if (b.prog !== a.prog) return b.prog - a.prog;
    return a.name.localeCompare(b.name);
  });
  players.forEach((p, i) => { p.rank = i + 1; });

  return {
    now,
    me: mePid || '',
    room: {
      code: room.id,
      track: room.track || 'neon',
      laps: Number(room.laps) || 3,
      state: room.state || 'lobby',
      host: room.host,
      start_at: Number(room.start_at) || 0,
      full: players.length >= MAX_PLAYERS,
    },
    players,
  };
}

/* =========================================================
   房间：业务操作
   ========================================================= */
async function opRoomCreate(p, now) {
  const pid = pick(p.pid || '', 40);
  if (!pid) return reply(400, { error: 'pid required' });
  const track = pick(p.track || 'neon', 24) || 'neon';
  const laps = Math.round(clampNum(p.laps, 1, 5, 3));
  const name = pick(p.name || '', 16).trim() || '车手';

  let code = '';
  for (let i = 0; i < 6 && !code; i++) {
    const c = genCode();
    const chk = await pgRooms(`?select=id&id=eq.${c}`, { method: 'GET' });
    if (chk.status >= 300) return reply(502, { error: 'db read failed', status: chk.status });
    if (!Array.isArray(chk.data) || !chk.data.length) code = c;
  }
  if (!code) return reply(503, { error: '房号用完了，再试一次' });

  const room = { id: code, track, laps, state: 'lobby', host: pid, start_at: 0, created_at: now, updated_at: now };
  const ins = await pgRooms('', {
    method: 'POST',
    headers: { Prefer: 'return=representation' },
    body: JSON.stringify(room),
  });
  if (ins.status >= 300) {
    return reply(502, { error: 'db write failed', status: ins.status, detail: String(ins.text || '').slice(0, 200) });
  }

  const pr = await insertPlayer({
    room: code, pid, name,
    model: pick(p.model || '', 4),
    color: pick(p.color || '', 16),
    lap: 1, prog: 0, t_ms: 0, fin: false, seen_at: now,
  });
  if (pr.status >= 300) {
    await pgRooms(`?id=eq.${code}`, { method: 'DELETE' });
    return reply(502, { error: 'db write failed', status: pr.status });
  }

  // 顺手清理过期房间（外键级联删除房间内玩家）
  if (Math.random() < 0.4) {
    pgRooms(`?created_at=lt.${now - ROOM_TTL}`, { method: 'DELETE' }).catch(() => {});
  }

  const snap = await snapshot(code, now, pid);
  return reply(200, { ok: true, ...(snap || {}) });
}

// 公共房间列表：列出大厅里还有活人、可以加入的房间
async function opRoomList(p, now) {
  const pid = pick(p.pid || '', 40);
  const limit = Math.round(clampNum(p.limit, 1, 24, 12));
  const rr = await pgRooms(
    '?select=id,track,laps,state,host,start_at,created_at,updated_at' +
      '&state=eq.lobby&order=updated_at.desc&limit=80',
    { method: 'GET' }
  );
  if (rr.status >= 300) return reply(502, { error: 'db read failed', status: rr.status });
  const rooms = Array.isArray(rr.data) ? rr.data : [];
  if (!rooms.length) return reply(200, { ok: true, rooms: [], now });

  const ids = rooms.map((r) => r.id).filter(Boolean);
  const pr = await pgPlayers(
    `?select=room,pid,name,model,color,seen_at&room=in.(${ids.map(encodeURIComponent).join(',')})`,
    { method: 'GET' }
  );
  if (pr.status >= 300) return reply(502, { error: 'db read failed', status: pr.status });
  const rows = Array.isArray(pr.data) ? pr.data : [];
  const byRoom = new Map();
  rows.forEach((r) => {
    if (!byRoom.has(r.room)) byRoom.set(r.room, []);
    byRoom.get(r.room).push(r);
  });

  const out = [];
  rooms.forEach((room) => {
    const all = byRoom.get(room.id) || [];
    // 只有心跳还活着的车手才算在房间里（大厅 25s 没心跳当离开）
    const live = all.filter((r) => now - (Number(r.seen_at) || 0) < 60000);
    if (!live.length) return;
    live.sort((a, b) => (b.pid === room.host ? 1 : 0) - (a.pid === room.host ? 1 : 0));
    const hostRow = live.find((r) => r.pid === room.host) || live[0];
    out.push({
      code: room.id,
      track: room.track || 'neon',
      laps: Number(room.laps) || 3,
      host: hostRow ? (hostRow.name || '车手') : '车手',
      players: live.length,
      cap: MAX_PLAYERS,
      full: live.length >= MAX_PLAYERS,
      mine: !!pid && live.some((r) => r.pid === pid),
      names: live.slice(0, 5).map((r) => r.name || '车手'),
      ttl: Math.max(0, 60000 - (now - Math.max.apply(null, live.map((r) => Number(r.seen_at) || 0)))),
    });
  });
  out.sort((a, b) => (b.players - a.players) || a.code.localeCompare(b.code));
  return reply(200, { ok: true, rooms: out.slice(0, limit), now });
}

async function opRoomJoin(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  if (!pid) return reply(400, { error: 'pid required' });
  if (!code) return reply(400, { error: '房号不能为空' });

  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间不存在，检查一下房号' });
  if (room.state !== 'lobby') return reply(409, { error: '这局已经开始了，等下一局' });

  const rows = await getPlayers(code);
  const mine = rows.find((r) => r.pid === pid);
  if (!mine && rows.length >= MAX_PLAYERS) return reply(409, { error: '房间满了（最多 5 人）' });

  const row = {
    room: code, pid,
    name: pick(p.name || '', 16).trim() || '车手',
    model: pick(p.model || '', 4),
    color: pick(p.color || '', 16),
    lap: 1, prog: 0, t_ms: 0, fin: false, seen_at: now,
  };
  const upsert = await insertPlayer(row);
  if (upsert.status >= 300 && upsert.status !== 409) {
    return reply(502, { error: 'db write failed', status: upsert.status });
  }
  const snap = await snapshot(code, now, pid);
  if (!snap) return reply(404, { error: '房间已关闭' });
  return reply(200, { ok: true, ...snap });
}

async function opRoomPoll(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  if (!pid || !code) return reply(400, { error: 'code/pid required' });

  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间已关闭' });

  const patch = { seen_at: now };
  if (p.name) patch.name = pick(p.name, 16).trim() || '车手';
  if (p.model != null) patch.model = pick(p.model, 4);
  if (p.color != null) patch.color = pick(p.color, 16);
  if (p.lap != null) patch.lap = Math.round(clampNum(p.lap, 1, 9, 1));
  if (p.prog != null) patch.prog = clampNum(p.prog, 0, 9, 0);
  if (p.t_ms != null) patch.t_ms = Math.round(clampNum(p.t_ms, 0, 24 * 3600 * 1000, 0));
  if (p.fin != null) patch.fin = !!p.fin;

  const upd = await patchPlayers(code, patch, pid);
  if (upd.status >= 300) return reply(502, { error: 'db write failed', status: upd.status });
  const changed = Array.isArray(upd.data) ? upd.data : [];
  if (!changed.length) {
    // 行不在了（被清理或首次重连）→ 重新落一个人
    if (room.state !== 'lobby') return reply(404, { error: '房间已开局' });
    const rows = await getPlayers(code);
    if (rows.length >= MAX_PLAYERS) return reply(409, { error: '房间满了（最多 5 人）' });
    await insertPlayer({
      room: code, pid,
      name: patch.name || '车手',
      model: patch.model || '',
      color: patch.color || '',
      lap: patch.lap || 1, prog: patch.prog || 0, t_ms: patch.t_ms || 0,
      fin: !!patch.fin, seen_at: now,
    });
  }

  const snap = await snapshot(code, now, pid);
  if (!snap) return reply(404, { error: '房间已关闭' });
  return reply(200, { ok: true, ...snap });
}

async function opRoomStart(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间不存在' });
  if (room.host !== pid) return reply(403, { error: '只有房主可以开始对战' });
  if (room.state === 'race') {
    const snap = await snapshot(code, now, pid);
    return reply(200, { ok: true, ...snap });
  }
  const rows = await getPlayers(code);
  if (!rows.length) return reply(400, { error: '房间里还没有人' });

  const startAt = now + 4300;
  await patchRoom(code, { state: 'race', start_at: startAt, updated_at: now });
  await patchPlayers(code, { lap: 1, prog: 0, t_ms: 0, fin: false, seen_at: now });
  const snap = await snapshot(code, now, pid);
  return reply(200, { ok: true, ...snap });
}

async function opRoomRematch(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间不存在' });
  if (room.host !== pid) return reply(403, { error: '只有房主可以开启新一局' });
  await patchRoom(code, { state: 'lobby', start_at: 0, updated_at: now });
  await patchPlayers(code, { lap: 1, prog: 0, t_ms: 0, fin: false, seen_at: now });
  const snap = await snapshot(code, now, pid);
  return reply(200, { ok: true, ...snap });
}

async function opRoomTrack(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间不存在' });
  if (room.host !== pid) return reply(403, { error: '只有房主可以换赛道' });
  if (room.state !== 'lobby') return reply(409, { error: '已经开始，不能换赛道' });
  const track = pick(p.track || 'neon', 24) || 'neon';
  await patchRoom(code, { track, updated_at: now });
  const snap = await snapshot(code, now, pid);
  return reply(200, { ok: true, ...snap });
}

async function opRoomLeave(p, now) {
  const pid = pick(p.pid || '', 40);
  const code = normCode(p.code);
  if (!code || !pid) return reply(400, { error: 'code/pid required' });
  await pgPlayers(`?room=eq.${encodeURIComponent(code)}&pid=eq.${encodeURIComponent(pid)}`, {
    method: 'DELETE',
  });
  const rows = await getPlayers(code);
  if (!rows.length) {
    await pgRooms(`?id=eq.${encodeURIComponent(code)}`, { method: 'DELETE' });
    return reply(200, { ok: true, closed: true });
  }
  const room = await getRoom(code);
  if (room && room.host === pid) {
    await patchRoom(code, { host: rows[0].pid, updated_at: now });
  }
  const snap = await snapshot(code, now, pid);
  return reply(200, { ok: true, left: true, ...(snap || {}) });
}

/* =========================================================
   社交：在线状态 / 好友 / 邀请
   ========================================================= */
function genFriendCode() {
  const A = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
  let s = '';
  for (let i = 0; i < 6; i++) s += A[Math.floor(Math.random() * A.length)];
  return s;
}

function safePids(v, max) {
  const arr = Array.isArray(v) ? v : String(v || '').split(',');
  return arr
    .map((x) => String(x == null ? '' : x).replace(/[^A-Za-z0-9_-]/g, '').slice(0, 40))
    .filter(Boolean)
    .slice(0, max || 8);
}

function presence(rows, now) {
  const m = {};
  (rows || []).forEach((r) => {
    m[r.pid] = {
      pid: r.pid,
      name: r.name || '车手',
      room: r.room || '',
      online: now - (Number(r.seen_at) || 0) < ONLINE_TTL,
    };
  });
  return m;
}

async function readFriends(pid) {
  const r = await pgFrd(`?select=friend,friend_name&owner=eq.${encodeURIComponent(pid)}`, { method: 'GET' });
  if (r.status >= 300) return [];
  return (Array.isArray(r.data) ? r.data : []).map((x) => ({
    pid: x.friend,
    name: x.friend_name || '车手',
  }));
}

async function friendListPayload(pid, now) {
  const friends = await readFriends(pid);
  let map = {};
  if (friends.length) {
    const ids = friends.map((f) => f.pid).join(',');
    const pr = await pgPly(`?select=pid,name,room,seen_at&pid=in.(${ids})`, { method: 'GET' });
    map = presence(Array.isArray(pr.data) ? pr.data : [], now);
  }
  const list = friends.map((f) => {
    const p = map[f.pid] || {};
    return {
      pid: f.pid,
      name: p.name || f.name,
      online: !!p.online,
      room: p.room || '',
    };
  });
  list.sort((a, b) => (b.online ? 1 : 0) - (a.online ? 1 : 0) || a.name.localeCompare(b.name));
  return list;
}

async function pendingInvites(pid, now) {
  const r = await pgInv(
    `?select=id,from_pid,from_name,code,track,ts&to_pid=eq.${encodeURIComponent(pid)}` +
      `&seen=eq.false&ts=gt.${now - INVITE_TTL}&order=ts.desc&limit=5`,
    { method: 'GET' }
  );
  if (r.status >= 300) return [];
  return (Array.isArray(r.data) ? r.data : []).map((x) => ({
    id: Number(x.id),
    from: x.from_pid,
    fromName: x.from_name || '好友',
    code: x.code,
    track: x.track || '',
    ts: Number(x.ts) || 0,
  }));
}

// social：一个接口拿全"我的好友码 + 好友列表 + 未读邀请"，顺便刷新在线心跳
async function opSocial(p, now) {
  const pid = pick(p.pid || '', 40);
  if (!pid) return reply(400, { error: 'pid required' });
  const name = pick(p.name || '', 16).trim() || '车手';
  const room = normCode(p.room || '');

  let code = '';
  const cur = await pgPly(`?select=code&pid=eq.${encodeURIComponent(pid)}`, { method: 'GET' });
  const mine = cur.status < 300 && Array.isArray(cur.data) ? cur.data[0] : null;
  if (mine && mine.code) {
    code = mine.code;
    await pgPly(`?pid=eq.${encodeURIComponent(pid)}`, {
      method: 'PATCH',
      headers: { Prefer: 'return=minimal' },
      body: JSON.stringify({ name, room, seen_at: now }),
    });
  } else {
    for (let i = 0; i < 6 && !code; i++) {
      const c = genFriendCode();
      const chk = await pgPly(`?select=pid&code=eq.${c}`, { method: 'GET' });
      if (chk.status >= 300) return reply(502, { error: 'db read failed', status: chk.status });
      if (!Array.isArray(chk.data) || !chk.data.length) code = c;
    }
    if (!code) return reply(503, { error: '好友码分配失败，再试一次' });
    const ins = await pgPly('', {
      method: 'POST',
      headers: { Prefer: 'return=representation,resolution=merge-duplicates' },
      body: JSON.stringify({ pid, name, code, room, seen_at: now }),
    });
    if (ins.status >= 300 && ins.status !== 409) {
      return reply(502, { error: 'db write failed', status: ins.status, detail: String(ins.text || '').slice(0, 160) });
    }
    // 冲突说明 pid 已存在（另一台设备抢建），回读一次
    if (ins.status === 409) {
      const again = await pgPly(`?select=code&pid=eq.${encodeURIComponent(pid)}`, { method: 'GET' });
      code = (Array.isArray(again.data) && again.data[0] && again.data[0].code) || code;
    }
  }

  const friends = await friendListPayload(pid, now);
  const invites = await pendingInvites(pid, now);
  if (Math.random() < 0.2) pgInv(`?ts=lt.${now - 3600e3}`, { method: 'DELETE' }).catch(() => {});
  return reply(200, { ok: true, code, friends, invites, now });
}

async function opFriendAdd(p, now) {
  const pid = pick(p.pid || '', 40);
  const target = pick(p.target || '', 12).toUpperCase().replace(/[^A-Z0-9]/g, '');
  if (!pid) return reply(400, { error: 'pid required' });
  if (!target) return reply(400, { error: '好友码不能为空' });
  const r = await pgPly(`?select=pid,name&code=eq.${encodeURIComponent(target)}`, { method: 'GET' });
  if (r.status >= 300) return reply(502, { error: 'db read failed', status: r.status });
  const row = Array.isArray(r.data) ? r.data[0] : null;
  if (!row) return reply(404, { error: '没有这个好友码' });
  if (row.pid === pid) return reply(400, { error: '不能加自己哦' });

  const meRow = await pgPly(`?select=name&pid=eq.${encodeURIComponent(pid)}`, { method: 'GET' });
  const myName = (Array.isArray(meRow.data) && meRow.data[0] && meRow.data[0].name) || '车手';

  // 双向写：输入好友码即成好友，两边都能互相邀请
  const ins = await pgFrd('', {
    method: 'POST',
    headers: { Prefer: 'return=minimal,resolution=merge-duplicates' },
    body: JSON.stringify([
      { owner: pid, friend: row.pid, friend_name: row.name, ts: now },
      { owner: row.pid, friend: pid, friend_name: myName, ts: now },
    ]),
  });
  if (ins.status >= 300 && ins.status !== 409) {
    return reply(502, { error: 'db write failed', status: ins.status });
  }
  const friends = await friendListPayload(pid, now);
  return reply(200, { ok: true, friend: { pid: row.pid, name: row.name }, friends });
}

async function opFriendDel(p, now) {
  const pid = pick(p.pid || '', 40);
  const target = pick(p.target || '', 40);
  if (!pid || !target) return reply(400, { error: 'pid/target required' });
  await pgFrd(`?owner=eq.${encodeURIComponent(pid)}&friend=eq.${encodeURIComponent(target)}`, { method: 'DELETE' });
  await pgFrd(`?owner=eq.${encodeURIComponent(target)}&friend=eq.${encodeURIComponent(pid)}`, { method: 'DELETE' });
  const friends = await friendListPayload(pid, now);
  return reply(200, { ok: true, friends });
}

async function opInvite(p, now) {
  const pid = pick(p.pid || '', 40);
  const name = pick(p.name || '', 16).trim() || '车手';
  const code = normCode(p.code);
  const to = safePids(p.to, 5).filter((x) => x !== pid);
  if (!pid || !code) return reply(400, { error: 'code/pid required' });
  if (!to.length) return reply(400, { error: '没有选择好友' });
  const room = await getRoom(code);
  if (!room) return reply(404, { error: '房间已关闭，先重新开房' });
  if (room.state !== 'lobby') return reply(409, { error: '这局已经开始了，等下一局再邀请' });

  const track = room.track || '';
  // 同一个人对同一个房间只保留最新一条，避免刷屏
  await pgInv(`?from_pid=eq.${encodeURIComponent(pid)}&code=eq.${code}`, { method: 'DELETE' });
  const rows = to.map((t) => ({
    to_pid: t, from_pid: pid, from_name: name, code, track, ts: now, seen: false,
  }));
  const ins = await pgInv('', {
    method: 'POST',
    headers: { Prefer: 'return=minimal' },
    body: JSON.stringify(rows),
  });
  if (ins.status >= 300) return reply(502, { error: 'db write failed', status: ins.status });
  return reply(200, { ok: true, sent: rows.length, code });
}

async function opInviteAck(p, now) {
  const pid = pick(p.pid || '', 40);
  const ids = safePids(p.ids, 10);
  if (!pid) return reply(400, { error: 'pid required' });
  if (ids.length) {
    await pgInv(`?to_pid=eq.${encodeURIComponent(pid)}&id=in.(${ids.join(',')})`, {
      method: 'PATCH',
      headers: { Prefer: 'return=minimal' },
      body: JSON.stringify({ seen: true }),
    });
  } else {
    await pgInv(`?to_pid=eq.${encodeURIComponent(pid)}&seen=eq.false`, {
      method: 'PATCH',
      headers: { Prefer: 'return=minimal' },
      body: JSON.stringify({ seen: true }),
    });
  }
  return reply(200, { ok: true });
}

/* =========================================================
   好友私信：仅双向好友可发；cid 由前端生成用于发送幂等/去重。
   消息按自增 id 增量拉取，read 标记已读。
   ========================================================= */
const DM_TEXT_MAX = 200;

async function opDmSend(p, now) {
  const pid = pick(p.pid || '', 40);
  const to = safePids(p.to, 1)[0] || '';
  const name = pick(p.name || '', 16).trim() || '车手';
  const text = pick(p.text || '', DM_TEXT_MAX).trim();
  const cid = pick(p.cid || '', 48);
  if (!pid) return reply(400, { error: 'pid required' });
  if (!to) return reply(400, { error: 'to required' });
  if (to === pid) return reply(400, { error: '不能给自己发私信' });
  if (!text) return reply(400, { error: '消息不能为空' });

  // 反骚扰：必须已经是好友（好友关系双向写）
  const friends = await readFriends(pid);
  if (!friends.some((f) => f.pid === to)) {
    return reply(403, { error: '还不是好友，先加好友再私聊' });
  }

  const row = {
    from_pid: pid, to_pid: to, from_name: name,
    text, cid: cid || null, ts: now, read: false,
  };
  const ins = await pgDm('', {
    method: 'POST',
    headers: { Prefer: 'return=minimal' },
    body: JSON.stringify(row),
  });
  // cid 唯一键冲突 = 客户端重试，按成功幂等返回，避免重复消息
  if (ins.status >= 300 && ins.status !== 409) {
    return reply(502, { error: 'db write failed', status: ins.status });
  }
  return reply(200, { ok: true, cid: cid || '', ts: now });
}

async function opDmPoll(p) {
  const pid = pick(p.pid || '', 40);
  if (!pid) return reply(400, { error: 'pid required' });
  let after = parseInt(p.after, 10);
  if (!isFinite(after) || after < 0) after = 0;

  // pg 兼容层不支持 or=，这里直接走参数化 SQL：我发出的 + 发给我的
  const [rows] = await pool.query(
    'SELECT id,from_pid,to_pid,from_name,text,cid,ts,`read` FROM `lb_dms`' +
    ' WHERE (to_pid = ? OR from_pid = ?) AND id > ? ORDER BY id ASC LIMIT 200',
    [pid, pid, after]
  );
  const msgs = (rows || []).map((x) => ({
    id: Number(x.id),
    cid: x.cid || '',
    from: x.from_pid,
    to: x.to_pid,
    n: x.from_name || '好友',
    m: x.text,
    ts: Number(x.ts) || 0,
    read: !!x.read,
  }));
  const maxId = msgs.reduce((mx, x) => Math.max(mx, x.id), after);

  const [unreadRows] = await pool.query(
    'SELECT from_pid AS pid, COUNT(*) AS n FROM `lb_dms`' +
    ' WHERE to_pid = ? AND `read` = 0 GROUP BY from_pid',
    [pid]
  );
  const unread = {};
  (unreadRows || []).forEach((u) => { unread[u.pid] = Number(u.n) || 0; });

  return reply(200, { ok: true, msgs, maxId, unread, now: Date.now() });
}

async function opDmRead(p) {
  const pid = pick(p.pid || '', 40);
  const peer = pick(p.peer || '', 40);
  if (!pid || !peer) return reply(400, { error: 'pid/peer required' });
  await pgDm(
    `?to_pid=eq.${encodeURIComponent(pid)}&from_pid=eq.${encodeURIComponent(peer)}&read=eq.false`,
    {
      method: 'PATCH',
      headers: { Prefer: 'return=minimal' },
      body: JSON.stringify({ read: true }),
    }
  );
  return reply(200, { ok: true });
}

/* =========================================================
   玩家账号：注册 / 登录 / 云存档（MySQL 原生实现）
   密码和密保答案均使用 scrypt + 独立盐；登录令牌只存 SHA-256 哈希。
   ========================================================= */
const crypto = require('crypto');
const USER_RE = /^[一-龥A-Za-z0-9_]{3,16}$/;
const TOKEN_TTL = 180 * 86400e3;

function hashSecret(secret) {
  const salt = crypto.randomBytes(16).toString('hex');
  const digest = crypto.scryptSync(String(secret), salt, 64).toString('hex');
  return 'scrypt$' + salt + '$' + digest;
}

function verifySecret(secret, stored) {
  try {
    const parts = String(stored || '').split('$');
    if (parts.length !== 3 || parts[0] !== 'scrypt') return false;
    const digest = crypto.scryptSync(String(secret), parts[1], 64);
    const expected = Buffer.from(parts[2], 'hex');
    return expected.length === digest.length && crypto.timingSafeEqual(digest, expected);
  } catch (e) {
    return false;
  }
}

function normAnswer(v) {
  return String(v == null ? '' : v).trim().toLowerCase().replace(/\s+/g, '');
}

function hashToken(token) {
  return crypto.createHash('sha256').update(String(token)).digest('hex');
}

function userDTO(row) {
  return { username: row.username };
}

function saveDTO(row) {
  if (!row || !row.save_data) return null;
  try {
    const data = typeof row.save_data === 'string' ? JSON.parse(row.save_data) : row.save_data;
    if (!data || typeof data !== 'object') return null;
    return { ts: Number(row.save_ts) || Number(data.ts) || 0, keys: data.keys || {} };
  } catch (e) {
    return null;
  }
}

async function issueToken(userId, now) {
  const raw = crypto.randomBytes(32).toString('hex');
  await pool.query(
    'INSERT INTO lb_user_tokens (token_hash,user_id,created_at,last_at,expires_at) VALUES (?,?,?,?,?)',
    [hashToken(raw), userId, now, now, now + TOKEN_TTL]
  );
  return raw;
}

async function authByToken(token, now, renew) {
  if (!token) return null;
  const [rows] = await pool.query(
    `SELECT u.id,u.username,u.save_data,u.save_ts,t.expires_at
       FROM lb_user_tokens t JOIN lb_users u ON u.id=t.user_id
      WHERE t.token_hash=? LIMIT 1`,
    [hashToken(token)]
  );
  const row = rows[0];
  if (!row) return null;
  if (Number(row.expires_at) < now) {
    await pool.query('DELETE FROM lb_user_tokens WHERE token_hash=?', [hashToken(token)]).catch(() => {});
    return { expired: true };
  }
  if (renew) {
    await pool.query('UPDATE lb_user_tokens SET last_at=?,expires_at=? WHERE token_hash=?',
      [now, now + TOKEN_TTL, hashToken(token)]).catch(() => {});
  }
  return row;
}

async function rpc(fn, args) {
  args = args || {};
  const now = Date.now();

  if (fn === 'nd_register') {
    const username = String(args.p_username || '').trim();
    const password = String(args.p_password || '');
    const secQ = String(args.p_sec_q || '').trim().slice(0, 60);
    const secA = normAnswer(args.p_sec_a).slice(0, 64);
    if (!USER_RE.test(username)) return { ok: false, err: '用户名需 3-16 位，可用字母、数字、下划线或中文' };
    if (password.length < 6 || password.length > 64) return { ok: false, err: '密码长度需为 6-64 位' };
    if (!secQ) return { ok: false, err: '请选择或填写密保问题' };
    if (!secA) return { ok: false, err: '请填写密保答案' };

    let userId;
    try {
      const [ret] = await pool.query(
        'INSERT INTO lb_users (username,pass_hash,sec_q,sec_a_hash,created_at,updated_at) VALUES (?,?,?,?,?,?)',
        [username, hashSecret(password), secQ, hashSecret(secA), now, now]
      );
      userId = ret.insertId;
    } catch (e) {
      if (e && (e.code === 'ER_DUP_ENTRY' || e.errno === 1062)) return { ok: false, err: '用户名已注册' };
      throw e;
    }
    const token = await issueToken(userId, now);
    return { ok: true, token, user: { username }, save: null };
  }

  if (fn === 'nd_login') {
    const username = String(args.p_username || '').trim();
    const password = String(args.p_password || '');
    const [rows] = await pool.query('SELECT * FROM lb_users WHERE username=? LIMIT 1', [username]);
    const user = rows[0];
    if (!user || !verifySecret(password, user.pass_hash)) {
      return { ok: false, err: '用户名或密码不正确' };
    }
    const token = await issueToken(user.id, now);
    return { ok: true, token, user: userDTO(user), save: saveDTO(user) };
  }

  if (fn === 'nd_load') {
    const row = await authByToken(args.p_token, now, true);
    if (!row) return { ok: false, err: '登录已过期，请重新登录' };
    if (row.expired) return { ok: false, err: '登录已过期，请重新登录' };
    return { ok: true, user: userDTO(row), save: saveDTO(row) };
  }

  if (fn === 'nd_save') {
    const row = await authByToken(args.p_token, now, true);
    if (!row || row.expired) return { ok: false, err: '登录已过期，请重新登录' };
    const data = args.p_data && typeof args.p_data === 'object' ? args.p_data : {};
    const ts = Number(data.ts) || now;
    await pool.query('UPDATE lb_users SET save_data=?,save_ts=?,updated_at=? WHERE id=?',
      [JSON.stringify(data), ts, now, row.id]);
    return { ok: true, ts };
  }

  if (fn === 'nd_logout') {
    if (args.p_token) await pool.query('DELETE FROM lb_user_tokens WHERE token_hash=?', [hashToken(args.p_token)]);
    return { ok: true };
  }

  if (fn === 'nd_secq') {
    const username = String(args.p_username || '').trim();
    const [rows] = await pool.query('SELECT sec_q FROM lb_users WHERE username=? LIMIT 1', [username]);
    if (!rows[0] || !rows[0].sec_q) return { ok: false, err: '没有这个账号' };
    return { ok: true, q: rows[0].sec_q };
  }

  if (fn === 'nd_reset') {
    const username = String(args.p_username || '').trim();
    const answer = normAnswer(args.p_sec_a);
    const newPassword = String(args.p_new_password || '');
    if (newPassword.length < 6 || newPassword.length > 64) return { ok: false, err: '新密码长度需为 6-64 位' };
    const [rows] = await pool.query('SELECT * FROM lb_users WHERE username=? LIMIT 1', [username]);
    const user = rows[0];
    if (!user || !verifySecret(answer, user.sec_a_hash)) return { ok: false, err: '密保答案不正确' };
    await pool.query('UPDATE lb_users SET pass_hash=?,updated_at=? WHERE id=?',
      [hashSecret(newPassword), now, user.id]);
    await pool.query('DELETE FROM lb_user_tokens WHERE user_id=?', [user.id]);
    return { ok: true };
  }

  if (fn === 'nd_changepwd') {
    const row = await authByToken(args.p_token, now, false);
    if (!row || row.expired) return { ok: false, err: '登录已过期，请重新登录' };
    const [fullRows] = await pool.query('SELECT pass_hash FROM lb_users WHERE id=? LIMIT 1', [row.id]);
    if (!verifySecret(args.p_old, fullRows[0] && fullRows[0].pass_hash)) {
      return { ok: false, err: '原密码不正确' };
    }
    const newPassword = String(args.p_new || '');
    if (newPassword.length < 6 || newPassword.length > 64) return { ok: false, err: '新密码长度需为 6-64 位' };
    await pool.query('UPDATE lb_users SET pass_hash=?,updated_at=? WHERE id=?',
      [hashSecret(newPassword), now, row.id]);
    return { ok: true };
  }

  return { ok: false, err: 'unknown auth op' };
}

async function opAuth(op, p) {
  const username = pick(p.username || '', 24).trim();
  const password = String(p.password == null ? '' : p.password).slice(0, 64);
  const token = pick(p.token || '', 80);

  if (op === 'authregister') {
    const secq = pick(p.secq || '', 60);
    const seca = String(p.seca == null ? '' : p.seca).slice(0, 64);
    const r = await rpc('nd_register', { p_username: username, p_password: password, p_sec_q: secq, p_sec_a: seca });
    return reply(r.ok ? 200 : 400, r);
  }
  if (op === 'authlogin') {
    const r = await rpc('nd_login', { p_username: username, p_password: password });
    return reply(r.ok ? 200 : 401, r);
  }
  if (op === 'authload') {
    const r = await rpc('nd_load', { p_token: token });
    return reply(r.ok ? 200 : 401, r);
  }
  if (op === 'authsave') {
    let data = p.data;
    if (typeof data === 'string') {
      try { data = JSON.parse(data); } catch (e) { return reply(400, { ok: false, err: '存档格式错误' }); }
    }
    if (!data || typeof data !== 'object' || Array.isArray(data)) {
      return reply(400, { ok: false, err: '存档格式错误' });
    }
    if (JSON.stringify(data).length > 280000) {
      return reply(400, { ok: false, err: '存档过大' });
    }
    const r = await rpc('nd_save', { p_token: token, p_data: data });
    return reply(r.ok ? 200 : 401, r);
  }
  if (op === 'authlogout') {
    const r = await rpc('nd_logout', { p_token: token });
    return reply(200, r);
  }
  if (op === 'authsecq') {
    const r = await rpc('nd_secq', { p_username: username });
    return reply(r.ok ? 200 : 404, r);
  }
  if (op === 'authreset') {
    const seca = String(p.seca == null ? '' : p.seca).slice(0, 64);
    const r = await rpc('nd_reset', { p_username: username, p_sec_a: seca, p_new_password: password });
    return reply(r.ok ? 200 : 400, r);
  }
  if (op === 'authchangepwd') {
    const oldPwd = String(p.old == null ? '' : p.old).slice(0, 64);
    const r = await rpc('nd_changepwd', { p_token: token, p_old: oldPwd, p_new: password });
    return reply(r.ok ? 200 : 400, r);
  }
  return reply(400, { ok: false, err: 'unknown auth op' });
}

/* =========================================================
   充值 / 点券：1 元 = 100 点券
   - 余额、订单、流水全部在 MySQL，客户端不能自报充值到账。
   - mock 渠道仅用于开发 / 演示（环境变量 PAY_MOCK_ENABLED=0 可关）。
   - 接入微信 / 支付宝后：下单走渠道，支付回调验签通过后，
     在事务里调用 creditPaidOrder() 即可，幂等由订单状态机保证。
   ========================================================= */
const CP_PER_YUAN = 100;
const PAY_MOCK_ENABLED = process.env.PAY_MOCK_ENABLED !== '0';
const PAY_MIN_FEN = 100;      // 单笔最低 1 元
const PAY_MAX_FEN = 500000;   // 单笔最高 5000 元

function genOrderNo(now) {
  const d = new Date(now);
  const p2 = (n) => String(n).padStart(2, '0');
  const ymd = '' + d.getFullYear() + p2(d.getMonth() + 1) + p2(d.getDate()) +
    p2(d.getHours()) + p2(d.getMinutes()) + p2(d.getSeconds());
  return 'ND' + ymd + crypto.randomBytes(4).toString('hex');
}

function orderDTO(r) {
  const fen = Number(r.amount_fen) || 0;
  return {
    orderNo: r.order_no,
    amountFen: fen,
    amountYuan: fen / 100,
    cp: Number(r.cp) || 0,
    channel: r.channel,
    status: r.status,
    tradeNo: r.trade_no || '',
    createdAt: Number(r.created_at) || 0,
    paidAt: Number(r.paid_at) || 0,
  };
}

async function ensureWallet(conn, userId, now) {
  await conn.query(
    'INSERT IGNORE INTO nd_wallet (user_id,cp_balance,total_cny_fen,updated_at) VALUES (?,0,0,?)',
    [userId, now]
  );
}

// 把一笔已确认收款的订单入账：行锁 + 订单状态机 + 流水，重复确认只到账一次。
// 调用方负责事务提交 / 回滚。
async function creditPaidOrder(conn, order, tradeNo, now) {
  if (order.status === 'paid') {
    const [w] = await conn.query('SELECT cp_balance FROM nd_wallet WHERE user_id=? LIMIT 1', [order.user_id]);
    return { idempotent: true, balance: w[0] ? Number(w[0].cp_balance) : Number(order.cp) || 0, order };
  }
  if (order.status !== 'pending') {
    const e = new Error('订单状态不可支付：' + order.status);
    e.code = 'BAD_STATE';
    throw e;
  }
  await ensureWallet(conn, order.user_id, now);
  await conn.query(
    `UPDATE nd_wallet
        SET cp_balance = cp_balance + ?,
            total_cny_fen = total_cny_fen + ?,
            updated_at = ?
      WHERE user_id = ?`,
    [order.cp, order.amount_fen, now, order.user_id]
  );
  const [wrows] = await conn.query('SELECT cp_balance FROM nd_wallet WHERE user_id=? LIMIT 1', [order.user_id]);
  const balance = Number(wrows[0].cp_balance) || 0;
  await conn.query(
    "UPDATE nd_orders SET status='paid', trade_no=?, paid_at=? WHERE id=? AND status='pending'",
    [tradeNo || order.trade_no || '', now, order.id]
  );
  await conn.query(
    `INSERT INTO nd_wallet_log (user_id,change_cp,balance_after,reason,order_no,remark,created_at)
     VALUES (?,?,?,'recharge',?,'',?)`,
    [order.user_id, order.cp, balance, order.order_no, now]
  );
  order.status = 'paid';
  order.paid_at = now;
  return { idempotent: false, balance, order };
}

async function opRecharge(op, p) {
  const now = Date.now();
  const token = pick(p.token || '', 80);
  const auth = await authByToken(token, now, true);
  if (!auth || auth.expired) return reply(401, { ok: false, err: '登录已过期，请重新登录' });
  const uid = auth.id;

  if (op === 'recharge_balance') {
    await pool.query(
      'INSERT IGNORE INTO nd_wallet (user_id,cp_balance,total_cny_fen,updated_at) VALUES (?,0,0,?)',
      [uid, now]
    );
    const [wrows] = await pool.query(
      'SELECT cp_balance,total_cny_fen FROM nd_wallet WHERE user_id=? LIMIT 1', [uid]
    );
    const [orders] = await pool.query(
      `SELECT order_no,amount_fen,cp,channel,status,trade_no,created_at,paid_at
         FROM nd_orders WHERE user_id=? ORDER BY id DESC LIMIT 50`, [uid]
    );
    const w = wrows[0] || {};
    return reply(200, {
      ok: true,
      cp: Number(w.cp_balance) || 0,
      totalFen: Number(w.total_cny_fen) || 0,
      rate: CP_PER_YUAN,
      mockEnabled: PAY_MOCK_ENABLED,
      orders: orders.map(orderDTO),
    });
  }

  if (op === 'recharge_create') {
    // 金额优先用整数分 amountFen；否则按元 amountYuan（最多两位小数）换算。
    let fen;
    if (p.amountFen != null && p.amountFen !== '') fen = Math.round(Number(p.amountFen));
    else fen = Math.round(Number(p.amountYuan) * 100);
    if (!isFinite(fen) || fen < PAY_MIN_FEN || fen > PAY_MAX_FEN) {
      return reply(400, { ok: false, err: '充值金额需在 1 ~ 5000 元之间' });
    }
    let channel = String(p.channel || 'mock');
    if (!['mock', 'wechat', 'alipay'].includes(channel)) channel = 'mock';
    if (channel === 'wechat' || channel === 'alipay') {
      // 真实下单需要商户号 / 密钥与异步回调；未配置前明确返回，不生成无法支付的假单。
      return reply(503, { ok: false, err: '微信 / 支付宝支付尚未开通，当前可使用演示支付', channel });
    }
    if (!PAY_MOCK_ENABLED) return reply(503, { ok: false, err: '演示支付已关闭' });

    const cp = Math.round((fen / 100) * CP_PER_YUAN);
    const orderNo = genOrderNo(now);
    await pool.query(
      `INSERT INTO nd_orders (order_no,user_id,amount_fen,cp,channel,status,created_at)
       VALUES (?,?,?,?,?,'pending',?)`,
      [orderNo, uid, fen, cp, channel, now]
    );
    return reply(200, {
      ok: true, orderNo, amountFen: fen, amountYuan: fen / 100,
      cp, channel, status: 'pending',
    });
  }

  if (op === 'recharge_pay_mock') {
    if (!PAY_MOCK_ENABLED) return reply(503, { ok: false, err: '演示支付已关闭' });
    const orderNo = pick(p.orderNo || '', 40);
    if (!orderNo) return reply(400, { ok: false, err: '缺少订单号' });

    const conn = await pool.getConnection();
    try {
      await conn.beginTransaction();
      const [ors] = await conn.query('SELECT * FROM nd_orders WHERE order_no=? FOR UPDATE', [orderNo]);
      const order = ors[0];
      if (!order || order.user_id !== uid) {
        await conn.rollback();
        return reply(404, { ok: false, err: '订单不存在' });
      }
      const r = await creditPaidOrder(conn, order, 'MOCK' + now, now);
      await conn.commit();
      return reply(200, {
        ok: true,
        idempotent: r.idempotent,
        cp: r.balance,
        gained: Number(order.cp) || 0,
        order: orderDTO(r.order),
      });
    } catch (e) {
      await conn.rollback().catch(() => {});
      if (e && e.code === 'BAD_STATE') return reply(400, { ok: false, err: e.message });
      throw e;
    } finally {
      conn.release();
    }
  }

  if (op === 'recharge_orders') {
    const [orders] = await pool.query(
      `SELECT order_no,amount_fen,cp,channel,status,trade_no,created_at,paid_at
         FROM nd_orders WHERE user_id=? ORDER BY id DESC LIMIT 50`, [uid]
    );
    return reply(200, { ok: true, orders: orders.map(orderDTO) });
  }

  return reply(400, { ok: false, err: 'unknown recharge op' });
}

exports.main = async (event) => {
  const p = readPayload(event);
  const op = String(p.op || (p.total != null ? 'submit' : 'list')).toLowerCase();
  const now = Date.now();

  try {
    if (op === 'roomlist' || op === 'room_list') return await opRoomList(p, now);
    if (op === 'roomcreate' || op === 'room_create') return await opRoomCreate(p, now);
    if (op === 'roomjoin' || op === 'room_join') return await opRoomJoin(p, now);
    if (op === 'roompoll' || op === 'room_poll') return await opRoomPoll(p, now);
    if (op === 'roomstart' || op === 'room_start') return await opRoomStart(p, now);
    if (op === 'roomrematch' || op === 'room_rematch') return await opRoomRematch(p, now);
    if (op === 'roomtrack' || op === 'room_track') return await opRoomTrack(p, now);
    if (op === 'roomleave' || op === 'room_leave') return await opRoomLeave(p, now);

    if (op.startsWith('auth')) return await opAuth(op, p);

    if (op.startsWith('recharge')) return await opRecharge(op, p);

    if (op === 'social') return await opSocial(p, now);
    if (op === 'friendadd' || op === 'friend_add') return await opFriendAdd(p, now);
    if (op === 'frienddel' || op === 'friend_del') return await opFriendDel(p, now);
    if (op === 'invite') return await opInvite(p, now);
    if (op === 'inviteack' || op === 'invite_ack') return await opInviteAck(p, now);

    if (op === 'dmsend' || op === 'dm_send') return await opDmSend(p, now);
    if (op === 'dmpoll' || op === 'dm_poll') return await opDmPoll(p, now);
    if (op === 'dmread' || op === 'dm_read') return await opDmRead(p, now);

    if (op === 'submit') {
      const track = pick(p.track || '', 32);
      const name = pick(p.name || '', 24).trim();
      const total = Math.round(Number(p.total));
      const best = Math.round(Number(p.best) || total);
      const drift = Math.floor(Number(p.drift) || 0);
      const ts = Math.round(Number(p.ts) || Date.now());

      if (!track) return reply(400, { error: 'track required' });
      if (!name) return reply(400, { error: 'name required' });
      if (!isFinite(total) || total < 5000 || total > 3600000) {
        return reply(400, { error: 'total out of range' });
      }

      const row = {
        track,
        name,
        total,
        best: isFinite(best) ? best : total,
        drift: isFinite(drift) ? drift : 0,
        model: pick(p.model || '', 16),
        color: pick(p.color || '', 16),
        ts,
        season: seasonOf(now),
      };

      const ins = await pgScores('', {
        method: 'POST',
        headers: { Prefer: 'return=representation' },
        body: JSON.stringify(row),
      });

      // 409 = 唯一键冲突（同一成绩重复上报），按成功处理
      if (ins.status >= 300 && ins.status !== 409) {
        return reply(502, {
          error: 'db write failed',
          status: ins.status,
          detail: String(ins.text || '').slice(0, 200),
        });
      }

      const meta = seasonMeta(now);
      const r = await top(track, 20, meta.season);
      const scores = r.ok ? r.scores : [];
      const rank = scores.findIndex((s) => s.ts === ts && s.name === name) + 1;
      return reply(200, { scores, rank, count: scores.length, online: true, ...meta });
    }

    // 默认：读榜
    const track = pick(p.track || 'neon', 32) || 'neon';
    const limit = Math.min(Math.max(parseInt(p.limit, 10) || 20, 1), 50);
    const meta = seasonMeta(now);
    const r = await top(track, limit, meta.season);
    if (!r.ok) return reply(502, { error: 'db read failed', status: r.status, scores: [] });
    return reply(200, { scores: r.scores, count: r.scores.length, online: true, ...meta });
  } catch (e) {
    console.error('[main]', e);
    return reply(500, { error: 'internal', detail: String((e && e.message) || e).slice(0, 200) });
  }
};

module.exports = { main: exports.main, pool };
