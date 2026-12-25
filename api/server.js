'use strict';

/* ECS 裸机 / systemd 运行入口：把 CloudBase 事件函数包成普通 HTTP 服务。
   Nginx 将 /lbapi 反代到 127.0.0.1:8787。 */

const http = require('http');
const { main, pool } = require('./index');

const PORT = Number(process.env.PORT || 8787);
const HOST = process.env.HOST || '127.0.0.1';
const MAX_BODY = 1024 * 1024; // 云存档上限约 280KB，1MB 足够

const CORS = {
  'Access-Control-Allow-Origin': process.env.CORS_ORIGIN || '*',
  'Access-Control-Allow-Methods': 'GET,POST,OPTIONS',
  'Access-Control-Allow-Headers': 'Content-Type,Prefer,X-Requested-With',
  'Access-Control-Max-Age': '86400',
};

function send(res, status, body, headers) {
  const buf = Buffer.isBuffer(body) ? body : Buffer.from(body || '', 'utf8');
  res.writeHead(status, {
    ...CORS,
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': buf.length,
    ...(headers || {}),
  });
  res.end(buf);
}

const server = http.createServer(async (req, res) => {
  if (req.method === 'OPTIONS') {
    res.writeHead(204, CORS);
    res.end();
    return;
  }

  const url = req.url || '/';
  if (req.method === 'GET' && (url === '/healthz' || url === '/lbapi/healthz')) {
    try {
      await pool.query('SELECT 1');
      send(res, 200, JSON.stringify({ ok: true, db: true, ts: Date.now() }));
    } catch (e) {
      send(res, 503, JSON.stringify({ ok: false, db: false, error: String(e.message || e).slice(0, 120) }));
    }
    return;
  }

  if (req.method !== 'POST') {
    send(res, 404, JSON.stringify({ ok: false, error: 'not found' }));
    return;
  }

  let size = 0;
  const chunks = [];
  let aborted = false;
  req.on('data', (chunk) => {
    size += chunk.length;
    if (size > MAX_BODY) {
      aborted = true;
      send(res, 413, JSON.stringify({ ok: false, error: '请求体过大' }));
      req.destroy();
      return;
    }
    chunks.push(chunk);
  });

  req.on('end', async () => {
    if (aborted) return;
    const raw = Buffer.concat(chunks).toString('utf8');
    try {
      const out = await main({
        body: raw,
        isBase64Encoded: false,
        httpMethod: 'POST',
        path: url,
        headers: req.headers,
      });
      const headers = { ...CORS, ...(out.headers || {}) };
      res.writeHead(out.statusCode || 200, headers);
      res.end(out.body || '');
    } catch (e) {
      console.error('[http]', e);
      send(res, 500, JSON.stringify({ ok: false, error: 'internal' }));
    }
  });

  req.on('error', () => {
    if (!res.headersSent) send(res, 400, JSON.stringify({ ok: false, error: 'bad request' }));
  });
});

server.listen(PORT, HOST, () => {
  console.log(`[neondrift-lbapi] listening on http://${HOST}:${PORT}`);
});

async function shutdown(signal) {
  console.log(`[neondrift-lbapi] ${signal}, closing...`);
  server.close(() => {});
  try { await pool.end(); } catch (e) {}
  process.exit(0);
}
process.on('SIGINT', () => shutdown('SIGINT'));
process.on('SIGTERM', () => shutdown('SIGTERM'));
