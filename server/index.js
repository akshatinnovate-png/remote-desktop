// Connection server: serves the phone web app and connects phones to PCs.
//
// It never sees passwords or screen contents. A PC ("agent") keeps a control
// socket open and proves it owns its code with its identity key. When a phone
// asks for that code, the server asks the agent to open a relay socket and then
// pipes bytes between the phone and the agent. Everything inside the pipe is
// end-to-end encrypted (see docs/PROTOCOL.md).

import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { WebSocketServer, WebSocket } from 'ws';
import { Registry } from './registry.js';
import { RateLimiter } from './ratelimit.js';
import { loadVapidKeys, PushSender, validSubscription } from './push.js';
import { DeviceHub } from './devices.js';
import { normalizeCode, registerSignedData, verify, unb64, PROTOCOL_VERSION } from '../public/js/protocol.js';

const here = path.dirname(fileURLToPath(import.meta.url));

const MIME = {
  '.woff2': 'font/woff2',
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.webmanifest': 'application/manifest+json; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.ico': 'image/x-icon',
  '.txt': 'text/plain; charset=utf-8',
};

const SECURITY_HEADERS = {
  'Content-Security-Policy':
    "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'",
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
  'X-Frame-Options': 'DENY',
  'Permissions-Policy': 'camera=(), microphone=(self), geolocation=()',
};

const MAX_SESSIONS_PER_AGENT = 3;
const PENDING_TIMEOUT_MS = 15000;
const REGISTER_TIMEOUT_MS = 10000;
const HEARTBEAT_MS = 25000;
const PIPE_HIGH_WATER = 8 * 1024 * 1024;
const PIPE_LOW_WATER = 1024 * 1024;

export function createAppServer({
  dataDir = process.env.DATA_DIR ?? path.join(here, '..', 'data'),
  publicDir = path.join(here, '..', 'public'),
  trustProxy = process.env.TRUST_PROXY === '1',
  allowedOrigins = (process.env.ALLOWED_ORIGINS ?? '').split(',').filter(Boolean),
  log = (...args) => console.log(new Date().toISOString(), ...args),
  pushSend, // for tests: replaces the real Web Push delivery
} = {}) {
  const registry = new Registry(dataDir);
  const vapid = loadVapidKeys(dataDir, process.env, log);
  const push = new PushSender({ keys: vapid, ...(pushSend ? { send: pushSend } : {}) });
  const alertLimiter = new RateLimiter({ limit: 60, windowMs: 3_600_000 });
  const hub = new DeviceHub({ dataDir, registry, log });
  const deviceLimiter = new RateLimiter({ limit: 30, windowMs: 60_000 });
  const phoneLimiter = new RateLimiter({ limit: 30, windowMs: 60_000 });
  const agentLimiter = new RateLimiter({ limit: 30, windowMs: 60_000 });
  const newCodeLimiter = new RateLimiter({ limit: 10, windowMs: 3_600_000 });

  const agents = new Map(); // code -> { ws, sessions: Set<sid> }
  const pending = new Map(); // sid -> { phone, token, code, timer }

  const server = http.createServer((req, res) => {
    if (req.url === '/api/push-key' && req.method === 'GET') {
      res.writeHead(200, { ...SECURITY_HEADERS, 'Content-Type': 'application/json', 'Cache-Control': 'no-store' }).end(JSON.stringify({ key: vapid.publicKey }));
      return;
    }
    serveStatic(req, res, publicDir);
  });

  const agentWss = new WebSocketServer({ noServer: true, maxPayload: 64 * 1024 });
  // (notify messages carry a push subscription, well under 64 KB)
  const phoneWss = new WebSocketServer({ noServer: true, maxPayload: 4 * 1024 * 1024 });
  const relayWss = new WebSocketServer({ noServer: true, maxPayload: 16 * 1024 * 1024 });
  // Phones send screen frames (a JPEG, base64, up to ~700 KB) on this socket.
  const deviceWss = new WebSocketServer({ noServer: true, maxPayload: 1024 * 1024 });
  // PC commands can carry an alert photo (a small JPEG).
  const ownerWss = new WebSocketServer({ noServer: true, maxPayload: 512 * 1024 });
  const allWss = [agentWss, phoneWss, relayWss, deviceWss, ownerWss];

  const clientIp = (req) => {
    if (trustProxy) {
      const fwd = req.headers['x-forwarded-for'];
      if (typeof fwd === 'string' && fwd) return fwd.split(',')[0].trim();
    }
    return req.socket.remoteAddress ?? 'unknown';
  };

  const originAllowed = (req) => {
    const origin = req.headers.origin;
    if (!origin) return true; // non-browser clients
    try {
      const o = new URL(origin);
      if (o.host === req.headers.host) return true;
      return allowedOrigins.includes(o.origin);
    } catch {
      return false;
    }
  };

  server.on('upgrade', (req, socket, head) => {
    let url;
    try {
      url = new URL(req.url, 'http://localhost');
    } catch {
      socket.destroy();
      return;
    }
    const ip = clientIp(req);
    const reject = (status) => {
      socket.write(`HTTP/1.1 ${status}\r\nConnection: close\r\n\r\n`);
      socket.destroy();
    };
    if (url.pathname === '/ws/agent') {
      if (!agentLimiter.take(ip)) return reject('429 Too Many Requests');
      agentWss.handleUpgrade(req, socket, head, (ws) => onAgent(ws, ip));
    } else if (url.pathname === '/ws/phone') {
      if (!originAllowed(req)) return reject('403 Forbidden');
      if (!phoneLimiter.take(ip)) return reject('429 Too Many Requests');
      phoneWss.handleUpgrade(req, socket, head, (ws) => onPhone(ws, url.searchParams.get('code'), ip));
    } else if (url.pathname === '/ws/device') {
      if (!deviceLimiter.take(ip)) return reject('429 Too Many Requests');
      deviceWss.handleUpgrade(req, socket, head, (ws) => {
        markAlive(ws);
        hub.onDevice(ws);
      });
    } else if (url.pathname === '/ws/owner') {
      if (!deviceLimiter.take(ip)) return reject('429 Too Many Requests');
      ownerWss.handleUpgrade(req, socket, head, (ws) => {
        markAlive(ws);
        hub.onOwner(ws);
      });
    } else if (url.pathname === '/ws/relay') {
      relayWss.handleUpgrade(req, socket, head, (ws) => onRelay(ws, url.searchParams.get('sid'), url.searchParams.get('token')));
    } else {
      reject('404 Not Found');
    }
  });

  // ----- agents -----

  function onAgent(ws, ip) {
    markAlive(ws);
    const nonce = crypto.randomBytes(32);
    let code = null;
    const timer = setTimeout(() => ws.close(4008, 'register timeout'), REGISTER_TIMEOUT_MS);
    sendJson(ws, { t: 'challenge', v: PROTOCOL_VERSION, nonce: nonce.toString('base64') });

    ws.on('message', async (data, isBinary) => {
      const msg = !isBinary && parseJson(data);
      if (!msg) return ws.close(4000, 'bad message');

      if (msg.t === 'register' && code === null) {
        clearTimeout(timer);
        const wanted = normalizeCode(msg.code);
        let idKey;
        let sig;
        try {
          idKey = unb64(msg.idKey);
          sig = unb64(msg.sig);
        } catch {
          return ws.close(4000, 'bad register');
        }
        if (!wanted || idKey.length !== 65) return ws.close(4000, 'bad register');
        if (!(await verify(idKey, sig, registerSignedData(nonce, wanted)))) {
          sendJson(ws, { t: 'register-failed', reason: 'bad-signature' });
          return ws.close(4003, 'bad signature');
        }
        const isNew = !registry.get(wanted);
        if (isNew && !newCodeLimiter.take(ip)) {
          sendJson(ws, { t: 'register-failed', reason: 'rate-limited' });
          return ws.close(4029, 'rate limited');
        }
        if (registry.claim(wanted, msg.idKey) === 'taken') {
          sendJson(ws, { t: 'register-failed', reason: 'code-taken' });
          return ws.close(4009, 'code taken');
        }
        const old = agents.get(wanted);
        if (old && old.ws !== ws) old.ws.close(4001, 'replaced by newer connection');
        code = wanted;
        agents.set(code, { ws, sessions: new Set() });
        sendJson(ws, { t: 'registered', code });
        log(`[agent] online ${code}`);
      } else if (msg.t === 'notify' && code) {
        // Security alert from the PC to one of its subscribed phones.
        if (!validSubscription(msg.sub) || !alertLimiter.take(code)) return;
        const title = String(msg.title ?? '').slice(0, 80);
        const body = String(msg.body ?? '').slice(0, 300);
        const result = await push.send(msg.sub, { title, body });
        if (result === 'gone') sendJson(ws, { t: 'notify-gone', endpoint: msg.sub.endpoint });
      } else if (msg.t === 'reject' && code) {
        const p = pending.get(msg.sid);
        if (p && p.code === code) {
          finishPending(msg.sid);
          sendJson(p.phone, { srv: msg.reason === 'busy' ? 'busy' : 'rejected' });
          p.phone.close(1000);
        }
      }
    });

    ws.on('close', () => {
      clearTimeout(timer);
      if (code && agents.get(code)?.ws === ws) {
        agents.delete(code);
        log(`[agent] offline ${code}`);
      }
    });
    ws.on('error', () => {});
  }

  // ----- phones -----

  function onPhone(ws, rawCode, ip) {
    markAlive(ws);
    ws.on('error', () => {});
    const code = normalizeCode(rawCode);
    if (!code) {
      sendJson(ws, { srv: 'bad-code' });
      return ws.close(1000);
    }
    const agent = agents.get(code);
    if (!agent) {
      sendJson(ws, { srv: 'offline' });
      return ws.close(1000);
    }
    if (agent.sessions.size >= MAX_SESSIONS_PER_AGENT) {
      sendJson(ws, { srv: 'busy' });
      return ws.close(1000);
    }

    const sid = crypto.randomBytes(16).toString('hex');
    const token = crypto.randomBytes(32).toString('hex');
    const timer = setTimeout(() => {
      if (!pending.has(sid)) return;
      finishPending(sid);
      sendJson(ws, { srv: 'timeout' });
      ws.close(1000);
    }, PENDING_TIMEOUT_MS);
    pending.set(sid, { phone: ws, token, code, timer });
    agent.sessions.add(sid);

    ws.on('close', () => {
      if (pending.has(sid)) finishPending(sid);
    });
    sendJson(ws, { srv: 'waiting' });
    sendJson(agent.ws, { t: 'session', sid, token, ip });
  }

  function finishPending(sid) {
    const p = pending.get(sid);
    if (!p) return;
    clearTimeout(p.timer);
    pending.delete(sid);
    agents.get(p.code)?.sessions.delete(sid);
  }

  // ----- relay -----

  function onRelay(ws, sid, token) {
    markAlive(ws);
    ws.on('error', () => {});
    const p = sid && pending.get(sid);
    const ok =
      p && typeof token === 'string' && token.length === p.token.length && crypto.timingSafeEqual(Buffer.from(token), Buffer.from(p.token));
    if (!ok) return ws.close(4404, 'unknown session');

    clearTimeout(p.timer);
    pending.delete(sid);
    const { phone, code } = p;
    if (phone.readyState !== WebSocket.OPEN) {
      agents.get(code)?.sessions.delete(sid);
      return ws.close(1000);
    }
    sendJson(phone, { srv: 'ready' });
    pipe(phone, ws, () => agents.get(code)?.sessions.delete(sid));
    log(`[session] started for ${code}`);
  }

  function pipe(a, b, onEnd) {
    let ended = false;
    const end = () => {
      if (ended) return;
      ended = true;
      onEnd();
      for (const s of [a, b]) if (s.readyState === WebSocket.OPEN || s.readyState === WebSocket.CONNECTING) s.close(1000);
    };
    const forward = (src, dst) => {
      src.on('message', (data, isBinary) => {
        if (dst.readyState !== WebSocket.OPEN) return;
        dst.send(data, { binary: isBinary });
        if (dst.bufferedAmount > PIPE_HIGH_WATER && !src.isPaused) {
          src.pause();
          const check = setInterval(() => {
            if (dst.readyState !== WebSocket.OPEN || dst.bufferedAmount < PIPE_LOW_WATER) {
              clearInterval(check);
              if (src.readyState === WebSocket.OPEN) src.resume();
            }
          }, 20);
        }
      });
      src.on('close', end);
    };
    forward(a, b);
    forward(b, a);
  }

  // ----- heartbeat -----

  function markAlive(ws) {
    ws.isAlive = true;
    ws.on('pong', () => {
      ws.isAlive = true;
    });
  }

  const heartbeat = setInterval(() => {
    for (const wss of allWss) {
      for (const ws of wss.clients) {
        if (!ws.isAlive) {
          ws.terminate();
          continue;
        }
        ws.isAlive = false;
        ws.ping();
      }
    }
  }, HEARTBEAT_MS);
  heartbeat.unref();

  async function close() {
    clearInterval(heartbeat);
    for (const l of [phoneLimiter, agentLimiter, newCodeLimiter, alertLimiter, deviceLimiter]) l.stop();
    hub.stop();
    for (const wss of allWss) for (const ws of wss.clients) ws.terminate();
    await new Promise((resolve) => server.close(resolve));
  }

  return { server, close, registry, agents, hub };
}

function sendJson(ws, obj) {
  if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
}

function parseJson(data) {
  try {
    const v = JSON.parse(data.toString('utf8'));
    return v && typeof v === 'object' ? v : null;
  } catch {
    return null;
  }
}

function serveStatic(req, res, publicDir) {
  const headers = { ...SECURITY_HEADERS };
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.writeHead(405, headers).end();
    return;
  }
  let pathname;
  try {
    pathname = decodeURIComponent(new URL(req.url, 'http://localhost').pathname);
  } catch {
    res.writeHead(400, headers).end();
    return;
  }
  if (pathname === '/healthz') {
    res.writeHead(200, { ...headers, 'Content-Type': 'text/plain' }).end('ok');
    return;
  }
  if (pathname === '/') pathname = '/index.html';
  const file = path.join(publicDir, path.normalize(pathname));
  if (!file.startsWith(publicDir + path.sep)) {
    res.writeHead(404, headers).end();
    return;
  }
  fs.stat(file, (err, st) => {
    if (err || !st.isFile()) {
      res.writeHead(404, { ...headers, 'Content-Type': 'text/plain' }).end('Not found');
      return;
    }
    const ext = path.extname(file);
    res.writeHead(200, {
      ...headers,
      'Content-Type': MIME[ext] ?? 'application/octet-stream',
      'Content-Length': st.size,
      'Cache-Control': ext === '.html' || pathname === '/sw.js' ? 'no-cache' : 'public, max-age=300',
    });
    if (req.method === 'HEAD') return res.end();
    fs.createReadStream(file).pipe(res);
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const port = Number(process.env.PORT ?? 8080);
  const { server } = createAppServer();
  server.listen(port, () => console.log(`Remote desktop server listening on http://localhost:${port}`));
}
