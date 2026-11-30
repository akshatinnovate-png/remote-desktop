// Phone side of a connection to one PC. No DOM access, so it also runs in Node tests.
//
// Events (CustomEvent, data in `detail`):
//   'status'      { stage: 'connecting'|'waiting'|'verifying'|'authenticating' }
//   'identity'    { fingerprint, idKey, name, pinned }  -> call session.trust() or session.close()
//   'open'        { name, screens, status, fingerprint, idKey }
//   'frame'       { id, streamW, streamH, rects: [{ x, y, w, h, jpeg }] }   -> call session.ack(id) after drawing
//   'message'     JSON message from the PC (fs, file-*, status, ...)
//   'filechunk'   { rid, data }
//   'close'       { reason, retryAfter?, message }

import {
  PROTOCOL_VERSION,
  MSG,
  DIR,
  AUTH_PROOF_TEXT,
  SecureChannel,
  b64,
  unb64,
  verify,
  fingerprint,
  derivePasswordKey,
  generateEphemeral,
  deriveSessionKey,
  helloSignedData,
  encodeJson,
  decodeMessage,
} from './protocol.js';

const SERVER_MESSAGES = {
  offline: 'That PC is offline. Check that it is switched on, connected to the internet and running the app.',
  'bad-code': 'That code is not valid. Codes are 9 digits.',
  busy: 'That PC already has the maximum number of phones connected.',
  rejected: 'The PC refused the connection.',
  timeout: 'The PC did not answer in time.',
};

export class RemoteSession extends EventTarget {
  // pinnedIdKey: base64 identity key remembered from an earlier connection, or null.
  // guest: { id, secret } from a share link, used instead of the password.
  // device: random id of this phone (so the PC doesn't alert this phone about itself).
  constructor({ wsUrl, code, password = null, pinnedIdKey = null, guest = null, device = null, expectFingerprint = null }) {
    super();
    this.wsUrl = wsUrl;
    this.code = code;
    this.password = password;
    this.pinnedIdKey = pinnedIdKey;
    this.guest = guest;
    this.device = device;
    this.expectFingerprint = expectFingerprint;
    this.stage = 'idle';
    this.closed = false;
    this.recvChain = Promise.resolve();
    this.sendChain = Promise.resolve();
  }

  emit(type, detail) {
    this.dispatchEvent(new CustomEvent(type, { detail }));
  }

  setStage(stage) {
    this.stage = stage;
    this.emit('status', { stage });
  }

  connect() {
    this.setStage('connecting');
    const ws = new WebSocket(`${this.wsUrl}/ws/phone?code=${encodeURIComponent(this.code)}`);
    ws.binaryType = 'arraybuffer';
    this.ws = ws;
    ws.addEventListener('message', (ev) => {
      this.recvChain = this.recvChain
        .then(() => this.onMessage(ev.data))
        .catch((err) => this.fail('error', `Connection problem: ${err.message}`));
    });
    ws.addEventListener('close', () => {
      if (!this.closed) {
        const msg =
          this.stage === 'open'
            ? 'The connection to the PC was lost.'
            : this.stage === 'connecting'
              ? 'Could not reach the server. Check your internet connection.'
              : 'The connection closed before it was ready.';
        this.fail('disconnected', msg);
      }
    });
    ws.addEventListener('error', () => {});
  }

  close() {
    this.fail('closed', 'Disconnected.');
  }

  fail(reason, message, extra = {}) {
    if (this.closed) return;
    this.closed = true;
    this.stage = 'closed';
    this.password = null;
    try {
      this.ws?.close(1000);
    } catch {
      /* already closed */
    }
    this.emit('close', { reason, message, ...extra });
  }

  async onMessage(data) {
    if (this.closed) return;
    const isText = typeof data === 'string';

    if (this.stage === 'connecting' || this.stage === 'waiting') {
      if (!isText) throw new Error('Unexpected data from server');
      const msg = JSON.parse(data);
      if (msg.srv === 'waiting') return this.setStage('waiting');
      if (msg.srv === 'ready') return this.setStage('verifying');
      return this.fail(msg.srv ?? 'error', SERVER_MESSAGES[msg.srv] ?? 'The server refused the connection.');
    }

    if (this.stage === 'verifying') {
      if (!isText) throw new Error('Expected hello from PC');
      const hello = JSON.parse(data);
      if (hello.t !== 'hello') throw new Error('Expected hello from PC');
      if (hello.v !== PROTOCOL_VERSION) {
        return this.fail('version', 'The PC app and this page are different versions. Update the PC app.');
      }
      await this.checkHello(hello);
      return;
    }

    if (this.stage === 'authenticating') {
      if (isText) {
        const msg = JSON.parse(data);
        if (msg.t === 'denied') {
          if (msg.reason === 'guest-expired') return this.fail('guest-expired', 'This share link has expired or was turned off by the owner.');
          if (msg.reason === 'locked-out') {
            return this.fail('locked-out', `Too many wrong passwords. Try again in ${formatWait(msg.retryAfter)}.`, { retryAfter: msg.retryAfter });
          }
          const extra = msg.retryAfter ? ` Too many attempts: wait ${formatWait(msg.retryAfter)} before trying again.` : '';
          return this.fail('password', `Wrong password.${extra}`, { retryAfter: msg.retryAfter });
        }
        throw new Error('Unexpected message during sign-in');
      }
      const m = decodeMessage(await this.channel.open(data));
      if (m.type !== MSG.JSON || m.body.t !== 'welcome') throw new Error('Expected welcome from PC');
      this.stage = 'open';
      this.emit('open', { ...m.body, fingerprint: this.fingerprint, idKey: this.hello.idKey });
      return;
    }

    if (this.stage === 'open') {
      if (isText) throw new Error('Unencrypted message after sign-in');
      const m = decodeMessage(await this.channel.open(data));
      if (m.type === MSG.FRAME) {
        // Older single-rectangle frames: present them like a one-rectangle update.
        this.emit('frame', { id: m.id, streamW: m.streamW, streamH: m.streamH, rects: [{ x: m.x, y: m.y, w: m.w, h: m.h, jpeg: m.jpeg }] });
      } else if (m.type === MSG.FRAME_RECTS) this.emit('frame', m);
      else if (m.type === MSG.FILE_CHUNK) this.emit('filechunk', m);
      else if (m.type === MSG.MEDIA) this.emit('media', m);
      else this.emit('message', m.body);
    }
  }

  async checkHello(hello) {
    const idKey = unb64(hello.idKey);
    const eph = unb64(hello.eph);
    const nonce = unb64(hello.nonce);
    const salt = unb64(hello.salt);
    const iterations = hello.iterations;
    if (!Number.isInteger(iterations) || iterations < 100000 || iterations > 10000000) throw new Error('Bad sign-in parameters');
    const ok = await verify(idKey, unb64(hello.sig), helloSignedData({ eph, nonce, salt, iterations }));
    if (!ok) return this.fail('identity', 'The PC sent an invalid signature. Not connecting.');
    this.hello = hello;
    this.fingerprint = await fingerprint(idKey);
    if (this.pinnedIdKey && this.pinnedIdKey !== hello.idKey) {
      return this.fail(
        'identity-changed',
        'Warning: this code now belongs to a different PC than last time. If you did not reinstall the PC app, someone may be impersonating your PC. Not connecting.',
        { fingerprint: this.fingerprint, idKey: hello.idKey },
      );
    }
    if (this.pinnedIdKey) return this.authenticate();
    // Share links carry the start of the PC's fingerprint, so guests are checked automatically.
    if (this.expectFingerprint) {
      if (this.fingerprint.replaceAll(' ', '').startsWith(this.expectFingerprint.toUpperCase())) return this.authenticate();
      return this.fail('identity', 'This link does not match the PC that answered. Not connecting.');
    }
    // First connection to this code: let the user compare fingerprints first.
    this.stage = 'confirm';
    this.emit('identity', { fingerprint: this.fingerprint, idKey: hello.idKey, name: hello.name, pinned: false });
  }

  // Call after the user confirms the fingerprint of a new PC.
  trust() {
    if (this.stage !== 'confirm') return;
    this.recvChain = this.recvChain.then(() => this.authenticate()).catch((err) => this.fail('error', err.message));
  }

  async authenticate() {
    this.setStage('authenticating');
    const { hello } = this;
    const agentEph = unb64(hello.eph);
    const pwKey = this.guest
      ? new Uint8Array(await crypto.subtle.digest('SHA-256', base64UrlToBytes(this.guest.secret)))
      : await derivePasswordKey(this.password, unb64(hello.salt), hello.iterations);
    this.password = null;
    const mine = await generateEphemeral();
    const key = await deriveSessionKey({
      myPrivate: mine.privateKey,
      theirPublicRaw: agentEph,
      pwKey,
      nonce: unb64(hello.nonce),
      agentEph,
      phoneEph: mine.publicRaw,
    });
    this.channel = new SecureChannel(key, DIR.PHONE);
    const proof = await this.channel.seal(encodeJson({ t: 'auth', proof: AUTH_PROOF_TEXT, ...(this.device ? { device: this.device } : {}) }));
    this.ws.send(JSON.stringify({ t: 'auth', eph: b64(mine.publicRaw), proof: b64(proof), ...(this.guest ? { guest: this.guest.id } : {}) }));
  }

  send(obj) {
    this.sendPlain(encodeJson(obj));
  }

  // Sends an already-encoded plaintext message (e.g. a file chunk for an upload).
  // Returns a promise that resolves once it has been handed to the socket.
  sendPlain(plain) {
    if (this.stage !== 'open' || this.closed) return Promise.resolve();
    const sealed = this.channel.seal(plain);
    this.sendChain = this.sendChain
      .then(async () => {
        const rec = await sealed;
        if (this.ws.readyState === WebSocket.OPEN) this.ws.send(rec);
      })
      .catch(() => {});
    return this.sendChain;
  }

  ack(id) {
    this.send({ t: 'ack', id });
  }
}

function base64UrlToBytes(s) {
  return unb64(s.replaceAll('-', '+').replaceAll('_', '/') + '='.repeat((4 - (s.length % 4)) % 4));
}

function formatWait(seconds) {
  if (!seconds) return 'a moment';
  if (seconds < 90) return `${seconds} seconds`;
  return `${Math.ceil(seconds / 60)} minutes`;
}
