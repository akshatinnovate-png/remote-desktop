// Shared protocol code. Runs unchanged in the phone's browser and in Node
// (the mock agent and the tests), using only the standard WebCrypto API.
// docs/PROTOCOL.md is the written spec; the Windows agent implements the same.

export const PROTOCOL_VERSION = 1;
export const PBKDF2_ITERATIONS = 310000;

// Plaintext message types inside an encrypted record (first byte).
export const MSG = Object.freeze({ JSON: 1, FRAME: 2, FILE_CHUNK: 3, FRAME_RECTS: 4, MEDIA: 5 });
// Media channels: camera pictures (JPEG) and game-mode video (H.264 Annex B).
export const MEDIA = Object.freeze({ CAMERA: 1, VIDEO: 2, KEY: 1 });

// Direction byte at the start of every record's IV.
export const DIR = Object.freeze({ PHONE: 1, AGENT: 2 });

const LABEL_HELLO = 'prd-hello-v1';
const LABEL_REGISTER = 'prd-register-v1';
const LABEL_SESSION = 'prd-session-v1';
const LABEL_AUTH = 'prd-auth-v1';

const subtle = globalThis.crypto.subtle;
const utf8 = new TextEncoder();
const fromUtf8 = new TextDecoder();

// ---------- byte helpers ----------

export function toBytes(data) {
  if (data instanceof Uint8Array) return data;
  if (data instanceof ArrayBuffer) return new Uint8Array(data);
  if (ArrayBuffer.isView(data)) return new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
  throw new TypeError('Expected binary data');
}

export function concat(...parts) {
  const arrays = parts.map((p) => (typeof p === 'string' ? utf8.encode(p) : toBytes(p)));
  const out = new Uint8Array(arrays.reduce((n, a) => n + a.length, 0));
  let off = 0;
  for (const a of arrays) {
    out.set(a, off);
    off += a.length;
  }
  return out;
}

export function u32(n) {
  const b = new Uint8Array(4);
  new DataView(b.buffer).setUint32(0, n >>> 0);
  return b;
}

export function b64(bytes) {
  const u = toBytes(bytes);
  let s = '';
  for (let i = 0; i < u.length; i += 0x8000) s += String.fromCharCode.apply(null, u.subarray(i, i + 0x8000));
  return btoa(s);
}

export function unb64(str) {
  if (typeof str !== 'string') throw new TypeError('Expected base64 string');
  const s = atob(str);
  const u = new Uint8Array(s.length);
  for (let i = 0; i < s.length; i++) u[i] = s.charCodeAt(i);
  return u;
}

export function randomBytes(n) {
  return globalThis.crypto.getRandomValues(new Uint8Array(n));
}

export function bytesEqual(a, b) {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a[i] ^ b[i];
  return diff === 0;
}

// ---------- codes and fingerprints ----------

export function normalizeCode(input) {
  const digits = String(input ?? '').replace(/\D/g, '');
  return /^[1-9]\d{8}$/.test(digits) ? digits : null;
}

export function formatCode(code) {
  return `${code.slice(0, 3)} ${code.slice(3, 6)} ${code.slice(6, 9)}`;
}

export function generateCode() {
  const r = randomBytes(8);
  let n = 0n;
  for (const byte of r) n = (n << 8n) | BigInt(byte);
  return String(100000000n + (n % 900000000n));
}

// Short, human-comparable fingerprint of a PC's identity key, e.g. "4F2A 9C01 77BE 0D13".
export async function fingerprint(idKeyRaw) {
  const hash = new Uint8Array(await subtle.digest('SHA-256', toBytes(idKeyRaw)));
  const hex = Array.from(hash.subarray(0, 8), (b) => b.toString(16).padStart(2, '0')).join('').toUpperCase();
  return hex.match(/.{4}/g).join(' ');
}

// ---------- signatures (identity key: ECDSA P-256, raw 64-byte r||s signatures) ----------

export async function generateIdentity() {
  const kp = await subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
  return {
    privateKey: kp.privateKey,
    publicRaw: new Uint8Array(await subtle.exportKey('raw', kp.publicKey)),
  };
}

export async function exportIdentity(identity) {
  return { publicRaw: b64(identity.publicRaw), privateJwk: await subtle.exportKey('jwk', identity.privateKey) };
}

export async function importIdentity(saved) {
  return {
    privateKey: await subtle.importKey('jwk', saved.privateJwk, { name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign']),
    publicRaw: unb64(saved.publicRaw),
  };
}

export async function sign(privateKey, data) {
  return new Uint8Array(await subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, privateKey, toBytes(data)));
}

export async function verify(publicRaw, signature, data) {
  try {
    const key = await subtle.importKey('raw', toBytes(publicRaw), { name: 'ECDSA', namedCurve: 'P-256' }, false, ['verify']);
    return await subtle.verify({ name: 'ECDSA', hash: 'SHA-256' }, key, toBytes(signature), toBytes(data));
  } catch {
    return false;
  }
}

export function registerSignedData(nonce, code) {
  return concat(LABEL_REGISTER, nonce, code);
}

export function helloSignedData({ eph, nonce, salt, iterations }) {
  return concat(LABEL_HELLO, eph, nonce, salt, u32(iterations));
}

// ---------- password + key agreement ----------

export async function derivePasswordKey(password, salt, iterations = PBKDF2_ITERATIONS) {
  const base = await subtle.importKey('raw', utf8.encode(String(password).normalize('NFC')), 'PBKDF2', false, ['deriveBits']);
  const bits = await subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt: toBytes(salt), iterations }, base, 256);
  return new Uint8Array(bits);
}

export async function generateEphemeral() {
  const kp = await subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
  return { privateKey: kp.privateKey, publicRaw: new Uint8Array(await subtle.exportKey('raw', kp.publicKey)) };
}

// Session key = HKDF-SHA256(ikm = ECDH secret || password key, salt = nonce,
// info = label || agent ephemeral || phone ephemeral). Both sides must know the
// password to get the same key; nobody relaying the traffic can compute it.
export async function deriveSessionKey({ myPrivate, theirPublicRaw, pwKey, nonce, agentEph, phoneEph }) {
  const theirs = await subtle.importKey('raw', toBytes(theirPublicRaw), { name: 'ECDH', namedCurve: 'P-256' }, false, []);
  const shared = new Uint8Array(await subtle.deriveBits({ name: 'ECDH', public: theirs }, myPrivate, 256));
  const ikm = await subtle.importKey('raw', concat(shared, pwKey), 'HKDF', false, ['deriveKey']);
  return subtle.deriveKey(
    { name: 'HKDF', hash: 'SHA-256', salt: toBytes(nonce), info: concat(LABEL_SESSION, agentEph, phoneEph) },
    ikm,
    { name: 'AES-GCM', length: 256 },
    false,
    ['encrypt', 'decrypt'],
  );
}

export const AUTH_PROOF_TEXT = LABEL_AUTH;

// ---------- encrypted channel ----------

// Each record is IV(12) || AES-GCM ciphertext+tag. The IV is
// [direction][0][0][0][64-bit big-endian counter]; the receiver insists on the
// exact next counter, so a relay cannot replay, reorder or reflect messages.
export class SecureChannel {
  constructor(key, myDir) {
    this.key = key;
    this.sendDir = myDir;
    this.recvDir = myDir === DIR.PHONE ? DIR.AGENT : DIR.PHONE;
    this.sendCounter = 0n;
    this.recvCounter = 0n;
  }

  static iv(dir, counter) {
    const iv = new Uint8Array(12);
    iv[0] = dir;
    new DataView(iv.buffer).setBigUint64(4, counter);
    return iv;
  }

  // Reserves the counter synchronously, so records sealed in call order carry
  // increasing counters. Callers must transmit them in the same order.
  async seal(plain) {
    const iv = SecureChannel.iv(this.sendDir, this.sendCounter++);
    const ct = new Uint8Array(await subtle.encrypt({ name: 'AES-GCM', iv }, this.key, toBytes(plain)));
    return concat(iv, ct);
  }

  // Must be called in arrival order (await each before the next).
  async open(record) {
    const r = toBytes(record);
    if (r.length < 12 + 16) throw new Error('Record too short');
    const expected = SecureChannel.iv(this.recvDir, this.recvCounter);
    if (!bytesEqual(r.subarray(0, 12), expected)) throw new Error('Unexpected record counter');
    const plain = await subtle.decrypt({ name: 'AES-GCM', iv: expected }, this.key, r.subarray(12));
    this.recvCounter++;
    return new Uint8Array(plain);
  }
}

// ---------- plaintext message encoding ----------

export function encodeJson(obj) {
  return concat(new Uint8Array([MSG.JSON]), JSON.stringify(obj));
}

// Frame header: id u32, streamW u16, streamH u16, x u16, y u16, w u16, h u16, then JPEG bytes.
// (x, y, w, h) is the rectangle the JPEG covers inside the streamW x streamH screen image.
export function encodeFrame({ id, streamW, streamH, x = 0, y = 0, w, h, jpeg }) {
  const head = new Uint8Array(1 + 16);
  const dv = new DataView(head.buffer);
  head[0] = MSG.FRAME;
  dv.setUint32(1, id >>> 0);
  dv.setUint16(5, streamW);
  dv.setUint16(7, streamH);
  dv.setUint16(9, x);
  dv.setUint16(11, y);
  dv.setUint16(13, w ?? streamW);
  dv.setUint16(15, h ?? streamH);
  return concat(head, jpeg);
}

// Several changed rectangles of one screen update, drawn together and acknowledged once:
// id u32, streamW u16, streamH u16, count u16, then per rectangle x u16, y u16, w u16, h u16, len u32, JPEG bytes.
export function encodeFrameRects({ id, streamW, streamH, rects }) {
  const head = new Uint8Array(1 + 10);
  const dv = new DataView(head.buffer);
  head[0] = MSG.FRAME_RECTS;
  dv.setUint32(1, id >>> 0);
  dv.setUint16(5, streamW);
  dv.setUint16(7, streamH);
  dv.setUint16(9, rects.length);
  const parts = [head];
  for (const r of rects) {
    const rh = new Uint8Array(12);
    const rv = new DataView(rh.buffer);
    rv.setUint16(0, r.x);
    rv.setUint16(2, r.y);
    rv.setUint16(4, r.w);
    rv.setUint16(6, r.h);
    rv.setUint32(8, r.jpeg.length);
    parts.push(rh, r.jpeg);
  }
  return concat(...parts);
}

export function encodeMedia(channel, seq, flags, data) {
  const head = new Uint8Array(7);
  head[0] = MSG.MEDIA;
  head[1] = channel;
  new DataView(head.buffer).setUint32(2, seq >>> 0);
  head[6] = flags;
  return concat(head, data);
}

export function encodeFileChunk(rid, bytes) {
  const head = new Uint8Array(5);
  head[0] = MSG.FILE_CHUNK;
  new DataView(head.buffer).setUint32(1, rid >>> 0);
  return concat(head, bytes);
}

export function decodeMessage(plain) {
  const p = toBytes(plain);
  const dv = new DataView(p.buffer, p.byteOffset, p.byteLength);
  switch (p[0]) {
    case MSG.JSON:
      return { type: MSG.JSON, body: JSON.parse(fromUtf8.decode(p.subarray(1))) };
    case MSG.FRAME:
      if (p.length < 17) throw new Error('Frame too short');
      return {
        type: MSG.FRAME,
        id: dv.getUint32(1),
        streamW: dv.getUint16(5),
        streamH: dv.getUint16(7),
        x: dv.getUint16(9),
        y: dv.getUint16(11),
        w: dv.getUint16(13),
        h: dv.getUint16(15),
        jpeg: p.subarray(17),
      };
    case MSG.FRAME_RECTS: {
      if (p.length < 11) throw new Error('Frame too short');
      const count = dv.getUint16(9);
      const rects = [];
      let off = 11;
      for (let i = 0; i < count; i++) {
        if (off + 12 > p.length) throw new Error('Frame truncated');
        const len = dv.getUint32(off + 8);
        if (off + 12 + len > p.length) throw new Error('Frame truncated');
        rects.push({ x: dv.getUint16(off), y: dv.getUint16(off + 2), w: dv.getUint16(off + 4), h: dv.getUint16(off + 6), jpeg: p.subarray(off + 12, off + 12 + len) });
        off += 12 + len;
      }
      return { type: MSG.FRAME_RECTS, id: dv.getUint32(1), streamW: dv.getUint16(5), streamH: dv.getUint16(7), rects };
    }
    case MSG.FILE_CHUNK:
      if (p.length < 5) throw new Error('Chunk too short');
      return { type: MSG.FILE_CHUNK, rid: dv.getUint32(1), data: p.subarray(5) };
    case MSG.MEDIA:
      // channel u8, seq u32, flags u8, payload
      if (p.length < 7) throw new Error('Media too short');
      return { type: MSG.MEDIA, channel: p[1], seq: dv.getUint32(2), flags: p[6], data: p.subarray(7) };
    default:
      throw new Error(`Unknown message type ${p[0]}`);
  }
}
