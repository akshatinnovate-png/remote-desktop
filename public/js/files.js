// File browser: list the PC's drives and folders, download files to the phone.

const LARGE_FILE = 500 * 1024 * 1024;

export class FileBrowser {
  constructor({ panel, list, pathEl, upButton, downloadsEl, send, confirm }) {
    this.panel = panel;
    this.list = list;
    this.pathEl = pathEl;
    this.upButton = upButton;
    this.downloadsEl = downloadsEl;
    this.send = send;
    this.confirm = confirm;
    this.rid = 1;
    this.requests = new Map(); // rid -> resolve, for listings
    this.downloads = new Map(); // rid -> download state
    this.current = null; // { path, parent, sep }

    upButton.addEventListener('click', () => this.goUp());
    list.addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-index]');
      if (btn) this.open(this.entries[Number(btn.dataset.index)]);
    });
    downloadsEl.addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-cancel]');
      if (btn) this.cancel(Number(btn.dataset.cancel));
    });
  }

  request(msg) {
    const rid = this.rid++;
    return new Promise((resolve) => {
      this.requests.set(rid, resolve);
      this.send({ ...msg, rid });
      setTimeout(() => {
        if (this.requests.delete(rid)) resolve({ ok: false, error: 'The PC did not answer.' });
      }, 15000);
    });
  }

  // Called by the app for every JSON message from the PC.
  handleMessage(msg) {
    if (msg.t === 'fs') {
      const resolve = this.requests.get(msg.rid);
      if (resolve) {
        this.requests.delete(msg.rid);
        resolve(msg);
      }
      return true;
    }
    const d = this.downloads.get(msg.rid);
    if (!d) return false;
    if (msg.t === 'file-start') {
      d.size = msg.size;
      d.name = msg.name || d.name;
      this.renderDownload(d);
    } else if (msg.t === 'file-end') {
      this.finish(d);
    } else if (msg.t === 'file-error') {
      d.error = msg.error === 'cancelled' ? 'Cancelled' : msg.error;
      this.renderDownload(d);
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
      this.renderDownload(d);
    }
  }

  async showDrives() {
    this.setLoading();
    const r = await this.request({ t: 'fs-drives' });
    this.current = null;
    this.render(r, 'This PC');
  }

  async showFolder(path) {
    this.setLoading();
    const r = await this.request({ t: 'fs-list', path });
    if (r.ok) this.current = { path: r.path, parent: r.parent, sep: r.sep };
    this.render(r, r.ok ? r.path : path);
  }

  goUp() {
    if (!this.current) return;
    if (this.current.parent == null) this.showDrives();
    else this.showFolder(this.current.parent);
  }

  open(entry) {
    if (!entry) return;
    if (entry.d) {
      const base = this.current?.path;
      const sep = this.current?.sep ?? '\\';
      const path = entry.path ?? (base.endsWith(sep) ? base + entry.n : base + sep + entry.n);
      this.showFolder(path);
    } else {
      const sep = this.current.sep ?? '\\';
      const base = this.current.path;
      this.download(base.endsWith(sep) ? base + entry.n : base + sep + entry.n, entry.n, entry.s);
    }
  }

  setLoading() {
    this.list.innerHTML = '<li class="empty">Loading…</li>';
  }

  render(r, title) {
    this.pathEl.textContent = title;
    this.upButton.disabled = !this.current;
    if (!r.ok) {
      this.entries = [];
      this.list.innerHTML = '';
      const li = document.createElement('li');
      li.className = 'empty';
      li.textContent = r.error || 'Could not open this folder.';
      this.list.append(li);
      return;
    }
    const entries = [...r.entries].sort((a, b) => (a.d === b.d ? a.n.localeCompare(b.n, undefined, { numeric: true }) : a.d ? -1 : 1));
    this.entries = entries;
    this.list.innerHTML = '';
    if (!entries.length) {
      this.list.innerHTML = '<li class="empty">This folder is empty.</li>';
      return;
    }
    const frag = document.createDocumentFragment();
    entries.forEach((e, i) => {
      const li = document.createElement('li');
      const btn = document.createElement('button');
      btn.dataset.index = String(i);
      const icon = document.createElement('span');
      const kind = e.path ? 'drive' : e.d ? 'folder' : 'file';
      icon.className = `icon ${kind}`;
      icon.innerHTML = `<svg class="ic"><use href="#i-${kind}"/></svg>`;
      const name = document.createElement('span');
      name.className = 'name';
      name.textContent = e.n;
      const meta = document.createElement('span');
      meta.className = 'meta';
      meta.textContent = e.d ? (e.free != null ? `${formatSize(e.free)} free` : '') : formatSize(e.s);
      btn.append(icon, name, meta);
      li.append(btn);
      frag.append(li);
    });
    this.list.append(frag);
  }

  async download(path, name, size) {
    if (size > LARGE_FILE && !(await this.confirm(`${name} is ${formatSize(size)}. Large files may not fit in your phone's memory. Download anyway?`))) return;
    const rid = this.rid++;
    const d = { rid, name, size, received: 0, chunks: [], lastRender: 0, el: null, error: null, done: false };
    this.downloads.set(rid, d);
    this.renderDownload(d);
    this.send({ t: 'fs-get', rid, path });
  }

  cancel(rid) {
    const d = this.downloads.get(rid);
    if (!d) return;
    this.send({ t: 'fs-cancel', rid });
    d.error = 'Cancelled';
    d.chunks = [];
    this.renderDownload(d);
    this.downloads.delete(rid);
  }

  finish(d) {
    d.done = true;
    this.downloads.delete(d.rid);
    const blob = new Blob(d.chunks);
    d.chunks = [];
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = d.name;
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
    this.renderDownload(d);
  }

  // The connection dropped: mark unfinished downloads as failed.
  abortAll() {
    for (const d of this.downloads.values()) {
      d.error = 'Connection lost';
      d.chunks = [];
      this.renderDownload(d);
    }
    this.downloads.clear();
    for (const resolve of this.requests.values()) resolve({ ok: false, error: 'Connection lost' });
    this.requests.clear();
  }

  renderDownload(d) {
    if (!d.el) {
      d.el = document.createElement('li');
      d.el.innerHTML = '<div class="row"><span class="dl-name"></span><span class="dl-meta muted"></span><button class="chip-btn dl-cancel">Cancel</button></div><progress max="1" value="0"></progress>';
      d.el.querySelector('.dl-cancel').dataset.cancel = String(d.rid);
      this.downloadsEl.prepend(d.el);
    }
    d.el.querySelector('.dl-name').textContent = d.name;
    const meta = d.el.querySelector('.dl-meta');
    const bar = d.el.querySelector('progress');
    const cancel = d.el.querySelector('.dl-cancel');
    if (d.error) {
      meta.textContent = d.error;
      bar.hidden = true;
      cancel.hidden = true;
    } else if (d.done) {
      meta.textContent = `Saved · ${formatSize(d.received)}`;
      bar.hidden = true;
      cancel.hidden = true;
    } else {
      meta.textContent = d.size ? `${Math.floor((d.received / d.size) * 100)}%` : 'Starting…';
      bar.value = d.size ? d.received / d.size : 0;
    }
  }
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
