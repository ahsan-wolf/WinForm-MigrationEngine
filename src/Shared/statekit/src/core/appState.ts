import type { Listener } from './store';
import type { StorageAdapter } from './storage';
import type { CacheProvider } from './cacheProvider';

export interface QueryState<T = unknown> {
  status: 'idle' | 'loading' | 'success' | 'error';
  data: T | undefined;
  error: unknown;
  updatedAt: number | null;
  /** null = never expires. A past timestamp = stale (set by invalidate()). */
  expiresAt: number | null;
}

const IDLE: QueryState<never> = Object.freeze({
  status: 'idle',
  data: undefined,
  error: undefined,
  updatedAt: null,
  expiresAt: null,
}) as QueryState<never>;

export interface AppStateOptions {
  /** Default freshness window for fetch(). */
  defaultTtlMs?: number;
  /** Optionally persist successful entries (e.g. lookup lists) across reloads. */
  persist?: { key: string; storage: StorageAdapter };
  /**
   * Optional shared/durable second-level cache (Redis via your backend, HTTP cache endpoint...).
   * Read-through on L1 miss, write-through on success. Failures are treated as misses.
   */
  l2?: CacheProvider;
}

/**
 * Application-wide state: shared, server-owned data (lookup lists, config, reference data)
 * plus client-side shared values. This is the browser-side replacement for Application[] / Cache[].
 *
 * Features: per-key subscriptions, TTL, stale-while-revalidate, request de-duplication,
 * prefix invalidation. The server remains the source of truth.
 */
export class AppState {
  private entries = new Map<string, QueryState>();
  private inflight = new Map<string, Promise<unknown>>();
  private keyListeners = new Map<string, Set<Listener>>();
  private allListeners = new Set<Listener>();

  constructor(private readonly opts: AppStateOptions = {}) {
    this.hydrate();
  }

  /** Stable snapshot per key (same reference until it changes). */
  snapshot<T = unknown>(key: string): QueryState<T> {
    return (this.entries.get(key) as QueryState<T> | undefined) ?? (IDLE as QueryState<T>);
  }

  isFresh(s: QueryState): boolean {
    return s.expiresAt === null || s.expiresAt > Date.now();
  }

  /** Current value, or undefined if missing/expired. */
  get<T = unknown>(key: string): T | undefined {
    const s = this.snapshot<T>(key);
    return s.status !== 'idle' && this.isFresh(s) ? s.data : undefined;
  }

  set<T>(key: string, value: T, opts: { ttlMs?: number } = {}): void {
    const now = Date.now();
    const ttl = opts.ttlMs ?? this.opts.defaultTtlMs;
    this.write(key, {
      status: 'success',
      data: value,
      error: undefined,
      updatedAt: now,
      expiresAt: ttl ? now + ttl : null,
    });
  }

  update<T>(key: string, fn: (prev: T | undefined) => T, opts: { ttlMs?: number } = {}): void {
    this.set(key, fn(this.snapshot<T>(key).data), opts);
  }

  remove(key: string): void {
    this.opts.l2?.delete(key).catch(() => undefined);
    if (this.entries.delete(key)) this.emit(key);
  }

  clear(): void {
    const keys = [...this.entries.keys()];
    this.entries.clear();
    this.persist();
    keys.forEach((k) => this.emitKey(k));
    this.allListeners.forEach((l) => l());
  }

  /** Mark every key starting with `prefix` as stale. Mounted hooks/signals refetch automatically. */
  invalidate(prefix = ''): void {
    this.opts.l2?.deleteByPrefix(prefix).catch(() => undefined);
    for (const [key, s] of this.entries) {
      if (key.startsWith(prefix)) this.write(key, { ...s, expiresAt: 0 });
    }
  }

  /**
   * Read-through fetch: returns fresh cached data, joins an in-flight request,
   * or calls `fetcher`. Stale data stays visible while refetching.
   */
  fetch<T>(
    key: string,
    fetcher: () => Promise<T>,
    opts: { ttlMs?: number; force?: boolean } = {},
  ): Promise<T> {
    const cur = this.snapshot<T>(key);
    if (!opts.force && cur.status === 'success' && this.isFresh(cur)) {
      return Promise.resolve(cur.data as T);
    }
    const existing = this.inflight.get(key);
    if (existing) return existing as Promise<T>;

    this.write(key, { ...cur, status: 'loading', error: undefined });
    const ttl = opts.ttlMs ?? this.opts.defaultTtlMs;
    const l2 = this.opts.l2;
    const p = (async () => {
      if (l2 && !opts.force) {
        try {
          const hit = await l2.get<T>(key);
          if (hit && (hit.expiresAt === null || hit.expiresAt > Date.now())) {
            this.write(key, { status: 'success', data: hit.data, error: undefined, updatedAt: hit.updatedAt, expiresAt: hit.expiresAt });
            return hit.data;
          }
        } catch { /* L2 down: behave as a miss */ }
      }
      const data = await fetcher();
      const now = Date.now();
      const entry = { data, updatedAt: now, expiresAt: ttl ? now + ttl : null };
      this.write(key, { status: 'success', error: undefined, ...entry });
      if (l2) l2.set(key, entry).catch(() => undefined); // write-through, never blocks or fails the caller
      return data;
    })()
      .catch((error: unknown) => {
        this.write(key, { ...this.snapshot<T>(key), status: 'error', error });
        throw error;
      })
      .finally(() => this.inflight.delete(key));
    this.inflight.set(key, p);
    return p;
  }

  subscribe(key: string, l: Listener): () => void {
    let set = this.keyListeners.get(key);
    if (!set) this.keyListeners.set(key, (set = new Set()));
    set.add(l);
    return () => void set!.delete(l);
  }

  subscribeAll(l: Listener): () => void {
    this.allListeners.add(l);
    return () => void this.allListeners.delete(l);
  }

  // ---- internals ----

  private write(key: string, s: QueryState): void {
    this.entries.set(key, s);
    this.persist();
    this.emit(key);
  }

  private emit(key: string): void {
    this.emitKey(key);
    this.allListeners.forEach((l) => l());
  }

  private emitKey(key: string): void {
    this.keyListeners.get(key)?.forEach((l) => l());
  }

  private persist(): void {
    const p = this.opts.persist;
    if (!p) return;
    try {
      const out: Record<string, QueryState> = {};
      for (const [k, s] of this.entries) if (s.status === 'success') out[k] = s;
      p.storage.setItem(p.key, JSON.stringify(out));
    } catch {
      /* ignore quota/blocked storage */
    }
  }

  private hydrate(): void {
    const p = this.opts.persist;
    if (!p) return;
    try {
      const raw = p.storage.getItem(p.key);
      if (!raw) return;
      const parsed = JSON.parse(raw) as Record<string, QueryState>;
      for (const [k, s] of Object.entries(parsed)) this.entries.set(k, s);
    } catch {
      /* ignore corrupt data */
    }
  }
}
