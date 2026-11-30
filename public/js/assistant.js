// Assistant tab: chat with the PC. The PC runs the AI (Groq) and its tools;
// this page shows progress, asks for confirmation and renders the answers.

import { $, el, icon, nextRid, renderMarkdown } from './util.js';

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
      if (s) this.ask(s.textContent);
    });
    $('ai-new').addEventListener('click', () => this.newChat());
  }

  setAvailable(on) {
    this.available = on;
    $('ai-off').hidden = on;
    $('ai-chat').hidden = !on;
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

  ask(text) {
    text = text.trim();
    if (!text || this.rid) return;
    this.messages.querySelector('.ai-intro').hidden = true;
    this.messages.append(el('div', 'msg user', text));
    this.input.value = '';
    this.autosize();
    this.rid = nextRid();
    this.showTyping();
    $('ai-send').disabled = true;
    this.send({ t: 'ai', rid: this.rid, text });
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
    if (!['ai-step', 'ai-ask', 'ai-reply', 'ai-error'].includes(msg.t)) return false;
    if (msg.rid !== this.rid) return true;
    this.hideTyping();
    if (msg.t === 'ai-step') {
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
      const yes = el('button', 'btn primary', 'Allow');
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
  }
}
