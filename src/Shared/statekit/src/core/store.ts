import type { StorageAdapter } from './storage';

export type Listener = () => void;

export interface PersistOptions<T> {
  /** Storage key. */
  key: string;
  storage: StorageAdapter;
  /** Bump when the persisted shape changes; pair with `migrate`. */
  version?: number;
  /** Only persist these keys (recommended: never persist secrets/tokens). */
  pick?: (keyof T)[];
  /** Re-hydrate when another tab changes the key (localStorage only; browsers don't fire this for sessionStorage). */
  syncTabs?: boolean;
  /** Convert data persisted under an older version. Return {} to discard. */
  migrate?: (persisted: unknown, fromVersion: number) => Partial<T>;
}

export interface Store<T> {
  getState(): T;
  setState(update: Partial<T> | ((s: T) => Partial<T>)): void;
  reset(): void;
  /** Stable reference, safe to pass directly to useSyncExternalStore. */
  subscribe(listener: Listener): () => void;
}

/**
 * Tiny observable store. Immutable updates: getState() returns the same reference
 * until something changes, which is what React/Angular adapters rely on.
 */
export function createStore<T extends object>(initial: T, persist?: PersistOptions<T>): Store<T> {
  let state: T = initial;
  const listeners = new Set<Listener>();
  const notify = () => listeners.forEach((l) => l());

  const version = persist?.version ?? 1;

  const save = () => {
    if (!persist) return;
    try {
      const data = persist.pick
        ? Object.fromEntries(persist.pick.map((k) => [k, state[k]]))
        : state;
      persist.storage.setItem(persist.key, JSON.stringify({ v: version, s: data }));
    } catch {
      /* quota exceeded or storage blocked: state still works in memory */
    }
  };

  const load = (): Partial<T> | null => {
    if (!persist) return null;
    try {
      const raw = persist.storage.getItem(persist.key);
      if (!raw) return null;
      const parsed = JSON.parse(raw) as { v?: number; s?: unknown };
      if (!parsed || typeof parsed !== 'object') return null;
      const from = parsed.v ?? 1;
      if (from === version) return (parsed.s ?? null) as Partial<T> | null;
      return persist.migrate ? persist.migrate(parsed.s, from) : null;
    } catch {
      return null; // corrupt data is discarded, never thrown
    }
  };

  const hydrated = load();
  if (hydrated) state = { ...state, ...hydrated };

  if (persist?.syncTabs && typeof window !== 'undefined') {
    window.addEventListener('storage', (e) => {
      if (e.key !== persist.key) return;
      const next = load();
      if (next) {
        state = { ...state, ...next };
        notify();
      }
    });
  }

  return {
    getState: () => state,
    setState(update) {
      const patch = typeof update === 'function' ? update(state) : update;
      const next = { ...state, ...patch };
      const changed = (Object.keys(patch) as (keyof T)[]).some((k) => !Object.is(state[k], next[k]));
      if (!changed) return;
      state = next;
      save();
      notify();
    },
    reset() {
      state = initial;
      persist?.storage.removeItem(persist.key);
      notify();
    },
    subscribe(l) {
      listeners.add(l);
      return () => void listeners.delete(l);
    },
  };
}
