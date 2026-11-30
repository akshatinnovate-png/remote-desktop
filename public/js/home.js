// Home tab: live status, quick actions, find-my-laptop alarm, clipboard, open apps.

import { $, el, formatSize, formatDuration, toast, confirmAction } from './util.js';

const STATUS_EVERY_MS = 5000;

export class Home {
  constructor({ rpc }) {
    this.rpc = rpc;
    this.timer = null;
    this.alarmOn = false;
    this.supported = false;

    document.querySelectorAll('[data-action]').forEach((btn) =>
      btn.addEventListener('click', async () => {
        if (btn.dataset.confirm && !(await confirmAction(btn.dataset.confirm, btn.querySelector('span').textContent, btn.classList.contains('danger')))) return;
        this.action(btn.dataset.action, btn);
      }),
    );
    $('alarm-button').addEventListener('click', () => this.toggleAlarm());
    $('status-refresh').addEventListener('click', () => this.refreshStatus());
    $('apps-refresh').addEventListener('click', () => this.refreshApps());
    $('clip-get').addEventListener('click', () => this.clipGet());
    $('clip-set').addEventListener('click', () => this.clipSet());
    $('apps-list').addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-pid]');
      if (btn) this.closeApp(Number(btn.dataset.pid), btn.dataset.title);
    });
  }

  setFeatures(features) {
    this.supported = features.includes('actions');
    $('home-unsupported').hidden = this.supported;
    $('home-content').hidden = !this.supported;
  }

  reset() {
    this.stop();
    this.alarmOn = false;
    this.renderAlarm();
    $('apps-list').innerHTML = '';
    $('clip-text').value = '';
    for (const id of ['stat-battery', 'stat-cpu', 'stat-memory', 'stat-disk']) this.setStat(id, '–', null, '');
  }

  onShow() {
    if (!this.supported) return;
    this.refreshStatus();
    this.refreshApps();
    clearInterval(this.timer);
    this.timer = setInterval(() => this.refreshStatus(), STATUS_EVERY_MS);
  }

  stop() {
    clearInterval(this.timer);
    this.timer = null;
  }

  // ---------- status ----------

  async refreshStatus() {
    const s = await this.rpc({ t: 'sysinfo' });
    if (!s.ok) return;
    if (s.battery) {
      const p = s.battery.percent;
      this.setStat('stat-battery', `${p}%`, p / 100, s.battery.charging ? 'Charging' : 'On battery', p <= 15 ? 'bad' : p <= 30 ? 'warn' : 'good');
    } else {
      this.setStat('stat-battery', 'Plugged in', 1, 'No battery', 'good');
    }
    this.setStat('stat-cpu', `${Math.round(s.cpu)}%`, s.cpu / 100, `Up ${formatDuration(s.uptime)}`, s.cpu > 85 ? 'bad' : s.cpu > 60 ? 'warn' : '');
    if (s.memory) {
      const used = s.memory.used / s.memory.total;
      this.setStat('stat-memory', `${Math.round(used * 100)}%`, used, `${formatSize(s.memory.used)} of ${formatSize(s.memory.total)}`, used > 0.9 ? 'bad' : used > 0.75 ? 'warn' : '');
    }
    const disk = s.disks?.[0];
    if (disk) {
      const used = 1 - disk.free / disk.total;
      this.setStat('stat-disk', `${formatSize(disk.free)}`, used, `free on ${disk.name}`, used > 0.95 ? 'bad' : used > 0.85 ? 'warn' : '');
    }
    if (typeof s.alarm === 'boolean' && s.alarm !== this.alarmOn) {
      this.alarmOn = s.alarm;
      this.renderAlarm();
    }
  }

  setStat(id, value, fraction, note, tone = '') {
    const card = $(id);
    card.querySelector('.stat-value').textContent = value;
    card.querySelector('.stat-note').textContent = note;
    const meter = card.querySelector('.meter');
    meter.className = `meter ${tone}`;
    meter.querySelector('span').style.width = fraction == null ? '0' : `${Math.max(2, Math.min(100, fraction * 100))}%`;
  }

  // ---------- actions ----------

  async action(name, btn) {
    btn?.classList.add('busy');
    const r = await this.rpc({ t: 'action', name });
    btn?.classList.remove('busy');
    if (!r.ok) return toast(r.error || 'That didn\'t work.', 'error');
    const done = { lock: 'PC locked', sleep: 'PC is going to sleep', restart: 'PC is restarting', shutdown: 'PC is shutting down' }[name];
    if (done) toast(done);
    btn?.classList.add('done');
    setTimeout(() => btn?.classList.remove('done'), 700);
  }

  async toggleAlarm() {
    const start = !this.alarmOn;
    if (start && !(await confirmAction('Play a loud alarm on your PC at full volume? It stops by itself after 3 minutes.', 'Sound alarm', true))) return;
    const r = await this.rpc({ t: 'action', name: start ? 'alarm-start' : 'alarm-stop' });
    if (!r.ok) return toast(r.error || 'That didn\'t work.', 'error');
    this.alarmOn = start;
    this.renderAlarm();
  }

  renderAlarm() {
    const b = $('alarm-button');
    b.classList.toggle('on', this.alarmOn);
    b.querySelector('b').textContent = this.alarmOn ? 'Alarm is sounding' : 'Find my laptop';
    b.querySelector('small').textContent = this.alarmOn ? 'Tap to stop' : 'Plays a loud alarm at full volume';
  }

  // ---------- clipboard ----------

  async clipGet() {
    const r = await this.rpc({ t: 'clip-get' });
    if (r.t !== 'clip') return toast(r.error || 'Couldn\'t read the PC clipboard.', 'error');
    $('clip-text').value = r.text;
    if (!r.text) return toast('The PC clipboard is empty.');
    try {
      await navigator.clipboard.writeText(r.text);
      toast('Copied to this phone');
    } catch {
      toast('Got it. Select the text to copy it.');
    }
  }

  async clipSet() {
    let text = $('clip-text').value;
    if (!text) {
      try {
        text = await navigator.clipboard.readText();
        $('clip-text').value = text;
      } catch {
        /* no permission: ask the user to type or paste */
      }
    }
    if (!text) return toast('Type or paste some text first.', 'error');
    const r = await this.rpc({ t: 'clip-set', text });
    if (!r.ok) return toast(r.error || 'Couldn\'t set the PC clipboard.', 'error');
    toast('Copied on your PC. Press Ctrl+V there to paste.');
  }

  // ---------- apps ----------

  async refreshApps() {
    const list = $('apps-list');
    const r = await this.rpc({ t: 'apps' });
    list.innerHTML = '';
    const apps = r.apps ?? [];
    if (!apps.length) {
      list.append(el('li', 'empty', r.t === 'apps' ? 'No open apps.' : 'Couldn\'t load apps.'));
      return;
    }
    for (const a of apps) {
      const li = el('li');
      li.append(el('span', 'app-icon', (a.name || '?').slice(0, 1)));
      const main = el('span', 'li-main');
      main.append(el('span', 'li-title', a.title || a.name), el('span', 'li-sub', `${a.name} · ${formatSize(a.mem)}`));
      const close = el('button', 'chip-btn', 'Close');
      close.dataset.pid = String(a.pid);
      close.dataset.title = a.title || a.name;
      li.append(main, close);
      list.append(li);
    }
  }

  async closeApp(pid, title) {
    if (!(await confirmAction(`Close “${title}”? Unsaved work in it may be lost.`, 'Close app', true))) return;
    const r = await this.rpc({ t: 'app-close', pid });
    if (!r.ok) return toast(r.error || 'Couldn\'t close it.', 'error');
    toast('Closed');
    this.refreshApps();
  }
}
