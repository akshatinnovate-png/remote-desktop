// Find-my-phone protocol: reference implementation (WebCrypto) used by tests and the
// test vector generator, and by the server (pairing codes). The PC side is agent-windows/RemoteDesktop.Core/PhoneLink.cs,
// the phone side android/findcore. Spec: docs/FIND-MY-PHONE.md.

import { concat, b64, unb64, sign, verify, toBytes } from '../public/js/protocol.js';

const subtle = globalThis.crypto.subtle;
const utf8 = new TextEncoder();
const fromUtf8 = new TextDecoder();

export const LABEL_DEVICE = 'prd-device-v1';
export const LABEL_OWNER = 'prd-owner-v1';
export const LABEL_CMD_SIG = 'prd-cmd-sig-v1';
export const INFO_CMD = 'prd-cmd-v1';
export const INFO_REPLY = 'prd-reply-v1';
export const INFO_REPORT = 'prd-report-v1';
export const INFO_SCREEN = 'prd-screen-v1';

// ---------- pairing code: first 60 bits of SHA-256(signPub), Crockford base32 ----------

const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';

export async function deviceCode(signPubRaw) {
  const h = new Uint8Array(await subtle.digest('SHA-256', toBytes(signPubRaw)));
  let bits = 0n;
  for (let i = 0; i < 8; i++) bits = (bits << 8n) | BigInt(h[i]);
  bits >>= 4n; // 60 bits
  let out = '';
  for (let i = 11; i >= 0; i--) out += CROCKFORD[Number((bits >> BigInt(i * 5)) & 31n)];
  return out;
}

export const formatDeviceCode = (c) => `${c.slice(0, 4)}-${c.slice(4, 8)}-${c.slice(8, 12)}`;

export function normalizeDeviceCode(input) {
  const c = String(input ?? '')
    .toUpperCase()
    .replace(/[^0-9A-Z]/g, '')
    .replace(/O/g, '0')
    .replace(/[IL]/g, '1');
  return /^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{12}$/.test(c) ? c : null;
}

export function registerSignedData(nonce, boxPub, name) {
  return concat(LABEL_DEVICE, nonce, boxPub, name);
}

export function ownerSignedData(nonce, code) {
  return concat(LABEL_OWNER, nonce, code);
}

// ---------- keys ----------

export async function generateBoxKey() {
  const kp = await subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
  return { privateKey: kp.privateKey, publicRaw: new Uint8Array(await subtle.exportKey('raw', kp.publicKey)) };
}

async function ecdh(privateKey, publicRaw) {
  const pub = await subtle.importKey('raw', toBytes(publicRaw), { name: 'ECDH', namedCurve: 'P-256' }, false, []);
  return new Uint8Array(await subtle.deriveBits({ name: 'ECDH', public: pub }, privateKey, 256));
}

async function hkdf(secret, salt, info) {
  const k = await subtle.importKey('raw', secret, 'HKDF', false, ['deriveKey']);
  return subtle.deriveKey({ name: 'HKDF', hash: 'SHA-256', salt, info: utf8.encode(info) }, k, { name: 'AES-GCM', length: 256 }, true, ['encrypt', 'decrypt']);
}

async function seal(key, plaintext, iv = crypto.getRandomValues(new Uint8Array(12))) {
  const ct = new Uint8Array(await subtle.encrypt({ name: 'AES-GCM', iv }, key, toBytes(plaintext)));
  return concat(iv, ct);
}

async function open(key, ivAndCt) {
  const b = toBytes(ivAndCt);
  return new Uint8Array(await subtle.decrypt({ name: 'AES-GCM', iv: b.subarray(0, 12) }, key, b.subarray(12)));
}

// ---------- PC -> phone command ----------

// Returns { blob, sig, replyKey, screenKey }. replyKey reads the phone's answer;
// screenKey decrypts screen frames when this command starts screen sharing.
export async function sealCommand({ pcIdentityPrivate, deviceBoxPub, command, ephemeral, iv }) {
  const eph = ephemeral ?? (await generateBoxKey());
  const shared = await ecdh(eph.privateKey, deviceBoxPub);
  const key = await hkdf(shared, eph.publicRaw, INFO_CMD);
  const replyKey = await hkdf(shared, eph.publicRaw, INFO_REPLY);
  const screenKey = await hkdf(shared, eph.publicRaw, INFO_SCREEN);
  const blob = concat(eph.publicRaw, await seal(key, utf8.encode(JSON.stringify(command)), iv));
  const sig = await sign(pcIdentityPrivate, concat(LABEL_CMD_SIG, blob));
  return { blob, sig, replyKey, screenKey };
}

// Phone side: returns { command, replyKey, screenKey } (does not check who signed: see verifyCommand).
export async function openCommand({ boxPrivate, blob }) {
  const b = toBytes(blob);
  const ephPub = b.subarray(0, 65);
  const shared = await ecdh(boxPrivate, ephPub);
  const key = await hkdf(shared, ephPub, INFO_CMD);
  const replyKey = await hkdf(shared, ephPub, INFO_REPLY);
  const screenKey = await hkdf(shared, ephPub, INFO_SCREEN);
  const command = JSON.parse(fromUtf8.decode(await open(key, b.subarray(65))));
  return { command, replyKey, screenKey };
}

// Screen frame: encrypted [w u16-be, h u16-be, ...jpeg]. Frames are independent images,
// so a random IV per frame is enough (a lost or late frame is harmless).
export async function sealFrame(screenKey, w, h, jpeg) {
  const head = new Uint8Array(4);
  new DataView(head.buffer).setUint16(0, w);
  new DataView(head.buffer).setUint16(2, h);
  return seal(screenKey, concat(head, jpeg));
}

// A status note instead of a picture: w = h = 0, then UTF-8 text
// ("screen-off", "locked", "unlocked", "secure", "error:<code>").
export const sealStatus = (screenKey, status) => seal(screenKey, concat(new Uint8Array(4), utf8.encode(status)));

// Returns { w, h, jpeg } for a picture, or { status } for a note.
export async function openFrame(screenKey, blob) {
  const plain = await open(screenKey, blob);
  const dv = new DataView(plain.buffer, plain.byteOffset, plain.byteLength);
  const w = dv.getUint16(0);
  const h = dv.getUint16(2);
  if (w === 0 && h === 0) return { status: fromUtf8.decode(plain.subarray(4)) };
  return { w, h, jpeg: plain.subarray(4) };
}

export const verifyCommand = (pcIdKey, blob, sig) => verify(pcIdKey, sig, concat(LABEL_CMD_SIG, blob));

export const sealReply = async (replyKey, reply, iv) => seal(replyKey, utf8.encode(JSON.stringify(reply)), iv);
export const openReply = async (replyKey, blob) => JSON.parse(fromUtf8.decode(await open(replyKey, blob)));

// ---------- phone -> PC location report (stored by the server for "last seen") ----------

export async function sealReport({ pcBoxPub, report, ephemeral, iv }) {
  const eph = ephemeral ?? (await generateBoxKey());
  const key = await hkdf(await ecdh(eph.privateKey, pcBoxPub), eph.publicRaw, INFO_REPORT);
  return concat(eph.publicRaw, await seal(key, utf8.encode(JSON.stringify(report)), iv));
}

export async function openReport({ pcBoxPrivate, blob }) {
  const b = toBytes(blob);
  const ephPub = b.subarray(0, 65);
  const key = await hkdf(await ecdh(pcBoxPrivate, ephPub), ephPub, INFO_REPORT);
  return JSON.parse(fromUtf8.decode(await open(key, b.subarray(65))));
}

// ---------- phone -> PC events (notifications, photo backup), passed on live ----------
// blob = E.pub || AES-GCM(HKDF(ECDH(E, PC box), salt E.pub, "prd-event-v1"), json);
// sig = ECDSA(phone sign key, "prd-event-sig-v1" || blob). json has ts and nonce.

export const INFO_EVENT = 'prd-event-v1';
const LABEL_EVENT_SIG = utf8.encode('prd-event-sig-v1');

export async function sealEvent({ pcBoxPub, event, phoneSignPrivate }) {
  const eph = await generateBoxKey();
  const key = await hkdf(await ecdh(eph.privateKey, pcBoxPub), eph.publicRaw, INFO_EVENT);
  const blob = concat(eph.publicRaw, await seal(key, utf8.encode(JSON.stringify(event))));
  const sig = await sign(phoneSignPrivate, concat(LABEL_EVENT_SIG, blob));
  return { blob, sig };
}

export async function openEvent({ pcBoxPrivate, phoneSignPub, blob, sig }) {
  const b = toBytes(blob);
  if (!(await verify(phoneSignPub, toBytes(sig), concat(LABEL_EVENT_SIG, b)))) throw new Error('bad event signature');
  const ephPub = b.subarray(0, 65);
  const key = await hkdf(await ecdh(pcBoxPrivate, ephPub), ephPub, INFO_EVENT);
  return JSON.parse(fromUtf8.decode(await open(key, b.subarray(65))));
}

export { b64, unb64 };
