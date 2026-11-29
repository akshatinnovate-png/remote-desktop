// Phone keyboard -> PC keystrokes.
//
// Mobile keyboards (autocorrect, swipe typing, predictive text) rarely send
// clean key events, so instead we mirror a hidden textarea: whenever its text
// changes we send backspaces for removed characters and the new text.

export class KeyboardBridge {
  constructor({ textarea, keysPanel, send }) {
    this.ta = textarea;
    this.send = send;
    this.sent = '';
    this.mods = new Set();
    this.modButtons = [...keysPanel.querySelectorAll('[data-mod]')];

    textarea.addEventListener('input', () => this.sync());
    textarea.addEventListener('keydown', (e) => this.keydown(e));
    textarea.addEventListener('blur', () => this.resetBuffer());

    keysPanel.addEventListener('click', (e) => {
      const btn = e.target.closest('button');
      if (!btn) return;
      if (btn.dataset.mod) this.toggleMod(btn.dataset.mod);
      else if (btn.dataset.key) this.press(btn.dataset.key);
      else if (btn.dataset.combo) this.combo(btn.dataset.combo);
    });
    // Keep the phone keyboard open while tapping special keys.
    keysPanel.addEventListener('pointerdown', (e) => {
      if (document.activeElement === textarea) e.preventDefault();
    });
  }

  get open() {
    return document.activeElement === this.ta;
  }

  show() {
    this.resetBuffer();
    this.ta.focus({ preventScroll: true });
  }

  hide() {
    this.ta.blur();
  }

  resetBuffer() {
    this.ta.value = '';
    this.sent = '';
  }

  sync() {
    const now = this.ta.value;
    const before = this.sent;
    let p = 0;
    while (p < now.length && p < before.length && now[p] === before[p]) p++;
    const removed = before.length - p;
    const added = now.slice(p);
    for (let i = 0; i < removed; i++) this.send({ t: 'key', key: 'Backspace', mods: [] });
    if (added) this.typeText(added);
    this.sent = now;
    if (now.length > 200 || now.includes('\n')) this.resetBuffer();
  }

  typeText(text) {
    // Modifiers (from the Keys panel) apply to the next character, e.g. Ctrl then "c".
    if (this.mods.size) {
      const [first, ...rest] = [...text];
      this.press(first === '\n' ? 'Enter' : first);
      text = rest.join('');
      if (!text) return;
    }
    const parts = text.split('\n');
    parts.forEach((part, i) => {
      if (part) this.send({ t: 'text', s: part });
      if (i < parts.length - 1) this.send({ t: 'key', key: 'Enter', mods: [] });
    });
  }

  keydown(e) {
    // Keys that never change the textarea text.
    const special = ['Enter', 'Tab', 'Escape', 'ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Delete', 'Home', 'End', 'PageUp', 'PageDown'];
    if (special.includes(e.key) || /^F\d{1,2}$/.test(e.key)) {
      e.preventDefault();
      this.press(e.key);
    } else if (e.key === 'Backspace' && this.ta.value === '') {
      e.preventDefault(); // nothing to delete locally, so the input event never fires
      this.press('Backspace');
    } else if ((e.ctrlKey || e.metaKey || e.altKey) && e.key.length === 1) {
      // Hardware keyboard shortcuts (e.g. a Bluetooth keyboard on a tablet).
      e.preventDefault();
      const mods = [e.ctrlKey && 'ctrl', e.altKey && 'alt', e.shiftKey && 'shift', e.metaKey && 'win'].filter(Boolean);
      this.send({ t: 'key', key: e.key.toLowerCase(), mods });
    }
  }

  toggleMod(mod) {
    if (this.mods.has(mod)) this.mods.delete(mod);
    else this.mods.add(mod);
    this.renderMods();
  }

  renderMods() {
    for (const b of this.modButtons) b.classList.toggle('on', this.mods.has(b.dataset.mod));
  }

  press(key) {
    const mods = [...this.mods];
    this.mods.clear();
    this.renderMods();
    this.send({ t: 'key', key: key.length === 1 && mods.length ? key.toLowerCase() : key, mods });
  }

  combo(spec) {
    const parts = spec.split('+');
    const key = parts.pop();
    this.send({ t: 'key', key, mods: parts });
  }
}
