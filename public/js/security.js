// Security tab: phone alerts (Web Push) and time-limited guest links.

import { $, el, para, dialog, toast, formatDuration, confirmAction, native } from './util.js';

function b64urlToBytes(s) {
  const b = atob(s.replaceAll('-', '+').replaceAll('_', '/') + '='.repeat((4 - (s.length % 4)) % 4));
  return Uint8Array.from(b, (c) => c.charCodeAt(0));
}

export class Security {
  constructor({ rpc }) {
    this.rpc = rpc;
    this.pc = null; // { code, fingerprint }
    $('alerts-toggle').addEventListener('click', () => this.toggleAlerts());
    $('guest-form').addEventListener('submit', (e) => {
      e.preventDefault();
      this.createGuest();
    });
    $('guest-list').addEventListener('click', (e) => {
      const btn = e.target.closest('button[data-revoke]');
      if (btn) this.revoke(btn.dataset.revoke, btn.dataset.label);
    });
  }

  setPc({ code, fingerprint, features, alerts }) {
    this.pc = { code, fingerprint };
    const supported = features.includes('guests');
    $('security-unsupported').hidden = supported;
    $('security-content').hidden = !supported;
    $('info-code').textContent = code.replace(/(\d{3})(\d{3})(\d{3})/, '$1 $2 $3');
    $('info-fp').textContent = fingerprint;
    this.setSwitch(!!alerts);
    $('alerts-note').textContent = '';
  }

  onShow() {
    this.loadGuests();
  }

  setSwitch(on) {
    $('alerts-toggle').setAttribute('aria-checked', String(on));
  }

  // ---------- alerts ----------

  async toggleAlerts() {
    const on = $('alerts-toggle').getAttribute('aria-checked') === 'true';
    const note = $('alerts-note');
    if (native) {
      // In the Android app, alerts come through the app itself once the phone is paired.
      note.textContent = native.isPaired?.()
        ? 'This app already gets alerts from your PC directly. Turn them off in the app\'s Settings tab.'
        : 'Pair this phone with your PC first: open the Remote Desktop app on the PC → Find my phone → Pair, and type the code from the Find tab.';
      return;
    }
    if (on) {
      const r = await this.rpc({ t: 'alerts', sub: null });
      if (r.ok) {
        this.setSwitch(false);
        note.textContent = 'Alerts are off for this phone.';
      }
      return;
    }
    if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window)) {
      note.textContent = 'This browser can\'t show notifications. On iPhone, add this page to your Home Screen first.';
      return;
    }
    try {
      const permission = await Notification.requestPermission();
      if (permission !== 'granted') {
        note.textContent = 'Notifications are blocked for this site. Allow them in your browser settings.';
        return;
      }
      const reg = await navigator.serviceWorker.register('/sw.js');
      await navigator.serviceWorker.ready;
      const { key } = await (await fetch('/api/push-key')).json();
      let sub = await reg.pushManager.getSubscription();
      const current = sub?.options?.applicationServerKey;
      if (sub && current && btoa(String.fromCharCode(...new Uint8Array(current))) !== btoa(String.fromCharCode(...b64urlToBytes(key)))) {
        await sub.unsubscribe(); // the server's keys changed
        sub = null;
      }
      sub ??= await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: b64urlToBytes(key) });
      const r = await this.rpc({ t: 'alerts', sub: sub.toJSON() });
      if (!r.ok) throw new Error(r.error || 'The PC refused.');
      this.setSwitch(true);
      note.textContent = 'You\'ll get a notification when someone connects or types a wrong password.';
    } catch (err) {
      note.textContent = `Couldn't turn on alerts: ${err.message}`;
    }
  }

  // ---------- guest links ----------

  async createGuest() {
    const label = $('guest-label').value.trim() || 'Guest';
    const hours = Number($('guest-hours').value);
    const perm = $('guest-perm').value;
    const g = await this.rpc({ t: 'guest-create', label, hours, perm });
    if (g.t !== 'guest') return toast(g.error || 'Couldn\'t create a link.', 'error');
    $('guest-label').value = '';
    const fp = this.pc.fingerprint.replaceAll(' ', '').slice(0, 8);
    const link = `${location.origin}/#g=${this.pc.code}.${g.id}.${g.secret}.${fp}`;
    const input = el('input');
    input.value = link;
    input.readOnly = true;
    const box = el('div', 'share-box');
    box.append(input);
    const share = await dialog({
      title: 'Link ready',
      icon: 'link',
      body: [
        para(`${label} can ${perm === 'control' ? 'see and control' : 'see'} your PC for ${formatDuration(hours * 3600)}. Anyone with this link has that access, so only send it to them.`),
        box,
      ],
      ok: navigator.share ? 'Share' : 'Copy',
      cancel: 'Done',
    });
    if (share) {
      try {
        if (navigator.share) await navigator.share({ title: 'Remote Desktop access', text: `Access to my PC (${perm === 'control' ? 'view and control' : 'view only'})`, url: link });
        else {
          await navigator.clipboard.writeText(link);
          toast('Link copied');
        }
      } catch {
        /* share sheet dismissed */
      }
    }
    this.loadGuests();
  }

  async loadGuests() {
    if ($('guest-list').hidden) return;
    const r = await this.rpc({ t: 'guest-list' });
    const list = $('guest-list');
    list.innerHTML = '';
    for (const g of r.guests ?? []) {
      const li = el('li');
      const main = el('span', 'li-main');
      main.append(el('span', 'li-title', g.label), el('span', 'li-sub', `Expires in ${formatDuration((g.expires - Date.now()) / 1000)}`));
      const badge = el('span', `guest-badge ${g.perm}`, g.perm === 'control' ? 'Control' : 'View');
      const revoke = el('button', 'chip-btn', 'Turn off');
      revoke.dataset.revoke = g.id;
      revoke.dataset.label = g.label;
      li.append(main, badge, revoke);
      list.append(li);
    }
  }

  async revoke(id, label) {
    if (!(await confirmAction(`Turn off ${label}'s link? They'll be disconnected right away.`, 'Turn off', true))) return;
    const r = await this.rpc({ t: 'guest-revoke', id });
    if (!r.ok) toast(r.error || 'Couldn\'t turn it off.', 'error');
    else toast('Link turned off');
    this.loadGuests();
  }
}
