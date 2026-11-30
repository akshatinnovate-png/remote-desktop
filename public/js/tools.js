// Tools tab: PowerShell terminal, one-tap macros, schedules and app limits.

import { $, el, para, dialog, toast, confirmAction } from './util.js';

const ACTIONS = ['lock', 'sleep', 'restart', 'shutdown', 'vol-up', 'vol-down', 'mute', 'play-pause', 'next', 'prev', 'alarm-start', 'alarm-stop'];
const STEP_HELP = {
  open: 'https://… , C:\\path\\file , or an app like notepad',
  action: ACTIONS.join(', '),
  keys: 'e.g. win+d or ctrl+shift+Escape',
  text: 'Text to type',
  wait: 'Seconds',
  ps: 'PowerShell command',
};
const DAYS = ['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'];

export class Tools {
  constructor({ xcall }) {
    this.xcall = xcall;
    this.ops = new Set();
    this.term = null; // terminal id
    this.macros = [];
    this.editing = null;

    $('term-open').addEventListener('click', () => this.openTerm(false));
    $('term-open-admin').addEventListener('click', () => this.openTerm(true));
    $('term-close').addEventListener('click', () => this.closeTerm());
    $('term-break').addEventListener('click', () => this.breakTerm());
    $('term-form').addEventListener('submit', (e) => {
      e.preventDefault();
      this.runCmd();
    });
    $('term-cmd').addEventListener('keydown', (e) => this.history(e));

    $('macro-new').addEventListener('click', () => this.editMacro(null));
    $('macro-add').addEventListener('click', () => this.addStep($('macro-add-kind').value, ''));
    $('macro-cancel').addEventListener('click', () => this.closeEditor());
    $('macro-save').addEventListener('click', () => this.saveMacro());
    $('macro-list').addEventListener('click', (e) => this.macroClick(e));

    $('sched-action').addEventListener('change', () => ($('sched-macro').hidden = $('sched-action').value !== 'macro'));
    $('sched-form').addEventListener('submit', (e) => {
      e.preventDefault();
      this.addSchedule();
    });
    $('sched-list').addEventListener('click', (e) => this.listDelete(e, 'sched-delete'));
    $('limit-form').addEventListener('submit', (e) => {
      e.preventDefault();
      this.addLimit();
    });
    $('limit-list').addEventListener('click', (e) => this.listDelete(e, 'limit-delete'));
    this.cmdHistory = [];
    this.histPos = 0;
  }

  setOps(ops) {
    this.ops = new Set(ops);
    const has = this.ops.has('term-start');
    $('tools-unsupported').hidden = has;
    for (const id of ['term-win', 'macro-win', 'sched-win', 'limit-win']) $(id).hidden = !has;
  }

  reset() {
    this.term = null;
    $('term-out').textContent = '';
    this.renderTerm();
  }

  onShow() {
    if (!this.ops.has('macro-list')) return;
    this.loadMacros();
    this.loadSchedules();
  }

  // ---------- terminal ----------

  renderTerm() {
    const open = !!this.term;
    $('term-form').hidden = !open;
    $('term-open').hidden = $('term-open-admin').hidden = open;
    $('term-break').hidden = !open;
    $('term-close').hidden = !open;
  }

  print(text, cls = '') {
    const out = $('term-out');
    const span = el('span', cls, text);
    out.append(span);
    // Keep the last ~200 KB.
    while (out.textContent.length > 200_000 && out.firstChild) out.firstChild.remove();
    out.scrollTop = out.scrollHeight;
  }

  async openTerm(admin) {
    if (admin && !(await confirmAction('Open PowerShell as administrator? Commands then have full control of the PC.', 'Open as admin', true))) return;
    const r = await this.xcall('term-start', { admin }, 20000);
    if (!r.ok) return toast(r.error, 'error');
    this.term = r.id;
    $('term-who').textContent = admin ? 'PowerShell · ADMIN' : 'PowerShell';
    $('term-out').textContent = '';
    this.print(`Connected to ${admin ? 'an administrator' : 'a'} PowerShell on the PC.\n`, 'sys');
    this.renderTerm();
    $('term-cmd').focus();
  }

  async runCmd() {
    const cmd = $('term-cmd').value;
    if (!cmd.trim() || !this.term) return;
    if (cmd.trim().toLowerCase() === 'cls' || cmd.trim().toLowerCase() === 'clear') {
      $('term-out').textContent = '';
      $('term-cmd').value = '';
      return;
    }
    this.cmdHistory.push(cmd);
    this.histPos = this.cmdHistory.length;
    $('term-cmd').value = '';
    this.print(`${$('term-cwd').textContent} ${cmd}\n`, 'cmd');
    const r = await this.xcall('term-in', { id: this.term, cmd });
    if (!r.ok) {
      this.print(`${r.error}\n`, 'sys');
      if (/closed/.test(r.error)) {
        this.term = null;
        this.renderTerm();
      }
    }
  }

  history(e) {
    if (e.key === 'ArrowUp' && this.histPos > 0) {
      this.histPos--;
      $('term-cmd').value = this.cmdHistory[this.histPos];
      e.preventDefault();
    } else if (e.key === 'ArrowDown') {
      this.histPos = Math.min(this.cmdHistory.length, this.histPos + 1);
      $('term-cmd').value = this.cmdHistory[this.histPos] ?? '';
      e.preventDefault();
    }
  }

  async breakTerm() {
    if (!this.term) return;
    const r = await this.xcall('term-break', { id: this.term });
    if (r.ok) {
      this.term = r.id;
      this.print('\n■ Stopped. Started a fresh PowerShell.\n', 'sys');
    }
  }

  async closeTerm() {
    if (!this.term) return;
    this.xcall('term-stop', { id: this.term });
    this.term = null;
    this.print('\nTerminal closed.\n', 'sys');
    this.renderTerm();
  }

  // Pushed by the PC: { op: 'term', id, data | done+cwd | exit }
  handleStream(m) {
    if (m.op === 'macro') {
      toast(m.error ? `Macro stopped: ${m.error}` : 'Macro finished', m.error ? 'error' : 'ok', 'MACROS.APP');
      this.loadMacros();
      return true;
    }
    if (m.op !== 'term') return false;
    if (m.id !== this.term) return true;
    if (m.data) this.print(m.data);
    if (m.done) $('term-cwd').textContent = `PS ${m.cwd}>`;
    if (m.exit) {
      this.print('\nPowerShell ended.\n', 'sys');
      this.term = null;
      this.renderTerm();
    }
    return true;
  }

  // ---------- macros ----------

  async loadMacros() {
    const r = await this.xcall('macro-list', {});
    if (!r.ok) return;
    this.macros = r.macros ?? [];
    this.presets = r.presets ?? [];
    const running = new Map((r.running ?? []).map((x) => [x.name, x.run]));
    const ul = $('macro-list');
    ul.innerHTML = '';
    if (!this.macros.length) {
      const li = el('li', 'empty', 'No macros yet. Tap + to make one, or start from an example:');
      ul.append(li);
      for (const p of this.presets) {
        const row = el('li');
        const main = el('span', 'li-main');
        main.append(el('span', 'li-title', p.name), el('span', 'li-sub', `${p.steps.length} step${p.steps.length === 1 ? '' : 's'}`));
        const add = el('button', 'chip-btn', '+ Add');
        add.dataset.preset = p.name;
        row.append(main, add);
        ul.append(row);
      }
    }
    for (const m of this.macros) {
      const li = el('li');
      const main = el('span', 'li-main');
      main.append(el('span', 'li-title', m.name), el('span', 'li-sub', m.steps.map((s) => s.kind).join(' → ')));
      const run = running.has(m.name) ? el('button', 'chip-btn', '■ Stop') : el('button', 'btn sm hot', '▶ Run');
      if (running.has(m.name)) run.dataset.cancel = running.get(m.name);
      else run.dataset.run = m.id;
      const edit = el('button', 'chip-btn', 'Edit');
      edit.dataset.edit = m.id;
      li.append(main, edit, run);
      ul.append(li);
    }
    // Schedules can run macros.
    const sel = $('sched-macro');
    sel.innerHTML = '';
    for (const m of this.macros) {
      const o = el('option', null, m.name);
      o.value = m.id;
      sel.append(o);
    }
  }

  async macroClick(e) {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.run) {
      const r = await this.xcall('macro-run', { id: b.dataset.run });
      if (!r.ok) return toast(r.error, 'error');
      toast('Running on the PC', 'ok', 'MACROS.APP');
      this.loadMacros();
    } else if (b.dataset.cancel) {
      await this.xcall('macro-cancel', { run: b.dataset.cancel });
      this.loadMacros();
    } else if (b.dataset.edit) {
      this.editMacro(this.macros.find((m) => m.id === b.dataset.edit));
    } else if (b.dataset.preset) {
      const p = this.presets.find((x) => x.name === b.dataset.preset);
      const r = await this.xcall('macro-save', { macro: p });
      if (!r.ok) return toast(r.error, 'error');
      this.loadMacros();
    } else if (b.dataset.del) {
      b.closest('li').remove();
    }
  }

  editMacro(m) {
    this.editing = m?.id ?? null;
    $('macro-editor').hidden = false;
    $('macro-name').value = m?.name ?? '';
    $('macro-steps').innerHTML = '';
    for (const s of m?.steps ?? []) this.addStep(s.kind, s.name ?? s.target ?? s.script ?? s.combo ?? s.text ?? String(s.sec ?? ''));
    if (!m) this.addStep('open', '');
    $('macro-name').focus();
  }

  addStep(kind, value) {
    const li = el('li');
    li.dataset.kind = kind;
    const input = kind === 'action' ? el('select', 'input') : el('input', 'input');
    if (kind === 'action') {
      for (const a of ACTIONS) {
        const o = el('option', null, a);
        o.value = a;
        input.append(o);
      }
      input.value = value || 'lock';
    } else {
      input.value = value;
      input.placeholder = STEP_HELP[kind];
      if (kind === 'wait') input.inputMode = 'numeric';
    }
    const del = el('button', 'chip-btn', '×');
    del.type = 'button';
    del.addEventListener('click', () => li.remove());
    li.append(el('span', 'kind', kind), input, del);
    $('macro-steps').append(li);
  }

  closeEditor() {
    $('macro-editor').hidden = true;
    this.editing = null;
  }

  async saveMacro() {
    const steps = [...$('macro-steps').children].map((li) => {
      const kind = li.dataset.kind;
      const v = li.querySelector('.input').value.trim();
      const key = { open: 'target', action: 'name', keys: 'combo', text: 'text', ps: 'script' }[kind];
      return kind === 'wait' ? { kind, sec: Number(v) || 1 } : { kind, [key]: v };
    });
    const r = await this.xcall('macro-save', { macro: { id: this.editing, name: $('macro-name').value, steps } });
    if (!r.ok) return toast(r.error, 'error');
    this.closeEditor();
    toast('Saved', 'ok', 'MACROS.APP');
    this.loadMacros();
  }

  // ---------- schedules and limits ----------

  async loadSchedules() {
    const r = await this.xcall('sched-list', {});
    if (!r.ok) return;
    const ul = $('sched-list');
    ul.innerHTML = '';
    if (!r.schedules.length) ul.append(el('li', 'empty', 'Nothing scheduled.'));
    for (const s of r.schedules) {
      const li = el('li');
      const main = el('span', 'li-main');
      const days = s.days?.length && s.days.length < 7 ? s.days.map((d) => DAYS[d]).join(' ') : 'every day';
      const what = s.action === 'macro' ? `run “${this.macros.find((m) => m.id === s.macro)?.name ?? 'macro'}”` : s.action;
      main.append(el('span', 'li-title', `${s.time} · ${what}`), el('span', 'li-sub', days));
      const del = el('button', 'chip-btn', 'Remove');
      del.dataset.id = s.id;
      li.append(main, del);
      ul.append(li);
    }
    const ll = $('limit-list');
    ll.innerHTML = '';
    if (!r.limits.length) ll.append(el('li', 'empty', 'No apps blocked.'));
    for (const l of r.limits) {
      const li = el('li');
      const main = el('span', 'li-main');
      main.append(el('span', 'li-title mono', l.app), el('span', 'li-sub', l.from ? `blocked ${l.from}–${l.to}` : 'blocked all day'));
      const del = el('button', 'chip-btn', 'Allow');
      del.dataset.id = l.id;
      li.append(main, del);
      ll.append(li);
    }
  }

  async addSchedule() {
    const days = [...$('sched-days').querySelectorAll('input:checked')].map((i) => Number(i.value));
    if (!days.length) return toast('Pick at least one day.', 'error');
    const action = $('sched-action').value;
    if (action === 'shutdown' || action === 'restart') {
      const ok = await dialog({ title: 'Schedule this?', body: para(`The PC will ${action === 'shutdown' ? 'shut down' : 'restart'} at ${$('sched-time').value} on the chosen days, even if someone is using it.`), ok: 'Schedule', icon: 'power' });
      if (!ok) return;
    }
    const r = await this.xcall('sched-save', { schedule: { time: $('sched-time').value, days, action, macro: action === 'macro' ? $('sched-macro').value : null } });
    if (!r.ok) return toast(r.error, 'error');
    toast('Scheduled', 'ok', 'SCHEDULE.CAL');
    this.loadSchedules();
  }

  async addLimit() {
    const r = await this.xcall('limit-save', { limit: { app: $('limit-app').value, from: $('limit-from').value, to: $('limit-to').value } });
    if (!r.ok) return toast(r.error, 'error');
    $('limit-app').value = '';
    toast(`${r.limit.app} will be closed when it opens`, 'ok', 'LIMITS.CFG');
    this.loadSchedules();
  }

  async listDelete(e, op) {
    const b = e.target.closest('button[data-id]');
    if (!b) return;
    const r = await this.xcall(op, { id: b.dataset.id });
    if (!r.ok) return toast(r.error, 'error');
    this.loadSchedules();
  }
}
