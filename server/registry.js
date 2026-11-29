// Remembers which PC identity key owns each code, so nobody else can take over
// a code while that PC is offline. Stored as a small JSON file.

import fs from 'node:fs';
import path from 'node:path';

export class Registry {
  constructor(dataDir) {
    this.file = dataDir ? path.join(dataDir, 'registry.json') : null;
    this.codes = new Map();
    if (this.file) {
      fs.mkdirSync(dataDir, { recursive: true });
      try {
        const saved = JSON.parse(fs.readFileSync(this.file, 'utf8'));
        for (const [code, entry] of Object.entries(saved.codes ?? {})) this.codes.set(code, entry);
      } catch (err) {
        if (err.code !== 'ENOENT') console.warn(`[registry] could not read ${this.file}: ${err.message}`);
      }
    }
  }

  get(code) {
    return this.codes.get(code) ?? null;
  }

  // Returns 'ok' if the code is now (or already was) bound to this key, 'taken' otherwise.
  claim(code, idKey) {
    const existing = this.codes.get(code);
    if (existing && existing.idKey !== idKey) return 'taken';
    const now = new Date().toISOString();
    this.codes.set(code, { idKey, created: existing?.created ?? now, lastSeen: now });
    this.save();
    return 'ok';
  }

  save() {
    if (!this.file) return;
    const tmp = `${this.file}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify({ codes: Object.fromEntries(this.codes) }, null, 2));
    fs.renameSync(tmp, this.file);
  }
}
