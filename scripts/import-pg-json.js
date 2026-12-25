'use strict';

/* 把 export-pg-json.js 导出的业务数据导入 RDS MySQL。
   重复主键/唯一键使用 INSERT IGNORE，可重复执行。
   注意：原 CloudBase 账号密码/云存档在 PostgreSQL RPC 与账号表中，
   若发布密钥无权读取账号表，本脚本不会迁移账号，需要单独导出或让玩家重置密码。

   用法：
     DB_HOST=... DB_USER=... DB_PASSWORD=... DB_NAME=neondrift \
       node import-pg-json.js pg-export.json
*/

const fs = require('fs');
const path = require('path');
const mysql = require(path.join(__dirname, '..', 'api', 'node_modules', 'mysql2', 'promise'));

const FILE = process.argv[2];
if (!FILE) {
  console.error('用法: node import-pg-json.js <pg-export.json>');
  process.exit(1);
}

const COLUMNS = {
  lb_rooms: ['id', 'track', 'laps', 'state', 'host', 'start_at', 'created_at', 'updated_at'],
  lb_room_players: ['room', 'pid', 'name', 'model', 'color', 'lap', 'prog', 't_ms', 'fin', 'seen_at'],
  lb_scores: ['track', 'name', 'total', 'best', 'drift', 'model', 'color', 'ts', 'season'],
  lb_players: ['pid', 'name', 'code', 'room', 'seen_at'],
  lb_friends: ['owner', 'friend', 'friend_name', 'ts'],
  lb_invites: ['id', 'to_pid', 'from_pid', 'from_name', 'code', 'track', 'ts', 'seen'],
};
const ORDER = ['lb_rooms', 'lb_room_players', 'lb_scores', 'lb_players', 'lb_friends', 'lb_invites'];
const BOOL = { lb_room_players: new Set(['fin']), lb_invites: new Set(['seen']) };

function cast(table, col, v) {
  if (v === undefined) return null;
  if (BOOL[table] && BOOL[table].has(col)) return v === true || v === 1 || v === 'true' ? 1 : 0;
  return v;
}

(async () => {
  const raw = JSON.parse(fs.readFileSync(FILE, 'utf8'));
  const tables = raw.tables || raw;
  const pool = mysql.createPool({
    host: process.env.DB_HOST || '127.0.0.1',
    port: Number(process.env.DB_PORT || 3306),
    user: process.env.DB_USER || 'neondrift',
    password: process.env.DB_PASSWORD || '',
    database: process.env.DB_NAME || 'neondrift',
    charset: 'utf8mb4',
    multipleStatements: false,
  });

  for (const table of ORDER) {
    const rows = Array.isArray(tables[table]) ? tables[table] : [];
    if (!rows.length) {
      console.log(`${table}: 0 行，跳过`);
      continue;
    }
    const cols = COLUMNS[table];
    let affected = 0;
    for (let i = 0; i < rows.length; i += 500) {
      const batch = rows.slice(i, i + 500).map((r) => cols.map((c) => cast(table, c, r[c])));
      const sql = `INSERT IGNORE INTO \`${table}\` (` +
        cols.map((c) => `\`${c}\``).join(',') +
        ') VALUES ?';
      const [ret] = await pool.query(sql, [batch]);
      affected += ret.affectedRows || 0;
    }
    console.log(`${table}: 源 ${rows.length} 行，写入/忽略影响 ${affected} 行`);
  }

  await pool.end();
  console.log('导入完成');
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
