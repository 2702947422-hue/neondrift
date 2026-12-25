'use strict';

/* 从腾讯云 CloudBase PostgreSQL 的 PostgREST 接口导出六张业务表为 JSON。
   前提：CB_PUBLISHABLE_KEY 仍有这些表的 SELECT 权限。
   用法：
     CB_ENV_ID=xxx CB_PUBLISHABLE_KEY=xxx node export-pg-json.js > pg-export.json
*/

const ENV_ID = process.env.CB_ENV_ID || 'realistic-quelea-d5ex4dk9ff7c89e';
const KEY = process.env.CB_PUBLISHABLE_KEY || '';
const OUT = process.env.OUT_FILE || '';
const fs = require('fs');

const TABLES = [
  'lb_scores',
  'lb_rooms',
  'lb_room_players',
  'lb_players',
  'lb_friends',
  'lb_invites',
];

if (!KEY) {
  console.error('缺少 CB_PUBLISHABLE_KEY');
  process.exit(1);
}

async function exportTable(name) {
  const base = `https://${ENV_ID}.api.tcloudbasegateway.com/v1/rdb/rest/${name}`;
  const limit = 1000;
  let offset = 0;
  const rows = [];
  for (;;) {
    const url = `${base}?select=*&limit=${limit}&offset=${offset}`;
    const res = await fetch(url, {
      headers: { Authorization: `Bearer ${KEY}`, Accept: 'application/json' },
    });
    if (!res.ok) {
      const text = await res.text();
      throw new Error(`${name} 导出失败 HTTP ${res.status}: ${text.slice(0, 300)}`);
    }
    const batch = await res.json();
    if (!Array.isArray(batch)) throw new Error(`${name} 返回不是数组`);
    rows.push(...batch);
    process.stderr.write(`${name}: ${rows.length}\r`);
    if (batch.length < limit) break;
    offset += limit;
  }
  process.stderr.write(`\n`);
  return rows;
}

(async () => {
  const result = { exportedAt: new Date().toISOString(), envId: ENV_ID, tables: {} };
  for (const t of TABLES) result.tables[t] = await exportTable(t);
  const json = JSON.stringify(result);
  if (OUT) fs.writeFileSync(OUT, json);
  else process.stdout.write(json);
  console.error('导出完成：' + (OUT || 'stdout'));
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
