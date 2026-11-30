// Drives the whole phone app in a real (headless) browser against the C# agent core
// (fake screen and system) with a fake AI service.
//   node test/ui-check.mjs [screenshot-dir]
// Needs Playwright with Chromium (require('playwright')) and the C# interop host:
//   dotnet build agent-windows/RemoteDesktop.InteropHost -c Release -o build/interop
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import jpeg from 'jpeg-js';
import { createAppServer } from '../server/index.js';
import { formatCode } from '../public/js/protocol.js';

const require = createRequire(import.meta.url);
const { chromium, devices } = require('playwright');

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const dll = path.join(root, 'build', 'interop', 'RemoteDesktop.InteropHost.dll');
if (!fs.existsSync(dll)) {
  console.error('Build the C# interop host first (see the top of this file).');
  process.exit(1);
}
const shotDir = process.argv[2] ?? null;
const PASSWORD = 'my test password';
const tmp = (p) => fs.mkdtempSync(path.join(os.tmpdir(), p));

// ----- fake AI (OpenAI-compatible) -----
const ai = http.createServer((req, res) => {
  let body = '';
  req.on('data', (d) => (body += d));
  req.on('end', () => {
    const msgs = JSON.parse(body).messages;
    const tools = msgs.slice(msgs.findLastIndex((m) => m.role === 'user')).filter((m) => m.role === 'tool');
    const call = (name, args) => ({ role: 'assistant', content: null, tool_calls: [{ id: `c${tools.length}`, type: 'function', function: { name, arguments: JSON.stringify(args) } }] });
    let message;
    if (tools.length === 0) message = call('search_files', { query: 'quarterly report' });
    else if (tools.length === 1) message = call('send_file_to_phone', { path: JSON.parse(tools[0].content)[0].path });
    else message = { role: 'assistant', content: 'Found it: **Quarterly Report 2026.txt** in `Work\\Reports`. It is downloading to your phone now.' };
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ choices: [{ message }] }));
  });
});
await new Promise((r) => ai.listen(0, '127.0.0.1', r));

// ----- server + C# agent with a real-looking screen image -----
const app = createAppServer({ dataDir: tmp('prd-ui-'), log: () => {} });
await new Promise((r) => app.server.listen(0, '127.0.0.1', r));
const base = `http://127.0.0.1:${app.server.address().port}`;

const filesDir = tmp('prd-ui-files-');
fs.mkdirSync(path.join(filesDir, 'Work', 'Reports'), { recursive: true });
fs.writeFileSync(path.join(filesDir, 'Work', 'Reports', 'Quarterly Report 2026.txt'), 'Revenue grew 12%.');
fs.writeFileSync(path.join(filesDir, 'Work', 'Budget.xlsx'), 'x'.repeat(48_000));
fs.mkdirSync(path.join(filesDir, 'Photos'));
fs.mkdirSync(path.join(filesDir, 'uploads'));
const imageFile = path.join(tmp('prd-ui-img-'), 'screen.jpg');
fs.writeFileSync(imageFile, fakeDesktop(1280, 720));

const agent = spawn('dotnet', [dll, '--server', base.replace('http', 'ws'), '--password', PASSWORD, '--state', path.join(tmp('prd-ui-state-'), 'c.json'), '--files', filesDir, '--ai-url', `http://127.0.0.1:${ai.address().port}`, '--jpeg', imageFile], { stdio: ['pipe', 'pipe', 'pipe'] });
const events = [];
let code;
await new Promise((resolve, reject) => {
  const t = setTimeout(() => reject(new Error('agent did not start')), 30000);
  createInterface({ input: agent.stdout }).on('line', (line) => {
    if (line.startsWith('READY ')) {
      code = line.split(' ')[1];
      clearTimeout(t);
      resolve();
    } else if (line.startsWith('EVENT ')) events.push(JSON.parse(line.slice(6)));
  });
});

const browser = await chromium.launch();
const context = await browser.newContext({ ...devices['Pixel 7'], acceptDownloads: true });
const page = await context.newPage();
const errors = [];
const watch = (p) => {
  p.on('pageerror', (e) => errors.push(e.message));
  p.on('console', (m) => m.type() === 'error' && errors.push(m.text()));
};
watch(page);
const shot = async (name, p = page) => shotDir && p.screenshot({ path: path.join(shotDir, `${name}.png`) });
const waitFor = async (cond, ms = 6000) => {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error('condition not met in time');
    await new Promise((r) => setTimeout(r, 25));
  }
};

try {
  // ----- connect -----
  await page.goto(base);
  await page.waitForTimeout(300);
  await shot('01-connect');
  await page.fill('#code-input', code);
  assert.equal(await page.inputValue('#code-input'), formatCode(code));
  await page.fill('#password-input', 'not the password');
  await page.click('#connect-button');
  await page.waitForSelector('#dialog:not([hidden])');
  await shot('02-fingerprint');
  await page.click('#dialog-ok');
  await page.waitForFunction(() => document.querySelector('#connect-status').textContent.includes('Wrong password'));

  await page.fill('#password-input', PASSWORD);
  await page.click('#connect-button');
  await page.waitForSelector('#dialog:not([hidden])');
  await page.click('#dialog-ok');

  // ----- home -----
  await page.waitForSelector('#app-view:not([hidden])');
  await page.waitForFunction(() => document.querySelector('#stat-battery .stat-value').textContent === '76%');
  await page.waitForSelector('#apps-list li .chip-btn');
  assert.equal(await page.textContent('#pc-name'), 'INTEROP-PC');
  await page.waitForTimeout(400);
  await shot('03-home');

  events.length = 0;
  await page.click('[data-action="lock"]');
  await waitFor(() => events.some((e) => e.type === 'action' && e.name === 'lock'));
  await page.click('[data-action="vol-up"]');
  await waitFor(() => events.some((e) => e.name === 'vol-up'));

  // Privacy curtain (extra feature): asks first, then the switch turns on.
  await page.click('#curtain-toggle');
  await page.click('#dialog-ok');
  await page.waitForSelector('#curtain-toggle[aria-checked="true"]');
  await shot('04-curtain');

  await page.fill('#clip-text', 'meeting link: https://example.com/call');
  await page.click('#clip-set');
  await waitFor(() => events.some((e) => e.type === 'clipboard' && e.text.startsWith('meeting link')));

  await page.locator('#apps-list li', { hasText: 'Notepad' }).locator('.chip-btn').click();
  await page.click('#dialog-ok');
  await waitFor(() => events.some((e) => e.type === 'close' && e.pid === 101));

  // ----- files: browse, search, download, upload -----
  await page.click('.dock [data-go="files"]');
  await page.waitForSelector('#files-list button');
  await page.click('#files-list button'); // the shared folder
  await page.waitForFunction(() => [...document.querySelectorAll('#files-list .name b')].some((n) => n.textContent === 'Work'));
  await page.fill('#file-search', 'report');
  await page.waitForFunction(() => document.querySelector('#search-summary').textContent.includes('2 matches')); // the Reports folder and the file
  await shot('05-search');
  const [download] = await Promise.all([page.waitForEvent('download'), page.locator('#search-list button', { hasText: 'Quarterly' }).click()]);
  assert.equal(download.suggestedFilename(), 'Quarterly Report 2026.txt');
  assert.equal(fs.readFileSync(await download.path(), 'utf8'), 'Revenue grew 12%.');

  await page.fill('#file-search', '');
  await page.waitForSelector('#browser:not([hidden])');
  const upFile = path.join(tmp('prd-ui-up-'), 'holiday photo.jpg');
  fs.writeFileSync(upFile, fakeDesktop(640, 480));
  await page.setInputFiles('#upload-input', upFile);
  await page.waitForFunction(() => [...document.querySelectorAll('#downloads .dl-meta')].some((m) => m.textContent === 'Uploaded'));
  const uploaded = fs.readdirSync(filesDir, { recursive: true }).find((f) => String(f).endsWith('holiday photo.jpg'));
  assert.ok(uploaded, 'upload landed on the PC');
  assert.ok(fs.readFileSync(path.join(filesDir, uploaded)).equals(fs.readFileSync(upFile)));
  await shot('06-files');

  // ----- assistant -----
  await page.click('.dock [data-go="ai"]');
  await page.waitForSelector('#ai-chat:not([hidden])');
  await shot('07-assistant-empty');
  const [aiDownload] = await Promise.all([
    page.waitForEvent('download'),
    (async () => {
      await page.fill('#ai-input', 'Send me the quarterly report');
      await page.click('#ai-send');
    })(),
  ]);
  assert.equal(aiDownload.suggestedFilename(), 'Quarterly Report 2026.txt');
  await page.waitForSelector('.msg.bot');
  assert.match(await page.textContent('.msg.bot'), /Quarterly Report 2026\.txt/);
  assert.equal(await page.locator('.step').count(), 2);
  await page.waitForTimeout(300);
  await shot('08-assistant');

  // ----- security: activity, find my laptop, camera, alarm -----
  await page.click('.dock [data-go="security"]');
  await page.waitForSelector('#activity-list li .k.usb');
  assert.ok(await page.isChecked('#alert-kinds input[data-alert="usb"]'));
  assert.ok(!(await page.isChecked('#alert-kinds input[data-alert="installs"]')));
  await page.click('#locate-btn');
  await page.waitForFunction(() => document.querySelector('#locate-out').textContent.includes('12.97160'));
  assert.match(await page.getAttribute('#locate-map', 'href'), /openstreetmap\.org.*12\.9716/);
  await page.click('#cam-live');
  await page.waitForSelector('#cam-state:text("live")');
  await page.waitForSelector('#prox-phones li:has-text("Pixel 8")');
  await page.click('#alarm-button');
  await page.click('#dialog-ok');
  await waitFor(() => events.some((e) => e.name === 'alarm-start'));
  await page.waitForFunction(() => document.querySelector('#alarm-button').textContent.includes('Stop'));
  await page.click('#alarm-button');
  await waitFor(() => events.some((e) => e.name === 'alarm-stop'));
  await page.waitForTimeout(300);
  await shot('09a-security-extras');

  // ----- tools: terminal, macros, schedules -----
  await page.click('.dock [data-go="tools"]');
  await page.click('#term-open');
  await page.waitForSelector('#term-form:not([hidden])');
  await page.fill('#term-cmd', 'Get-Date');
  await page.press('#term-cmd', 'Enter');
  await page.waitForFunction(() => document.querySelector('#term-out').textContent.includes('you typed: Get-Date'));
  await page.waitForFunction(() => document.querySelector('#term-cwd').textContent.includes('C:\\Users\\test'));
  await page.click('#macro-list button[data-preset]');
  await page.waitForSelector('#macro-list button[data-run]');
  await page.click('#macro-list button[data-run]');
  await page.waitForSelector('.toast:has-text("Macro finished")');
  await page.waitForSelector('#sched-list li:has-text("23:00")');
  await page.waitForSelector('#limit-list li:has-text("game.exe")');
  await page.waitForTimeout(300);
  await shot('09b-tools');

  // ----- security: guest link -----
  await page.click('.dock [data-go="security"]');
  await page.fill('#guest-label', 'Rahul');
  await page.selectOption('#guest-hours', '24');
  await page.click('#guest-form button[type="submit"]');
  await page.waitForSelector('#dialog:not([hidden]) .share-box input');
  const link = await page.inputValue('.share-box input');
  assert.match(link, new RegExp(`^${base}/#g=${code}\\.`));
  await shot('09-guest-link');
  await page.click('#dialog-cancel');
  await page.waitForSelector('#guest-list li');
  assert.match(await page.textContent('#guest-list'), /Rahul/);
  await shot('10-security');

  // The guest opens the link on another phone: straight to a view-only screen.
  const guestCtx = await browser.newContext({ ...devices['Pixel 7'] });
  const guestPage = await guestCtx.newPage();
  watch(guestPage);
  await guestPage.goto(link);
  await guestPage.waitForSelector('#viewer-view:not([hidden])');
  await guestPage.waitForSelector('#stage-message[hidden]', { state: 'attached' });
  assert.ok(await guestPage.evaluate(() => document.body.classList.contains('view-only')));
  assert.equal(await guestPage.isVisible('#btn-keyboard'), false);
  assert.ok(!guestPage.url().includes('#g='), 'secret removed from the address bar');
  await guestPage.waitForTimeout(300);
  await shot('11-guest-view', guestPage);
  await guestCtx.close();

  // ----- screen -----
  await page.click('.dock [data-go="screen"]');
  await page.waitForSelector('#viewer-view:not([hidden])');
  await page.waitForSelector('#stage-message[hidden]', { state: 'attached' });
  events.length = 0;
  const box = await page.locator('#stage').boundingBox();
  await page.touchscreen.tap(box.x + box.width / 2, box.y + box.height / 2);
  await waitFor(() => events.some((e) => e.type === 'mouse' && e.k === 'up'));
  const down = events.find((e) => e.k === 'down');
  assert.ok(Math.abs(down.x - 0.5) < 0.02 && Math.abs(down.y - 0.5) < 0.02, `click at ${down.x},${down.y}`);

  // Two-finger flick: scroll down with momentum, no zoom, no click.
  events.length = 0;
  const transformBefore = await page.$eval('#screen', (c) => c.style.transform);
  await page.evaluate(async ({ x, y }) => {
    const stage = document.getElementById('stage');
    const fire = (type, id, cx, cy) => stage.dispatchEvent(new PointerEvent(type, { pointerId: id, pointerType: 'touch', clientX: cx, clientY: cy, bubbles: true, cancelable: true, isPrimary: id === 1 }));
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
  await page.waitForTimeout(1200);
  const wheel = events.filter((e) => e.type === 'wheel');
  const totalDy = wheel.reduce((a, e) => a + e.dy, 0);
  assert.ok(totalDy > 160, `momentum scroll (got ${totalDy})`);
  assert.ok(wheel.every((e) => e.dy >= 0));
  assert.equal(await page.$eval('#screen', (c) => c.style.transform), transformBefore, 'scrolling must not zoom');
  assert.ok(!events.some((e) => e.type === 'mouse'), 'scrolling must not click');

  await page.click('#btn-keyboard');
  await page.keyboard.type('hi there');
  await waitFor(() => events.filter((e) => e.type === 'text').map((e) => e.s).join('') === 'hi there');
  await page.click('#btn-keys');
  await page.click('[data-mod="ctrl"]');
  await page.click('[data-key="Home"]');
  await waitFor(() => events.some((e) => e.type === 'key' && e.key === 'Home' && e.mods.includes('ctrl')));
  await page.click('#btn-keys');
  await page.click('#btn-cad');
  await waitFor(() => events.some((e) => e.type === 'sas'));
  await page.waitForSelector('#badge:not([hidden])');
  await page.waitForTimeout(400);
  await shot('12-screen');

  await page.click('#btn-back');
  await page.waitForSelector('#app-view:not([hidden])');
  assert.equal(await page.textContent('#pc-state'), 'Locked');

  // ----- disconnect -----
  await page.click('#btn-leave');
  await page.click('#dialog-ok');
  await page.waitForSelector('#connect-view:not([hidden])');
  assert.match(await page.textContent('#saved-list'), /INTEROP-PC/);
  await shot('13-saved');

  assert.deepEqual(errors, []);
  console.log('UI check passed');
} catch (err) {
  await shot('failure');
  console.error('UI check failed:', err);
  console.error('Page errors:', errors);
  process.exitCode = 1;
} finally {
  await browser.close();
  agent.stdin.end();
  agent.kill();
  await app.close();
  ai.close();
}

// A plausible desktop picture: wallpaper gradient, a window and a taskbar.
function fakeDesktop(w, h) {
  const px = Buffer.alloc(w * h * 4);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      const i = (y * w + x) * 4;
      let r = 18 + (x / w) * 30;
      let g = 40 + (y / h) * 50;
      let b = 90 + (x / w) * 90;
      const inWindow = x > w * 0.12 && x < w * 0.68 && y > h * 0.12 && y < h * 0.72;
      if (inWindow) [r, g, b] = y < h * 0.17 ? [40, 44, 60] : [244, 246, 250];
      if (inWindow && y > h * 0.22 && y < h * 0.24 && x < w * 0.5) [r, g, b] = [120, 130, 150];
      if (inWindow && y > h * 0.28 && y < h * 0.3 && x < w * 0.6) [r, g, b] = [160, 168, 185];
      if (y > h - 40) [r, g, b] = [22, 24, 32];
      px[i] = r;
      px[i + 1] = g;
      px[i + 2] = b;
      px[i + 3] = 255;
    }
  }
  return jpeg.encode({ data: px, width: w, height: h }, 80).data;
}
