import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  DIR,
  SecureChannel,
  derivePasswordKey,
  generateEphemeral,
  deriveSessionKey,
  encodeFrame,
  encodeJson,
  encodeFileChunk,
  encodeFrameRects,
  decodeMessage,
  normalizeCode,
  generateCode,
  formatCode,
  randomBytes,
  MSG,
} from '../public/js/protocol.js';

async function pair(phonePassword, agentPassword) {
  const salt = randomBytes(16);
  const nonce = randomBytes(32);
  const a = await generateEphemeral();
  const p = await generateEphemeral();
  const agentKey = await deriveSessionKey({
    myPrivate: a.privateKey,
    theirPublicRaw: p.publicRaw,
    pwKey: await derivePasswordKey(agentPassword, salt, 100000),
    nonce,
    agentEph: a.publicRaw,
    phoneEph: p.publicRaw,
  });
  const phoneKey = await deriveSessionKey({
    myPrivate: p.privateKey,
    theirPublicRaw: a.publicRaw,
    pwKey: await derivePasswordKey(phonePassword, salt, 100000),
    nonce,
    agentEph: a.publicRaw,
    phoneEph: p.publicRaw,
  });
  return { agent: new SecureChannel(agentKey, DIR.AGENT), phone: new SecureChannel(phoneKey, DIR.PHONE) };
}

test('both sides derive the same key from the same password', async () => {
  const { agent, phone } = await pair('pass word 1', 'pass word 1');
  const rec = await phone.seal(encodeJson({ t: 'hi' }));
  assert.deepEqual(decodeMessage(await agent.open(rec)).body, { t: 'hi' });
  const back = await agent.seal(encodeJson({ t: 'yo' }));
  assert.deepEqual(decodeMessage(await phone.open(back)).body, { t: 'yo' });
});

test('a different password gives a key that cannot decrypt', async () => {
  const { agent, phone } = await pair('pass word 1', 'pass word 2');
  await assert.rejects(agent.open(await phone.seal(encodeJson({ t: 'hi' }))));
});

test('replayed, reordered and reflected records are rejected', async () => {
  const { agent, phone } = await pair('pw pw pw pw', 'pw pw pw pw');
  const r0 = await phone.seal(encodeJson({ n: 0 }));
  const r1 = await phone.seal(encodeJson({ n: 1 }));
  await assert.rejects(agent.open(r1), /counter/); // out of order
  await agent.open(r0);
  await assert.rejects(agent.open(r0), /counter/); // replay
  await agent.open(r1);
  const mine = await agent.seal(encodeJson({ n: 2 }));
  await assert.rejects(agent.open(mine), /counter/); // reflected back to sender
});

test('tampered records are rejected', async () => {
  const { agent, phone } = await pair('pw pw pw pw', 'pw pw pw pw');
  const rec = await phone.seal(encodeJson({ t: 'click' }));
  rec[rec.length - 1] ^= 1;
  await assert.rejects(agent.open(rec));
});

test('frame and file chunk encoding round-trips', () => {
  const jpeg = new Uint8Array([0xff, 0xd8, 1, 2, 3]);
  const f = decodeMessage(encodeFrame({ id: 7, streamW: 1920, streamH: 1080, x: 10, y: 20, w: 30, h: 40, jpeg }));
  assert.equal(f.type, MSG.FRAME);
  assert.deepEqual([f.id, f.streamW, f.streamH, f.x, f.y, f.w, f.h], [7, 1920, 1080, 10, 20, 30, 40]);
  assert.deepEqual([...f.jpeg], [...jpeg]);
  const multi = decodeMessage(
    encodeFrameRects({
      id: 9,
      streamW: 1600,
      streamH: 900,
      rects: [
        { x: 0, y: 64, w: 128, h: 64, jpeg: new Uint8Array([0xff, 0xd8, 7]) },
        { x: 640, y: 832, w: 960, h: 68, jpeg: new Uint8Array([0xff, 0xd8, 8, 9]) },
      ],
    }),
  );
  assert.equal(multi.type, MSG.FRAME_RECTS);
  assert.deepEqual([multi.id, multi.streamW, multi.streamH, multi.rects.length], [9, 1600, 900, 2]);
  assert.deepEqual([multi.rects[1].x, multi.rects[1].y, multi.rects[1].w, multi.rects[1].h, ...multi.rects[1].jpeg], [640, 832, 960, 68, 0xff, 0xd8, 8, 9]);
  const c = decodeMessage(encodeFileChunk(99, new Uint8Array([5, 6])));
  assert.equal(c.rid, 99);
  assert.deepEqual([...c.data], [5, 6]);
});

test('codes are 9 digits and normalised from user input', () => {
  for (let i = 0; i < 200; i++) assert.match(generateCode(), /^[1-9]\d{8}$/);
  assert.equal(normalizeCode('482 913-557'), '482913557');
  assert.equal(normalizeCode('012345678'), null);
  assert.equal(normalizeCode('12345'), null);
  assert.equal(formatCode('482913557'), '482 913 557');
});
