// Simple per-key token bucket: `limit` events per `windowMs`, refilled smoothly.
export class RateLimiter {
  constructor({ limit, windowMs }) {
    this.limit = limit;
    this.windowMs = windowMs;
    this.buckets = new Map();
    this.sweeper = setInterval(() => this.sweep(), windowMs).unref();
  }

  take(key) {
    const now = Date.now();
    const b = this.buckets.get(key) ?? { tokens: this.limit, at: now };
    b.tokens = Math.min(this.limit, b.tokens + ((now - b.at) / this.windowMs) * this.limit);
    b.at = now;
    const ok = b.tokens >= 1;
    if (ok) b.tokens -= 1;
    this.buckets.set(key, b);
    return ok;
  }

  sweep() {
    const cutoff = Date.now() - this.windowMs;
    for (const [key, b] of this.buckets) if (b.at < cutoff) this.buckets.delete(key);
  }

  stop() {
    clearInterval(this.sweeper);
  }
}
