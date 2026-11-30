// Reference implementation of the PC ("agent") side of the protocol, in Node.
// The mock agent uses it with a fake screen; the Windows agent implements the
// same behaviour in C#. Platform-specific work (screen, input, files) is
// delegated to a `host` object; see tools/mock-agent.js for the interface.

import WebSocket from 'ws';
import {
  PROTOCOL_VERSION,
  PBKDF2_ITERATIONS,
  MSG,
  DIR,
  AUTH_PROOF_TEXT,
  SecureChannel,
  b64,
  unb64,
  randomBytes,
  sign,
  generateIdentity,
  exportIdentity,
  importIdentity,
  generateCode,
  derivePasswordKey,
  generateEphemeral,
  deriveSessionKey,
  helloSignedData,
  registerSignedData,
  encodeJson,
  encodeFrame,
  encodeFileChunk,
  decodeMessage,
  fingerprint,
} from '../public/js/protocol.js';

const AUTH_TIMEOUT_MS = 120_000; // the phone user may be checking the fingerprint
const FREE_ATTEMPTS = 5;
const MAX_LOCKOUT_MS = 3_600_000;
const MAX_FRAMES_IN_FLIGHT = 3;
const FILE_CHUNK = 256 * 1024;
const FILE_WINDOW = 8;

// Creates or loads the agent's permanent state: code, identity key, password key.
export async function setupState(saved, { password } = {}) {
  const state = saved ? { ...saved } : {};
  if (!state.identity) state.identity = await exportIdentity(await generateIdentity());
  if (!state.code) state.code = generateCode();
  if (password !== undefined) state.password = await hashPassword(password);
  if (!state.password) throw new Error('A password must be set before the agent can accept connections');
  return state;
}

export async function hashPassword(password) {
  if (String(password).length < 8) throw new Error('Password must be at least 8 characters');
  const salt = randomBytes(16);
  const pwKey = await derivePasswordKey(password, salt, PBKDF2_ITERATIONS);
  return { salt: b64(salt), iterations: PBKDF2_ITERATIONS, pwKey: b64(pwKey) };
}

export class Agent {
  constructor({ serverUrl, state, host, log = console.log, reconnect = true }) {
    this.serverUrl = serverUrl.replace(/\/+$/, '');
    this.state = state;
    this.host = host;
    this.log = log;
    this.reconnect = reconnect;
    this.failures = 0;
    this.lockedUntil = 0;
    this.sessions = new Set();
    this.stopped = false;
    this.backoff = 1000;
  }

  async start() {
    this.identity = await importIdentity(this.state.identity);
    this.fingerprint = await fingerprint(this.identity.publicRaw);
    this.connectControl();
    return new Promise((resolve, reject) => {
      this.onRegistered = resolve;
      this.onFatal = reject;
    });
  }

  stop() {
    this.stopped = true;
    this.control?.close();
    for (const s of this.sessions) s.close();
  }

  connectControl() {
    const ws = new WebSocket(`${this.serverUrl}/ws/agent`);
    this.control = ws;
    ws.on('message', async (data) => {
      let msg;
      try {
        msg = JSON.parse(data.toString());
      } catch {
        return;
      }
      if (msg.t === 'challenge') {
        const sig = await sign(this.identity.privateKey, registerSignedData(unb64(msg.nonce), this.state.code));
        ws.send(JSON.stringify({ t: 'register', code: this.state.code, idKey: b64(this.identity.publicRaw), sig: b64(sig) }));
      } else if (msg.t === 'registered') {
        this.backoff = 1000;
        this.log(`[agent] online with code ${this.state.code}`);
        this.onRegistered?.();
      } else if (msg.t === 'register-failed') {
        this.log(`[agent] registration failed: ${msg.reason}`);
        if (msg.reason === 'code-taken') {
          this.reconnect = false;
          this.onFatal?.(new Error('This code is registered to a different PC on this server'));
        }
      } else if (msg.t === 'session') {
        this.openSession(msg);
      }
    });
    ws.on('close', () => {
      if (this.stopped || !this.reconnect) return;
      const delay = this.backoff;
      this.backoff = Math.min(this.backoff * 2, 30_000);
      setTimeout(() => this.connectControl(), delay).unref?.();
    });
    ws.on('error', (err) => this.log(`[agent] connection error: ${err.message}`));
  }

  openSession({ sid, token, ip }) {
    const ws = new WebSocket(`${this.serverUrl}/ws/relay?sid=${encodeURIComponent(sid)}&token=${encodeURIComponent(token)}`);
    const session = new AgentSession(this, ws, ip);
    this.sessions.add(session);
    ws.on('close', () => {
      this.sessions.delete(session);
      session.cleanup();
    });
    ws.on('error', () => {});
  }

  lockoutRemaining() {
    return Math.max(0, this.lockedUntil - Date.now());
  }

  recordFailure() {
    this.failures++;
    if (this.failures >= FREE_ATTEMPTS) {
      const ms = Math.min(30_000 * 2 ** (this.failures - FREE_ATTEMPTS), MAX_LOCKOUT_MS);
      this.lockedUntil = Date.now() + ms;
    }
  }
}

class AgentSession {
  constructor(agent, ws, ip) {
    this.agent = agent;
    this.host = agent.host;
    this.ws = ws;
    this.ip = ip;
    this.state = 'hello';
    this.recvChain = Promise.resolve();
    this.sendChain = Promise.resolve();
    this.framesInFlight = 0;
    this.frameId = 0;
    this.view = { screen: 0, maxW: 1280, quality: 0.6 };
    this.downloads = new Map();
    this.closed = false;

    ws.on('open', () => this.sendHello());
    ws.on('message', (data, isBinary) => {
      this.recvChain = this.recvChain
        .then(() => this.onMessage(data, isBinary))
        .catch((err) => {
          this.agent.log(`[session] closing: ${err.message}`);
          this.close();
        });
    });
    this.authTimer = setTimeout(() => this.close(), AUTH_TIMEOUT_MS);
  }

  close() {
    if (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING) this.ws.close(1000);
  }

  cleanup() {
    this.closed = true;
    clearTimeout(this.authTimer);
    clearTimeout(this.frameTimer);
    for (const d of this.downloads.values()) d.cancelled = true;
    if (this.state === 'open') this.agent.log('[session] ended');
  }

  async sendHello() {
    const { salt, iterations } = this.agent.state.password;
    this.eph = await generateEphemeral();
    this.nonce = randomBytes(32);
    const saltBytes = unb64(salt);
    const sig = await sign(
      this.agent.identity.privateKey,
      helloSignedData({ eph: this.eph.publicRaw, nonce: this.nonce, salt: saltBytes, iterations }),
    );
    this.ws.send(
      JSON.stringify({
        t: 'hello',
        v: PROTOCOL_VERSION,
        name: this.host.name,
        idKey: b64(this.agent.identity.publicRaw),
        eph: b64(this.eph.publicRaw),
        nonce: b64(this.nonce),
        salt,
        iterations,
        sig: b64(sig),
      }),
    );
  }

  sendPlain(obj) {
    if (this.ws.readyState === WebSocket.OPEN) this.ws.send(JSON.stringify(obj));
  }

  // Encrypts and sends, preserving order. Resolves once handed to the socket.
  send(plain) {
    if (!this.channel) return Promise.reject(new Error('Channel not ready'));
    const sealed = this.channel.seal(plain);
    this.sendChain = this.sendChain.then(async () => {
      const rec = await sealed;
      if (this.ws.readyState === WebSocket.OPEN) this.ws.send(rec);
    });
    return this.sendChain;
  }

  sendJson(obj) {
    return this.send(encodeJson(obj));
  }

  async onMessage(data, isBinary) {
    if (this.state === 'hello') {
      if (isBinary) throw new Error('Expected auth message');
      const msg = JSON.parse(data.toString());
      if (msg.t !== 'auth') throw new Error('Expected auth message');
      await this.authenticate(msg);
      return;
    }
    if (this.state !== 'open' || !isBinary) throw new Error('Unexpected message');
    const m = decodeMessage(await this.channel.open(data));
    if (m.type !== MSG.JSON) throw new Error('Unexpected message type from phone');
    await this.handle(m.body);
  }

  async authenticate(msg) {
    const wait = this.agent.lockoutRemaining();
    if (wait > 0) {
      this.sendPlain({ t: 'denied', reason: 'locked-out', retryAfter: Math.ceil(wait / 1000) });
      return this.close();
    }
    const { pwKey } = this.agent.state.password;
    const phoneEph = unb64(msg.eph);
    const key = await deriveSessionKey({
      myPrivate: this.eph.privateKey,
      theirPublicRaw: phoneEph,
      pwKey: unb64(pwKey),
      nonce: this.nonce,
      agentEph: this.eph.publicRaw,
      phoneEph,
    });
    const channel = new SecureChannel(key, DIR.AGENT);
    let proofOk = false;
    try {
      const m = decodeMessage(await channel.open(unb64(msg.proof)));
      proofOk = m.type === MSG.JSON && m.body.t === 'auth' && m.body.proof === AUTH_PROOF_TEXT;
    } catch {
      proofOk = false;
    }
    if (!proofOk) {
      this.agent.recordFailure();
      const retry = this.agent.lockoutRemaining();
      this.agent.log(`[session] wrong password from ${this.ip ?? 'unknown'} (${this.agent.failures} in a row)`);
      this.sendPlain({ t: 'denied', reason: 'password', retryAfter: retry ? Math.ceil(retry / 1000) : 0 });
      return this.close();
    }
    this.agent.failures = 0;
    clearTimeout(this.authTimer);
    this.channel = channel;
    this.state = 'open';
    this.agent.log(`[session] phone connected from ${this.ip ?? 'unknown'}`);
    await this.sendJson({
      t: 'welcome',
      v: PROTOCOL_VERSION,
      name: this.host.name,
      screens: this.host.screens(),
      status: this.host.status(),
    });
    this.scheduleFrame(0, true);
  }

  // ----- screen -----

  scheduleFrame(delay, force = false) {
    clearTimeout(this.frameTimer);
    this.frameTimer = setTimeout(() => this.pumpFrame(force), delay);
  }

  async pumpFrame(force) {
    if (this.closed) return;
    try {
      // Status goes out even while frames are backed up.
      const status = this.host.status();
      if (status.desktop !== this.lastDesktop) {
        this.lastDesktop = status.desktop;
        force = true;
        await this.sendJson({ t: 'status', ...status });
      }
      if (this.streaming === false || this.framesInFlight >= MAX_FRAMES_IN_FLIGHT) {
        this.scheduleFrame(250); // resumed sooner by the next ack
        return;
      }
      const frame = await this.host.capture({ ...this.view, force });
      if (frame) {
        this.framesInFlight++;
        await this.send(encodeFrame({ id: ++this.frameId, ...frame }));
      }
    } catch (err) {
      this.agent.log(`[session] capture failed: ${err.message}`);
    }
    this.scheduleFrame(this.host.frameIntervalMs ?? 50);
  }

  // ----- phone requests -----

  async handle(msg) {
    switch (msg.t) {
      case 'stream':
        this.streaming = !!msg.on;
        if (this.streaming) {
          this.framesInFlight = 0;
          this.scheduleFrame(0, true);
        }
        break;
      case 'ping':
        await this.sendJson({ t: 'pong', ts: Number(msg.ts) || 0 });
        break;
      case 'ack':
        this.framesInFlight = Math.max(0, this.framesInFlight - 1);
        if (this.framesInFlight < MAX_FRAMES_IN_FLIGHT) this.scheduleFrame(0);
        break;
      case 'view': {
        const screens = this.host.screens();
        const screen = Number.isInteger(msg.screen) && msg.screen >= 0 && msg.screen < screens.length ? msg.screen : this.view.screen;
        const maxW = clamp(Number(msg.maxW) || this.view.maxW, 320, 3840);
        const quality = clamp(Number(msg.quality) || this.view.quality, 0.1, 0.95);
        this.view = { screen, maxW, quality };
        this.scheduleFrame(0, true);
        break;
      }
      case 'mouse':
        if (['move', 'down', 'up'].includes(msg.k)) {
          this.host.mouse({ k: msg.k, x: clamp(Number(msg.x), 0, 1), y: clamp(Number(msg.y), 0, 1), b: [0, 1, 2].includes(msg.b) ? msg.b : 0 }, this.view.screen);
        }
        break;
      case 'wheel':
        this.host.wheel({ dx: clamp(Number(msg.dx) || 0, -10000, 10000), dy: clamp(Number(msg.dy) || 0, -10000, 10000) });
        break;
      case 'key':
        if (typeof msg.key === 'string' && msg.key.length <= 32) {
          const mods = Array.isArray(msg.mods) ? msg.mods.filter((m) => ['ctrl', 'alt', 'shift', 'win'].includes(m)) : [];
          this.host.key({ key: msg.key, mods });
        }
        break;
      case 'text':
        if (typeof msg.s === 'string' && msg.s.length <= 4096) this.host.text(msg.s);
        break;
      case 'sas':
        this.host.sas();
        break;
      case 'fs-drives':
        await this.sendJson({ t: 'fs', rid: msg.rid, ok: true, path: null, parent: null, entries: await this.host.drives() });
        break;
      case 'fs-list':
        try {
          const r = await this.host.list(String(msg.path));
          await this.sendJson({ t: 'fs', rid: msg.rid, ok: true, ...r });
        } catch (err) {
          await this.sendJson({ t: 'fs', rid: msg.rid, ok: false, error: err.message });
        }
        break;
      case 'fs-get':
        this.startDownload(msg.rid >>> 0, String(msg.path));
        break;
      case 'fs-ack': {
        const d = this.downloads.get(msg.rid >>> 0);
        if (d) {
          d.inFlight--;
          d.wake?.();
        }
        break;
      }
      case 'fs-cancel': {
        const d = this.downloads.get(msg.rid >>> 0);
        if (d) {
          d.cancelled = true;
          d.wake?.();
        }
        break;
      }
      default:
        break; // ignore unknown messages from newer phone apps
    }
  }

  async startDownload(rid, path) {
    if (this.downloads.has(rid)) return;
    const d = { inFlight: 0, cancelled: false, wake: null };
    this.downloads.set(rid, d);
    try {
      const file = await this.host.openRead(path);
      await this.sendJson({ t: 'file-start', rid, name: file.name, size: file.size });
      for await (const chunk of file.chunks(FILE_CHUNK)) {
        while (d.inFlight >= FILE_WINDOW && !d.cancelled && !this.closed) await new Promise((r) => (d.wake = r));
        if (d.cancelled || this.closed) break;
        d.inFlight++;
        await this.send(encodeFileChunk(rid, chunk));
      }
      await file.close?.();
      if (!this.closed) await this.sendJson(d.cancelled ? { t: 'file-error', rid, error: 'cancelled' } : { t: 'file-end', rid });
    } catch (err) {
      if (!this.closed) await this.sendJson({ t: 'file-error', rid, error: err.message });
    } finally {
      this.downloads.delete(rid);
    }
  }
}

function clamp(v, lo, hi) {
  return Number.isFinite(v) ? Math.min(hi, Math.max(lo, v)) : lo;
}
