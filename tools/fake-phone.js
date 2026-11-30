// A pretend Android companion app for tests: same protocol and rules as
// android/app (see docs/FIND-MY-PHONE.md), with a fixed location.

import WebSocket from 'ws';
import { generateIdentity, sign, b64, unb64, bytesEqual } from '../public/js/protocol.js';
import { generateBoxKey, registerSignedData, openCommand, verifyCommand, sealReply, sealReport } from '../server/device-crypto.js';

const MAX_SKEW_MS = 10 * 60 * 1000;

export class FakePhone {
  constructor({ serverUrl, name = 'Pixel Test', location = { lat: 12.9716, lon: 77.5946, acc: 18 } }) {
    this.serverUrl = serverUrl;
    this.name = name;
    this.location = location;
    this.pc = null; // { idKey, name, box }
    this.ringing = false;
    this.seen = new Set();
    this.log = [];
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
        }
      });
      ws.on('error', reject);
    });
  }

  stop() {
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
    const { command, replyKey } = opened;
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
      default:
        return reply({ ok: false, error: 'unknown-op' });
    }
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
