// Find my phone with the real C# PC code (PhoneLink) talking to the JS fake phone.
// Build first:  dotnet build agent-windows/RemoteDesktop.InteropHost -c Release -o build/interop
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { spawn, execFile } from 'node:child_process';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { createAppServer } from '../server/index.js';
import { FakePhone } from '../tools/fake-phone.js';
import { formatDeviceCode } from '../server/device-crypto.js';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const dll = path.join(root, 'build', 'interop', 'RemoteDesktop.InteropHost.dll');
const skip = fs.existsSync(dll) ? false : 'C# interop host not built (see top of this file)';

let app, wsUrl, agent, phone, stateFile;

before(async () => {
  if (skip) return;
  app = createAppServer({ dataDir: fs.mkdtempSync(path.join(os.tmpdir(), 'prd-findcs-')), log: () => {} });
  await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
  wsUrl = `ws://127.0.0.1:${app.server.address().port}`;
  stateFile = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'prd-findcs-state-')), 'config.json');
  // The PC's background agent registers its code with the server.
  agent = spawn('dotnet', [dll, '--server', wsUrl, '--password', 'phone test 123', '--state', stateFile, '--files', os.tmpdir()], { stdio: ['pipe', 'pipe', 'pipe'] });
  await new Promise((resolve, reject) => {
    createInterface({ input: agent.stdout }).on('line', (l) => l.startsWith('READY') && resolve());
    agent.on('exit', reject);
  });
  phone = new FakePhone({ serverUrl: wsUrl, name: 'Akshat’s Pixel' });
  await phone.start();
});

after(async () => {
  if (skip) return;
  phone.stop();
  agent.stdin.end();
  agent.kill();
  await app.close();
});

function pc(op, device = phone.code) {
  return new Promise((resolve, reject) => {
    execFile('dotnet', [dll, '--phone', op, '--state', stateFile, '--device', device], { timeout: 60_000 }, (err, stdout, stderr) => {
      if (err) return reject(new Error(`${err.message}\n${stderr}`));
      const line = stdout.split('\n').find((l) => l.startsWith('RESULT '));
      resolve(JSON.parse(line.slice(7)));
    });
  });
}

test('the PC pairs with a phone by its pairing code (typed with dashes and lower case)', { skip }, async () => {
  const r = await pc('pair', formatDeviceCode(phone.code).toLowerCase());
  assert.equal(r.ok, true, JSON.stringify(r));
  assert.equal(r.name, 'Akshat’s Pixel');
  assert.ok(phone.pc, 'phone stored the PC');
  assert.ok(phone.pc.name.length > 0);
});

test('ring, stop and locate from the PC', { skip }, async () => {
  assert.equal((await pc('ring')).ok, true);
  assert.equal(phone.ringing, true);
  assert.equal((await pc('stop')).ok, true);
  assert.equal(phone.ringing, false);
  const loc = await pc('locate');
  assert.equal(loc.ok, true);
  assert.equal(loc.lat, 12.9716);
  assert.equal(loc.lon, 77.5946);
  assert.equal(loc.battery, 54);
});

test('screen sharing: the PC starts it, receives decrypted frames, and taps reach the phone', { skip }, async () => {
  phone.taps = [];
  phone.globals = [];
  phone.statusOnStart = 'locked';
  const r = await pc('screen');
  phone.statusOnStart = null;
  assert.equal(r.ok, true, JSON.stringify(r));
  assert.ok(r.frames >= 2, `received ${r.frames} frames`);
  assert.equal(r.w, phone.screen.w);
  assert.ok(r.jpegLen > 0);
  assert.deepEqual(phone.taps, [{ x: 0.5, y: 0.25 }]);
  assert.deepEqual(phone.globals, ['home']);
  assert.deepEqual(r.tap, { ok: true });
  assert.deepEqual(r.wake, { ok: true });
  assert.deepEqual(r.notes, ['locked'], 'status notes arrive separately from pictures');
  assert.equal(phone.screenTimer, null, 'the phone stopped capturing after the session ended');
});

test('phone events: the PC verifies and decrypts them, and its alerts (with a photo) reach the phone', { skip }, async () => {
  const r = await new Promise((resolve, reject) => {
    const child = spawn('dotnet', [dll, '--phone', 'events', '--state', stateFile, '--device', phone.code]);
    let out = '';
    child.stdout.on('data', async (d) => {
      const before = out;
      out += d.toString();
      if (!before.includes('SUBSCRIBED') && out.includes('SUBSCRIBED')) {
        await phone.sendEvent({ type: 'notif', app: 'WhatsApp', title: 'Mom', text: 'Call me', key: 'k9', reply: true });
      }
    });
    child.on('error', reject);
    child.on('close', () => {
      const line = out.split('\n').find((l) => l.startsWith('RESULT '));
      line ? resolve(JSON.parse(line.slice(7))) : reject(new Error(out));
    });
  });
  assert.equal(r.ok, true, JSON.stringify(r));
  assert.equal(r.event?.text, 'Call me');
  assert.equal(r.alert.ok, true);
  assert.equal(phone.alerts.at(-1).title, 'Test alert');
  assert.ok(phone.alerts.at(-1).photo.length > 60_000);
});

test('AI drives the phone: the PC assistant reads the screen and taps (asking first for "Send")', { skip }, async () => {
  // Fake OpenAI-compatible service: look, then tap element 1 ("Send"), then answer.
  const ai = http.createServer((req, res) => {
    let body = '';
    req.on('data', (d) => (body += d));
    req.on('end', () => {
      const msgs = JSON.parse(body).messages;
      const tools = msgs.filter((m) => m.role === 'tool');
      const call = (name, args) => ({ role: 'assistant', content: null, tool_calls: [{ id: `c${tools.length}`, type: 'function', function: { name, arguments: JSON.stringify(args) } }] });
      const message = tools.length === 0 ? call('phone_look', {}) : tools.length === 1 ? call('phone_tap', { id: 1 }) : { role: 'assistant', content: 'Sent it.' };
      res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ choices: [{ message }] }));
    });
  });
  await new Promise((r) => ai.listen(0, '127.0.0.1', r));
  phone.taps = [];
  const r = await new Promise((resolve, reject) => {
    execFile('dotnet', [dll, '--phone', 'agent', '--state', stateFile, '--device', phone.code, '--ai', `http://127.0.0.1:${ai.address().port}`], { timeout: 60_000 }, (err, stdout, stderr) => {
      if (err) return reject(new Error(`${err.message}\n${stderr}`));
      resolve(JSON.parse(stdout.split('\n').find((l) => l.startsWith('RESULT ')).slice(7)));
    });
  });
  ai.close();
  assert.equal(r.ok, true, JSON.stringify(r));
  assert.equal(r.answer, 'Sent it.');
  assert.match(r.asked[0], /Send/);
  assert.deepEqual(phone.taps.find((t) => t.act), { act: 'click', id: 1, text: undefined });
});

test('last seen: the PC decrypts the phone\'s stored report', { skip }, async () => {
  await phone.report();
  await new Promise((r) => setTimeout(r, 100));
  const last = await pc('last');
  assert.equal(last.lat, 12.9716);
  assert.equal(last.online, true);
  assert.ok(last.received > Date.now() - 60_000);
});

test('an offline phone: the PC gets "offline" plus the last known location', { skip }, async () => {
  phone.stop();
  await new Promise((r) => setTimeout(r, 200));
  const r = await pc('locate');
  assert.equal(r.ok, false);
  assert.equal(r.error, 'offline');
  assert.equal(r.last.lat, 12.9716);
  await phone.connect();
});

test('a wrong or unknown pairing code gives a clear message', { skip }, async () => {
  const r = await pc('pair', 'ZZZZ-ZZZZ-ZZZZ');
  assert.equal(r.ok, false);
  assert.match(r.exception, /isn't connected/);
  const bad = await pc('pair', 'nope');
  assert.match(bad.exception, /isn't valid/);
});
