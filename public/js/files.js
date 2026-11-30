// Files tab: browse the PC, instant search, download to the phone, upload to the PC.

import { $, el, icon, nextRid, formatSize, toast } from './util.js';
import { native } from './util.js';
import { encodeFileChunk } from './protocol.js';

const LARGE_FILE = 500 * 1024 * 1024;
const CHUNK = 256 * 1024;
const SEARCH_DELAY = 350;

export class Files {
  constructor({ send, sendPlain, confirm }) {
    this.send = send;
    this.sendPlain = sendPlain;
    this.confirm = confirm;
    this.requests = new Map(); // rid -> resolve (listings)
    this.downloads = new Map(); // rid -> state
    this.uploads = new Map(); // rid -> state
    this.current = null; // { path, parent, sep } of the open folder
    this.entries = null;
    this.searchRid = null;
    this.canSearch = false;
    this.canUpload = false;

    this.list = $('files-list');
    this.pathEl = $('files-path');
    this.upButton = $('files-up');
    this.transfers = $('downloads');

    this.upButton.addEventListener('click', () => this.goUp());
    this.list.addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-index]');
      if (btn) this.open(this.entries[Number(btn.dataset.index)]);
    });
    $('search-list').addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-index]');
      if (btn) this.openHit(this.hits[Number(btn.dataset.index)]);
    });
    this.transfers.addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-cancel]');
      if (btn) this.cancel(Number(btn.dataset.cancel));
    });

    let timer = null;
    $('file-search').addEventListener('input', (e) => {
      clearTimeout(timer);
      const q = e.target.value.trim();
      timer = setTimeout(() => this.search(q), SEARCH_DELAY);
    });
    $('upload-input').addEventListener('change', (e) => {
      const files = [...e.target.files];
      e.target.value = '';
      for (const f of files) this.upload(f);
    });
  }

  setFeatures(features) {
    this.canSearch = features.includes('search');
    this.canUpload = features.includes('upload');
    $('file-search').closest('.toolbar').hidden = !this.canSearch && !this.canUpload;
    $('file-search').closest('.search-box').hidden = !this.canSearch;
    $('upload-label').hidden = !this.canUpload;
  }

  reset() {
    this.abortAll();
    this.entries = null;
    this.current = null;
    this.transfers.innerHTML = '';
    $('transfers-section').hidden = true;
    $('file-search').value = '';
    $('search-results').hidden = true;
    $('browser').hidden = false;
  }

  onShow() {
    if (!this.entries) this.showDrives();
  }

  request(msg) {
    const rid = nextRid();
    return new Promise((resolve) => {
      this.requests.set(rid, resolve);
      this.send({ ...msg, rid });
      setTimeout(() => {
        if (this.requests.delete(rid)) resolve({ ok: false, error: 'The PC did not answer.' });
      }, 15000);
    });
  }

  // Every JSON message from the PC passes through here first; returns true if handled.
  handleMessage(msg) {
    if (msg.t === 'fs' && this.requests.has(msg.rid)) {
      this.requests.get(msg.rid)(msg);
      this.requests.delete(msg.rid);
      return true;
    }
    if (msg.t === 'fs-hits' && msg.rid === this.searchRid) {
      this.addHits(msg.items, msg.done, msg.partial);
      return true;
    }
    if (msg.t === 'file-offer') {
      // The PC (assistant) is sending a file: track it like a download we asked for.
      this.startDownloadState(msg.rid, msg.name, 0);
      toast(`Downloading ${msg.name}`);
      return true;
    }
    if (msg.t?.startsWith('up-') && this.uploads.has(msg.rid)) {
      this.uploads.get(msg.rid).onMessage(msg);
      return true;
    }
    const d = this.downloads.get(msg.rid);
    if (!d) return false;
    if (msg.t === 'file-start') {
      d.size = msg.size;
      d.name = msg.name || d.name;
      this.renderTransfer(d);
    } else if (msg.t === 'file-end') {
      this.finish(d);
    } else if (msg.t === 'file-error') {
      d.error = msg.error === 'cancelled' ? 'Cancelled' : msg.error;
      this.renderTransfer(d);
      this.downloads.delete(d.rid);
    }
    return true;
  }

  handleChunk({ rid, data }) {
    const d = this.downloads.get(rid);
    if (!d) return;
    d.chunks.push(data.slice());
    d.received += data.length;
    this.send({ t: 'fs-ack', rid });
    const now = performance.now();
    if (now - d.lastRender > 150) {
      d.lastRender = now;
      this.renderTransfer(d);
    }
  }

  // ---------- browsing ----------

  async showDrives() {
    this.setLoading(this.list);
    const r = await this.request({ t: 'fs-drives' });
    this.current = null;
    this.render(r, 'This PC');
  }

  async showFolder(path) {
    this.setLoading(this.list);
    const r = await this.request({ t: 'fs-list', path });
    if (r.ok) this.current = { path: r.path, parent: r.parent, sep: r.sep };
    this.render(r, r.ok ? r.path : path);
  }

  goUp() {
    if (!this.current) return;
    if (this.current.parent == null) this.showDrives();
    else this.showFolder(this.current.parent);
  }

  join(base, name, sep = '\\') {
    return base.endsWith(sep) ? base + name : base + sep + name;
  }

  open(entry) {
    if (!entry) return;
    if (entry.d) this.showFolder(entry.path ?? this.join(this.current.path, entry.n, this.current.sep));
    else this.download(this.join(this.current.path, entry.n, this.current.sep), entry.n, entry.s);
  }

  setLoading(list) {
    list.innerHTML = '';
    list.append(el('li', 'empty', 'Loading…'));
  }

  render(r, title) {
    this.pathEl.textContent = `\u200E${title}\u200E`;
    this.upButton.disabled = !this.current;
    this.list.innerHTML = '';
    if (!r.ok) {
      this.entries = [];
      this.list.append(el('li', 'empty', r.error || 'Could not open this folder.'));
      return;
    }
    const entries = [...r.entries].sort((a, b) => (a.d === b.d ? a.n.localeCompare(b.n, undefined, { numeric: true }) : a.d ? -1 : 1));
    this.entries = entries;
    if (!entries.length) {
      this.list.append(el('li', 'empty', 'This folder is empty.'));
      return;
    }
    const frag = document.createDocumentFragment();
    entries.forEach((e, i) => frag.append(this.row(e, i, null)));
    this.list.append(frag);
  }

  row(e, index, folder) {
    const li = el('li');
    const btn = el('button');
    btn.dataset.index = String(index);
    const kind = e.path && e.d && !folder ? 'drive' : e.d ? 'folder' : 'file';
    const ic = el('span', `icon ${kind}`);
    ic.append(icon(kind));
    const name = el('span', 'name');
    name.append(el('b', null, e.n));
    // \u200E keeps slashes in place when long paths are truncated from the left.
    if (folder) name.append(el('small', null, `\u200E${folder}\u200E`));
    const meta = el('span', 'meta', e.d ? (e.free != null ? `${formatSize(e.free)} free` : '') : formatSize(e.s));
    btn.append(ic, name, meta);
    li.append(btn);
    return li;
  }

  // ---------- search ----------

  search(q) {
    if (this.searchRid) this.send({ t: 'fs-search-cancel', rid: this.searchRid });
    this.searchRid = null;
    const results = $('search-results');
    if (!q) {
      results.hidden = true;
      $('browser').hidden = false;
      return;
    }
    this.hits = [];
    this.searchRid = nextRid();
    results.hidden = false;
    $('browser').hidden = true;
    $('search-list').innerHTML = '';
    $('search-summary').textContent = 'Searching your PC…';
    $('search-spinner').hidden = false;
    this.send({ t: 'fs-search', rid: this.searchRid, q });
  }

  addHits(items, done, partial) {
    const list = $('search-list');
    const frag = document.createDocumentFragment();
    for (const h of items) {
      const sepIdx = Math.max(h.path.lastIndexOf('\\'), h.path.lastIndexOf('/'));
      frag.append(this.row(h, this.hits.length, h.path.slice(0, sepIdx)));
      this.hits.push(h);
    }
    list.append(frag);
    const n = this.hits.length;
    if (done) {
      $('search-spinner').hidden = true;
      $('search-summary').textContent = n === 0 ? 'No matches' : `${n} match${n === 1 ? '' : 'es'}${partial ? ' (stopped after 30 s)' : ''}`;
      if (n === 0) list.append(el('li', 'empty', 'Nothing with that name. Try fewer words.'));
    } else {
      $('search-summary').textContent = `${n} found so far…`;
    }
  }

  openHit(h) {
    if (!h) return;
    if (h.d) {
      $('file-search').value = '';
      this.search('');
      this.showFolder(h.path);
    } else {
      this.download(h.path, h.n, h.s);
    }
  }

  // ---------- downloads (PC -> phone) ----------

  startDownloadState(rid, name, size) {
    const d = { kind: 'down', rid, name, size, received: 0, chunks: [], lastRender: 0, el: null, error: null, done: false };
    this.downloads.set(rid, d);
    this.renderTransfer(d);
    return d;
  }

  async download(path, name, size) {
    if (size > LARGE_FILE && !(await this.confirm(`${name} is ${formatSize(size)}. Large files may not fit in your phone's memory. Download anyway?`))) return;
    const rid = nextRid();
    this.startDownloadState(rid, name, size);
    this.send({ t: 'fs-get', rid, path });
  }

  cancel(rid) {
    const d = this.downloads.get(rid);
    if (d) {
      this.send({ t: 'fs-cancel', rid });
      d.error = 'Cancelled';
      d.chunks = [];
      this.renderTransfer(d);
      this.downloads.delete(rid);
      return;
    }
    const u = this.uploads.get(rid);
    if (u) u.cancel();
  }

  finish(d) {
    d.done = true;
    this.downloads.delete(d.rid);
    const blob = new Blob(d.chunks);
    d.chunks = [];
    if (native?.saveStart) {
      // Inside the Android app: hand the file to the app, which saves it to Downloads.
      saveNative(d.name, blob).then(() => this.renderTransfer(d));
      return;
    }
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = d.name;
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
    this.renderTransfer(d);
  }

  // ---------- uploads (phone -> PC) ----------

  upload(file) {
    const rid = nextRid();
    const u = { kind: 'up', rid, name: file.name, size: file.size, received: 0, el: null, error: null, done: false, acked: 0, sent: 0, cancelled: false };
    let waiter = null;
    const wake = () => {
      const w = waiter;
      waiter = null;
      w?.();
    };
    u.onMessage = (msg) => {
      if (msg.t === 'up-ready') {
        u.path = msg.path;
        u.window = msg.window ?? 8;
        u.ready = true;
      } else if (msg.t === 'up-ack') {
        u.acked++;
      } else if (msg.t === 'up-done') {
        u.done = true;
        u.path = msg.path;
        this.uploads.delete(rid);
        toast(`Saved to your PC: ${file.name}`);
      } else if (msg.t === 'up-error') {
        u.error = msg.error;
        this.uploads.delete(rid);
      }
      this.renderTransfer(u);
      wake();
    };
    u.cancel = () => {
      u.cancelled = true;
      u.error = 'Cancelled';
      this.send({ t: 'up-cancel', rid });
      this.uploads.delete(rid);
      this.renderTransfer(u);
      wake();
    };
    this.uploads.set(rid, u);
    this.renderTransfer(u);
    const until = (cond) => new Promise((resolve) => {
      const check = () => (cond() || u.error || u.cancelled ? resolve() : (waiter = check));
      check();
    });

    (async () => {
      this.send({ t: 'up-start', rid, name: file.name, size: file.size, ...(this.current?.path ? { folder: this.current.path } : {}) });
      await until(() => u.ready);
      for (let off = 0; off < file.size && !u.error && !u.cancelled; off += CHUNK) {
        await until(() => u.sent - u.acked < u.window);
        if (u.error || u.cancelled) break;
        const buf = new Uint8Array(await file.slice(off, off + CHUNK).arrayBuffer());
        await this.sendPlain(encodeFileChunk(rid, buf));
        u.sent++;
        u.received = Math.min(file.size, off + buf.length);
        const now = performance.now();
        if (!u.lastRender || now - u.lastRender > 150) {
          u.lastRender = now;
          this.renderTransfer(u);
        }
      }
      if (!u.error && !u.cancelled) {
        await until(() => u.acked >= u.sent);
        this.send({ t: 'up-end', rid });
      }
    })();
  }

  // ---------- transfer list ----------

  renderTransfer(t) {
    $('transfers-section').hidden = false;
    if (!t.el) {
      t.el = el('li');
      const row = el('div', 'row');
      row.append(icon(t.kind === 'up' ? 'upload' : 'download', 'dl-dir'), el('span', 'dl-name'), el('span', 'dl-meta muted'));
      const cancel = el('button', 'chip-btn dl-cancel', 'Cancel');
      cancel.dataset.cancel = String(t.rid);
      row.append(cancel);
      t.el.append(row, Object.assign(el('progress'), { max: 1, value: 0 }));
      this.transfers.prepend(t.el);
    }
    t.el.querySelector('.dl-name').textContent = t.name;
    const meta = t.el.querySelector('.dl-meta');
    const bar = t.el.querySelector('progress');
    const cancel = t.el.querySelector('.dl-cancel');
    if (t.error) {
      meta.textContent = t.error;
      bar.hidden = cancel.hidden = true;
    } else if (t.done) {
      meta.textContent = t.kind === 'up' ? 'Uploaded' : `Saved · ${formatSize(t.received)}`;
      bar.hidden = cancel.hidden = true;
    } else {
      meta.textContent = t.size ? `${Math.floor((t.received / t.size) * 100)}%` : 'Starting…';
      bar.value = t.size ? t.received / t.size : 0;
    }
  }

  // The connection dropped: mark unfinished transfers as failed.
  abortAll() {
    for (const d of this.downloads.values()) {
      d.error = 'Connection lost';
      d.chunks = [];
      this.renderTransfer(d);
    }
    this.downloads.clear();
    for (const u of this.uploads.values()) {
      u.error = 'Connection lost';
      this.renderTransfer(u);
    }
    this.uploads.clear();
    for (const resolve of this.requests.values()) resolve({ ok: false, error: 'Connection lost' });
    this.requests.clear();
  }
}

// Passes a file to the Android app in pieces (the WebView can't save blob: downloads itself).
async function saveNative(name, blob) {
  const id = native.saveStart(name, blob.type || 'application/octet-stream');
  const CHUNK = 512 * 1024;
  for (let off = 0; off < blob.size; off += CHUNK) {
    const buf = new Uint8Array(await blob.slice(off, off + CHUNK).arrayBuffer());
    let bin = '';
    for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode(...buf.subarray(i, i + 0x8000));
    native.saveChunk(id, btoa(bin));
  }
  native.saveEnd(id);
}
