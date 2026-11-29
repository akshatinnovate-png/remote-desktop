#!/usr/bin/env node
// A pretend PC for testing the server and phone app without Windows.
// It draws a fake desktop that shows your taps, drags and typing, and lets you
// browse and download files from one folder.
//
//   node tools/mock-agent.js --server ws://localhost:8080 --password "test password"
//
// Options: --server URL, --password PW (first run, or to change it),
//          --files DIR (folder to share, default: current folder),
//          --state FILE (where the code and keys are kept).

import fs from 'node:fs';
import fsp from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { fileURLToPath } from 'node:url';
import jpeg from 'jpeg-js';
import { Agent, setupState } from './agent-core.js';
import { formatCode } from '../public/js/protocol.js';

const W = 1280;
const H = 720;
const TASKBAR = 48;

// 3x5 pixel font, rows top to bottom.
const FONT = {
  0: '111101101101111', 1: '010110010010111', 2: '111001111100111', 3: '111001111001111', 4: '101101111001001',
  5: '111100111001111', 6: '111100111101111', 7: '111001001001001', 8: '111101111101111', 9: '111101111001111',
  A: '010101111101101', B: '110101110101110', C: '011100100100011', D: '110101101101110', E: '111100110100111',
  F: '111100110100100', G: '011100101101011', H: '101101111101101', I: '111010010010111', J: '001001001101010',
  K: '101101110101101', L: '100100100100111', M: '101111111101101', N: '110101101101101', O: '010101101101010',
  P: '110101110100100', Q: '010101101110011', R: '110101110101101', S: '011100010001110', T: '111010010010010',
  U: '101101101101111', V: '101101101101010', W: '101101111111101', X: '101101010101101', Y: '101101010010010',
  Z: '111001010100111', ' ': '000000000000000', ':': '000010000010000', '.': '000000000000010', '-': '000000111000000',
  '!': '010010010000010', '?': '111001010000010', '/': '001001010100100', _: '000000000000111', '>': '100010001010100',
  ',': '000000000010100', "'": '010010000000000', '+': '000010111010000', '=': '000111000111000', '#': '101111101111101',
};

export class MockHost {
  constructor({ name = `MOCK-${os.hostname().toUpperCase().slice(0, 12)}`, filesRoot = process.cwd(), log = console.log } = {}) {
    this.name = name;
    this.filesRoot = path.resolve(filesRoot);
    this.log = log;
    this.frameIntervalMs = 100;
    this.cursor = { x: W / 2, y: H / 2 };
    this.buttons = new Set();
    this.ripples = [];
    this.trail = [];
    this.typed = '';
    this.locked = false;
    this.scroll = 0;
    this.dirty = true;
    this.lastSecond = -1;
    this.events = []; // recorded for tests
    this.background = makeBackground();
  }

  screens() {
    return [{ w: W, h: H, primary: true, name: 'Mock display' }];
  }

  status() {
    return { desktop: this.locked ? 'locked' : 'normal' };
  }

  record(evt) {
    this.events.push(evt);
    if (this.events.length > 500) this.events.shift();
    this.dirty = true;
  }

  mouse({ k, x, y, b }) {
    this.cursor = { x: x * (W - 1), y: y * (H - 1) };
    if (k === 'down') {
      this.buttons.add(b);
      this.ripples.push({ x: this.cursor.x, y: this.cursor.y, b, at: Date.now() });
      this.log(`[mock] ${['left', 'middle', 'right'][b]} button down at ${Math.round(this.cursor.x)},${Math.round(this.cursor.y)}`);
    } else if (k === 'up') {
      this.buttons.delete(b);
    } else if (this.buttons.has(0)) {
      this.trail.push({ ...this.cursor });
      if (this.trail.length > 400) this.trail.shift();
    }
    this.record({ type: 'mouse', k, x, y, b });
  }

  wheel({ dx, dy }) {
    this.scroll += dy;
    this.log(`[mock] scroll ${dy > 0 ? 'down' : 'up'} ${Math.abs(dy)}`);
    this.record({ type: 'wheel', dx, dy });
  }

  key({ key, mods }) {
    this.log(`[mock] key ${[...mods, key].join('+')}`);
    if (key === 'Backspace') this.typed = this.typed.slice(0, -1);
    else if (key === 'Enter') this.typed += ' / ';
    else if (key.length === 1 && mods.length === 0) this.typed += key;
    if (mods.includes('win') && key.toLowerCase() === 'l') this.locked = true;
    this.typed = this.typed.slice(-60);
    this.record({ type: 'key', key, mods });
  }

  text(s) {
    this.log(`[mock] typed "${s}"`);
    this.typed = (this.typed + s).slice(-60);
    if (this.locked && s.length) this.locked = false; // "typing the PIN" unlocks
    this.record({ type: 'text', s });
  }

  sas() {
    this.log('[mock] Ctrl+Alt+Del');
    this.locked = true;
    this.record({ type: 'sas' });
  }

  async capture({ quality, force }) {
    const now = Date.now();
    const second = Math.floor(now / 1000);
    const animating = this.ripples.some((r) => now - r.at < 600);
    if (!force && !this.dirty && !animating && second === this.lastSecond) return null;
    this.dirty = false;
    this.lastSecond = second;
    const img = this.render(now);
    const encoded = jpeg.encode({ data: img, width: W, height: H }, Math.round(quality * 100));
    return { streamW: W, streamH: H, w: W, h: H, jpeg: new Uint8Array(encoded.data) };
  }

  render(now) {
    const px = Buffer.from(this.background);
    const rect = (x, y, w, h, [r, g, b], a = 1) => {
      const x0 = Math.max(0, Math.round(x));
      const y0 = Math.max(0, Math.round(y));
      const x1 = Math.min(W, Math.round(x + w));
      const y1 = Math.min(H, Math.round(y + h));
      for (let yy = y0; yy < y1; yy++) {
        for (let xx = x0; xx < x1; xx++) {
          const i = (yy * W + xx) * 4;
          px[i] = px[i] * (1 - a) + r * a;
          px[i + 1] = px[i + 1] * (1 - a) + g * a;
          px[i + 2] = px[i + 2] * (1 - a) + b * a;
        }
      }
    };
    const text = (s, x, y, scale, color) => {
      let cx = x;
      for (const ch of s.toUpperCase()) {
        const g = FONT[ch] ?? FONT['?'];
        for (let i = 0; i < 15; i++) if (g[i] === '1') rect(cx + (i % 3) * scale, y + Math.floor(i / 3) * scale, scale, scale, color);
        cx += 4 * scale;
      }
    };
    const clock = new Date(now).toTimeString().slice(0, 8);

    if (this.locked) {
      rect(0, 0, W, H, [10, 20, 40], 0.75);
      text(clock.slice(0, 5), W / 2 - 150, 200, 20, [255, 255, 255]);
      text('LOCKED - TYPE ANY PIN TO UNLOCK', W / 2 - 370, 380, 6, [200, 210, 230]);
    } else {
      // window
      rect(120, 80, 760, 440, [245, 246, 250]);
      rect(120, 80, 760, 36, [40, 90, 200]);
      text('MOCK PC - ' + this.name, 136, 90, 4, [255, 255, 255]);
      text('TYPED:', 140, 140, 4, [60, 60, 70]);
      text(this.typed.slice(-30) + (Math.floor(now / 500) % 2 ? '_' : ' '), 140, 170, 4, [20, 20, 30]);
      text(this.typed.length > 30 ? this.typed.slice(-60, -30) : '', 140, 200, 4, [20, 20, 30]);
      text('SCROLL: ' + Math.round(this.scroll), 140, 250, 4, [60, 60, 70]);
      const last = this.events.at(-1);
      text('LAST: ' + (last ? describe(last) : 'NOTHING YET'), 140, 290, 4, [60, 60, 70]);
      // second window
      rect(920, 140, 300, 300, [30, 30, 38]);
      rect(920, 140, 300, 30, [70, 70, 90]);
      text('CLOCK', 932, 148, 4, [220, 220, 230]);
      text(clock, 940, 260, 7, [120, 220, 160]);
      // drag trail
      for (const p of this.trail) rect(p.x - 2, p.y - 2, 4, 4, [255, 200, 0]);
      // click ripples
      for (const r of this.ripples) {
        const age = (now - r.at) / 600;
        if (age > 1) continue;
        const rad = 8 + age * 30;
        const color = r.b === 2 ? [230, 60, 60] : [40, 200, 255];
        rect(r.x - rad, r.y - rad, rad * 2, rad * 2, color, 0.5 * (1 - age));
      }
      this.ripples = this.ripples.filter((r) => now - r.at < 600);
    }
    // taskbar
    rect(0, H - TASKBAR, W, TASKBAR, [20, 22, 30], 0.92);
    rect(16, H - TASKBAR + 10, 28, 28, [70, 140, 255]);
    text(clock.slice(0, 5), W - 110, H - TASKBAR + 14, 4, [230, 230, 240]);
    // cursor (simple arrow)
    const { x, y } = this.cursor;
    for (let i = 0; i < 18; i++) rect(x, y + i, Math.max(1, i * 0.6), 1, [255, 255, 255]);
    for (let i = 0; i < 18; i++) rect(x + Math.max(1, i * 0.6), y + i, 1.5, 1, [0, 0, 0]);
    return px;
  }

  // ----- files (restricted to filesRoot; paths are relative, "/" separated) -----

  resolve(rel) {
    const full = path.resolve(this.filesRoot, '.' + path.posix.normalize('/' + String(rel ?? '')));
    if (full !== this.filesRoot && !full.startsWith(this.filesRoot + path.sep)) throw new Error('Outside shared folder');
    return full;
  }

  async drives() {
    return [{ n: `Shared folder (${path.basename(this.filesRoot)})`, d: true, path: '/' }];
  }

  async list(rel) {
    const dir = this.resolve(rel);
    const items = await fsp.readdir(dir, { withFileTypes: true });
    const entries = [];
    for (const it of items) {
      if (it.name.startsWith('.')) continue;
      try {
        const st = await fsp.stat(path.join(dir, it.name));
        entries.push({ n: it.name, d: st.isDirectory(), s: st.isDirectory() ? 0 : st.size, m: st.mtimeMs });
      } catch {
        /* skip unreadable entries */
      }
    }
    const relNorm = path.posix.normalize('/' + String(rel ?? ''));
    return {
      path: relNorm,
      parent: relNorm === '/' ? null : path.posix.dirname(relNorm),
      sep: '/',
      entries,
    };
  }

  async openRead(rel) {
    const full = this.resolve(rel);
    const st = await fsp.stat(full);
    if (!st.isFile()) throw new Error('Not a file');
    return {
      name: path.basename(full),
      size: st.size,
      async *chunks(size) {
        const stream = fs.createReadStream(full, { highWaterMark: size });
        for await (const c of stream) yield new Uint8Array(c.buffer, c.byteOffset, c.byteLength);
      },
    };
  }
}

function describe(e) {
  if (e.type === 'mouse') return `${e.k} ${['L', 'M', 'R'][e.b]} ${Math.round(e.x * 100)}% ${Math.round(e.y * 100)}%`;
  if (e.type === 'key') return `KEY ${[...e.mods, e.key].join('+')}`;
  if (e.type === 'text') return `TEXT ${e.s}`;
  if (e.type === 'wheel') return `SCROLL ${e.dy}`;
  return e.type;
}

function makeBackground() {
  const px = Buffer.alloc(W * H * 4);
  for (let y = 0; y < H; y++) {
    for (let x = 0; x < W; x++) {
      const i = (y * W + x) * 4;
      px[i] = 20 + (x / W) * 40;
      px[i + 1] = 60 + (y / H) * 60;
      px[i + 2] = 120 + (x / W) * 80;
      px[i + 3] = 255;
    }
  }
  return px;
}

// ----- command line -----

function parseArgs(argv) {
  const args = {};
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a.startsWith('--')) args[a.slice(2)] = argv[i + 1]?.startsWith('--') ? true : argv[++i];
  }
  return args;
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const serverUrl = args.server ?? 'ws://localhost:8080';
  const stateFile = path.resolve(args.state ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '.mock-agent.json'));
  let saved = null;
  try {
    saved = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
  } catch {
    /* first run */
  }
  if (!saved?.password && !args.password) {
    console.error('First run: choose a password with --password "something at least 8 characters"');
    process.exit(1);
  }
  const state = await setupState(saved, { password: args.password });
  fs.writeFileSync(stateFile, JSON.stringify(state, null, 2), { mode: 0o600 });

  const host = new MockHost({ filesRoot: args.files ?? process.cwd() });
  const agent = new Agent({ serverUrl, state, host });
  await agent.start();
  console.log('');
  console.log(`  Mock PC is online.  Code: ${formatCode(state.code)}`);
  console.log(`  Fingerprint: ${agent.fingerprint}`);
  console.log(`  Open ${serverUrl.replace(/^ws/, 'http')} on your phone and enter the code.`);
  console.log('');
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((err) => {
    console.error(err.message);
    process.exit(1);
  });
}
