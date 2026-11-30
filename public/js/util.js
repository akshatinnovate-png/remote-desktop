// Small shared helpers for the phone app.

export const $ = (id) => document.getElementById(id);

let ridCounter = 1;
export const nextRid = () => ridCounter++;

export function el(tag, className, text) {
  const e = document.createElement(tag);
  if (className) e.className = className;
  if (text != null) e.textContent = text;
  return e;
}

export function icon(name, extra = '') {
  const s = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  s.setAttribute('class', `ic ${extra}`.trim());
  const u = document.createElementNS('http://www.w3.org/2000/svg', 'use');
  u.setAttribute('href', `#i-${name}`);
  s.append(u);
  return s;
}

export function para(text, className) {
  return el('p', className, text);
}

export function formatSize(n) {
  if (!Number.isFinite(n)) return '';
  if (n < 1024) return `${n} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${units[i]}`;
}

export function formatDuration(seconds) {
  const s = Math.max(0, Math.round(seconds));
  const d = Math.floor(s / 86400);
  const h = Math.floor((s % 86400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  if (d) return `${d}d ${h}h`;
  if (h) return `${h}h ${m}m`;
  return `${m}m`;
}

// ---------- dialog ----------

// Window title per kind of dialog, like a file name on the desktop.
const DIALOG_KINDS = { shield: 'SECURITY.MSG', warn: 'WARNING.MSG', plug: 'CONNECTION.MSG', file: 'FILE.MSG', link: 'LINK.MSG', power: 'POWER.MSG', photo: 'PHOTO.JPG' };

export function dialog({ title, body, ok = 'OK', cancel = 'Cancel', danger = false, icon: iconName = 'shield' }) {
  return new Promise((resolve) => {
    $('dialog-kind').textContent = DIALOG_KINDS[iconName] ?? 'NOTICE.MSG';
    document.querySelector('#dialog .modal').classList.toggle('warn', iconName === 'warn' || danger);
    $('dialog-title').textContent = title;
    $('dialog-title').hidden = !title;
    const b = $('dialog-body');
    b.innerHTML = '';
    b.append(...(Array.isArray(body) ? body : [body]));
    $('dialog-ok').textContent = ok;
    $('dialog-ok').className = `btn ${danger ? 'danger' : ''}`;
    $('dialog-cancel').textContent = cancel ?? '';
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

export const confirmAction = (text, okLabel = 'Continue', danger = false) =>
  dialog({ title: 'Are you sure?', body: para(text), ok: okLabel, danger, icon: danger ? 'warn' : 'shield' });

// ---------- toasts ----------

export function toast(text, kind = 'ok', title = null) {
  const t = el('div', `toast ${kind === 'error' ? 'error' : ''}`);
  const head = el('div', 'th');
  head.append(el('span', null, title ?? (kind === 'error' ? 'ERROR' : 'DONE')), el('span', null, '×'));
  t.append(head, el('div', 'tbd', text));
  t.addEventListener('click', () => t.remove());
  // At most two at a time: the newest replace the oldest.
  while ($('toasts').children.length >= 2) $('toasts').firstElementChild.remove();
  $('toasts').append(t);
  setTimeout(() => {
    t.classList.add('out');
    t.addEventListener('animationend', () => t.remove());
  }, kind === 'error' ? 4000 : 2200);
}

// ---------- storage (best effort) ----------

export const store = {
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

// The Android app (one app for everything) shows this page in a WebView and adds a bridge.
export const native = window.RDNative ?? null;

export function deviceId() {
  // Inside the Android app the PC knows this phone by its pairing code (alerts go to the app directly).
  const nativeCode = native?.deviceCode?.();
  if (nativeCode) return `native:${nativeCode}`;
  let id = store.read('prd.device', null);
  if (!id) {
    id = Array.from(crypto.getRandomValues(new Uint8Array(12)), (b) => b.toString(16).padStart(2, '0')).join('');
    store.write('prd.device', id);
  }
  return id;
}

// Tiny, safe Markdown subset for assistant replies: paragraphs, **bold**, `code`, - lists.
export function renderMarkdown(text) {
  const frag = document.createDocumentFragment();
  const inline = (line, parent) => {
    const parts = line.split(/(\*\*[^*]+\*\*|`[^`]+`)/g);
    for (const p of parts) {
      if (!p) continue;
      if (p.startsWith('**') && p.endsWith('**')) parent.append(el('b', null, p.slice(2, -2)));
      else if (p.startsWith('`') && p.endsWith('`')) parent.append(el('code', null, p.slice(1, -1)));
      else parent.append(document.createTextNode(p));
    }
  };
  let list = null;
  for (const raw of text.split('\n')) {
    const line = raw.trimEnd();
    const item = line.match(/^\s*(?:[-*•]|\d+\.)\s+(.*)$/);
    if (item) {
      list ??= frag.appendChild(el('ul'));
      const li = el('li');
      inline(item[1], li);
      list.append(li);
      continue;
    }
    list = null;
    if (!line.trim()) continue;
    const p = el('p');
    inline(line.replace(/^#+\s*/, ''), p);
    frag.append(p);
  }
  return frag;
}
