// End-to-end: real server + mock PC + phone session, all over real WebSockets.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { createAppServer } from '../server/index.js';
import { Agent, setupState } from '../tools/agent-core.js';
import { MockHost } from '../tools/mock-agent.js';
import { RemoteSession } from '../public/js/session.js';

const PASSWORD = 'correct horse battery';
let app;
let wsUrl;
let agent;
let host;
let state;
let filesDir;
const quiet = () => {};

before(async () => {
  const dataDir = fs.mkdtempSync(path.join(os.tmpdir(), 'prd-data-'));
  filesDir = fs.mkdtempSync(path.join(os.tmpdir(), 'prd-files-'));
  fs.writeFileSync(path.join(filesDir, 'notes.txt'), 'hello from the pc');
  fs.mkdirSync(path.join(filesDir, 'docs'));
  fs.writeFileSync(path.join(filesDir, 'docs', 'big.bin'), crypto.randomBytes(3 * 1024 * 1024 + 123));

  app = createAppServer({ dataDir, log: quiet });
  await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
  wsUrl = `ws://127.0.0.1:${app.server.address().port}`;

  state = await setupState(null, { password: PASSWORD });
  host = new MockHost({ filesRoot: filesDir, log: quiet });
  agent = new Agent({ serverUrl: wsUrl, state, host, log: quiet });
  await agent.start();
});

after(async () => {
  agent.stop();
  await app.close();
});

// Connects a phone session and resolves when it opens or closes.
function connect({ password = PASSWORD, code = state.code, pinnedIdKey = null, autoTrust = true } = {}) {
  const s = new RemoteSession({ wsUrl, code, password, pinnedIdKey });
  const result = new Promise((resolve) => {
    s.addEventListener('identity', (e) => {
      s.identityEvent = e.detail;
      if (autoTrust) s.trust();
    });
    s.addEventListener('open', (e) => resolve({ ok: true, session: s, welcome: e.detail }));
    s.addEventListener('close', (e) => resolve({ ok: false, session: s, close: e.detail }));
  });
  s.connect();
  return result;
}

function nextEvent(target, type, filter = () => true, timeoutMs = 5000) {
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

test('connects with the right password and streams the screen', async () => {
  const r = await connect();
  assert.equal(r.ok, true, r.close?.message);
  assert.equal(r.welcome.name, host.name);
  assert.equal(r.welcome.screens[0].w, 1280);
  assert.equal(r.session.identityEvent.fingerprint, agent.fingerprint);
  const frame = await nextEvent(r.session, 'frame');
  assert.equal(frame.streamW, 1280);
  assert.equal(frame.rects[0].jpeg[0], 0xff); // JPEG start-of-image marker
  assert.equal(frame.rects[0].jpeg[1], 0xd8);
  r.session.send({ t: 'ping', ts: 1234.5 });
  const pong = await nextEvent(r.session, 'message', (m) => m.t === 'pong');
  assert.equal(pong.ts, 1234.5);
  r.session.close();
});

test('sends mouse, keyboard, scroll and Ctrl+Alt+Del to the PC', async () => {
  const { session } = await connect({ pinnedIdKey: state.identity.publicRaw });
  host.events.length = 0;
  session.send({ t: 'mouse', k: 'move', x: 0.5, y: 0.25 });
  session.send({ t: 'mouse', k: 'down', x: 0.5, y: 0.25, b: 0 });
  session.send({ t: 'mouse', k: 'up', x: 0.5, y: 0.25, b: 0 });
  session.send({ t: 'text', s: 'hello' });
  session.send({ t: 'key', key: 'c', mods: ['ctrl', 'bogus'] });
  session.send({ t: 'wheel', dx: 0, dy: 120 });
  session.send({ t: 'sas' });
  await waitFor(() => host.events.length >= 7);
  assert.deepEqual(
    host.events.map((e) => e.type + (e.k ? ':' + e.k : '')),
    ['mouse:move', 'mouse:down', 'mouse:up', 'text', 'key', 'wheel', 'sas'],
  );
  assert.deepEqual(host.events[1], { type: 'mouse', k: 'down', x: 0.5, y: 0.25, b: 0 });
  assert.deepEqual(host.events[4].mods, ['ctrl']);
  session.close();
  host.locked = false;
});

test('a pinned PC skips the fingerprint prompt', async () => {
  const r = await connect({ pinnedIdKey: state.identity.publicRaw });
  assert.equal(r.ok, true);
  assert.equal(r.session.identityEvent, undefined);
  r.session.close();
});

test('refuses to connect if the PC identity changed', async () => {
  const other = await setupState(null, { password: 'another password' });
  const r = await connect({ pinnedIdKey: other.identity.publicRaw });
  assert.equal(r.ok, false);
  assert.equal(r.close.reason, 'identity-changed');
});

test('wrong password is rejected, and repeated guesses are locked out', async () => {
  const r1 = await connect({ password: 'wrong password 1' });
  assert.equal(r1.ok, false);
  assert.equal(r1.close.reason, 'password');

  for (let i = 0; i < 4; i++) await connect({ password: `wrong password ${i + 2}` });
  const locked = await connect(); // even the right password is refused during lockout
  assert.equal(locked.ok, false);
  assert.equal(locked.close.reason, 'locked-out');
  assert.ok(locked.close.retryAfter > 0);

  agent.lockedUntil = 0; // fast-forward the lockout
  const ok = await connect();
  assert.equal(ok.ok, true, ok.close?.message);
  assert.equal(agent.failures, 0);
  ok.session.close();
});

test('unknown or malformed codes are reported', async () => {
  const offline = await connect({ code: '999999999' });
  assert.equal(offline.close.reason, 'offline');
  const bad = await connect({ code: '12' });
  assert.equal(bad.close.reason, 'bad-code');
});

test('another PC cannot take over a registered code', async () => {
  const thief = await setupState({ code: state.code }, { password: 'thief password' });
  const thiefAgent = new Agent({ serverUrl: wsUrl, state: thief, host: new MockHost({ log: quiet }), log: quiet, reconnect: false });
  await assert.rejects(thiefAgent.start(), /different PC/);
  thiefAgent.stop();
  const r = await connect({ pinnedIdKey: state.identity.publicRaw });
  assert.equal(r.ok, true, 'real PC still reachable');
  r.session.close();
});

test('browses folders and downloads files intact', async () => {
  const { session } = await connect({ pinnedIdKey: state.identity.publicRaw });
  const request = (msg) => {
    session.send(msg);
    return nextEvent(session, 'message', (m) => m.rid === msg.rid);
  };
  const drives = await request({ t: 'fs-drives', rid: 1 });
  assert.equal(drives.entries[0].path, '/');
  const root = await request({ t: 'fs-list', rid: 2, path: '/' });
  assert.deepEqual(root.entries.map((e) => e.n).sort(), ['docs', 'notes.txt']);
  const escape = await request({ t: 'fs-list', rid: 3, path: '/../../etc' });
  assert.ok(escape.ok === false || !escape.entries.some((e) => e.n === 'passwd'));

  const chunks = [];
  session.addEventListener('filechunk', (e) => {
    if (e.detail.rid !== 4) return;
    chunks.push(Buffer.from(e.detail.data));
    session.send({ t: 'fs-ack', rid: 4 });
  });
  const start = await request({ t: 'fs-get', rid: 4, path: '/docs/big.bin' });
  assert.equal(start.t, 'file-start');
  await nextEvent(session, 'message', (m) => m.rid === 4 && m.t === 'file-end', 15000);
  const got = Buffer.concat(chunks);
  assert.equal(got.length, start.size);
  assert.ok(got.equals(fs.readFileSync(path.join(filesDir, 'docs', 'big.bin'))));
  session.close();
});

async function waitFor(cond, timeoutMs = 5000) {
  const end = Date.now() + timeoutMs;
  while (!cond()) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 20));
  }
}
