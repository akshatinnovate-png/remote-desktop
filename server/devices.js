// Find-my-phone routing. Phones (the Android companion app) keep a socket on
// /ws/device; the PC's setup app connects on /ws/owner, proving it owns a PC code.
// The server only passes along encrypted, PC-signed commands and the phones'
// encrypted answers, and keeps each phone's latest encrypted location report.

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { WebSocket } from 'ws';
import { unb64, verify } from '../public/js/protocol.js';
import { deviceCode, normalizeDeviceCode, registerSignedData, ownerSignedData } from './device-crypto.js';
import { RateLimiter } from './ratelimit.js';

const COMMAND_TIMEOUT_MS = 45_000; // locating can take a while
const MAX_BLOB = 256 * 1024; // commands may carry an alert photo; replies a screen description
const MAX_FRAME = 700 * 1024; // base64 of one screen JPEG
const MAX_EVENT = 400 * 1024; // phone -> PC events (notifications, photo backup chunks)

export class DeviceHub {
  constructor({ dataDir, registry, log }) {
    this.registry = registry;
    this.log = log;
    this.devices = new Map(); // code -> { ws, signPub, boxPub, name, regNonce, regSig }
    this.waiting = new Map(); // server req id -> { owner, req, timer }
    this.screenViewers = new Map(); // device code -> owner ws currently watching its screen
    this.subscribers = new Map(); // device code -> Set of owner ws that get its events
    this.cmdLimiter = new RateLimiter({ limit: 60, windowMs: 60_000 });
    this.reportFile = dataDir ? path.join(dataDir, 'reports.json') : null;
    this.reports = new Map(); // code -> { blob, at }
    try {
      if (this.reportFile) for (const [k, v] of Object.entries(JSON.parse(fs.readFileSync(this.reportFile, 'utf8')))) this.reports.set(k, v);
    } catch {
      /* none yet */
    }
  }

  stop() {
    this.cmdLimiter.stop();
    for (const w of this.waiting.values()) clearTimeout(w.timer);
  }

  saveReports() {
    if (!this.reportFile || this.saveTimer) return;
    this.saveTimer = setTimeout(() => {
      this.saveTimer = null;
      try {
        fs.writeFileSync(this.reportFile, JSON.stringify(Object.fromEntries(this.reports)));
      } catch (err) {
        this.log(`[devices] could not save reports: ${err.message}`);
      }
    }, 2000);
    this.saveTimer.unref?.();
  }

  // ----- phones -----

  onDevice(ws) {
    const nonce = crypto.randomBytes(32);
    let code = null;
    send(ws, { t: 'challenge', nonce: nonce.toString('base64') });
    const timer = setTimeout(() => code || ws.close(4008, 'register timeout'), 10_000);

    ws.on('message', async (data, isBinary) => {
      const msg = !isBinary && parse(data);
      if (!msg) return ws.close(4000, 'bad message');
      if (msg.t === 'register' && !code) {
        clearTimeout(timer);
        try {
          const signPub = unb64(msg.signPub);
          const boxPub = unb64(msg.boxPub);
          const name = String(msg.name ?? 'Phone').slice(0, 60);
          if (signPub.length !== 65 || boxPub.length !== 65) throw new Error('bad keys');
          if (!(await verify(signPub, unb64(msg.sig), registerSignedData(nonce, boxPub, name)))) throw new Error('bad signature');
          const c = await deviceCode(signPub);
          const existing = this.devices.get(c);
          if (existing && existing.ws !== ws) existing.ws.close(4001, 'replaced by newer connection');
          code = c;
          this.devices.set(c, { ws, signPub: msg.signPub, boxPub: msg.boxPub, name, regNonce: nonce.toString('base64'), regSig: msg.sig });
          send(ws, { t: 'registered', code: c });
          this.log(`[device] online ${c}`);
        } catch (err) {
          send(ws, { t: 'register-failed', reason: err.message });
          ws.close(4003, 'bad register');
        }
      } else if (msg.t === 'reply' && code) {
        const w = this.waiting.get(msg.req);
        if (!w || w.device !== code) return;
        clearTimeout(w.timer);
        this.waiting.delete(msg.req);
        send(w.owner, { t: 'reply', req: w.req, blob: String(msg.blob ?? '').slice(0, MAX_BLOB * 2) });
      } else if (msg.t === 'event' && code) {
        // Phone -> its PC: encrypted to the PC and signed by the phone, so only passed along.
        const blob = String(msg.blob ?? '');
        const sig = String(msg.sig ?? '');
        let delivered = 0;
        if (blob.length <= MAX_EVENT && sig.length <= 200) {
          for (const owner of this.subscribers.get(code) ?? []) {
            if (owner.readyState !== WebSocket.OPEN) continue;
            send(owner, { t: 'event', device: code, blob, sig });
            delivered++;
          }
        }
        send(ws, { t: 'event-ack', id: msg.id ?? null, delivered });
      } else if (msg.t === 'report' && code) {
        const blob = String(msg.blob ?? '');
        if (blob.length > MAX_BLOB * 2) return;
        this.reports.set(code, { blob, at: Date.now() });
        this.saveReports();
      } else if (msg.t === 'frame' && code) {
        // Screen frame from the phone: forward to the one PC watching it.
        const viewer = this.screenViewers.get(code);
        const blob = String(msg.blob ?? '');
        if (viewer && viewer.readyState === WebSocket.OPEN && blob.length <= MAX_FRAME) send(viewer, { t: 'frame', blob });
      }
    });
    ws.on('close', () => {
      clearTimeout(timer);
      if (code && this.devices.get(code)?.ws === ws) {
        this.devices.delete(code);
        this.log(`[device] offline ${code}`);
      }
    });
    ws.on('error', () => {});
  }

  // ----- PC setup app -----

  onOwner(ws) {
    const nonce = crypto.randomBytes(32);
    let pcCode = null;
    send(ws, { t: 'challenge', nonce: nonce.toString('base64') });
    const timer = setTimeout(() => pcCode || ws.close(4008, 'auth timeout'), 10_000);

    ws.on('message', async (data, isBinary) => {
      const msg = !isBinary && parse(data);
      if (!msg) return ws.close(4000, 'bad message');
      if (msg.t === 'auth' && !pcCode) {
        clearTimeout(timer);
        // Proves it holds the identity key registered for this PC code.
        const entry = this.registry.get(String(msg.code));
        const ok = entry && entry.idKey === msg.idKey && (await verify(unb64(msg.idKey), unb64(msg.sig), ownerSignedData(nonce, String(msg.code))));
        if (!ok) {
          send(ws, { t: 'denied' });
          return ws.close(4003, 'not the owner');
        }
        pcCode = String(msg.code);
        send(ws, { t: 'ready' });
        return;
      }
      if (!pcCode) return;
      const device = normalizeDeviceCode(msg.device);
      if (!device) return send(ws, { t: 'error', req: msg.req, error: 'bad-code' });

      if (msg.t === 'lookup') {
        const d = this.devices.get(device);
        if (!d) return send(ws, { t: 'error', req: msg.req, error: 'offline' });
        send(ws, { t: 'device', req: msg.req, code: device, signPub: d.signPub, boxPub: d.boxPub, name: d.name, regNonce: d.regNonce, regSig: d.regSig });
      } else if (msg.t === 'cmd') {
        if (!this.cmdLimiter.take(pcCode)) return send(ws, { t: 'error', req: msg.req, error: 'rate-limited' });
        const d = this.devices.get(device);
        const last = this.reports.get(device) ?? null;
        if (!d || d.ws.readyState !== WebSocket.OPEN) return send(ws, { t: 'error', req: msg.req, error: 'offline', last });
        const id = crypto.randomBytes(9).toString('base64url');
        const timer2 = setTimeout(() => {
          this.waiting.delete(id);
          send(ws, { t: 'error', req: msg.req, error: 'timeout', last });
        }, COMMAND_TIMEOUT_MS);
        this.waiting.set(id, { owner: ws, req: msg.req, device, timer: timer2 });
        send(d.ws, { t: 'cmd', req: id, from: pcCode, idKey: msg.idKey, blob: String(msg.blob ?? '').slice(0, MAX_BLOB * 2), sig: msg.sig });
      } else if (msg.t === 'last') {
        const r = this.reports.get(device);
        send(ws, { t: 'last', req: msg.req, blob: r?.blob ?? null, at: r?.at ?? null, online: this.devices.has(device) });
      } else if (msg.t === 'watch') {
        // Route this phone's screen frames to this PC. (The phone only sends frames after
        // a valid signed screen-start command, and frames are encrypted, so routing alone
        // grants nothing.) One viewer per phone.
        this.screenViewers.set(device, ws);
      } else if (msg.t === 'unwatch') {
        if (this.screenViewers.get(device) === ws) this.screenViewers.delete(device);
      } else if (msg.t === 'subscribe') {
        // Pass this phone's events to this PC. Events are encrypted to the paired PC and
        // signed by the phone, so subscribing alone reveals nothing.
        let set = this.subscribers.get(device);
        if (!set) this.subscribers.set(device, (set = new Set()));
        if (set.size < 8) set.add(ws);
      }
    });
    ws.on('close', () => {
      clearTimeout(timer);
      for (const [dev, viewer] of this.screenViewers) if (viewer === ws) this.screenViewers.delete(dev);
      for (const [dev, set] of this.subscribers) {
        set.delete(ws);
        if (set.size === 0) this.subscribers.delete(dev);
      }
    });
    ws.on('error', () => {});
  }
}

function send(ws, obj) {
  if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
}

function parse(data) {
  try {
    const v = JSON.parse(data.toString('utf8'));
    return v && typeof v === 'object' ? v : null;
  } catch {
    return null;
  }
}
