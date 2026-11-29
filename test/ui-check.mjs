// Drives the phone page in a real (headless) browser against the mock PC.
//   node test/ui-check.mjs [screenshot-dir]
// Needs Playwright with Chromium available (require('playwright')).
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { createAppServer } from '../server/index.js';
import { Agent, setupState } from '../tools/agent-core.js';
import { MockHost } from '../tools/mock-agent.js';
import { formatCode } from '../public/js/protocol.js';

const require = createRequire(import.meta.url);
const { chromium, devices } = require('playwright');

const shotDir = process.argv[2] ?? null;
const PASSWORD = 'my test password';
const quiet = () => {};

const app = createAppServer({ dataDir: fs.mkdtempSync(path.join(os.tmpdir(), 'prd-ui-')), log: quiet });
await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
const base = `http://127.0.0.1:${app.server.address().port}`;

const filesDir = fs.mkdtempSync(path.join(os.tmpdir(), 'prd-ui-files-'));
fs.writeFileSync(path.join(filesDir, 'report.txt'), 'quarterly numbers');
fs.mkdirSync(path.join(filesDir, 'Photos'));
const state = await setupState(null, { password: PASSWORD });
const host = new MockHost({ name: 'TEST-PC', filesRoot: filesDir, log: quiet });
const agent = new Agent({ serverUrl: base.replace('http', 'ws'), state, host, log: quiet });
await agent.start();

const browser = await chromium.launch();
const context = await browser.newContext({ ...devices['Pixel 7'], acceptDownloads: true });
const page = await context.newPage();
const errors = [];
page.on('pageerror', (e) => errors.push(e.message));
page.on('console', (m) => m.type() === 'error' && errors.push(m.text()));
const shot = async (name) => shotDir && page.screenshot({ path: path.join(shotDir, `${name}.png`) });

try {
  await page.goto(base);
  await shot('1-connect');

  // Wrong password first.
  await page.fill('#code-input', state.code);
  assert.equal(await page.inputValue('#code-input'), formatCode(state.code));
  await page.fill('#password-input', 'not the password');
  await page.click('#connect-button');
  await page.waitForSelector('#dialog:not([hidden])');
  assert.ok((await page.textContent('#dialog-body')).includes(agent.fingerprint.replaceAll(' ', '')));
  await shot('2-fingerprint');
  await page.click('#dialog-ok');
  await page.waitForFunction(() => document.querySelector('#connect-status').textContent.includes('Wrong password'));

  // Right password. The PC was not trusted yet (wrong password never opened), so confirm again.
  await page.fill('#password-input', PASSWORD);
  await page.click('#connect-button');
  await page.waitForSelector('#dialog:not([hidden])');
  await page.click('#dialog-ok');
  await page.waitForSelector('#viewer-view:not([hidden])');
  await page.waitForSelector('#stage-message[hidden]', { state: 'attached' });
  await page.waitForTimeout(300);
  await shot('3-screen');

  // Tap in the middle of the stage -> left click near the middle of the PC screen.
  host.events.length = 0;
  const box = await page.locator('#stage').boundingBox();
  await page.touchscreen.tap(box.x + box.width / 2, box.y + box.height / 2);
  await waitFor(() => host.events.some((e) => e.type === 'mouse' && e.k === 'up'));
  const down = host.events.find((e) => e.k === 'down');
  assert.equal(down.b, 0);
  assert.ok(Math.abs(down.x - 0.5) < 0.02 && Math.abs(down.y - 0.5) < 0.02, `click at ${down.x},${down.y}`);

  // Two-finger flick upwards -> scroll down on the PC (natural scrolling), with momentum, and no zoom.
  host.events.length = 0;
  const transformBefore = await page.$eval('#screen', (c) => c.style.transform);
  await page.evaluate(async ({ x, y }) => {
    const stage = document.getElementById('stage');
    const fire = (type, id, cx, cy) =>
      stage.dispatchEvent(new PointerEvent(type, { pointerId: id, pointerType: 'touch', clientX: cx, clientY: cy, bubbles: true, cancelable: true, isPrimary: id === 1 }));
    const frame = () => new Promise((r) => requestAnimationFrame(r));
    fire('pointerdown', 1, x - 40, y);
    fire('pointerdown', 2, x + 40, y);
    for (let i = 1; i <= 8; i++) {
      await frame();
      fire('pointermove', 1, x - 40, y - i * 20);
      fire('pointermove', 2, x + 40, y - i * 20);
    }
    fire('pointerup', 1, x - 40, y - 160);
    fire('pointerup', 2, x + 40, y - 160);
  }, { x: box.x + box.width / 2, y: box.y + box.height * 0.7 });
  await page.waitForTimeout(1200); // let the flick momentum run out
  const wheel = host.events.filter((e) => e.type === 'wheel');
  const totalDy = wheel.reduce((a, e) => a + e.dy, 0);
  assert.ok(wheel.length > 0, 'scroll reached the PC');
  assert.ok(totalDy > 160, `momentum carried the scroll further than the fingers moved (got ${totalDy})`);
  assert.ok(wheel.every((e) => e.dy >= 0), 'always scrolls the same way');
  assert.equal(await page.$eval('#screen', (c) => c.style.transform), transformBefore, 'scrolling must not zoom');
  assert.ok(!host.events.some((e) => e.type === 'mouse'), 'scrolling must not click');

  // Type through the phone keyboard bridge.
  await page.click('#btn-keyboard');
  await page.keyboard.type('hi there');
  await waitFor(() => host.events.filter((e) => e.type === 'text').map((e) => e.s).join('') === 'hi there');
  await page.keyboard.press('Backspace');
  await waitFor(() => host.events.some((e) => e.type === 'key' && e.key === 'Backspace'));

  // Special keys panel: Ctrl then a shortcut.
  await page.click('#btn-keys');
  await page.click('[data-mod="ctrl"]');
  await page.click('[data-key="Home"]');
  await waitFor(() => host.events.some((e) => e.type === 'key' && e.key === 'Home' && e.mods.includes('ctrl')));
  await shot('4-keys');

  // Ctrl+Alt+Del
  await page.click('#btn-cad');
  await waitFor(() => host.events.some((e) => e.type === 'sas'));
  await page.waitForSelector('#badge:not([hidden])');

  // Files: browse and download.
  await page.click('#btn-files');
  await page.waitForSelector('#files-list button');
  await page.click('#files-list button'); // the shared folder
  await page.waitForFunction(() => [...document.querySelectorAll('#files-list .name')].some((n) => n.textContent === 'report.txt'));
  await shot('5-files');
  const [download] = await Promise.all([
    page.waitForEvent('download'),
    page.locator('#files-list button', { hasText: 'report.txt' }).click(),
  ]);
  assert.equal(download.suggestedFilename(), 'report.txt');
  assert.equal(fs.readFileSync(await download.path(), 'utf8'), 'quarterly numbers');

  // Disconnect returns to the connect screen with the PC remembered.
  await page.click('#btn-disconnect');
  await page.click('#dialog-ok');
  await page.waitForSelector('#connect-view:not([hidden])');
  assert.match(await page.textContent('#saved-list'), /TEST-PC/);
  await shot('6-saved');

  // Second connection: pinned, so no fingerprint dialog.
  await page.fill('#password-input', PASSWORD);
  await page.click('#connect-button');
  await page.waitForSelector('#viewer-view:not([hidden])');
  assert.equal(await page.isVisible('#dialog'), false);

  assert.deepEqual(errors, []);
  console.log('UI check passed');
} catch (err) {
  await shot('failure');
  console.error('UI check failed:', err);
  console.error('Page errors:', errors);
  process.exitCode = 1;
} finally {
  await browser.close();
  agent.stop();
  await app.close();
}

async function waitFor(cond, timeoutMs = 5000) {
  const end = Date.now() + timeoutMs;
  while (!cond()) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 20));
  }
}
