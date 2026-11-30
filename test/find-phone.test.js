// Find my phone: server routing + protocol, with a JS fake phone and a JS "PC" owner.
// The C# PC side is covered in find-phone-csharp.test.js.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import WebSocket from 'ws';
import { createAppServer } from '../server/index.js';
import { generateIdentity, sign, verify, b64, unb64, concat, generateCode } from '../public/js/protocol.js';
import { deviceCode, normalizeDeviceCode, formatDeviceCode, ownerSignedData, registerSignedData, sealCommand, openReply, openReport, openFrame, openEvent, generateBoxKey } from '../server/device-crypto.js';
import { FakePhone } from '../tools/fake-phone.js';

let app, wsUrl, phone, pc;

before(async () => {
  app = createAppServer({ dataDir: fs.mkdtempSync(path.join(os.tmpdir(), 'prd-find-')), log: () => {} });
  await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
  wsUrl = `ws://127.0.0.1:${app.server.address().port}`;
  // A PC that has registered its code (as the Windows agent does).
  const identity = await generateIdentity();
  const code = generateCode();
  app.registry.claim(code, b64(identity.publicRaw));
  pc = { identity, code, box: await generateBoxKey() };
  phone = new FakePhone({ serverUrl: wsUrl });
  await phone.start();
});

after(async () => {
  phone.stop();
  await app.close();
});

// Minimal PC-side client for /ws/owner.
async function owner(identity = pc.identity, code = pc.code) {
  const ws = new WebSocket(`${wsUrl}/ws/owner`);
  const inbox = [];
  const waiters = [];
  ws.on('message', (d) => {
    const m = JSON.parse(d.toString());
    const i = waiters.findIndex((w) => w.match(m));
    if (i >= 0) waiters.splice(i, 1)[0].resolve(m);
    else inbox.push(m);
  });
  const next = (match) => new Promise((resolve) => {
    const i = inbox.findIndex(match);
    if (i >= 0) return resolve(inbox.splice(i, 1)[0]);
    waiters.push({ match, resolve });
  });
  const challenge = await next((m) => m.t === 'challenge');
  const sig = await sign(identity.privateKey, ownerSignedData(unb64(challenge.nonce), code));
  ws.send(JSON.stringify({ t: 'auth', code, idKey: b64(identity.publicRaw), sig: b64(sig) }));
  const res = await next((m) => m.t === 'ready' || m.t === 'denied');
  let req = 0;
  return {
    ok: res.t === 'ready',
    ws,
    async call(msg) {
      const id = ++req;
      ws.send(JSON.stringify({ ...msg, req: id }));
      return next((m) => m.req === id);
    },
    close: () => ws.close(),
  };
}

async function command(o, device, op, extra = {}) {
  const { blob, sig, replyKey } = await sealCommand({
    pcIdentityPrivate: pc.identity.privateKey,
    deviceBoxPub: unb64(device.boxPub),
    command: { op, ts: Date.now(), nonce: crypto.randomUUID(), ...extra },
  });
  const r = await o.call({ t: 'cmd', device: device.code, blob: b64(blob), sig: b64(sig), idKey: b64(pc.identity.publicRaw) });
  if (r.t !== 'reply') return r;
  return openReply(replyKey, unb64(r.blob));
}

test('pairing codes are 12 Crockford base32 characters and forgiving to type', async () => {
  const c = await deviceCode(new Uint8Array(65).fill(7));
  assert.match(c, /^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{12}$/);
  assert.equal(normalizeDeviceCode(formatDeviceCode(c).toLowerCase()), c);
  assert.equal(normalizeDeviceCode('oil0-0000-0000'), '011000000000');
  assert.equal(normalizeDeviceCode('short'), null);
});

test('only the real owner of a PC code can send commands', async () => {
  const stranger = await owner(await generateIdentity());
  assert.equal(stranger.ok, false);
  const good = await owner();
  assert.equal(good.ok, true);
  good.close();
});

test('pair, ring, stop and locate through the server', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: formatDeviceCode(phone.code) });
  assert.equal(device.t, 'device');
  assert.equal(device.name, 'Pixel Test');
  // The PC checks the server didn't swap the phone's keys.
  assert.equal(await deviceCode(unb64(device.signPub)), phone.code);
  assert.ok(await verify(unb64(device.signPub), unb64(device.regSig), registerSignedData(unb64(device.regNonce), unb64(device.boxPub), device.name)));

  assert.deepEqual(await command(o, device, 'ring'), { ok: false, error: 'not-paired' });
  const paired = await command(o, device, 'pair', { pcName: 'DESKTOP-TEST', pcBox: b64(pc.box.publicRaw) });
  assert.equal(paired.ok, true);
  assert.equal(phone.pc.name, 'DESKTOP-TEST');

  assert.deepEqual(await command(o, device, 'ring'), { ok: true });
  assert.equal(phone.ringing, true);
  assert.deepEqual(await command(o, device, 'stop'), { ok: true });
  assert.equal(phone.ringing, false);

  const loc = await command(o, device, 'locate');
  assert.equal(loc.ok, true);
  assert.equal(loc.lat, 12.9716);
  assert.equal(loc.battery, 54);
  o.close();
});

test('a different PC cannot control a paired phone', async () => {
  const other = await generateIdentity();
  const otherCode = generateCode();
  app.registry.claim(otherCode, b64(other.publicRaw));
  const o = await owner(other, otherCode);
  const device = await o.call({ t: 'lookup', device: phone.code });
  const { blob, sig, replyKey } = await sealCommand({ pcIdentityPrivate: other.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'ring', ts: Date.now(), nonce: 'n1' } });
  const r = await o.call({ t: 'cmd', device: phone.code, blob: b64(blob), sig: b64(sig), idKey: b64(other.publicRaw) });
  assert.deepEqual(await openReply(replyKey, unb64(r.blob)), { ok: false, error: 'not-paired' });
  assert.equal(phone.ringing, false);
  o.close();
});

test('replayed or forged commands are refused', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: phone.code });
  const cmd = { op: 'ring', ts: Date.now(), nonce: 'same-nonce' };
  const first = await sealCommand({ pcIdentityPrivate: pc.identity.privateKey, deviceBoxPub: unb64(device.boxPub), command: cmd });
  const send = (s, sigOverride) => o.call({ t: 'cmd', device: phone.code, blob: b64(s.blob), sig: b64(sigOverride ?? s.sig), idKey: b64(pc.identity.publicRaw) });
  assert.deepEqual(await openReply(first.replyKey, unb64((await send(first)).blob)), { ok: true });
  // Same command again (the server, or anyone, replaying it):
  assert.deepEqual(await openReply(first.replyKey, unb64((await send(first)).blob)), { ok: false, error: 'stale' });
  // Old timestamp:
  const old = await sealCommand({ pcIdentityPrivate: pc.identity.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'ring', ts: Date.now() - 3600_000, nonce: 'x' } });
  assert.deepEqual(await openReply(old.replyKey, unb64((await send(old)).blob)), { ok: false, error: 'stale' });
  // Signature that doesn't match:
  const forged = await sealCommand({ pcIdentityPrivate: pc.identity.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'stop', ts: Date.now(), nonce: 'y' } });
  const badSig = new Uint8Array(64).fill(1);
  assert.deepEqual(await openReply(forged.replyKey, unb64((await send(forged, badSig)).blob)), { ok: false, error: 'bad-signature' });
  await command(o, device, 'stop');
  o.close();
});

test('"last seen" reports are stored by the server but only readable by the PC', async () => {
  await phone.report();
  await new Promise((r) => setTimeout(r, 100));
  const o = await owner();
  const last = await o.call({ t: 'last', device: phone.code });
  assert.equal(last.online, true);
  assert.ok(last.at > Date.now() - 10_000);
  const report = await openReport({ pcBoxPrivate: pc.box.privateKey, blob: unb64(last.blob) });
  assert.equal(report.lat, 12.9716);
  // The server's copy is ciphertext.
  assert.ok(!Buffer.from(unb64(last.blob)).toString('latin1').includes('12.9716'));
  o.close();
});

test('screen sharing: the PC starts it, frames are routed and decrypt with the screen key', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: phone.code });
  // Must be paired first.
  await command(o, device, 'pair', { pcName: 'DESKTOP-TEST', pcBox: b64(pc.box.publicRaw) });

  o.ws.send(JSON.stringify({ t: 'watch', device: phone.code }));
  const frames = [];
  o.ws.on('message', (d) => {
    const m = JSON.parse(d.toString());
    if (m.t === 'frame') frames.push(m.blob);
  });

  const { blob, sig, replyKey, screenKey } = await sealCommand({
    pcIdentityPrivate: pc.identity.privateKey,
    deviceBoxPub: unb64(device.boxPub),
    command: { op: 'screen', action: 'start', ts: Date.now(), nonce: crypto.randomUUID() },
  });
  const started = await o.call({ t: 'cmd', device: phone.code, blob: b64(blob), sig: b64(sig), idKey: b64(pc.identity.publicRaw) });
  assert.equal((await openReply(replyKey, unb64(started.blob))).ok, true);

  await new Promise((r) => setTimeout(r, 400));
  assert.ok(frames.length >= 2, `got ${frames.length} frames`);
  const frame = await openFrame(screenKey, unb64(frames[0]));
  assert.equal(frame.w, phone.screen.w);
  assert.deepEqual([...frame.jpeg.subarray(0, 2)], [0xff, 0xd8]);

  // A status note (screen off, locked, ...) travels the same way and reads as { status }.
  const before = frames.length;
  await phone.sendStatus('screen-off');
  await new Promise((r) => setTimeout(r, 150));
  const notes = [];
  for (const f of frames.slice(before)) {
    const opened = await openFrame(screenKey, unb64(f));
    if (opened.status) notes.push(opened.status);
  }
  assert.deepEqual(notes, ['screen-off']);

  await command(o, device, 'screen', { action: 'stop' });
  o.ws.send(JSON.stringify({ t: 'unwatch', device: phone.code }));
  const count = frames.length;
  await new Promise((r) => setTimeout(r, 300));
  assert.ok(frames.length - count <= 1, 'frames stop after unwatch');
  o.close();
});

test('taps and global buttons during screen sharing reach the phone', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: phone.code });
  phone.taps = [];
  phone.globals = [];
  await command(o, device, 'tap', { x: 0.5, y: 0.3 });
  await command(o, device, 'global', { key: 'home' });
  assert.deepEqual(phone.taps, [{ x: 0.5, y: 0.3 }]);
  assert.deepEqual(phone.globals, ['home']);
  const woke = await command(o, device, 'wake', {});
  assert.equal(woke.ok, true);
  assert.equal(phone.wakes, 1);
  phone.refuse = true;
  const refused = await command(o, device, 'tap', { x: 0.1, y: 0.1 });
  phone.refuse = false;
  assert.deepEqual(refused, { ok: false, error: 'refused' });
  o.close();
});

test('phone events reach subscribed PCs, signed by the phone and readable only by the PC', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: phone.code });
  const events = [];
  o.ws.on('message', (d) => {
    const m = JSON.parse(d.toString());
    if (m.t === 'event') events.push(m);
  });
  o.ws.send(JSON.stringify({ t: 'subscribe', device: phone.code }));
  await new Promise((r) => setTimeout(r, 100));
  phone.eventAcks = [];
  await phone.sendEvent({ type: 'notif', app: 'WhatsApp', title: 'Mom', text: 'Call me', key: 'k1', reply: true });
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(events.length, 1);
  assert.equal(phone.eventAcks.at(-1).delivered, 1);
  const ev = await openEvent({ pcBoxPrivate: pc.box.privateKey, phoneSignPub: unb64(device.signPub), blob: unb64(events[0].blob), sig: unb64(events[0].sig) });
  assert.equal(ev.text, 'Call me');
  assert.ok(!Buffer.from(unb64(events[0].blob)).toString('latin1').includes('Call me'));
  // A forged signature is rejected.
  await assert.rejects(openEvent({ pcBoxPrivate: pc.box.privateKey, phoneSignPub: unb64(device.signPub), blob: unb64(events[0].blob), sig: new Uint8Array(64) }));
  // New phone ops: alerts with a photo, notification replies.
  assert.equal((await command(o, device, 'alert', { title: 'Wrong Windows password', body: 'x', photo: b64(new Uint8Array(40_000)) })).ok, true);
  assert.equal(phone.alerts.at(-1).title, 'Wrong Windows password');
  assert.equal((await command(o, device, 'notif-reply', { key: 'k1', text: 'On my way' })).ok, true);
  assert.deepEqual(phone.replies.at(-1), { key: 'k1', text: 'On my way' });
  o.close();
  await new Promise((r) => setTimeout(r, 100));
  phone.eventAcks = [];
  await phone.sendEvent({ type: 'notif', text: 'nobody listening' });
  await new Promise((r) => setTimeout(r, 150));
  assert.equal(phone.eventAcks.at(-1).delivered, 0, 'subscription ends with the connection');
});

test('a phone without the screen feature refuses screen sharing', async () => {
  const noScreen = new FakePhone({ serverUrl: wsUrl, name: 'Old Phone', canScreen: false });
  await noScreen.start();
  const other = await generateIdentity();
  const code = generateCode();
  app.registry.claim(code, b64(other.publicRaw));
  const o = await owner(other, code);
  const device = await o.call({ t: 'lookup', device: noScreen.code });
  const paired = await (async () => {
    const { blob, sig, replyKey } = await sealCommand({ pcIdentityPrivate: other.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'pair', pcName: 'X', pcBox: b64((await generateBoxKey()).publicRaw), ts: Date.now(), nonce: 'p1' } });
    const r = await o.call({ t: 'cmd', device: noScreen.code, blob: b64(blob), sig: b64(sig), idKey: b64(other.publicRaw) });
    return openReply(replyKey, unb64(r.blob));
  })();
  assert.equal(paired.ok, true);
  const { blob, sig, replyKey } = await sealCommand({ pcIdentityPrivate: other.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'screen', action: 'start', ts: Date.now(), nonce: 's1' } });
  const r = await o.call({ t: 'cmd', device: noScreen.code, blob: b64(blob), sig: b64(sig), idKey: b64(other.publicRaw) });
  assert.deepEqual(await openReply(replyKey, unb64(r.blob)), { ok: false, error: 'no-screen' });
  noScreen.stop();
  o.close();
});

test('commands to an offline phone report offline with the last known location', async () => {
  const o = await owner();
  const device = await o.call({ t: 'lookup', device: phone.code });
  phone.stop();
  await new Promise((r) => setTimeout(r, 150));
  const { blob, sig } = await sealCommand({ pcIdentityPrivate: pc.identity.privateKey, deviceBoxPub: unb64(device.boxPub), command: { op: 'locate', ts: Date.now(), nonce: 'z' } });
  const r = await o.call({ t: 'cmd', device: phone.code, blob: b64(blob), sig: b64(sig), idKey: b64(pc.identity.publicRaw) });
  assert.equal(r.t, 'error');
  assert.equal(r.error, 'offline');
  assert.ok(r.last?.blob);
  await phone.connect(); // back online for any later test
  o.close();
});
