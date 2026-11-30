// Assistant tab: chat with the PC. The PC runs the AI (Groq) and its tools;
// this page shows progress, asks for confirmation and renders the answers.

import { $, el, icon, nextRid, renderMarkdown, toast } from './util.js';

const MAX_RECORD_MS = 30_000;

export class Assistant {
  constructor({ send }) {
    this.send = send;
    this.rid = null;
    this.available = false;
    this.messages = $('ai-messages');
    this.input = $('ai-input');

    $('ai-form').addEventListener('submit', (e) => {
      e.preventDefault();
      this.ask(this.input.value);
    });
    this.input.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
        e.preventDefault();
        this.ask(this.input.value);
      }
    });
    this.input.addEventListener('input', () => this.autosize());
    this.messages.addEventListener('click', (e) => {
      const s = e.target.closest('.suggestion');
      if (!s) return;
      if (s.dataset.agent && this.features.includes('ai-agent')) this.setMode('agent');
      this.ask(s.textContent);
    });
    $('ai-new').addEventListener('click', () => this.newChat());
    $('ai-stop').addEventListener('click', () => this.send({ t: 'ai-stop' }));
    $('ai-mode').addEventListener('click', (e) => {
      const b = e.target.closest('button[data-mode]');
      if (b) this.setMode(b.dataset.mode);
    });
    // Hold the mic to talk; let go to send.
    const mic = $('ai-mic');
    mic.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      this.startRecording();
    });
    for (const ev of ['pointerup', 'pointerleave', 'pointercancel']) mic.addEventListener(ev, () => this.stopRecording());
    mic.addEventListener('contextmenu', (e) => e.preventDefault());
    this.mode = 'chat';
    this.features = [];
  }

  setAvailable(on, features = []) {
    this.available = on;
    this.features = features;
    $('ai-off').hidden = on;
    $('ai-chat').hidden = !on;
    $('ai-mode').hidden = !features.includes('ai-agent');
    $('ai-mode-note').hidden = !features.includes('ai-agent');
    $('ai-mic').hidden = !features.includes('ai-voice') || !navigator.mediaDevices?.getUserMedia || typeof MediaRecorder !== 'function';
  }

  setMode(mode) {
    this.mode = mode;
    $('ai-mode').querySelectorAll('button').forEach((b) => {
      const on = b.dataset.mode === mode;
      b.classList.toggle('on', on);
      b.setAttribute('aria-pressed', String(on));
    });
    $('ai-mode-note').textContent = mode === 'agent' ? 'Opens apps, clicks and types on the PC' : 'Answers and quick jobs';
    this.input.placeholder = mode === 'agent' ? 'Tell the PC what to do…' : 'Ask your PC…';
  }

  // ---------- voice ----------

  async startRecording() {
    if (this.rid || this.recorder) return;
    try {
      this.stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    } catch {
      return toast('Allow the microphone to talk to your PC.', 'error');
    }
    const mime = ['audio/webm;codecs=opus', 'audio/webm', 'audio/ogg;codecs=opus', 'audio/mp4'].find((m) => MediaRecorder.isTypeSupported?.(m)) ?? '';
    const chunks = [];
    const rec = new MediaRecorder(this.stream, mime ? { mimeType: mime } : undefined);
    this.recorder = rec;
    rec.ondataavailable = (e) => e.data.size && chunks.push(e.data);
    rec.onstop = async () => {
      this.stream?.getTracks().forEach((t) => t.stop());
      this.stream = null;
      this.recorder = null;
      $('ai-mic').classList.remove('rec');
      const blob = new Blob(chunks, { type: rec.mimeType || mime || 'audio/webm' });
      if (Date.now() - this.recStart < 600 || blob.size < 1000) return toast('Hold the button while you talk.', 'error');
      const buf = new Uint8Array(await blob.arrayBuffer());
      let bin = '';
      for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode(...buf.subarray(i, i + 0x8000));
      this.ask('', { audio: btoa(bin), mime: blob.type });
    };
    this.recStart = Date.now();
    rec.start();
    $('ai-mic').classList.add('rec');
    navigator.vibrate?.(15);
    this.recTimer = setTimeout(() => this.stopRecording(), MAX_RECORD_MS);
  }

  stopRecording() {
    clearTimeout(this.recTimer);
    if (this.recorder?.state === 'recording') this.recorder.stop();
  }

  reset() {
    this.rid = null;
    this.messages.querySelectorAll('.msg, .step, .ask, .typing').forEach((n) => n.remove());
    this.messages.querySelector('.ai-intro').hidden = false;
    this.input.value = '';
  }

  newChat() {
    this.send({ t: 'ai-reset' });
    this.reset();
  }

  autosize() {
    this.input.style.height = 'auto';
    this.input.style.height = `${Math.min(120, this.input.scrollHeight)}px`;
  }

  scroll() {
    requestAnimationFrame(() => window.scrollTo({ top: document.body.scrollHeight, behavior: 'smooth' }));
  }

  ask(text, voice = null) {
    text = text.trim();
    if ((!text && !voice) || this.rid) return;
    this.messages.querySelector('.ai-intro').hidden = true;
    if (text) this.messages.append(el('div', 'msg user', text));
    this.input.value = '';
    this.autosize();
    this.rid = nextRid();
    this.showTyping();
    $('ai-send').disabled = true;
    $('ai-stop').hidden = false;
    const agent = this.mode === 'agent';
    if (voice) this.send({ t: 'ai-voice', rid: this.rid, audio: voice.audio, mime: voice.mime, agent });
    else this.send({ t: 'ai', rid: this.rid, text, agent });
    this.scroll();
  }

  showTyping() {
    this.hideTyping();
    const t = el('div', 'typing');
    t.append(el('span'), el('span'), el('span'));
    this.typing = t;
    this.messages.append(t);
  }

  hideTyping() {
    this.typing?.remove();
    this.typing = null;
  }

  finishSteps() {
    this.messages.querySelectorAll('.step.running').forEach((s) => {
      s.classList.remove('running');
      s.querySelector('.spinner')?.replaceWith(icon('check'));
    });
  }

  handleMessage(msg) {
    if (!['ai-step', 'ai-ask', 'ai-reply', 'ai-error', 'ai-heard'].includes(msg.t)) return false;
    if (msg.rid !== this.rid) return true;
    this.hideTyping();
    if (msg.t === 'ai-heard') {
      this.finishSteps();
      this.messages.append(el('div', 'msg heard', msg.text));
      this.showTyping();
    } else if (msg.t === 'ai-step') {
      this.finishSteps();
      const s = el('div', 'step running');
      s.append(el('span', 'spinner sm'), el('span', null, msg.label));
      this.messages.append(s);
      this.showTyping();
    } else if (msg.t === 'ai-ask') {
      this.finishSteps();
      const card = el('div', 'ask');
      const p = el('p');
      p.append(icon('warn'), el('span', null, msg.text));
      const row = el('div', 'row');
      const no = el('button', 'btn', 'Don\'t');
      const yes = el('button', 'btn hot', 'Allow');
      const answer = (ok) => {
        this.send({ t: 'ai-confirm', cid: msg.cid, ok });
        row.replaceWith(el('p', 'muted', ok ? 'Allowed' : 'Declined'));
        this.showTyping();
        this.scroll();
      };
      no.onclick = () => answer(false);
      yes.onclick = () => answer(true);
      row.append(no, yes);
      card.append(p, row);
      this.messages.append(card);
    } else {
      this.finishSteps();
      const bubble = el('div', msg.t === 'ai-reply' ? 'msg bot' : 'msg error');
      if (msg.t === 'ai-reply') bubble.append(renderMarkdown(msg.text));
      else bubble.textContent = msg.error;
      this.messages.append(bubble);
      this.rid = null;
      $('ai-send').disabled = false;
      $('ai-stop').hidden = true;
    }
    this.scroll();
    return true;
  }

  // Connection lost mid-answer.
  abort() {
    if (!this.rid) return;
    this.hideTyping();
    this.finishSteps();
    this.messages.append(el('div', 'msg error', 'The connection dropped before the PC answered.'));
    this.rid = null;
    $('ai-send').disabled = false;
    $('ai-stop').hidden = true;
  }
}
