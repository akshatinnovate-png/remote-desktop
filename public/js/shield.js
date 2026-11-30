// More of the Security tab: alert choices, the PC's camera (live view, motion alarm,
// intruder photos), find my laptop (location, alarm, lost mode), walk-away lock and
// the activity log.

import { $, el, para, dialog, toast, confirmAction } from './util.js';
import { MEDIA } from './protocol.js';

const b64ToBlobUrl = (b64) => URL.createObjectURL(new Blob([Uint8Array.from(atob(b64), (c) => c.charCodeAt(0))], { type: 'image/jpeg' }));
const KIND_LABEL = { intruder: 'Intruder', motion: 'Motion', photo: 'Photo' };

export class Shield {
  constructor({ xcall, rpc }) {
    this.xcall = xcall;
    this.rpc = rpc;
    this.ops = new Set();
    this.camOn = false;
    this.alarmOn = false;
    this.urls = [];

    $('alert-kinds').addEventListener('change', (e) => {
      const box = e.target.closest('input[data-alert]');
      if (box) this.xcall('alert-settings', { [box.dataset.alert]: box.checked });
    });
    $('cam-live').addEventListener('click', () => (this.camOn ? this.stopCam() : this.startCam()));
    $('cam-snap').addEventListener('click', () => this.snap());
    $('cctv-toggle').addEventListener('click', () => this.toggleCctv());
    $('cctv-sens').addEventListener('change', () => {
      if ($('cctv-toggle').getAttribute('aria-checked') === 'true') this.xcall('cctv', { on: true, sensitivity: Number($('cctv-sens').value) });
    });
    $('captures-refresh').addEventListener('click', () => this.loadCaptures());
    $('captures-clear').addEventListener('click', () => this.clearCaptures());
    $('captures').addEventListener('click', (e) => {
      const b = e.target.closest('button[data-id]');
      if (b) this.openCapture(b.dataset.id, b.dataset.label);
    });
    $('locate-btn').addEventListener('click', () => this.locate());
    $('alarm-button').addEventListener('click', () => this.toggleAlarm());
    $('lost-toggle').addEventListener('click', () => this.toggleLost());
    $('prox-toggle').addEventListener('click', () => this.toggleProx());
    $('prox-seconds').addEventListener('change', () => this.xcall('prox', { seconds: Number($('prox-seconds').value) }));
    $('activity-refresh').addEventListener('click', () => this.loadActivity());
  }

  setOps(ops) {
    this.ops = new Set(ops);
    const has = (op) => this.ops.has(op);
    $('alert-kinds').hidden = !has('alert-settings');
    $('alerts-what').textContent = has('alert-settings')
      ? 'Connections, wrong passwords, USB drives, sign-ins, new apps, intruders and motion.'
      : 'When someone connects to your PC or types a wrong password.';
    $('cam-win').hidden = !has('cam-start');
    $('captures-win').hidden = !has('captures');
    $('find-win').hidden = !has('locate');
    $('prox-win').hidden = !has('prox');
    $('activity-win').hidden = !has('activity');
  }

  reset() {
    this.camOn = false;
    this.renderCam();
    for (const u of this.urls) URL.revokeObjectURL(u);
    this.urls = [];
  }

  onShow() {
    if (this.ops.has('activity')) this.loadActivity();
    if (this.ops.has('captures')) this.loadCaptures();
    if (this.ops.has('cam-list')) this.loadCam();
    if (this.ops.has('phones')) this.loadProx();
  }

  onHide() {
    if (this.camOn) this.stopCam();
  }

  // ---------- activity ----------

  async loadActivity() {
    const r = await this.xcall('activity', { count: 120 });
    if (!r.ok) return;
    for (const [k, v] of Object.entries(r.alerts ?? {})) {
      const box = $('alert-kinds').querySelector(`input[data-alert="${k}"]`);
      if (box) box.checked = !!v;
    }
    const ul = $('activity-list');
    ul.innerHTML = '';
    if (!r.events.length) ul.append(el('li', 'empty', 'Nothing yet.'));
    for (const e of r.events) {
      const li = el('li');
      const d = new Date(e.at);
      const today = d.toDateString() === new Date().toDateString();
      const t = el('time', null, today ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : d.toLocaleDateString([], { day: 'numeric', month: 'short' }));
      t.dateTime = d.toISOString();
      const text = el('span');
      text.append(el('span', `k ${e.kind}`, e.kind), document.createTextNode(e.text));
      li.append(t, text);
      ul.append(li);
    }
  }

  // ---------- camera ----------

  async loadCam() {
    const r = await this.xcall('cam-list', {});
    if (!r.ok) {
      $('cam-msg').textContent = r.error;
      return;
    }
    const pick = $('cam-pick');
    pick.innerHTML = '';
    for (const c of r.cameras) {
      const o = el('option', null, c.name);
      o.value = c.id;
      pick.append(o);
    }
    pick.hidden = r.cameras.length < 2;
    if (!r.cameras.length) $('cam-msg').textContent = 'This PC has no camera.';
    $('cctv-toggle').setAttribute('aria-checked', String(!!r.cctv));
    $('cctv-sens').value = String(r.sensitivity ?? 3);
  }

  renderCam() {
    $('cam-live').textContent = this.camOn ? '■ Stop' : '▶ Watch live';
    $('cam-state').textContent = this.camOn ? 'live' : 'off';
    $('cam-msg').hidden = this.camOn;
    if (!this.camOn) $('cam-msg').textContent = 'Camera is off';
  }

  async startCam() {
    $('cam-msg').textContent = 'Starting the camera…';
    const r = await this.xcall('cam-start', { id: $('cam-pick').value || null, fps: 6 }, 20000);
    if (!r.ok) {
      $('cam-msg').textContent = r.error;
      return;
    }
    this.camOn = true;
    $('cam-canvas').width = r.w;
    $('cam-canvas').height = r.h;
    this.renderCam();
  }

  stopCam() {
    this.camOn = false;
    this.xcall('cam-stop', {});
    this.renderCam();
  }

  // A camera picture from the PC.
  async handleMedia(m) {
    if (m.channel !== MEDIA.CAMERA || !this.camOn) return;
    try {
      const bmp = await createImageBitmap(new Blob([m.data], { type: 'image/jpeg' }));
      const c = $('cam-canvas');
      if (c.width !== bmp.width) {
        c.width = bmp.width;
        c.height = bmp.height;
      }
      c.getContext('2d').drawImage(bmp, 0, 0);
      bmp.close();
    } catch {
      /* a bad picture: skip it */
    }
  }

  async snap() {
    toast('Taking a photo…', 'ok', 'CAMERA.CAM');
    const r = await this.xcall('cam-snap', {}, 20000);
    if (!r.ok) return toast(r.error, 'error');
    this.showPhoto(b64ToBlobUrl(r.jpeg), 'Photo from the PC camera', r.id);
    this.loadCaptures();
  }

  async toggleCctv() {
    const on = $('cctv-toggle').getAttribute('aria-checked') !== 'true';
    const r = await this.xcall('cctv', { on, sensitivity: Number($('cctv-sens').value) });
    if (!r.ok) return toast(r.error, 'error');
    $('cctv-toggle').setAttribute('aria-checked', String(r.on));
    toast(r.on ? 'Motion alarm on. You\'ll get a photo when something moves.' : 'Motion alarm off', 'ok', 'CAMERA.CAM');
  }

  // ---------- captures ----------

  async loadCaptures() {
    const r = await this.xcall('captures', {});
    if (!r.ok) return;
    const grid = $('captures');
    grid.innerHTML = '';
    $('captures-count').textContent = `${r.items.length} photo${r.items.length === 1 ? '' : 's'}`;
    if (!r.items.length) {
      grid.append(el('div', 'empty', 'No photos. Intruder and motion photos appear here.'));
      return;
    }
    for (const item of r.items.slice(0, 24)) {
      const b = el('button');
      const label = `${KIND_LABEL[item.kind] ?? item.kind} · ${new Date(item.at).toLocaleString([], { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' })}`;
      b.dataset.id = item.id;
      b.dataset.label = label;
      b.append(el('span', 'cap-label', label));
      grid.append(b);
      // Thumbnails load one by one (they're full photos).
      this.xcall('capture-get', { id: item.id }).then((p) => {
        if (!p.ok) return;
        const url = b64ToBlobUrl(p.jpeg);
        this.urls.push(url);
        const img = el('img');
        img.src = url;
        img.alt = label;
        b.prepend(img);
      });
    }
  }

  async openCapture(id, label) {
    const r = await this.xcall('capture-get', { id });
    if (!r.ok) return toast(r.error, 'error');
    this.showPhoto(b64ToBlobUrl(r.jpeg), label, id);
  }

  async showPhoto(url, label, id) {
    this.urls.push(url);
    const img = el('img', 'photo-full');
    img.src = url;
    img.alt = label;
    const del = await dialog({ title: label, body: [img], ok: 'Close', cancel: id ? 'Delete' : null, icon: 'photo' });
    if (!del && id) {
      await this.xcall('capture-delete', { id });
      this.loadCaptures();
    }
  }

  async clearCaptures() {
    if (!(await confirmAction('Delete every photo saved on the PC?', 'Delete all', true))) return;
    await this.xcall('capture-delete', { id: 'all' });
    this.loadCaptures();
  }

  // ---------- find my laptop ----------

  async locate() {
    $('locate-out').textContent = 'Asking the PC where it is…';
    $('locate-map').hidden = true;
    const r = await this.xcall('locate', {}, 30000);
    if (!r.ok) {
      $('locate-out').textContent = r.error;
      return;
    }
    const acc = r.acc >= 1000 ? `${(r.acc / 1000).toFixed(1)} km` : `${Math.round(r.acc)} m`;
    $('locate-out').textContent = `${r.lat.toFixed(5)}, ${r.lon.toFixed(5)} · ±${acc} · ${r.source}${r.city ? ` · ${r.city}` : ''}${r.note ? `\n${r.note}` : ''}`;
    const map = $('locate-map');
    map.href = `https://www.openstreetmap.org/?mlat=${r.lat}&mlon=${r.lon}#map=16/${r.lat}/${r.lon}`;
    map.hidden = false;
  }

  async toggleAlarm() {
    const start = !this.alarmOn;
    if (start && !(await confirmAction('Play a loud alarm on your PC at full volume? It stops by itself after 3 minutes.', 'Sound alarm', true))) return;
    const r = await this.rpc({ t: 'action', name: start ? 'alarm-start' : 'alarm-stop' });
    if (!r.ok) return toast(r.error || 'That didn\'t work.', 'error');
    this.alarmOn = start;
    $('alarm-button').textContent = start ? '■ Stop alarm' : '⚡ Alarm';
  }

  async toggleLost() {
    const on = $('lost-toggle').getAttribute('aria-checked') !== 'true';
    const message = $('lost-message').value.trim();
    if (on) {
      const ok = await dialog({
        title: 'Turn on lost mode?',
        body: [para('The PC locks now, and the sign-in screen shows this message to whoever has it:'), para(message || 'This laptop is lost. Please contact its owner.', 'callout'), para('You can sound the alarm too.', 'muted')],
        ok: 'Lock and show message',
        icon: 'warn',
      });
      if (!ok) return;
    }
    const r = await this.xcall('lost', { on, message, alarm: false });
    if (!r.ok) return toast(r.error, 'error');
    $('lost-toggle').setAttribute('aria-checked', String(r.on));
    toast(r.on ? 'Lost mode on: the PC is locked and shows your message.' : 'Lost mode off', 'ok', 'FIND-LAPTOP.MAP');
  }

  // ---------- walk-away lock ----------

  async loadProx() {
    const r = await this.xcall('phones', {});
    if (!r.ok) return;
    $('prox-toggle').setAttribute('aria-checked', String(!!r.prox?.on));
    if (r.prox?.seconds) $('prox-seconds').value = String(r.prox.seconds);
    const ul = $('prox-phones');
    ul.innerHTML = '';
    if (!r.phones.length) ul.append(el('li', 'empty', 'No phone paired. Install the Android app and pair it in the PC app (Find my phone).'));
    for (const p of r.phones) {
      const li = el('li');
      const main = el('span', 'li-main');
      main.append(el('span', 'li-title', p.name), el('span', 'li-sub', p.near ? `near · ${p.rssi ?? ''} dBm` : p.seen ? `last seen ${new Date(p.seen).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}` : 'not seen yet'));
      li.append(el('span', `tag ${p.near ? 'ok' : ''}`, p.near ? 'NEAR' : 'AWAY'), main);
      ul.append(li);
    }
  }

  async toggleProx() {
    const on = $('prox-toggle').getAttribute('aria-checked') !== 'true';
    const r = await this.xcall('prox', { on, seconds: Number($('prox-seconds').value) });
    if (!r.ok) return toast(r.error, 'error');
    $('prox-toggle').setAttribute('aria-checked', String(!!r.prox.on));
    if (on) toast('The PC now locks when your phone leaves. Keep Bluetooth on.', 'ok', 'WALK-AWAY.LCK');
    this.loadProx();
  }
}
