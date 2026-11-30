import { RemoteSession } from './session.js';
import { Viewer } from './viewer.js';
import { KeyboardBridge } from './keyboard.js';
import { Files } from './files.js';
import { Home } from './home.js';
import { Assistant } from './assistant.js';
import { Security } from './security.js';
import { Shield } from './shield.js';
import { Tools } from './tools.js';
import { GameMode, GamePad, gameModeSupported } from './game.js';
import { drawDesk } from './desk.js';
import { normalizeCode, formatCode } from './protocol.js';
import { $, el, para, dialog, toast, store, deviceId, nextRid, formatDuration, native } from './util.js';

const WS_URL = `${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}`;
const QUALITY = {
  fast: { maxW: 1024, quality: 0.45 },
  balanced: { maxW: 1600, quality: 0.6 },
  sharp: { maxW: 2560, quality: 0.8 },
};
const OFFLINE_RETRY_MS = 5000;
const OFFLINE_MAX_RETRIES = 12; // ~1 minute: covers a sleeping server waking up and the PC reconnecting
const DEFAULT_FEATURES = ['screen', 'files']; // PC apps from before the dashboard

// ---------- saved PCs (code, name, identity key; never the password) ----------

const savedPcs = () => store.read('prd.pcs', []);
const findPc = (code) => savedPcs().find((p) => p.code === code) ?? null;
function savePc(pc) {
  const list = savedPcs().filter((p) => p.code !== pc.code);
  list.unshift({ ...pc, lastUsed: Date.now() });
  store.write('prd.pcs', list.slice(0, 20));
}
function forgetPc(code) {
  store.write('prd.pcs', savedPcs().filter((p) => p.code !== code));
}

// ---------- state ----------

let session = null;
let password = null; // in memory only while connected, for quick reconnects
let guest = null; // { code, id, secret, fp } when opened from a share link
let current = null; // { code, name, fingerprint, features, role, perm, expires }
let screens = [];
let currentScreen = 0;
let tab = 'home';
let wakeLock = null;
let offlineRetries = 0;
const pending = new Map(); // rid -> resolve, for request/response messages

// ---------- RPC: request with a rid, resolve on the reply ----------

const REPLY_TYPES = new Set(['result', 'sysinfo', 'apps', 'clip', 'guest', 'guests', 'x']);

function rpc(msg, timeoutMs = 15000) {
  const rid = nextRid();
  return new Promise((resolve) => {
    if (!session) return resolve({ ok: false, error: 'Not connected.' });
    pending.set(rid, resolve);
    session.send({ ...msg, rid });
    setTimeout(() => {
      if (pending.delete(rid)) resolve({ ok: false, error: 'The PC did not answer.' });
    }, timeoutMs);
  });
}

// Extra features (terminal, camera, macros, ...): { t: 'x', op, args } -> { ok, ...reply }.
const xcall = (op, args = {}, timeoutMs = 15000) => rpc({ t: 'x', op, args }, timeoutMs);

function failPending() {
  for (const resolve of pending.values()) resolve({ ok: false, error: 'Connection lost.' });
  pending.clear();
}

// ---------- modules ----------

const send = (m) => session?.send(m);
const viewer = new Viewer({
  stage: $('stage'),
  canvas: $('screen'),
  onMouse: (k, x, y, b = 0) => send({ t: 'mouse', k, x: round(x), y: round(y), b }),
  onWheel: (dx, dy) => send({ t: 'wheel', dx: Math.round(dx), dy: Math.round(dy) }),
  onFirstFrame: () => {
    $('stage-message').hidden = true;
  },
});
const round = (v) => Math.round(v * 100000) / 100000;
const keyboard = new KeyboardBridge({ textarea: $('kbd-input'), keysPanel: $('keys-panel'), send });
const files = new Files({
  send,
  sendPlain: (p) => session?.sendPlain(p) ?? Promise.resolve(),
  confirm: (text) => dialog({ title: 'Large file', body: para(text), ok: 'Download', icon: 'file' }),
});
const home = new Home({ rpc, xcall });
const assistant = new Assistant({ send });
const security = new Security({ rpc });
const shield = new Shield({ xcall, rpc });
const tools = new Tools({ xcall });
const game = new GameMode({
  draw: (frame, w, h) => viewer.drawVideo(frame, w, h),
  xcall,
  send,
  onState: (on) => {
    $('hud-mode').textContent = on ? 'GAME' : 'PICTURES';
    $('stream-mode').querySelectorAll('button').forEach((b) => {
      const sel = (b.dataset.stream === 'game') === on;
      b.classList.toggle('on', sel);
      b.setAttribute('aria-pressed', String(sel));
    });
  },
});
const pad = new GamePad({ root: $('pad'), xcall });

// ---------- connect screen ----------

const codeInput = $('code-input');
const passwordInput = $('password-input');

function setStatus(text, kind = '') {
  $('connect-status').textContent = text;
  $('connect-status').className = `status ${kind}`;
}

const STEP_ORDER = ['connecting', 'waiting', 'verifying', 'authenticating'];
function setStep(stage) {
  const idx = STEP_ORDER.indexOf(stage);
  $('connect-steps').hidden = idx < 0;
  $('connect-form').classList.toggle('busy', idx >= 0);
  $('connect-steps').querySelectorAll('.ln').forEach((li, i) => {
    li.classList.toggle('done', i < idx);
    li.classList.toggle('active', i === idx);
    li.querySelector('.st').textContent = i < idx ? '[ OK ]' : '[ .. ]';
  });
  $('connect-steps').querySelector('.bar i').style.width = `${Math.max(0, ((idx + 0.5) / STEP_ORDER.length) * 100)}%`;
}

codeInput.addEventListener('input', () => {
  const digits = codeInput.value.replace(/\D/g, '').slice(0, 9);
  codeInput.value = digits.replace(/(\d{3})(?=\d)/g, '$1 ');
});

$('toggle-password').addEventListener('click', () => {
  const show = passwordInput.type === 'password';
  passwordInput.type = show ? 'text' : 'password';
  $('toggle-password').classList.toggle('on', show);
  $('toggle-password').setAttribute('aria-label', show ? 'Hide password' : 'Show password');
});

function renderSaved() {
  const list = savedPcs();
  $('saved-section').hidden = list.length === 0;
  const ul = $('saved-list');
  ul.innerHTML = '';
  for (const pc of list) {
    const li = el('li');
    const avatar = el('span', 'pc-avatar');
    const img = el('img');
    img.src = '/px/screen.svg';
    img.alt = '';
    avatar.append(img);
    const pick = el('button', 'pc-pick');
    pick.type = 'button';
    pick.append(el('span', 'pc-name', pc.name || 'PC'), el('span', 'pc-code', formatCode(pc.code)));
    pick.addEventListener('click', () => {
      codeInput.value = formatCode(pc.code);
      passwordInput.focus();
    });
    const remove = el('button', 'chip-btn', 'Forget');
    remove.type = 'button';
    remove.setAttribute('aria-label', `Forget ${pc.name || 'PC'}`);
    remove.addEventListener('click', async () => {
      const yes = await dialog({ title: 'Forget this PC?', body: para(`${pc.name || 'This PC'} (${formatCode(pc.code)}) will be removed from this phone. You can add it again with its code.`), ok: 'Forget', danger: true, icon: 'warn' });
      if (yes) {
        forgetPc(pc.code);
        renderSaved();
      }
    });
    li.append(avatar, pick, remove);
    ul.append(li);
  }
}

$('connect-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const code = normalizeCode(codeInput.value);
  if (!code) return setStatus('Enter the 9-digit code shown on your PC.', 'error');
  if (!passwordInput.value) return setStatus('Enter the password you set on your PC.', 'error');
  offlineRetries = 0;
  startSession({ code, pw: passwordInput.value });
});

// ---------- session ----------

function startSession({ code, pw = null, guestInfo = null }) {
  const saved = findPc(code);
  $('connect-button').disabled = true;
  password = pw;
  const s = new RemoteSession({
    wsUrl: WS_URL,
    code,
    password: pw,
    pinnedIdKey: saved?.idKey ?? null,
    guest: guestInfo ? { id: guestInfo.id, secret: guestInfo.secret } : null,
    expectFingerprint: guestInfo?.fp ?? null,
    device: deviceId(),
  });
  session = s;
  const reconnecting = !$('app-view').hidden || !$('viewer-view').hidden;
  if (reconnecting) showBadge('Reconnecting…', '');

  const stageText = { connecting: 'Connecting to the server…', waiting: 'Waking up your PC…', verifying: 'Checking the PC…', authenticating: guestInfo ? 'Opening the shared screen…' : 'Checking your password…' };
  s.addEventListener('status', (e) => {
    setStatus(stageText[e.detail.stage] ?? '');
    if (!reconnecting) setStep(e.detail.stage);
  });

  s.addEventListener('identity', async (e) => {
    const { fingerprint, name } = e.detail;
    const fp = el('div', 'fp');
    fp.setAttribute('aria-label', `Fingerprint ${fingerprint}`);
    for (const group of fingerprint.split(' ')) fp.append(el('span', null, group));
    const ok = await dialog({
      title: `New PC: ${name}`,
      body: [para('First time connecting to this code. To be sure it\'s really your PC, check that the PC app shows this fingerprint:'), fp, para('If it doesn\'t match, cancel.', 'muted')],
      ok: 'It matches',
    });
    if (ok && s === session) s.trust();
    else s.close();
  });

  s.addEventListener('open', (e) => {
    const w = e.detail;
    offlineRetries = 0;
    current = { code, name: w.name, fingerprint: w.fingerprint, features: w.features ?? DEFAULT_FEATURES, role: w.role ?? 'owner', perm: w.perm ?? 'control', expires: w.expires ?? null };
    if (current.role === 'owner') savePc({ code, name: w.name, idKey: w.idKey, fingerprint: w.fingerprint });
    screens = w.screens ?? [];
    currentScreen = Math.max(0, screens.findIndex((sc) => sc.primary));
    passwordInput.value = '';
    $('connect-button').disabled = false;
    setStatus('');
    setStep(null);
    stats.rtt = null;
    if (reconnecting) {
      hideBadge();
      updateStatus(w.status);
      sendView();
      send({ t: 'stream', on: !$('viewer-view').hidden });
      if (tab === 'home' && !$('app-view').hidden) home.onShow();
      return;
    }
    enterApp(w);
  });

  s.addEventListener('frame', async (e) => {
    stats.frames++;
    for (const r of e.detail.rects) stats.bytes += r.jpeg.length;
    stats.last = performance.now();
    try {
      await viewer.drawFrame(e.detail);
    } finally {
      s.ack(e.detail.id);
    }
  });

  s.addEventListener('message', (e) => {
    const m = e.detail;
    if (m.t === 'pong') {
      const rtt = performance.now() - m.ts;
      stats.rtt = stats.rtt == null ? rtt : stats.rtt * 0.6 + rtt * 0.4;
      return;
    }
    if (m.t === 'status') return updateStatus(m);
    if (m.t === 'xs') {
      if (m.op === 'video' && m.ended) return game.on && game.stop(false);
      tools.handleStream(m);
      return;
    }
    if (m.t === 'x-ask') return askFromPc(m);
    if (files.handleMessage(m) || assistant.handleMessage(m)) return;
    if (m.rid != null && pending.has(m.rid) && REPLY_TYPES.has(m.t)) {
      pending.get(m.rid)(m);
      pending.delete(m.rid);
    }
  });
  s.addEventListener('filechunk', (e) => files.handleChunk(e.detail));
  s.addEventListener('media', (e) => {
    const m = e.detail;
    if (m.channel === 2) {
      stats.frames++;
      stats.bytes += m.data.length;
      stats.last = performance.now();
      game.handle(m);
    } else shield.handleMedia(m);
  });

  s.addEventListener('close', async (e) => {
    if (s !== session) return;
    $('connect-button').disabled = false;
    setStep(null);
    failPending();
    files.abortAll();
    assistant.abort();
    if (game.on) game.stop(false);
    pad.toggle(false);
    shield.reset();
    tools.reset();
    const { reason, message } = e.detail;
    if (reason === 'closed') return;

    if (!$('app-view').hidden || !$('viewer-view').hidden) {
      // Lost an open connection: offer to reconnect.
      hideBadge();
      const canRetry = guestInfo || password;
      const again = await dialog({ title: 'Disconnected', body: para(message), ok: canRetry ? 'Reconnect' : 'OK', cancel: canRetry ? 'Leave' : null, icon: 'plug' });
      if (again && canRetry && s === session) startSession({ code, pw: password, guestInfo });
      else if (s === session) leave();
      return;
    }
    if (reason === 'identity-changed') {
      const forget = await dialog({
        title: 'PC identity changed',
        body: [para(message), para('If you reinstalled the PC app or reset it, choose "Forget" and connect again, then check the new fingerprint against the PC app.')],
        ok: 'Forget old PC',
        cancel: 'Keep blocked',
        danger: true,
        icon: 'warn',
      });
      if (forget) {
        forgetPc(code);
        renderSaved();
        setStatus('Forgotten. Connect again to check the new fingerprint.');
      } else setStatus(message, 'error');
      return;
    }
    if (reason === 'offline' && offlineRetries < OFFLINE_MAX_RETRIES && (password || guestInfo)) {
      offlineRetries++;
      setStatus(`Waiting for your PC to come online… (${offlineRetries}/${OFFLINE_MAX_RETRIES})`);
      setTimeout(() => {
        if (s === session) startSession({ code, pw: password, guestInfo });
      }, OFFLINE_RETRY_MS);
      return;
    }
    password = null;
    setStatus(message, 'error');
  });

  s.connect();
}

function enterApp(w) {
  document.body.classList.add('in-app');
  $('connect-view').hidden = true;
  document.title = `${w.name} · Remote Desktop`;
  $('pc-name').textContent = w.name;
  $('hud-name').textContent = w.name;
  updateStatus(w.status);
  const sel = $('screen-select');
  sel.innerHTML = '';
  screens.forEach((sc, i) => {
    const o = el('option', null, `${sc.name || `Monitor ${i + 1}`} (${sc.w}×${sc.h})${sc.primary ? ' · main' : ''}`);
    o.value = String(i);
    sel.append(o);
  });
  sel.value = String(currentScreen);
  $('screen-select-wrap').hidden = screens.length < 2;
  sendView();
  requestWakeLock();

  if (current.role === 'guest') {
    // Guests only get the screen.
    document.body.classList.add('guest');
    document.body.classList.toggle('view-only', current.perm !== 'control');
    $('btn-back').querySelector('span').textContent = 'Leave';
    showScreen();
    const left = current.expires ? ` · ${formatDuration((current.expires - Date.now()) / 1000)} left` : '';
    toast(`${current.perm === 'control' ? 'You can see and control' : 'You can see'} this PC${left}`);
    return;
  }

  const f = current.features;
  const ops = w.ops ?? [];
  current.ops = ops;
  home.setFeatures(f, ops);
  files.setFeatures(f);
  assistant.setAvailable(!!w.ai, f);
  security.setPc({ code: current.code, fingerprint: current.fingerprint, features: f, alerts: w.alerts });
  shield.setOps(ops);
  tools.setOps(ops);
  $('go-tools').hidden = !ops.includes('term-start');
  document.querySelector('.dock').style.gridTemplateColumns = `repeat(${ops.includes('term-start') ? 6 : 5}, 1fr)`;
  $('stream-mode').closest('.field').hidden = !ops.includes('video-start') || !gameModeSupported();
  $('game-note').hidden = $('stream-mode').closest('.field').hidden;
  $('pad-button').hidden = !ops.includes('keyx');
  setTimeout(() => window.rdShared(), 300);
  if (f.includes('actions')) {
    showTab('home');
  } else {
    // An older PC app only streams the screen: open it straight away.
    showTab('files', false);
    showScreen();
  }
}

function leave() {
  const s = session;
  session = null;
  current = null;
  password = null;
  s?.close();
  failPending();
  keyboard.hide();
  closePanels();
  home.reset();
  files.reset();
  assistant.reset();
  shield.reset();
  tools.reset();
  if (game.on) game.stop(false);
  pad.toggle(false);
  viewer.reset();
  releaseWakeLock();
  hideBadge();
  document.body.classList.remove('in-app', 'viewing', 'guest', 'view-only');
  $('btn-back').querySelector('span').textContent = 'Back';
  $('viewer-view').hidden = true;
  $('app-view').hidden = true;
  $('connect-view').hidden = false;
  document.title = 'Remote Desktop';
  native?.viewing?.(false);
  if (document.fullscreenElement) document.exitFullscreen?.().catch(() => {});
  guest = null;
  renderSaved();
}

async function confirmLeave() {
  const yes = await dialog({ title: 'Disconnect?', body: para(`Disconnect from ${current?.name ?? 'your PC'}.`), ok: 'Disconnect', danger: true, icon: 'plug' });
  if (yes) leave();
}

// ---------- tabs ----------

function showTab(name, show = true) {
  if (show) native?.viewing?.(false);
  if (tab === 'security' && name !== 'security') shield.onHide();
  tab = name;
  document.querySelectorAll('.tab').forEach((t) => (t.hidden = t.dataset.tab !== name));
  document.querySelectorAll('.dock button').forEach((b) => b.classList.toggle('active', b.dataset.go === name));
  if (!show) return;
  $('viewer-view').hidden = true;
  $('app-view').hidden = false;
  document.body.classList.remove('viewing');
  send({ t: 'stream', on: false }); // don't use data on a screen nobody is looking at
  if (game.on) game.stop();
  pad.toggle(false);
  window.scrollTo(0, 0);
  if (name === 'home') home.onShow();
  else home.stop();
  if (name === 'files') files.onShow();
  if (name === 'security') {
    security.onShow();
    shield.onShow();
  }
  if (name === 'tools') tools.onShow();
}

function showScreen() {
  native?.viewing?.(true);
  home.stop();
  $('app-view').hidden = true;
  $('viewer-view').hidden = false;
  document.body.classList.add('viewing');
  if (!viewer.hasFrame) $('stage-message').hidden = false;
  send({ t: 'stream', on: true });
  requestWakeLock();
}

document.querySelectorAll('.dock button').forEach((b) =>
  b.addEventListener('click', () => (b.dataset.go === 'screen' ? showScreen() : showTab(b.dataset.go))),
);
$('btn-leave').addEventListener('click', confirmLeave);
$('btn-disconnect').addEventListener('click', confirmLeave);
$('btn-back').addEventListener('click', () => {
  keyboard.hide();
  closePanels();
  if (current?.role === 'guest') confirmLeave();
  else showTab(tab);
});

// ---------- status ----------

function updateStatus(status) {
  const text = { locked: 'PC is locked · type your PIN or password', secure: 'Windows security screen', login: 'Windows sign-in screen' }[status?.desktop];
  if (text) showBadge(text, 'warn');
  else if ($('badge').textContent !== 'Reconnecting…') hideBadge();
  $('pc-state').textContent = { locked: 'Locked', secure: 'Security screen', login: 'Signed out' }[status?.desktop] ?? 'Online';
  $('pc-state-dot').className = `state-dot ${status?.desktop && status.desktop !== 'normal' ? 'warn' : ''}`;
}

function showBadge(text, kind) {
  $('badge').hidden = false;
  $('badge').className = `badge glass ${kind}`;
  $('badge').textContent = text;
}

function hideBadge() {
  $('badge').hidden = true;
  $('badge').textContent = '';
}

function sendView() {
  const q = QUALITY[$('quality-select').value] ?? QUALITY.balanced;
  send({ t: 'view', screen: currentScreen, maxW: q.maxW, quality: q.quality });
}

// ---------- viewer toolbar ----------

const panels = { keys: $('keys-panel'), settings: $('settings-panel') };
const panelButtons = { keys: $('btn-keys'), settings: $('btn-settings') };

function closePanels() {
  for (const [k, p] of Object.entries(panels)) {
    p.hidden = true;
    panelButtons[k].classList.remove('active');
  }
}

function togglePanel(name) {
  const opening = panels[name].hidden;
  closePanels();
  if (opening) {
    panels[name].hidden = false;
    panelButtons[name].classList.add('active');
  }
}

$('btn-keys').addEventListener('click', () => togglePanel('keys'));
$('btn-settings').addEventListener('click', () => togglePanel('settings'));
$('btn-keyboard').addEventListener('pointerdown', (e) => e.preventDefault());
$('btn-keyboard').addEventListener('click', () => {
  if (keyboard.open) keyboard.hide();
  else keyboard.show();
  $('btn-keyboard').classList.toggle('active', keyboard.open);
});
$('kbd-input').addEventListener('blur', () => $('btn-keyboard').classList.remove('active'));
$('btn-cad').addEventListener('click', () => send({ t: 'sas' }));
$('quality-select').addEventListener('change', sendView);
$('screen-select').addEventListener('change', (e) => {
  currentScreen = Number(e.target.value);
  sendView();
});
$('fit-button').addEventListener('click', () => {
  viewer.fit();
  closePanels();
});
$('fullscreen-button').addEventListener('click', () => {
  const root = document.documentElement;
  if (document.fullscreenElement) document.exitFullscreen?.();
  else (root.requestFullscreen ?? root.webkitRequestFullscreen)?.call(root)?.catch?.(() => {});
});
$('fullscreen-button').hidden = !(document.documentElement.requestFullscreen || document.documentElement.webkitRequestFullscreen);

// Game mode (H.264 video) or pictures.
$('stream-mode').addEventListener('click', async (e) => {
  const b = e.target.closest('button[data-stream]');
  if (!b) return;
  if (b.dataset.stream === 'game' && !game.on) {
    const q = QUALITY[$('quality-select').value] ?? QUALITY.balanced;
    toast('Starting game mode…', 'ok', 'GAME MODE');
    try {
      send({ t: 'stream', on: false }); // pictures off while video runs
      await game.start({ screen: currentScreen, maxW: Math.min(1920, q.maxW), fps: 30, kbps: q.maxW >= 2000 ? 8000 : q.maxW >= 1500 ? 5000 : 3000 });
      closePanels();
    } catch (err) {
      send({ t: 'stream', on: true });
      toast(err.message, 'error');
    }
  } else if (b.dataset.stream === 'pictures' && game.on) {
    game.stop();
    send({ t: 'stream', on: true });
  }
});
$('pad-button').addEventListener('click', () => {
  pad.toggle();
  $('pad-button').classList.toggle('on', pad.visible);
  closePanels();
});
$('curtain-button').addEventListener('click', () => home.setCurtain(!home.curtain));

// A yes/no question from the PC (e.g. a feature asking before something risky).
async function askFromPc(m) {
  const ok = await dialog({ title: m.title, body: para(m.text), ok: 'Allow', cancel: 'Don\'t', icon: 'warn' });
  send({ t: 'ai-confirm', cid: m.cid, ok });
}

// ---------- live stats: delay, frames per second, data rate ----------

const stats = { frames: 0, bytes: 0, last: 0, rtt: null, tick: 0 };
setInterval(() => {
  if (!session || !current) return;
  if (stats.tick++ % 2 === 0) send({ t: 'ping', ts: performance.now() });
  const ping = stats.rtt == null ? '' : `${Math.round(stats.rtt)} ms`;
  $('pc-ping').textContent = ping;
  $('hud-ping').textContent = ping || '– ms';
  $('hud-ping').className = `hud-stat ${stats.rtt > 250 ? 'bad' : stats.rtt > 120 ? 'meh' : 'good'}`;
  if (!$('viewer-view').hidden) {
    $('hud-fps').textContent = `${stats.frames} fps`;
    const kb = stats.bytes / 1024;
    $('hud-rate').textContent = kb >= 1024 ? `${(kb / 1024).toFixed(1)} MB/s` : `${Math.round(kb)} KB/s`;
    $('hud').classList.toggle('stale', performance.now() - stats.last > 5000);
  }
  stats.frames = 0;
  stats.bytes = 0;
}, 1000);

// ---------- touch effects ----------

const fx = $('touch-fx');
$('stage').addEventListener('pointerdown', (e) => {
  if (!viewer.hasFrame || e.pointerType === 'mouse') return;
  spawnRipple(e.clientX, e.clientY, '');
  const id = e.pointerId;
  const start = { x: e.clientX, y: e.clientY };
  let moved = false;
  const onMove = (m) => {
    if (m.pointerId === id && Math.hypot(m.clientX - start.x, m.clientY - start.y) > 10) moved = true;
  };
  const timer = setTimeout(() => !moved && spawnRipple(start.x, start.y, 'hold'), 450);
  const done = (u) => {
    if (u.pointerId !== id) return;
    clearTimeout(timer);
    window.removeEventListener('pointermove', onMove);
    window.removeEventListener('pointerup', done);
    window.removeEventListener('pointercancel', done);
  };
  window.addEventListener('pointermove', onMove);
  window.addEventListener('pointerup', done);
  window.addEventListener('pointercancel', done);
});

function spawnRipple(clientX, clientY, kind) {
  const r = fx.getBoundingClientRect();
  const dot = el('span', `ripple ${kind}`);
  dot.style.left = `${clientX - r.left}px`;
  dot.style.top = `${clientY - r.top}px`;
  dot.addEventListener('animationend', () => dot.remove());
  fx.append(dot);
}

// ---------- keep the phone screen on while connected ----------

async function requestWakeLock() {
  try {
    wakeLock = await navigator.wakeLock?.request('screen');
  } catch {
    wakeLock = null;
  }
}
function releaseWakeLock() {
  wakeLock?.release?.().catch(() => {});
  wakeLock = null;
}
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'visible' && session && current) requestWakeLock();
});

// ---------- guest links: #g=<code>.<id>.<secret>.<fingerprint start> ----------

function startFromLink() {
  const m = location.hash.match(/^#g=(\d{9})\.([\w-]+)\.([\w-]+)\.([0-9A-Fa-f]{8})$/);
  if (!m) return;
  guest = { code: m[1], id: m[2], secret: m[3], fp: m[4] };
  history.replaceState(null, '', location.pathname); // keep the secret out of the address bar
  setStatus('Opening a shared screen…');
  startSession({ code: guest.code, guestInfo: guest });
}

// ---------- Share → Remote Desktop (Android app) ----------

window.rdShared = async () => {
  if (!native?.shared || !session || !current || current.role !== 'owner') return;
  const raw = native.shared();
  if (!raw) return;
  const s = JSON.parse(raw);
  if (s.kind === 'text') {
    native.sharedDone();
    const url = s.text.match(/https?:\/\/\S+/)?.[0];
    if (url && current.ops?.includes('open')) {
      const open = await dialog({ title: 'Open this on your PC?', body: [para(url, 'mono small')], ok: 'Open on PC', cancel: 'Copy to PC', icon: 'link' });
      const r = open ? await xcall('open', { target: url }) : await rpc({ t: 'clip-set', text: s.text });
      return r.ok ? toast(open ? 'Opened on your PC' : 'Copied on your PC', 'ok', 'SHARE') : toast(r.error, 'error');
    }
    const r = await rpc({ t: 'clip-set', text: s.text });
    return r.ok ? toast('Copied on your PC. Press Ctrl+V there.', 'ok', 'SHARE') : toast(r.error, 'error');
  }
  const ok = await dialog({ title: 'Send to your PC?', body: para(`“${s.name}” goes to the PC's Downloads folder.`), ok: 'Send', icon: 'file' });
  if (!ok) return native.sharedDone();
  const parts = [];
  const CHUNK = 512 * 1024;
  for (let off = 0; s.size < 0 || off < s.size; off += CHUNK) {
    const b64 = native.sharedChunk(off, CHUNK);
    if (!b64) break;
    const bin = atob(b64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    parts.push(bytes);
    if (bytes.length < CHUNK) break;
  }
  native.sharedDone();
  showTab('files');
  files.upload(new File(parts, s.name, { type: s.mime }));
};

// ---------- start ----------

drawDesk($('desk'));
if (native) document.body.classList.add('native');
renderSaved();
const last = savedPcs()[0];
if (last) codeInput.value = formatCode(last.code);
startFromLink();
