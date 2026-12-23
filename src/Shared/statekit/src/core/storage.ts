/** Minimal storage contract. Matches the browser Storage API so localStorage/sessionStorage fit directly. */
export interface StorageAdapter {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

/** In-memory storage. Used for SSR, tests, private-mode fallbacks, or "never persist" setups. */
export function memoryStorage(): StorageAdapter {
  const m = new Map<string, string>();
  return {
    getItem: (k) => (m.has(k) ? (m.get(k) as string) : null),
    setItem: (k, v) => void m.set(k, v),
    removeItem: (k) => void m.delete(k),
  };
}

/** Safe wrapper over localStorage/sessionStorage. Falls back to memory when unavailable (SSR, blocked storage). */
export function webStorage(kind: 'local' | 'session'): StorageAdapter {
  try {
    if (typeof window === 'undefined') return memoryStorage();
    const s = kind === 'local' ? window.localStorage : window.sessionStorage;
    const probe = '__statekit_probe__';
    s.setItem(probe, probe);
    s.removeItem(probe);
    return s;
  } catch {
    return memoryStorage();
  }
}
