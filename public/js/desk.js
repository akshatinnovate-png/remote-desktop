// The desktop background: a pink field with halftone "planets" on a 7px dot grid and a
// few pixel stars (the design system's Desktop, drawn the same way every time).

export function drawDesk(canvas) {
  const css = getComputedStyle(document.documentElement);
  const PINK = css.getPropertyValue('--pink').trim() || '#f3879f';
  const DOT = css.getPropertyValue('--desk-planet').trim() || '#2a2024';
  const draw = () => {
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const W = canvas.clientWidth;
    const H = canvas.clientHeight;
    if (!W || !H) return;
    canvas.width = W * dpr;
    canvas.height = H * dpr;
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.fillStyle = PINK;
    ctx.fillRect(0, 0, W, H);
    let seed = 7;
    const rnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
    const M = Math.max(W, H);
    const blobs = [
      { x: W * 0.9, y: H * 0.95, r: M * 0.42 },
      { x: W * 0.06, y: H * 1.1, r: M * 0.3 },
      { x: W * 0.5, y: -H * 0.25, r: M * 0.22 },
    ];
    const cell = 7;
    ctx.fillStyle = DOT;
    for (let y = cell / 2; y < H; y += cell) {
      for (let x = cell / 2; x < W; x += cell) {
        let v = 0;
        for (const b of blobs) {
          const d = Math.hypot(x - b.x, y - b.y) / b.r;
          if (d < 1) v = Math.max(v, Math.pow(1 - d, 0.9));
        }
        const r = v > 0.02 ? Math.min(cell * 0.62, 0.6 + v * cell * 0.75) : 0.55;
        ctx.globalAlpha = v > 0.02 ? 1 : 0.28;
        ctx.beginPath();
        ctx.arc(x, y, r, 0, Math.PI * 2);
        ctx.fill();
      }
    }
    ctx.globalAlpha = 1;
    for (let k = 0; k < 70; k++) {
      const px = rnd() * W;
      const py = rnd() * H * 0.75;
      const pr = rnd() < 0.2 ? 2 : 1.2;
      ctx.fillRect(px, py, pr * 1.5, pr * 1.5);
    }
  };
  draw();
  let t = null;
  addEventListener('resize', () => {
    clearTimeout(t);
    t = setTimeout(draw, 120);
  });
}
