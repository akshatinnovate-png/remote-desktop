// Game mode: real H.264 video from the PC (decoded with WebCodecs) instead of pictures,
// plus an on-screen game pad whose buttons hold keys down on the PC.

import { MEDIA } from './protocol.js';

export const gameModeSupported = () => typeof window.VideoDecoder === 'function';

export class GameMode {
  constructor({ draw, xcall, send, onState }) {
    this.draw = draw; // (videoFrame, w, h) => void
    this.xcall = xcall;
    this.send = send;
    this.onState = onState; // (on, info) => void
    this.decoder = null;
    this.on = false;
    this.waitingKey = true;
    this.lastAck = 0;
    this.frames = 0;
    this.bytes = 0;
    this.w = 0;
    this.h = 0;
  }

  async start({ screen, maxW, fps = 30, kbps = 4000 }) {
    if (!gameModeSupported()) throw new Error('This browser can\'t play game mode. Update Chrome, or use picture mode.');
    this.stop(false);
    const r = await this.xcall('video-start', { screen, maxW, fps, kbps }, 20000);
    if (!r.ok) throw new Error(r.error);
    this.w = r.w;
    this.h = r.h;
    this.decoder = new VideoDecoder({
      output: (frame) => {
        try {
          this.draw(frame, this.w, this.h);
        } finally {
          frame.close();
        }
        this.frames++;
      },
      error: (e) => {
        console.warn('decoder', e);
        this.waitingKey = true;
        this.xcall('video-key', {});
      },
    });
    // No description: the stream is Annex B with SPS/PPS before every key frame.
    this.decoder.configure({ codec: r.codec || 'avc1.42E01F', optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
    this.on = true;
    this.waitingKey = true;
    this.onState(true, r);
    return r;
  }

  // A video access unit from the PC.
  handle(m) {
    if (!this.on || m.channel !== MEDIA.VIDEO || !this.decoder) return;
    const key = (m.flags & MEDIA.KEY) !== 0;
    if (this.waitingKey && !key) {
      this.ack(m.seq);
      return;
    }
    this.waitingKey = false;
    this.bytes += m.data.length;
    try {
      if (this.decoder.decodeQueueSize > 6) {
        // The phone can't keep up: skip to the next key frame.
        this.waitingKey = true;
        this.xcall('video-key', {});
      } else {
        this.decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: m.seq * 1000, data: m.data }));
      }
    } catch (e) {
      console.warn(e);
      this.waitingKey = true;
    }
    this.ack(m.seq);
  }

  ack(seq) {
    // Tell the PC how far we've got (it skips frames when we fall behind).
    if (seq - this.lastAck >= 2 || seq < this.lastAck) {
      this.lastAck = seq;
      this.send({ t: 'vack', seq });
    }
  }

  stop(tell = true) {
    if (this.on && tell) this.xcall('video-stop', {});
    this.on = false;
    try {
      this.decoder?.close();
    } catch {
      /* already closed */
    }
    this.decoder = null;
    this.onState(false, null);
  }
}

// On-screen game pad: each button holds its key down on the PC while pressed.
export class GamePad {
  constructor({ root, xcall }) {
    this.root = root;
    this.xcall = xcall;
    this.held = new Set();
    root.querySelectorAll('[data-padkey]').forEach((b) => {
      const key = b.dataset.padkey;
      const down = (e) => {
        e.preventDefault();
        b.setPointerCapture?.(e.pointerId);
        b.classList.add('down-now');
        if (!this.held.has(key)) {
          this.held.add(key);
          this.xcall('keyx', { key, down: true });
          navigator.vibrate?.(8);
        }
      };
      const up = (e) => {
        e.preventDefault();
        b.classList.remove('down-now');
        if (this.held.delete(key)) this.xcall('keyx', { key, down: false });
      };
      b.addEventListener('pointerdown', down);
      b.addEventListener('pointerup', up);
      b.addEventListener('pointercancel', up);
      b.addEventListener('contextmenu', (e) => e.preventDefault());
    });
  }

  get visible() {
    return !this.root.hidden;
  }

  toggle(show = this.root.hidden) {
    this.root.hidden = !show;
    if (!show) this.releaseAll();
  }

  releaseAll() {
    if (this.held.size) this.xcall('keyx', { key: '*release' });
    this.held.clear();
    this.root.querySelectorAll('.down-now').forEach((b) => b.classList.remove('down-now'));
  }
}
