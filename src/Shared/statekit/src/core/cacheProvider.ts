/**
 * Pluggable second-level (L2) cache for AppState.
 *
 *   L1 = in-process memory inside AppState (always on, synchronous, per tab/process)
 *   L2 = optional CacheProvider (shared / durable): Redis, an HTTP cache endpoint, etc.
 *
 * Contract: providers may throw or be unavailable. AppState treats every L2 failure
 * as a cache miss, so a Redis outage degrades to "call the origin", never to an error.
 */
export interface CacheEntry<T = unknown> {
  data: T;
  updatedAt: number;
  /** Epoch ms, or null for no expiry. */
  expiresAt: number | null;
}

export interface CacheProvider {
  get<T = unknown>(key: string): Promise<CacheEntry<T> | undefined>;
  set<T = unknown>(key: string, entry: CacheEntry<T>): Promise<void>;
  delete(key: string): Promise<void>;
  deleteByPrefix(prefix: string): Promise<void>;
  clear?(): Promise<void>;
}

/* ------------------------------------------------------------------ */
/* In-memory provider (tests, SSR per-request cache)                   */
/* ------------------------------------------------------------------ */

export function memoryProvider(): CacheProvider {
  const m = new Map<string, CacheEntry>();
  return {
    async get(key) { return m.get(key) as never; },
    async set(key, entry) { m.set(key, entry); },
    async delete(key) { m.delete(key); },
    async deleteByPrefix(prefix) { for (const k of [...m.keys()]) if (k.startsWith(prefix)) m.delete(k); },
    async clear() { m.clear(); },
  };
}

/* ------------------------------------------------------------------ */
/* HTTP provider: browser -> YOUR backend -> Redis/Memcached/whatever  */
/* ------------------------------------------------------------------ */

export interface HttpProviderOptions {
  /** e.g. '/api/cache'. Expected routes are documented in the README. */
  baseUrl: string;
  fetchImpl?: typeof fetch;
  headers?: Record<string, string>;
  /** Default 'include' so httpOnly session cookies authorise the call. */
  credentials?: RequestCredentials;
}

export function httpProvider(o: HttpProviderOptions): CacheProvider {
  const f = o.fetchImpl ?? ((...a: Parameters<typeof fetch>) => fetch(...a));
  const init = (method: string, body?: unknown): RequestInit => ({
    method,
    credentials: o.credentials ?? 'include',
    headers: { 'Content-Type': 'application/json', ...o.headers },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const url = (key: string) => `${o.baseUrl}/${encodeURIComponent(key)}`;
  const ok = (r: Response) => { if (!r.ok) throw new Error(`cache http ${r.status}`); };

  return {
    async get(key) {
      const r = await f(url(key), init('GET'));
      if (r.status === 404) return undefined;
      ok(r);
      return (await r.json()) as never;
    },
    async set(key, entry) { ok(await f(url(key), init('PUT', entry))); },
    async delete(key) { ok(await f(url(key), init('DELETE'))); },
    async deleteByPrefix(prefix) { ok(await f(`${o.baseUrl}?prefix=${encodeURIComponent(prefix)}`, init('DELETE'))); },
  };
}

/* ------------------------------------------------------------------ */
/* Redis provider: SERVER-SIDE ONLY (Node BFF, SSR, API layer)         */
/* ------------------------------------------------------------------ */

/** Subset of the ioredis API. Any client exposing these methods works. */
export interface RedisLike {
  get(key: string): Promise<string | null>;
  set(key: string, value: string, ...args: (string | number)[]): Promise<unknown>;
  del(...keys: string[]): Promise<unknown>;
  scan(cursor: string | number, ...args: (string | number)[]): Promise<[string, string[]]>;
}

export interface RedisProviderOptions {
  /** Key namespace; also scopes deleteByPrefix/clear so you never touch foreign keys. */
  namespace?: string;
  scanCount?: number;
}

export function redisProvider(client: RedisLike, o: RedisProviderOptions = {}): CacheProvider {
  const ns = o.namespace ?? 'statekit:';
  const count = o.scanCount ?? 200;
  const esc = (s: string) => s.replace(/[\\*?\[\]]/g, '\\$&'); // glob-escape for SCAN MATCH

  const deletePattern = async (pattern: string) => {
    let cursor = '0';
    do {
      const [next, keys] = await client.scan(cursor, 'MATCH', pattern, 'COUNT', count);
      if (keys.length) await client.del(...keys);
      cursor = next;
    } while (cursor !== '0');
  };

  return {
    async get(key) {
      const raw = await client.get(ns + key);
      return raw ? (JSON.parse(raw) as never) : undefined;
    },
    async set(key, entry) {
      const json = JSON.stringify(entry);
      if (entry.expiresAt === null) await client.set(ns + key, json);
      else await client.set(ns + key, json, 'PX', Math.max(1, entry.expiresAt - Date.now()));
    },
    async delete(key) { await client.del(ns + key); },
    async deleteByPrefix(prefix) { await deletePattern(`${esc(ns + prefix)}*`); },
    async clear() { await deletePattern(`${esc(ns)}*`); },
  };
}
