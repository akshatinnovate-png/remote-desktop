// Phone (JavaScript) <-> PC (C# agent core) over the real server.
// Proves the Windows agent's crypto and message format match the phone's.
// Build first:  dotnet build agent-windows/RemoteDesktop.InteropHost -c Release -o build/interop
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { createAppServer } from '../server/index.js';
import { RemoteSession } from '../public/js/session.js';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const dll = path.join(root, 'build', 'interop', 'RemoteDesktop.InteropHost.dll');
const skip = fs.existsSync(dll) ? false : 'C# interop host not built (see top of this file)';

const PASSWORD = 'interop password 123';
let app;
let wsUrl;
let proc;
let code;
let fingerprint;
let filesDir;
const events = [];

before(async () => {
  if (skip) return;
  app = createAppServer({ dataDir: fs.mkdtempSync(path.join(os.tmpdir(), 'prd-interop-')), log: () => {} });
  await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
  wsUrl = `ws://127.0.0.1:${app.server.address().port}`;
  filesDir = fs.mkdtempSync(path.join(os.tmpdir(), 'prd-interop-files-'));
  fs.mkdirSync(path.join(filesDir, 'sub'));
  fs.writeFileSync(path.join(filesDir, 'sub', 'data.bin'), crypto.randomBytes(2 * 1024 * 1024 + 7));
  const stateFile = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'prd-interop-state-')), 'config.json');

  proc = spawn('dotnet', [dll, '--server', wsUrl, '--password', PASSWORD, '--state', stateFile, '--files', filesDir], {
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  let stderr = '';
  proc.stderr.on('data', (d) => (stderr += d));
  const lines = createInterface({ input: proc.stdout });
  await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`C# agent did not come online.\n${stderr}`)), 30000);
    lines.on('line', (line) => {
      if (line.startsWith('READY ')) {
        [, code, fingerprint] = line.split(' ');
        fingerprint = fingerprint.replaceAll('-', ' ');
        clearTimeout(t);
        resolve();
      } else if (line.startsWith('EVENT ')) {
        events.push(JSON.parse(line.slice(6)));
      }
    });
    proc.on('exit', (c) => reject(new Error(`C# agent exited (${c}).\n${stderr}`)));
  });
});

after(async () => {
  if (skip) return;
  proc.stdin.end();
  proc.kill();
  await app.close();
});

async function connect(password = PASSWORD) {
  // Sessions closed by the previous test may still be winding down on the server (max 3 per PC).
  await waitFor(() => (app.agents.get(code)?.sessions.size ?? 0) < 3, 5000);
  const s = new RemoteSession({ wsUrl, code, password });
  const result = new Promise((resolve) => {
    s.addEventListener('identity', (e) => {
      s.identity = e.detail;
      s.trust();
    });
    s.addEventListener('open', (e) => resolve({ ok: true, session: s, welcome: e.detail }));
    s.addEventListener('close', (e) => resolve({ ok: false, session: s, close: e.detail }));
  });
  s.connect();
  return result;
}

function nextEvent(target, type, filter = () => true, timeoutMs = 10000) {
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

async function waitFor(cond, timeoutMs = 5000) {
  const end = Date.now() + timeoutMs;
  while (!cond()) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 20));
  }
}

test('phone signs in to the C# agent and gets frames', { skip }, async () => {
  const r = await connect();
  assert.equal(r.ok, true, r.close?.message);
  assert.equal(r.session.identity.fingerprint, fingerprint, 'fingerprints computed the same way in C# and JS');
  assert.equal(r.welcome.name, 'INTEROP-PC');
  assert.equal(r.welcome.screens.length, 2);
  const frame = await nextEvent(r.session, 'frame');
  assert.equal(frame.streamW, 1280);
  assert.equal(frame.streamH, 720);
  assert.equal(frame.rects.length, 1, 'first frame is the whole screen');
  assert.deepEqual([frame.rects[0].x, frame.rects[0].y, frame.rects[0].w, frame.rects[0].h], [0, 0, 1280, 720]);
  assert.deepEqual([...frame.rects[0].jpeg.subarray(0, 2)], [0xff, 0xd8]);

  r.session.ack(frame.id);
  r.session.send({ t: 'view', screen: 1, maxW: 640, quality: 0.5 });
  const f2 = await nextEvent(r.session, 'frame', (f) => f.streamW === 640);
  assert.equal(f2.streamH, 512);
  r.session.ack(f2.id);

  // After input, only the changed areas are sent.
  r.session.send({ t: 'mouse', k: 'move', x: 0.1, y: 0.1 });
  const partial = await nextEvent(r.session, 'frame', (f) => f.rects.length === 2);
  assert.deepEqual(partial.rects.map((x) => [x.x, x.y, x.w, x.h]), [[64, 128, 192, 64], [0, 448, 640, 64]]);

  r.session.send({ t: 'ping', ts: 42.5 });
  const pong = await nextEvent(r.session, 'message', (m) => m.t === 'pong');
  assert.equal(pong.ts, 42.5);
  r.session.close();
});

test('input reaches the C# agent in order', { skip }, async () => {
  const { session } = await connect();
  events.length = 0;
  const statusMessage = nextEvent(session, 'message', (m) => m.t === 'status'); // listen before it can arrive
  session.send({ t: 'mouse', k: 'down', x: 0.25, y: 0.75, b: 2 });
  session.send({ t: 'mouse', k: 'up', x: 0.25, y: 0.75, b: 2 });
  session.send({ t: 'text', s: 'héllo ✓' });
  session.send({ t: 'key', key: 'Tab', mods: ['alt', 'evil'] });
  session.send({ t: 'wheel', dx: 0, dy: -80 });
  session.send({ t: 'sas' });
  await waitFor(() => events.length >= 6);
  assert.deepEqual(events[0], { type: 'mouse', k: 'down', x: 0.25, y: 0.75, b: 2, screen: 0 });
  assert.deepEqual(events[2], { type: 'text', s: 'héllo ✓' });
  assert.deepEqual(events[3], { type: 'key', key: 'Tab', mods: ['alt'] });
  assert.deepEqual(events[4], { type: 'wheel', dx: 0, dy: -80 });
  assert.equal(events[5].type, 'sas');
  const status = await statusMessage;
  assert.equal(status.desktop, 'locked');
  session.close();
});

test('wrong password is rejected by the C# agent', { skip }, async () => {
  const r = await connect('not the password');
  assert.equal(r.ok, false);
  assert.equal(r.close.reason, 'password');
});

test('files list and download from the C# agent', { skip }, async () => {
  const { session } = await connect();
  const request = (msg) => {
    session.send(msg);
    return nextEvent(session, 'message', (m) => m.rid === msg.rid);
  };
  const drives = await request({ t: 'fs-drives', rid: 1 });
  const top = drives.entries[0].path;
  const listing = await request({ t: 'fs-list', rid: 2, path: top });
  assert.deepEqual(listing.entries.map((e) => e.n), ['sub']);
  assert.equal(listing.parent, null);
  const sub = await request({ t: 'fs-list', rid: 3, path: path.join(top, 'sub') });
  assert.equal(sub.entries[0].n, 'data.bin');
  const outside = await request({ t: 'fs-list', rid: 4, path: path.join(top, '..') });
  assert.equal(outside.ok, false);

  const chunks = [];
  session.addEventListener('filechunk', (e) => {
    chunks.push(Buffer.from(e.detail.data));
    session.send({ t: 'fs-ack', rid: 5 });
  });
  const start = await request({ t: 'fs-get', rid: 5, path: path.join(top, 'sub', 'data.bin') });
  assert.equal(start.t, 'file-start');
  await nextEvent(session, 'message', (m) => m.rid === 5 && m.t === 'file-end');
  assert.ok(Buffer.concat(chunks).equals(fs.readFileSync(path.join(filesDir, 'sub', 'data.bin'))));
  session.close();
});

test('C# screen change detection finds the right rectangles', { skip }, async () => {
  const out = await new Promise((resolve) => {
    const p = spawn('dotnet', [dll, '--selftest']);
    let text = '';
    p.stdout.on('data', (d) => (text += d));
    p.stderr.on('data', (d) => (text += d));
    p.on('exit', (code) => resolve({ code, text }));
  });
  assert.equal(out.code, 0, out.text);
  assert.match(out.text, /SELFTEST OK/);
});
