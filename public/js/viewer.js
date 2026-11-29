// Draws the PC screen and turns touch gestures into mouse actions.
//
//   tap                      -> left click (a quick second tap reuses the first
//                               tap's position so Windows sees a double-click)
//   press and hold, release  -> right click
//   press and hold, move     -> drag with the left button held
//   one finger drag          -> pan the view (when zoomed in)
//   pinch                    -> zoom
//   two finger drag          -> scroll wheel

const HOLD_MS = 450;
const MOVE_SLOP = 10; // CSS px before a touch counts as movement
const DOUBLE_TAP_MS = 350;
const DOUBLE_TAP_SLOP = 30;
const PINCH_THRESHOLD = 0.08;
const SCROLL_THRESHOLD = 12;

export class Viewer {
  constructor({ stage, canvas, onMouse, onWheel, onFirstFrame }) {
    this.stage = stage;
    this.canvas = canvas;
    this.ctx = canvas.getContext('2d', { alpha: false });
    this.onMouse = onMouse;
    this.onWheel = onWheel;
    this.onFirstFrame = onFirstFrame;
    this.view = { scale: 1, tx: 0, ty: 0 };
    this.fitScale = 1;
    this.pointers = new Map();
    this.mode = null;
    this.lastTap = null;
    this.hasFrame = false;
    this.pendingMove = null;

    stage.addEventListener('pointerdown', (e) => this.down(e));
    stage.addEventListener('pointermove', (e) => this.move(e));
    stage.addEventListener('pointerup', (e) => this.up(e, false));
    stage.addEventListener('pointercancel', (e) => this.up(e, true));
    stage.addEventListener('contextmenu', (e) => e.preventDefault());
    // Desktop browsers: mouse wheel scrolls the PC, ctrl+wheel zooms.
    stage.addEventListener(
      'wheel',
      (e) => {
        e.preventDefault();
        if (e.ctrlKey) this.zoomAt(e.clientX, e.clientY, this.view.scale * Math.exp(-e.deltaY / 200));
        else this.onWheel(e.deltaX, e.deltaY);
      },
      { passive: false },
    );
    document.addEventListener('gesturestart', (e) => e.preventDefault()); // iOS page zoom
    this.resizeObserver = new ResizeObserver(() => this.relayout());
    this.resizeObserver.observe(stage);
  }

  destroy() {
    this.resizeObserver.disconnect();
    clearTimeout(this.holdTimer);
  }

  reset() {
    this.hasFrame = false;
    this.canvas.width = 0;
    this.canvas.height = 0;
  }

  // ----- drawing -----

  async drawFrame(frame) {
    const { streamW, streamH, rects } = frame;
    let resized = false;
    if (this.canvas.width !== streamW || this.canvas.height !== streamH) {
      this.canvas.width = streamW;
      this.canvas.height = streamH;
      this.canvas.style.width = `${streamW}px`;
      this.canvas.style.height = `${streamH}px`;
      resized = true;
    }
    // Decode every changed rectangle first, then draw them together (no half-updated screen).
    const bitmaps = await Promise.all(rects.map((r) => createImageBitmap(new Blob([r.jpeg], { type: 'image/jpeg' }))));
    bitmaps.forEach((bmp, i) => {
      const r = rects[i];
      this.ctx.drawImage(bmp, r.x, r.y, r.w, r.h);
      bmp.close?.();
    });
    if (resized) this.fit();
    if (!this.hasFrame) {
      this.hasFrame = true;
      this.onFirstFrame?.();
    }
  }

  // ----- view transform -----

  stageSize() {
    return { w: this.stage.clientWidth, h: this.stage.clientHeight };
  }

  fit() {
    const { w, h } = this.stageSize();
    if (!this.canvas.width || !w || !h) return;
    this.fitScale = Math.min(w / this.canvas.width, h / this.canvas.height);
    this.view.scale = this.fitScale;
    this.clampAndApply();
  }

  relayout() {
    if (!this.canvas.width) return;
    const wasFit = Math.abs(this.view.scale - this.fitScale) < 1e-3;
    const { w, h } = this.stageSize();
    this.fitScale = Math.min(w / this.canvas.width, h / this.canvas.height);
    if (wasFit) this.view.scale = this.fitScale;
    this.clampAndApply();
  }

  maxScale() {
    return Math.max(this.fitScale * 6, 3);
  }

  clampAndApply() {
    const { w, h } = this.stageSize();
    const v = this.view;
    v.scale = Math.min(this.maxScale(), Math.max(this.fitScale, v.scale));
    const cw = this.canvas.width * v.scale;
    const ch = this.canvas.height * v.scale;
    v.tx = cw <= w ? (w - cw) / 2 : Math.min(0, Math.max(w - cw, v.tx));
    v.ty = ch <= h ? (h - ch) / 2 : Math.min(0, Math.max(h - ch, v.ty));
    this.canvas.style.transform = `translate(${v.tx}px, ${v.ty}px) scale(${v.scale})`;
  }

  zoomAt(clientX, clientY, newScale) {
    const r = this.stage.getBoundingClientRect();
    const px = clientX - r.left;
    const py = clientY - r.top;
    const cx = (px - this.view.tx) / this.view.scale;
    const cy = (py - this.view.ty) / this.view.scale;
    this.view.scale = Math.min(this.maxScale(), Math.max(this.fitScale, newScale));
    this.view.tx = px - cx * this.view.scale;
    this.view.ty = py - cy * this.view.scale;
    this.clampAndApply();
  }

  // Client coordinates -> position on the PC screen, 0..1 in each direction.
  toRemote(clientX, clientY) {
    const r = this.stage.getBoundingClientRect();
    const x = (clientX - r.left - this.view.tx) / this.view.scale / this.canvas.width;
    const y = (clientY - r.top - this.view.ty) / this.view.scale / this.canvas.height;
    return { x: Math.min(1, Math.max(0, x)), y: Math.min(1, Math.max(0, y)) };
  }

  // ----- gestures -----

  down(e) {
    if (!this.hasFrame) return;
    e.preventDefault();
    this.stage.setPointerCapture?.(e.pointerId);
    this.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

    // A real mouse (desktop browser) maps straight to mouse buttons.
    if (e.pointerType === 'mouse') {
      this.mode = 'mouse';
      const p = this.toRemote(e.clientX, e.clientY);
      this.onMouse('down', p.x, p.y, e.button === 2 ? 2 : e.button === 1 ? 1 : 0);
      return;
    }

    if (this.pointers.size === 1) {
      this.mode = 'pending';
      this.start = { x: e.clientX, y: e.clientY, t: performance.now() };
      clearTimeout(this.holdTimer);
      this.holdTimer = setTimeout(() => {
        if (this.mode !== 'pending') return;
        this.mode = 'hold';
        navigator.vibrate?.(15);
        const p = this.toRemote(this.start.x, this.start.y);
        this.onMouse('move', p.x, p.y);
      }, HOLD_MS);
    } else if (this.pointers.size === 2) {
      clearTimeout(this.holdTimer);
      if (this.mode === 'drag') this.releaseDrag();
      const [a, b] = [...this.pointers.values()];
      this.two = {
        d0: Math.hypot(a.x - b.x, a.y - b.y) || 1,
        mid0: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 },
        lastMid: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 },
        scale0: this.view.scale,
        tx0: this.view.tx,
        ty0: this.view.ty,
      };
      this.mode = 'two-pending';
    } else {
      this.mode = 'ignore';
    }
  }

  move(e) {
    const ptr = this.pointers.get(e.pointerId);
    if (this.mode === 'mouse' || (e.pointerType === 'mouse' && !ptr)) {
      if (!this.hasFrame) return;
      const p = this.toRemote(e.clientX, e.clientY);
      this.queueMove(p);
      return;
    }
    if (!ptr) return;
    ptr.x = e.clientX;
    ptr.y = e.clientY;

    if (this.pointers.size === 1) {
      const dist = Math.hypot(e.clientX - this.start.x, e.clientY - this.start.y);
      if (this.mode === 'pending' && dist > MOVE_SLOP) {
        clearTimeout(this.holdTimer);
        this.mode = 'pan';
        this.panStart = { x: e.clientX, y: e.clientY, tx: this.view.tx, ty: this.view.ty };
      }
      if (this.mode === 'pan') {
        this.view.tx = this.panStart.tx + (e.clientX - this.panStart.x);
        this.view.ty = this.panStart.ty + (e.clientY - this.panStart.y);
        this.clampAndApply();
      } else if (this.mode === 'hold' && dist > MOVE_SLOP) {
        this.mode = 'drag';
        const p = this.toRemote(this.start.x, this.start.y);
        this.onMouse('down', p.x, p.y, 0);
      }
      if (this.mode === 'drag') this.queueMove(this.toRemote(e.clientX, e.clientY));
      return;
    }

    if (this.pointers.size === 2 && this.two) {
      const [a, b] = [...this.pointers.values()];
      const d = Math.hypot(a.x - b.x, a.y - b.y);
      const mid = { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
      const t = this.two;
      if (this.mode === 'two-pending') {
        if (Math.abs(d / t.d0 - 1) > PINCH_THRESHOLD) this.mode = 'pinch';
        else if (Math.hypot(mid.x - t.mid0.x, mid.y - t.mid0.y) > SCROLL_THRESHOLD) {
          this.mode = 'scroll';
          t.lastMid = mid;
        }
      }
      if (this.mode === 'pinch') {
        const r = this.stage.getBoundingClientRect();
        const scale = Math.min(this.maxScale(), Math.max(this.fitScale, t.scale0 * (d / t.d0)));
        const cx = (t.mid0.x - r.left - t.tx0) / t.scale0;
        const cy = (t.mid0.y - r.top - t.ty0) / t.scale0;
        this.view.scale = scale;
        this.view.tx = mid.x - r.left - cx * scale;
        this.view.ty = mid.y - r.top - cy * scale;
        this.clampAndApply();
      } else if (this.mode === 'scroll') {
        // Natural scrolling: fingers up -> content moves up -> scroll down.
        const dx = -(mid.x - t.lastMid.x);
        const dy = -(mid.y - t.lastMid.y);
        t.lastMid = mid;
        if (dx || dy) this.onWheel(dx * 2, dy * 2);
      }
    }
  }

  up(e, cancelled) {
    if (!this.pointers.has(e.pointerId)) return;
    this.pointers.delete(e.pointerId);
    clearTimeout(this.holdTimer);

    if (this.mode === 'mouse') {
      const p = this.toRemote(e.clientX, e.clientY);
      this.onMouse('up', p.x, p.y, e.button === 2 ? 2 : e.button === 1 ? 1 : 0);
      this.mode = null;
      return;
    }

    if (!cancelled) {
      if (this.mode === 'pending') this.tap(this.start.x, this.start.y);
      else if (this.mode === 'hold') this.click(this.toRemote(this.start.x, this.start.y), 2);
    }
    if (this.mode === 'drag') this.releaseDrag(e);

    if (this.pointers.size === 0) {
      this.mode = null;
      this.two = null;
    } else if (this.mode !== 'ignore') {
      this.mode = 'ignore'; // wait for all fingers to lift
    }
  }

  tap(clientX, clientY) {
    const now = performance.now();
    let pos = { x: clientX, y: clientY };
    if (this.lastTap && now - this.lastTap.t < DOUBLE_TAP_MS && Math.hypot(clientX - this.lastTap.x, clientY - this.lastTap.y) < DOUBLE_TAP_SLOP) {
      pos = { x: this.lastTap.x, y: this.lastTap.y };
      this.lastTap = null;
    } else {
      this.lastTap = { ...pos, t: now };
    }
    this.click(this.toRemote(pos.x, pos.y), 0);
  }

  click(p, button) {
    this.onMouse('move', p.x, p.y);
    this.onMouse('down', p.x, p.y, button);
    this.onMouse('up', p.x, p.y, button);
  }

  releaseDrag(e) {
    this.flushMove();
    const ptr = e ? { x: e.clientX, y: e.clientY } : [...this.pointers.values()][0] ?? this.start;
    const p = this.toRemote(ptr.x, ptr.y);
    this.onMouse('up', p.x, p.y, 0);
    this.mode = 'ignore';
  }

  // Sends at most one move per animation frame.
  queueMove(p) {
    const first = !this.pendingMove;
    this.pendingMove = p;
    if (first) requestAnimationFrame(() => this.flushMove());
  }

  flushMove() {
    if (!this.pendingMove) return;
    const p = this.pendingMove;
    this.pendingMove = null;
    this.onMouse('move', p.x, p.y);
  }
}
