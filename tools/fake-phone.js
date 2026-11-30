// A pretend Android companion app for tests: same protocol and rules as
// android/app (see docs/FIND-MY-PHONE.md), with a fixed location.

import WebSocket from 'ws';
import { generateIdentity, sign, b64, unb64, bytesEqual } from '../public/js/protocol.js';
import { generateBoxKey, registerSignedData, openCommand, verifyCommand, sealReply, sealReport, sealFrame, sealStatus, sealEvent } from '../server/device-crypto.js';

const MAX_SKEW_MS = 10 * 60 * 1000;

export class FakePhone {
  constructor({ serverUrl, name = 'Pixel Test', location = { lat: 12.9716, lon: 77.5946, acc: 18 }, canScreen = true }) {
    this.serverUrl = serverUrl;
    this.name = name;
    this.location = location;
    this.canScreen = canScreen;
    this.pc = null; // { idKey, name, box }
    this.ringing = false;
    this.seen = new Set();
    this.log = [];
    this.taps = [];
    this.globals = [];
    this.screen = { w: 320, h: 680 };
    this.screenTimer = null;
    this.refuse = false; // pretend Android refuses gestures
    this.statusOnStart = null; // e.g. 'locked': a note sent right after sharing starts
    this.alerts = []; // alerts the PC sent
    this.replies = []; // notification replies typed on the PC
    this.backedUp = []; // photo backups the PC confirmed
    this.prox = null; // { key, on } for the walk-away lock
    this.eventAcks = [];
    this.wakes = 0;
  }

  async start() {
    this.identity = await generateIdentity();
    this.box = await generateBoxKey();
    return this.connect();
  }

  connect() {
    return new Promise((resolve, reject) => {
      const ws = new WebSocket(`${this.serverUrl}/ws/device`);
      this.ws = ws;
      ws.on('message', async (data) => {
        const msg = JSON.parse(data.toString());
        if (msg.t === 'challenge') {
          const sig = await sign(this.identity.privateKey, registerSignedData(unb64(msg.nonce), this.box.publicRaw, this.name));
          ws.send(JSON.stringify({ t: 'register', signPub: b64(this.identity.publicRaw), boxPub: b64(this.box.publicRaw), name: this.name, sig: b64(sig) }));
        } else if (msg.t === 'registered') {
          this.code = msg.code;
          resolve(msg.code);
        } else if (msg.t === 'register-failed') {
          reject(new Error(msg.reason));
        } else if (msg.t === 'cmd') {
          await this.onCommand(msg);
        } else if (msg.t === 'event-ack') {
          this.eventAcks.push(msg);
        }
      });
      ws.on('error', reject);
    });
  }

  stop() {
    this.stopScreen();
    this.ws?.close();
  }

  async onCommand(msg) {
    let opened;
    try {
      opened = await openCommand({ boxPrivate: this.box.privateKey, blob: unb64(msg.blob) });
    } catch {
      this.log.push('undecryptable');
      return; // not for us: ignore silently
    }
    const { command, replyKey, screenKey } = opened;
    const reply = (obj) => sealReply(replyKey, obj).then((blob) => this.ws.send(JSON.stringify({ t: 'reply', req: msg.req, blob: b64(blob) })));
    const idKey = unb64(msg.idKey ?? '');
    if (!(await verifyCommand(idKey, unb64(msg.blob), unb64(msg.sig)))) return reply({ ok: false, error: 'bad-signature' });
    if (Math.abs(Date.now() - command.ts) > MAX_SKEW_MS || this.seen.has(command.nonce)) return reply({ ok: false, error: 'stale' });
    this.seen.add(command.nonce);
    if (this.pc && !bytesEqual(this.pc.idKey, idKey)) return reply({ ok: false, error: 'not-paired' });
    if (!this.pc && command.op !== 'pair') return reply({ ok: false, error: 'not-paired' });

    this.log.push(command.op);
    switch (command.op) {
      case 'pair':
        this.pc = { idKey, name: command.pcName, box: unb64(command.pcBox) };
        return reply({ ok: true, name: this.name, model: 'Test Phone' });
      case 'ring':
        this.ringing = true;
        return reply({ ok: true });
      case 'stop':
        this.ringing = false;
        return reply({ ok: true });
      case 'locate':
        return reply({ ok: true, ...this.fix() });
      case 'unpair':
        this.pc = null;
        return reply({ ok: true });
      case 'screen':
        if (command.action === 'start') {
          if (!this.canScreen) return reply({ ok: false, error: 'no-screen' });
          this.startScreen(screenKey, command.w ?? 360, command.h ?? 760);
          return reply({ ok: true, w: this.screen.w, h: this.screen.h });
        }
        this.stopScreen();
        return reply({ ok: true });
      case 'tap':
        if (this.refuse) return reply({ ok: false, error: 'refused' });
        this.taps.push({ x: command.x, y: command.y });
        return reply({ ok: true });
      case 'swipe':
        if (this.refuse) return reply({ ok: false, error: 'refused' });
        this.taps.push({ swipe: [command.x1, command.y1, command.x2, command.y2] });
        return reply({ ok: true });
      case 'global':
        if (this.refuse) return reply({ ok: false, error: 'refused' });
        this.globals.push(command.key);
        return reply({ ok: true });
      case 'wake':
        this.wakes++;
        return reply({ ok: true });
      case 'alert':
        this.alerts.push({ title: command.title, body: command.body, photo: command.photo ?? null });
        return reply({ ok: true });
      case 'notif-reply':
        this.replies.push({ key: command.key, text: command.text });
        return reply({ ok: true });
      case 'backup-done':
        this.backedUp.push(command.id);
        return reply({ ok: true });
      case 'prox':
        this.prox = { key: command.key, on: command.on };
        return reply({ ok: true });
      case 'ui-tree':
        return reply({ ok: true, app: 'com.example.chat', nodes: [{ id: 1, text: 'Send', cls: 'Button', click: true, b: [10, 10, 90, 40] }] });
      case 'ui-act':
        this.taps.push({ act: command.act, id: command.id, text: command.text });
        return reply({ ok: true });
      default:
        return reply({ ok: false, error: 'unknown-op' });
    }
  }

  // ---------- fake screen sharing ----------

  // Sends an event to the paired PC (notification mirroring, photo backup ...).
  async sendEvent(event) {
    const { blob, sig } = await sealEvent({
      pcBoxPub: this.pc.box,
      event: { ts: Date.now(), nonce: crypto.randomUUID(), ...event },
      phoneSignPrivate: this.identity.privateKey,
    });
    const id = crypto.randomUUID();
    this.ws.send(JSON.stringify({ t: 'event', id, blob: b64(blob), sig: b64(sig) }));
    return id;
  }

  // Sends a status note to the watching PC (as the app does when the screen is off, locked, ...).
  async sendStatus(status) {
    const blob = await sealStatus(this.screenKey, status);
    this.ws.send(JSON.stringify({ t: 'frame', blob: b64(blob) }));
  }

  startScreen(screenKey, w, h) {
    this.stopScreen();
    this.screenKey = screenKey;
    if (this.statusOnStart) setTimeout(() => this.sendStatus(this.statusOnStart), 50);
    this.screen = { w: 320, h: 680 }; // the phone decides the real size
    let id = 0;
    this.screenTimer = setInterval(async () => {
      // A stand-in the size of a real screenshot (~120 KB): JPEG start marker, then noise.
      const jpeg = new Uint8Array(120 * 1024);
      crypto.getRandomValues(jpeg.subarray(0, 65536));
      crypto.getRandomValues(jpeg.subarray(65536));
      jpeg.set([0xff, 0xd8, 0xff, 0xe0, id++ & 0xff]);
      const blob = await sealFrame(screenKey, this.screen.w, this.screen.h, jpeg);
      this.ws.send(JSON.stringify({ t: 'frame', blob: b64(blob) }));
    }, 80);
  }

  stopScreen() {
    clearInterval(this.screenTimer);
    this.screenTimer = null;
  }

  fix() {
    return { ...this.location, at: Date.now(), locOn: true, battery: 54, charging: false, provider: 'fused' };
  }

  // Periodic "last seen" report, encrypted to the paired PC.
  async report() {
    if (!this.pc) return;
    const blob = await sealReport({ pcBoxPub: this.pc.box, report: this.fix() });
    this.ws.send(JSON.stringify({ t: 'report', blob: b64(blob) }));
  }
}
