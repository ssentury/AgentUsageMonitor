import fs from 'node:fs';

// Service options the taskbar indicator can change, kept in <stateRoot>/settings.json.
// Unknown keys in the file are kept so an older service never drops a newer option.
export const DEFAULT_SETTINGS = Object.freeze({
  // Run `agy models` shortly before agy's login token expires so agy refreshes it.
  agyAutoRenew: false,
});

export class ServiceSettings {
  constructor(filePath) {
    this.filePath = filePath;
    this.values = { ...DEFAULT_SETTINGS };
    try {
      const saved = JSON.parse(fs.readFileSync(filePath, 'utf8'));
      if (saved && typeof saved === 'object') this.values = { ...this.values, ...saved };
    } catch (error) {
      if (error.code !== 'ENOENT') console.error(`Settings could not be read: ${error.message}`);
    }
  }

  get(key) {
    return this.values[key];
  }

  snapshot() {
    return Object.fromEntries(Object.keys(DEFAULT_SETTINGS).map((key) => [key, this.values[key]]));
  }

  // Applies known boolean options from `changes`; returns the keys that changed.
  update(changes) {
    if (!changes || typeof changes !== 'object') throw new Error('Expected a JSON object.');
    const changed = [];
    for (const [key, value] of Object.entries(changes)) {
      if (!(key in DEFAULT_SETTINGS)) throw new Error(`Unknown setting: ${key}`);
      if (typeof value !== typeof DEFAULT_SETTINGS[key]) throw new Error(`${key} must be a ${typeof DEFAULT_SETTINGS[key]}.`);
      if (this.values[key] !== value) changed.push(key);
      this.values[key] = value;
    }
    if (changed.length) fs.writeFileSync(this.filePath, JSON.stringify(this.values, null, 2));
    return changed;
  }
}
