// New features, end to end: phone (JS) <-> server <-> PC (C# agent core with a fake
// screen/system), plus a fake OpenAI-compatible AI service and a fake push service.
// Build first:  dotnet build agent-windows/RemoteDesktop.InteropHost -c Release -o build/interop
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import crypto from 'node:crypto';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { createAppServer } from '../server/index.js';
import { RemoteSession } from '../public/js/session.js';
import { encodeFileChunk } from '../public/js/protocol.js';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const dll = path.join(root, 'build', 'interop', 'RemoteDesktop.InteropHost.dll');
const skip = fs.existsSync(dll) ? false : 'C# interop host not built (see top of this file)';

const PASSWORD = 'feature password 123';
let app, wsUrl, proc, code, filesDir, ai;
const events = [];
const pushes = [];
const aiRequests = [];

before(async () => {
  if (skip) return;
  ai = await startFakeAi();
  app = createAppServer({
    dataDir: fs.mkdtempSync(path.join(os.tmpdir(), 'prd-feat-')),
    log: () => {},
    pushSend: async (sub, payload) => {
      pushes.push({ endpoint: sub.endpoint, ...JSON.parse(payload) });
      if (sub.endpoint.includes('gone')) throw Object.assign(new Error('gone'), { statusCode: 410 });
    },
  });
  await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
  wsUrl = `ws://127.0.0.1:${app.server.address().port}`;
  filesDir = fs.mkdtempSync(path.join(os.tmpdir(), 'prd-feat-files-'));
  fs.mkdirSync(path.join(filesDir, 'Work', 'Reports'), { recursive: true });
  fs.writeFileSync(path.join(filesDir, 'Work', 'Reports', 'Quarterly Report 2026.txt'), 'Revenue grew 12%.');
  fs.writeFileSync(path.join(filesDir, 'Work', 'notes.txt'), 'call the bank');
  fs.mkdirSync(path.join(filesDir, 'uploads'));
  const stateFile = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'prd-feat-state-')), 'config.json');
  proc = spawn('dotnet', [dll, '--server', wsUrl, '--password', PASSWORD, '--state', stateFile, '--files', filesDir, '--ai-url', ai.url], { stdio: ['pipe', 'pipe', 'pipe'] });
  let stderr = '';
  proc.stderr.on('data', (d) => (stderr += d));
  const lines = createInterface({ input: proc.stdout });
  await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`C# agent did not come online.\n${stderr}`)), 30000);
    lines.on('line', (line) => {
      if (line.startsWith('READY ')) {
        code = line.split(' ')[1];
        clearTimeout(t);
        resolve();
      } else if (line.startsWith('EVENT ')) events.push(JSON.parse(line.slice(6)));
    });
    proc.on('exit', (c) => reject(new Error(`C# agent exited (${c}).\n${stderr}`)));
  });
});

after(async () => {
  if (skip) return;
  proc.stdin.end();
  proc.kill();
  await app.close();
  ai.server.close();
});

// ---------- helpers ----------

async function connect(opts = {}) {
  // Sessions closed by the previous test may still be winding down on the server (max 3 per PC).
  await waitFor(() => (app.agents.get(code)?.sessions.size ?? 0) < 3, 5000);
  const s = new RemoteSession({ wsUrl, code, password: PASSWORD, ...opts });
  const result = new Promise((resolve) => {
    s.addEventListener('identity', () => s.trust());
    s.addEventListener('open', (e) => resolve({ ok: true, session: s, welcome: e.detail }));
    s.addEventListener('close', (e) => resolve({ ok: false, session: s, close: e.detail }));
  });
  s.connect();
  return result;
}

function next(target, type, filter = () => true, timeoutMs = 10000) {
  return new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`timed out waiting for ${type}`)), timeoutMs);
    const fn = (e) => {
      if (!filter(e.detail)) return;
      clearTimeout(t);
      target.removeEventListener(type, fn);
      resolve(e.detail);
    };
    target.addEventListener(type, fn);
  });
}

let rid = 1;
function request(session, msg, replyType = null) {
  const id = rid++;
  const reply = next(session, 'message', (m) => m.rid === id && (!replyType || m.t === replyType));
  session.send({ ...msg, rid: id });
  return reply;
}

async function waitFor(cond, timeoutMs = 5000) {
  const end = Date.now() + timeoutMs;
  while (!cond()) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 20));
  }
}

// A scripted stand-in for Groq's OpenAI-compatible chat completions API.
function startFakeAi() {
  return new Promise((resolve) => {
    const server = http.createServer((req, res) => {
      let body = '';
      req.on('data', (d) => (body += d));
      req.on('end', () => {
        const json = JSON.parse(body);
        aiRequests.push({ auth: req.headers.authorization, body: json });
        const msgs = json.messages;
        const lastUser = [...msgs].reverse().find((m) => m.role === 'user').content;
        const toolResults = msgs.slice(msgs.findLastIndex((m) => m.role === 'user')).filter((m) => m.role === 'tool');
        const call = (name, args) => ({ role: 'assistant', content: null, tool_calls: [{ id: `call_${toolResults.length}`, type: 'function', function: { name, arguments: JSON.stringify(args) } }] });
        const say = (content) => ({ role: 'assistant', content });
        let message;
        if (lastUser.includes('report')) {
          if (toolResults.length === 0) message = call('search_files', { query: 'quarterly report' });
          else if (toolResults.length === 1) message = call('send_file_to_phone', { path: JSON.parse(toolResults[0].content)[0].path });
          else message = say('Sent **Quarterly Report 2026.txt** from Work\\Reports to your phone.');
        } else if (lastUser.includes('close')) {
          if (toolResults.length === 0) message = call('close_app', { pid: 101 });
          else message = say(toolResults[0].content.includes('declined') ? 'OK, I left Notepad open.' : 'Closed Notepad.');
        } else {
          message = say('Hello from the fake AI.');
        }
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ choices: [{ index: 0, message, finish_reason: message.tool_calls ? 'tool_calls' : 'stop' }] }));
      });
    });
    server.listen(0, '127.0.0.1', () => resolve({ server, url: `http://127.0.0.1:${server.address().port}` }));
  });
}

// ---------- tests ----------

test('owner welcome lists features; guest-only features are off', { skip }, async () => {
  const { ok, session, welcome } = await connect({ device: 'phone-A' });
  assert.ok(ok);
  assert.equal(welcome.role, 'owner');
  assert.equal(welcome.ai, true);
  for (const f of ['actions', 'status', 'search', 'upload', 'clipboard', 'guests', 'alerts', 'ai']) assert.ok(welcome.features.includes(f), f);
  session.close();
});

test('quick actions, status, apps and clipboard', { skip }, async () => {
  const { session } = await connect();
  events.length = 0;
  assert.equal((await request(session, { t: 'action', name: 'vol-up' })).ok, true);
  assert.equal((await request(session, { t: 'action', name: 'alarm-start' })).ok, true);
  const bad = await request(session, { t: 'action', name: 'format-disk' });
  assert.equal(bad.ok, false);
  await waitFor(() => events.filter((e) => e.type === 'action').length === 2);
  assert.deepEqual(events.filter((e) => e.type === 'action').map((e) => e.name), ['vol-up', 'alarm-start']);

  const info = await request(session, { t: 'sysinfo' });
  assert.equal(info.ok, true);
  assert.equal(info.battery.percent, 76);
  assert.equal(info.disks[0].name, 'C:');

  const apps = await request(session, { t: 'apps' });
  assert.deepEqual(apps.apps.map((a) => a.pid), [101, 202]);
  assert.equal((await request(session, { t: 'app-close', pid: 101 })).ok, true);
  assert.equal((await request(session, { t: 'app-close', pid: 999 })).ok, false);

  assert.equal((await request(session, { t: 'clip-set', text: 'from my phone ✓' })).ok, true);
  assert.equal((await request(session, { t: 'clip-get' }, 'clip')).text, 'from my phone ✓');
  session.close();
});

test('file search streams results and finishes', { skip }, async () => {
  const { session } = await connect();
  const id = rid++;
  const hits = [];
  const done = new Promise((resolve) => {
    session.addEventListener('message', (e) => {
      if (e.detail.rid !== id) return;
      hits.push(...e.detail.items);
      if (e.detail.done) resolve();
    });
  });
  session.send({ t: 'fs-search', rid: id, q: 'report 2026' });
  await done;
  assert.deepEqual(hits.map((h) => h.n), ['Quarterly Report 2026.txt']);
  assert.ok(hits[0].path.endsWith(path.join('Work', 'Reports', 'Quarterly Report 2026.txt')));
  session.close();
});

test('upload from phone to PC, with flow control and name clash handling', { skip }, async () => {
  const { session } = await connect();
  const data = crypto.randomBytes(700 * 1024 + 5);
  for (const expectedName of ['photo.jpg', 'photo (2).jpg']) {
    const ready = await request(session, { t: 'up-start', name: 'photo.jpg', size: data.length }, 'up-ready');
    assert.ok(ready.path.endsWith(expectedName), ready.path);
    const chunk = 256 * 1024;
    let acks = 0;
    const onAck = (e) => e.detail.t === 'up-ack' && e.detail.rid === ready.rid && acks++;
    session.addEventListener('message', onAck);
    for (let off = 0, n = 0; off < data.length; off += chunk, n++) {
      await waitFor(() => n - acks < 8); // at most 8 chunks in flight
      await session.sendPlain(encodeFileChunk(ready.rid, data.subarray(off, off + chunk)));
    }
    const done = next(session, 'message', (m) => m.rid === ready.rid && (m.t === 'up-done' || m.t === 'up-error'));
    session.send({ t: 'up-end', rid: ready.rid });
    const result = await done;
    session.removeEventListener('message', onAck);
    assert.equal(result.t, 'up-done', result.error);
    assert.ok(fs.readFileSync(result.path).equals(data));
  }
  session.close();
});

test('guest links: view-only guest sees the screen but cannot control; revoking ends access', { skip }, async () => {
  const owner = (await connect()).session;
  const guest = await request(owner, { t: 'guest-create', hours: 2, perm: 'view', label: 'Mum' }, 'guest');
  assert.equal(guest.perm, 'view');
  assert.ok(guest.expires > Date.now() + 3600_000);

  const g = await connect({ password: null, guest: { id: guest.id, secret: guest.secret } });
  assert.equal(g.ok, true, g.close?.message);
  assert.equal(g.welcome.role, 'guest');
  assert.deepEqual(g.welcome.features, ['screen']);
  await next(g.session, 'frame');
  events.length = 0;
  g.session.send({ t: 'mouse', k: 'down', x: 0.5, y: 0.5, b: 0 });
  g.session.send({ t: 'sysinfo', rid: 5 });
  await new Promise((r) => setTimeout(r, 300));
  assert.deepEqual(events, [], 'view-only guest input ignored');

  const list = await request(owner, { t: 'guest-list' }, 'guests');
  assert.deepEqual(list.guests.map((x) => x.label), ['Mum']);
  assert.equal((await request(owner, { t: 'guest-revoke', id: guest.id })).ok, true);
  const closed = next(g.session, 'close');
  g.session.send({ t: 'mouse', k: 'move', x: 0.1, y: 0.1 });
  await closed;

  const again = await connect({ password: null, guest: { id: guest.id, secret: guest.secret } });
  assert.equal(again.ok, false);
  assert.equal(again.close.reason, 'guest-expired');

  const wrong = await request(owner, { t: 'guest-create', hours: 1, perm: 'control', label: 'Friend' }, 'guest');
  const bad = await connect({ password: null, guest: { id: wrong.id, secret: 'AAAAAAAAAAAAAAAAAAAAAA' } });
  assert.equal(bad.ok, false, 'a wrong secret is refused');
  owner.close();
});

test('security alerts go to other phones, not the one connecting', { skip }, async () => {
  const a = (await connect({ device: 'phone-A' })).session;
  const sub = { endpoint: 'https://push.example/A', keys: { p256dh: 'BPk', auth: 'xyz' } };
  assert.equal((await request(a, { t: 'alerts', sub })).ok, true);
  const gone = { endpoint: 'https://push.example/gone', keys: { p256dh: 'BPk', auth: 'xyz' } };
  const c = (await connect({ device: 'phone-C' })).session;
  assert.equal((await request(c, { t: 'alerts', sub: gone })).ok, true);
  c.close();
  pushes.length = 0;

  const b = await connect({ device: 'phone-B' });
  await waitFor(() => pushes.some((p) => p.title === 'Phone connected'));
  assert.ok(pushes.every((p) => p.endpoint !== 'https://push.example/B'));

  pushes.length = 0;
  const wrong = await connect({ password: 'definitely wrong', device: 'phone-X' });
  assert.equal(wrong.ok, false);
  await waitFor(() => pushes.some((p) => p.title === 'Wrong password' && p.endpoint === sub.endpoint));

  // The expired subscription was removed after the push service said it's gone.
  pushes.length = 0;
  const d = await connect({ device: 'phone-D' });
  await waitFor(() => pushes.length > 0);
  await new Promise((r) => setTimeout(r, 300));
  assert.ok(!pushes.some((p) => p.endpoint.includes('gone')), 'gone subscription dropped');
  for (const s of [a, b.session, d.session]) s.close();
});

test('AI assistant: finds a file and sends it to the phone', { skip }, async () => {
  const c = await connect();
  assert.equal(c.ok, true, c.close?.message);
  const { session } = c;
  const steps = [];
  session.addEventListener('message', (e) => e.detail.t === 'ai-step' && steps.push(e.detail.label));
  const offer = next(session, 'message', (m) => m.t === 'file-offer');
  const start = next(session, 'message', (m) => m.t === 'file-start');
  const id = rid++;
  const replyP = next(session, 'message', (m) => m.rid === id && (m.t === 'ai-reply' || m.t === 'ai-error'), 20000);
  session.send({ t: 'ai', rid: id, text: 'send me the quarterly report' });
  const reply = await replyP;
  assert.equal(reply.t, 'ai-reply', JSON.stringify(reply));
  assert.match(reply.text, /Quarterly Report 2026/);
  assert.equal((await offer).name, 'Quarterly Report 2026.txt');
  assert.equal((await start).size, 'Revenue grew 12%.'.length);
  assert.deepEqual(steps, ['Searching for “quarterly report”', 'Sending Quarterly Report 2026.txt to your phone']);
  const last = aiRequests.at(-1);
  assert.equal(last.auth, 'Bearer test-key');
  assert.equal(last.body.model, 'openai/gpt-oss-120b');
  assert.ok(last.body.tools.some((t) => t.function.name === 'send_file_to_phone'));
  session.close();
});

test('AI assistant asks before risky actions and respects "no"', { skip }, async () => {
  const { session } = await connect();
  events.length = 0;
  session.addEventListener('message', (e) => {
    if (e.detail.t === 'ai-ask') session.send({ t: 'ai-confirm', cid: e.detail.cid, ok: false });
  });
  const ask = next(session, 'message', (m) => m.t === 'ai-ask');
  const id = rid++;
  const replyP = next(session, 'message', (m) => m.rid === id && (m.t === 'ai-reply' || m.t === 'ai-error'), 20000);
  session.send({ t: 'ai', rid: id, text: 'close notepad' });
  const reply = await replyP;
  assert.match((await ask).text, /Close notes\.txt - Notepad\?/);
  assert.equal(reply.text, 'OK, I left Notepad open.');
  assert.ok(!events.some((e) => e.type === 'close'), 'app was not closed');
  session.close();
});
