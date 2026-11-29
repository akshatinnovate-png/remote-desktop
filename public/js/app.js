import { RemoteSession } from './session.js';
import { Viewer } from './viewer.js';
import { KeyboardBridge } from './keyboard.js';
import { FileBrowser } from './files.js';
import { normalizeCode, formatCode } from './protocol.js';

const $ = (id) => document.getElementById(id);
const WS_URL = `${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}`;
const QUALITY = {
  fast: { maxW: 1024, quality: 0.45 },
  balanced: { maxW: 1600, quality: 0.6 },
  sharp: { maxW: 2560, quality: 0.8 },
};

// ---------- saved PCs (code, name, identity key; never the password) ----------

const store = {
  read(key, fallback) {
    try {
      const v = localStorage.getItem(key);
      return v ? JSON.parse(v) : fallback;
    } catch {
      return fallback;
    }
  },
  write(key, value) {
    try {
      localStorage.setItem(key, JSON.stringify(value));
    } catch {
      /* private mode or storage full: remembering is optional */
    }
  },
};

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

// ---------- dialog ----------

function dialog({ title, body, ok = 'OK', cancel = 'Cancel', danger = false }) {
  return new Promise((resolve) => {
    $('dialog-title').textContent = title;
    const b = $('dialog-body');
    b.innerHTML = '';
    b.append(...(Array.isArray(body) ? body : [body]));
    $('dialog-ok').textContent = ok;
    $('dialog-ok').classList.toggle('danger', danger);
    $('dialog-cancel').textContent = cancel;
    $('dialog-cancel').hidden = cancel === null;
    $('dialog').hidden = false;
    const done = (v) => {
      $('dialog').hidden = true;
      $('dialog-ok').onclick = $('dialog-cancel').onclick = null;
      resolve(v);
    };
    $('dialog-ok').onclick = () => done(true);
    $('dialog-cancel').onclick = () => done(false);
    $('dialog-ok').focus();
  });
}

function para(text, className) {
  const p = document.createElement('p');
  p.textContent = text;
  if (className) p.className = className;
  return p;
}

// ---------- connect screen ----------

const codeInput = $('code-input');
const passwordInput = $('password-input');
const statusEl = $('connect-status');

function setStatus(text, kind = '') {
  statusEl.textContent = text;
  statusEl.className = `status ${kind}`;
}

codeInput.addEventListener('input', () => {
  const digits = codeInput.value.replace(/\D/g, '').slice(0, 9);
  codeInput.value = digits.replace(/(\d{3})(?=\d)/g, '$1 ');
});

$('toggle-password').addEventListener('click', () => {
  const show = passwordInput.type === 'password';
  passwordInput.type = show ? 'text' : 'password';
  $('toggle-password').textContent = show ? 'Hide' : 'Show';
});

function renderSaved() {
  const list = savedPcs();
  $('saved-section').hidden = list.length === 0;
  const ul = $('saved-list');
  ul.innerHTML = '';
  for (const pc of list) {
    const li = document.createElement('li');
    const pick = document.createElement('button');
    pick.type = 'button';
    pick.className = 'pc-pick';
    const name = document.createElement('span');
    name.className = 'pc-name';
    name.textContent = pc.name || 'PC';
    const code = document.createElement('span');
    code.className = 'pc-code';
    code.textContent = formatCode(pc.code);
    pick.append(name, code);
    pick.addEventListener('click', () => {
      codeInput.value = formatCode(pc.code);
      passwordInput.focus();
    });
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'ghost small';
    remove.textContent = 'Forget';
    remove.setAttribute('aria-label', `Forget ${pc.name || 'PC'}`);
    remove.addEventListener('click', async () => {
      const yes = await dialog({
        title: 'Forget this PC?',
        body: para(`${pc.name || 'This PC'} (${formatCode(pc.code)}) will be removed from this phone. You can add it again with its code.`),
        ok: 'Forget',
        danger: true,
      });
      if (yes) {
        forgetPc(pc.code);
        renderSaved();
      }
    });
    li.append(pick, remove);
    ul.append(li);
  }
}

$('connect-form').addEventListener('submit', (e) => {
  e.preventDefault();
  const code = normalizeCode(codeInput.value);
  if (!code) return setStatus('Enter the 9-digit code shown on your PC.', 'error');
  if (!passwordInput.value) return setStatus('Enter the password you set on your PC.', 'error');
  startSession(code, passwordInput.value);
});

// ---------- session ----------

let session = null;
let password = null; // kept in memory only while connected, for quick reconnects
let currentCode = null;
let wakeLock = null;
let screens = [];
let currentScreen = 0;

const viewer = new Viewer({
  stage: $('stage'),
  canvas: $('screen'),
  onMouse: (k, x, y, b = 0) => session?.send({ t: 'mouse', k, x: round(x), y: round(y), b }),
  onWheel: (dx, dy) => session?.send({ t: 'wheel', dx: Math.round(dx), dy: Math.round(dy) }),
  onFirstFrame: () => {
    $('stage-message').hidden = true;
  },
});
const round = (v) => Math.round(v * 100000) / 100000;

const keyboard = new KeyboardBridge({
  textarea: $('kbd-input'),
  keysPanel: $('keys-panel'),
  send: (m) => session?.send(m),
});

const files = new FileBrowser({
  panel: $('files-panel'),
  list: $('files-list'),
  pathEl: $('files-path'),
  upButton: $('files-up'),
  downloadsEl: $('downloads'),
  send: (m) => session?.send(m),
  confirm: (text) => dialog({ title: 'Large file', body: para(text), ok: 'Download' }),
});

let offlineRetries = 0;
const OFFLINE_RETRY_MS = 5000;
const OFFLINE_MAX_RETRIES = 12; // ~1 minute: covers a sleeping server waking up and the PC reconnecting

function startSession(code, pw, { retry = false } = {}) {
  if (!retry) offlineRetries = 0;
  const saved = findPc(code);
  const connectButton = $('connect-button');
  connectButton.disabled = true;
  currentCode = code;
  password = pw;

  const s = new RemoteSession({ wsUrl: WS_URL, code, password: pw, pinnedIdKey: saved?.idKey ?? null });
  session = s;
  if (!$('viewer-view').hidden) {
    $('badge').hidden = false;
    $('badge').className = 'badge';
    $('badge').textContent = 'Reconnecting…';
  }
  const stageText = {
    connecting: 'Connecting to the server…',
    waiting: 'Waking up your PC…',
    verifying: 'Checking the PC…',
    authenticating: 'Checking your password…',
  };
  s.addEventListener('status', (e) => setStatus(stageText[e.detail.stage] ?? '', ''));

  s.addEventListener('identity', async (e) => {
    const { fingerprint, name } = e.detail;
    const fp = para(fingerprint, 'fp');
    const ok = await dialog({
      title: `New PC: ${name}`,
      body: [
        para('This is the first time this phone connects to this code. To be sure it is really your PC, check that the PC app shows this fingerprint:'),
        fp,
        para('If it does not match, cancel.', 'muted'),
      ],
      ok: 'It matches',
    });
    if (ok && s === session) s.trust();
    else s.close();
  });

  s.addEventListener('open', (e) => {
    const { name, idKey, fingerprint } = e.detail;
    savePc({ code, name, idKey, fingerprint });
    screens = e.detail.screens ?? [];
    currentScreen = Math.max(0, screens.findIndex((sc) => sc.primary));
    passwordInput.value = '';
    connectButton.disabled = false;
    setStatus('');
    showViewer(name, fingerprint);
    updateBadge(e.detail.status);
    sendView();
  });

  s.addEventListener('frame', async (e) => {
    try {
      await viewer.drawFrame(e.detail);
    } finally {
      s.ack(e.detail.id);
    }
  });

  s.addEventListener('message', (e) => {
    const m = e.detail;
    if (m.t === 'status') updateBadge(m);
    else files.handleMessage(m);
  });
  s.addEventListener('filechunk', (e) => files.handleChunk(e.detail));

  s.addEventListener('close', async (e) => {
    if (s !== session) return;
    connectButton.disabled = false;
    files.abortAll();
    const { reason, message } = e.detail;
    if (reason === 'closed') return;
    if (!$('viewer-view').hidden) {
      // Lost an open connection: offer to reconnect.
      const again = await dialog({ title: 'Disconnected', body: para(message), ok: 'Reconnect', cancel: 'Close' });
      if (again && password && s === session) {
        startSession(code, password);
      } else if (s === session) {
        endSession();
      }
      return;
    }
    if (reason === 'identity-changed') {
      const forget = await dialog({
        title: 'PC identity changed',
        body: [
          para(message),
          para('If you reinstalled the PC app or reset it, choose "Forget" and connect again, then check the new fingerprint against the PC app.'),
        ],
        ok: 'Forget old PC',
        cancel: 'Keep blocked',
        danger: true,
      });
      if (forget) {
        forgetPc(code);
        renderSaved();
        setStatus('Forgotten. Connect again to check the new fingerprint.');
      } else setStatus(message, 'error');
      return;
    }
    if (reason === 'offline' && offlineRetries < OFFLINE_MAX_RETRIES && password) {
      offlineRetries++;
      setStatus(`Waiting for your PC to come online… (${offlineRetries}/${OFFLINE_MAX_RETRIES})`);
      setTimeout(() => {
        if (s === session && password) startSession(code, password, { retry: true });
      }, OFFLINE_RETRY_MS);
      return;
    }
    password = null;
    setStatus(message, 'error');
  });

  s.connect();
}

function endSession() {
  const s = session;
  session = null;
  password = null;
  s?.close();
  keyboard.hide();
  closePanels();
  viewer.reset();
  releaseWakeLock();
  $('viewer-view').hidden = true;
  $('connect-view').hidden = false;
  document.title = 'Remote Desktop';
  if (document.fullscreenElement) document.exitFullscreen?.().catch(() => {});
  renderSaved();
}

function showViewer(name, fingerprint) {
  $('connect-view').hidden = true;
  $('viewer-view').hidden = false;
  if (!viewer.hasFrame) $('stage-message').hidden = false;
  $('stage-message').textContent = 'Waiting for the screen…';
  document.title = `${name} · Remote Desktop`;
  $('pc-info').textContent = `${name} · code ${formatCode(currentCode)} · fingerprint ${fingerprint}`;
  const sel = $('screen-select');
  sel.innerHTML = '';
  screens.forEach((sc, i) => {
    const o = document.createElement('option');
    o.value = String(i);
    o.textContent = `${sc.name || `Monitor ${i + 1}`} (${sc.w}×${sc.h})${sc.primary ? ' · main' : ''}`;
    sel.append(o);
  });
  sel.value = String(currentScreen);
  $('screen-select-wrap').hidden = screens.length < 2;
  requestWakeLock();
}

function sendView() {
  const q = QUALITY[$('quality-select').value] ?? QUALITY.balanced;
  session?.send({ t: 'view', screen: currentScreen, maxW: q.maxW, quality: q.quality });
}

function updateBadge(status) {
  const badge = $('badge');
  const text = { locked: 'PC is locked · type your PIN or password', secure: 'Windows security screen', login: 'Windows sign-in screen' }[status?.desktop];
  badge.hidden = !text;
  badge.textContent = text ?? '';
  badge.className = 'badge warn';
}

// ---------- toolbar ----------

const panels = { keys: $('keys-panel'), files: $('files-panel'), settings: $('settings-panel') };
const panelButtons = { keys: $('btn-keys'), files: $('btn-files'), settings: $('btn-settings') };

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
    if (name === 'files' && !files.entries) files.showDrives();
  }
}

$('btn-keys').addEventListener('click', () => togglePanel('keys'));
$('btn-files').addEventListener('click', () => togglePanel('files'));
$('btn-settings').addEventListener('click', () => togglePanel('settings'));
$('files-close').addEventListener('click', closePanels);

// Keyboard toggle: pointerdown+preventDefault keeps focus logic predictable on iOS.
$('btn-keyboard').addEventListener('pointerdown', (e) => e.preventDefault());
$('btn-keyboard').addEventListener('click', () => {
  if (keyboard.open) keyboard.hide();
  else keyboard.show();
  $('btn-keyboard').classList.toggle('active', keyboard.open);
});
$('kbd-input').addEventListener('blur', () => $('btn-keyboard').classList.remove('active'));

$('btn-cad').addEventListener('click', () => session?.send({ t: 'sas' }));

$('btn-disconnect').addEventListener('click', async () => {
  const yes = await dialog({ title: 'End session?', body: para('Disconnect from your PC.'), ok: 'Disconnect', danger: true });
  if (yes) endSession();
});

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
  const el = document.documentElement;
  if (document.fullscreenElement) document.exitFullscreen?.();
  else (el.requestFullscreen ?? el.webkitRequestFullscreen)?.call(el)?.catch?.(() => {});
});
$('fullscreen-button').hidden = !(document.documentElement.requestFullscreen || document.documentElement.webkitRequestFullscreen);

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
  if (document.visibilityState === 'visible' && session && !$('viewer-view').hidden) requestWakeLock();
});

// ---------- start ----------

renderSaved();
const last = savedPcs()[0];
if (last) codeInput.value = formatCode(last.code);
