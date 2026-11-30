// Web Push for security alerts. The PC decides when to alert and to which
// subscriptions; the server only delivers. VAPID keys must stay the same across
// restarts (phones subscribe against the public key), so they come from:
//   VAPID_SEED (any random string; keys are derived from it)  - recommended on Render
//   or VAPID_PUBLIC_KEY + VAPID_PRIVATE_KEY
//   or a generated pair saved in DATA_DIR/vapid.json.

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import webpush from 'web-push';

const P256_ORDER = BigInt('0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551');

const b64url = (buf) => Buffer.from(buf).toString('base64url');

function keysFromSeed(seed) {
  for (let i = 0; ; i++) {
    const d = Buffer.from(crypto.hkdfSync('sha256', seed, 'prd-vapid', `key-${i}`, 32));
    const n = BigInt('0x' + d.toString('hex'));
    if (n === 0n || n >= P256_ORDER) continue; // practically never
    const ecdh = crypto.createECDH('prime256v1');
    ecdh.setPrivateKey(d);
    return { publicKey: b64url(ecdh.getPublicKey()), privateKey: b64url(d) };
  }
}

export function loadVapidKeys(dataDir, env = process.env, log = console.log) {
  if (env.VAPID_SEED) return keysFromSeed(env.VAPID_SEED);
  if (env.VAPID_PUBLIC_KEY && env.VAPID_PRIVATE_KEY) return { publicKey: env.VAPID_PUBLIC_KEY, privateKey: env.VAPID_PRIVATE_KEY };
  const file = dataDir ? path.join(dataDir, 'vapid.json') : null;
  try {
    if (file) return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    /* create below */
  }
  const keys = webpush.generateVAPIDKeys();
  if (file) {
    fs.mkdirSync(dataDir, { recursive: true });
    fs.writeFileSync(file, JSON.stringify(keys));
  }
  log('[push] No VAPID_SEED set: generated alert keys. Set VAPID_SEED so alerts keep working after the server restarts.');
  return keys;
}

export function validSubscription(sub) {
  return (
    sub &&
    typeof sub.endpoint === 'string' &&
    sub.endpoint.startsWith('https://') &&
    sub.endpoint.length < 2000 &&
    typeof sub.keys?.p256dh === 'string' &&
    typeof sub.keys?.auth === 'string' &&
    sub.keys.p256dh.length < 200 &&
    sub.keys.auth.length < 100
  );
}

export class PushSender {
  constructor({ keys, subject = process.env.VAPID_SUBJECT || 'mailto:alerts@remote-desktop.invalid', send = webpush.sendNotification }) {
    this.keys = keys;
    this.subject = subject;
    this.sendImpl = send;
  }

  // Resolves to 'sent', 'gone' (subscription no longer valid) or 'failed'.
  async send(sub, payload) {
    try {
      await this.sendImpl(sub, JSON.stringify(payload), {
        TTL: 3600,
        urgency: 'high',
        vapidDetails: { subject: this.subject, publicKey: this.keys.publicKey, privateKey: this.keys.privateKey },
      });
      return 'sent';
    } catch (err) {
      if (err?.statusCode === 404 || err?.statusCode === 410) return 'gone';
      return 'failed';
    }
  }
}
