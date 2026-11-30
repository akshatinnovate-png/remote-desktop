// Writes test vectors for the Kotlin phone code (android/findcore) using the JS reference.
//   node tools/gen-phone-vectors.mjs > android/findcore/src/test/resources/vectors.json
import { generateIdentity, sign, b64 } from '../public/js/protocol.js';
import { deviceCode, registerSignedData, sealCommand, sealReply, sealReport, sealEvent, generateBoxKey } from '../server/device-crypto.js';

const subtle = globalThis.crypto.subtle;
const pkcs8 = async (k) => b64(new Uint8Array(await subtle.exportKey('pkcs8', k)));

const device = await generateIdentity();
const deviceBox = await generateBoxKey();
const pc = await generateIdentity();
const pcBox = await generateBoxKey();
const nonce = crypto.getRandomValues(new Uint8Array(32));
const name = 'Pixel 8 Pro';
const regSig = await sign(device.privateKey, registerSignedData(nonce, deviceBox.publicRaw, name));
const command = { op: 'pair', ts: 1764400000000, nonce: 'abc123', pcName: 'DESKTOP-TEST', pcBox: b64(pcBox.publicRaw) };
const { blob, sig, replyKey } = await sealCommand({ pcIdentityPrivate: pc.privateKey, deviceBoxPub: deviceBox.publicRaw, command });
const reply = { ok: true, name, model: 'Pixel 8 Pro' };
const replyBlob = await sealReply(replyKey, reply);
const report = { lat: 12.9716, lon: 77.5946, acc: 18.5, at: 1764400000000, battery: 54, charging: false, locOn: true };
const reportBlob = await sealReport({ pcBoxPub: pcBox.publicRaw, report });
const event = { type: 'notif', app: 'WhatsApp', title: 'Mom', text: 'Call me', key: 'k1', reply: true, ts: 1764400000000, nonce: 'ev1' };
const ev = await sealEvent({ pcBoxPub: pcBox.publicRaw, event, phoneSignPrivate: device.privateKey });

console.log(JSON.stringify({
  device: { signPrivate: await pkcs8(device.privateKey), signPub: b64(device.publicRaw), code: await deviceCode(device.publicRaw), boxPrivate: await pkcs8(deviceBox.privateKey), boxPub: b64(deviceBox.publicRaw) },
  pc: { idKey: b64(pc.publicRaw), boxPrivate: await pkcs8(pcBox.privateKey), boxPub: b64(pcBox.publicRaw) },
  pcKeys: { idPrivate: await pkcs8(pc.privateKey) },
  register: { nonce: b64(nonce), name, sig: b64(regSig) },
  command: { blob: b64(blob), sig: b64(sig), plain: command },
  reply: { blob: b64(replyBlob), plain: reply },
  report: { blob: b64(reportBlob), plain: report },
  event: { blob: b64(ev.blob), sig: b64(ev.sig), plain: event },
}, null, 2));
