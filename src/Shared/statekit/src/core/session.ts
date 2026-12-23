import { createStore, type Store } from './store';
import { webStorage, type StorageAdapter } from './storage';

export interface SessionUser {
  id: string;
  name: string;
  roles: string[];
  [key: string]: unknown;
}

export type SessionStatus = 'unknown' | 'authenticated' | 'anonymous';
export type EndReason = 'signout' | 'expired' | 'idle' | 'remote';

export interface SessionState<U extends SessionUser = SessionUser> {
  /** 'unknown' until init() resolves: render a loader, don't redirect to login yet. */
  status: SessionStatus;
  user: U | null;
  /** Epoch ms when the session hard-expires, or null for no fixed expiry. */
  expiresAt: number | null;
}

export interface SessionOptions<U extends SessionUser = SessionUser> {
  /** Namespace for storage key and cross-tab channel. */
  name?: string;
  /** Where the (non-secret) user profile is mirrored. Default: sessionStorage. */
  storage?: StorageAdapter;
  /**
   * Source of truth on startup, typically GET /api/me using an httpOnly cookie.
   * Return null when not signed in. This is what replaces server-side Session.
   */
  loader?: () => Promise<U | null>;
  /** Hard session lifetime from sign-in. */
  ttlMs?: number;
  /** Sign out after this long without user activity. */
  idleTimeoutMs?: number;
  /** Propagate sign-out to other tabs (BroadcastChannel). Default true. */
  syncTabs?: boolean;
  /** Called whenever the session ends (call your logout endpoint / redirect here). */
  onEnd?: (reason: EndReason) => void | Promise<void>;
}

const ACTIVITY_EVENTS = ['pointerdown', 'keydown', 'scroll', 'visibilitychange'] as const;

/**
 * Session state: who is signed in, their roles, expiry and idle handling.
 *
 * Security model: this is UI state only. Credentials belong in httpOnly cookies set by
 * your backend; the manager never stores tokens. Always enforce permissions server-side.
 */
export class SessionManager<U extends SessionUser = SessionUser> {
  readonly store: Store<SessionState<U>>;

  private readonly opts: SessionOptions<U> & { name: string; syncTabs: boolean };
  private channel: BroadcastChannel | null = null;
  private timer: ReturnType<typeof setInterval> | null = null;
  private lastActivity = Date.now();
  private lastTouch = 0;
  private activityBound = false;

  constructor(options: SessionOptions<U> = {}) {
    this.opts = { name: 'session', syncTabs: true, ...options };
    this.store = createStore<SessionState<U>>(
      { status: 'unknown', user: null, expiresAt: null },
      {
        key: `statekit:${this.opts.name}`,
        storage: options.storage ?? webStorage('session'),
        pick: ['user', 'expiresAt'],
      },
    );

    // Optimistic restore from the persisted profile; init() re-validates with the server.
    const { user, expiresAt } = this.store.getState();
    if (user && (expiresAt === null || expiresAt > Date.now())) {
      this.store.setState({ status: 'authenticated' });
      this.startWatchers();
    } else if (user) {
      this.store.setState({ user: null, expiresAt: null });
    }

    if (this.opts.syncTabs && typeof BroadcastChannel !== 'undefined') {
      this.channel = new BroadcastChannel(`statekit:${this.opts.name}`);
      this.channel.onmessage = (e) => {
        if (e.data === 'end' && this.store.getState().status === 'authenticated') {
          void this.end('remote', false);
        }
      };
    }
  }

  /** Call once at app startup. Resolves the 'unknown' status. */
  async init(): Promise<SessionState<U>> {
    const { loader } = this.opts;
    if (loader) {
      try {
        const user = await loader();
        if (user) this.signIn(user, { keepExpiry: true });
        else this.setAnonymous();
      } catch {
        this.setAnonymous();
      }
    } else if (this.store.getState().status === 'unknown') {
      this.setAnonymous();
    }
    return this.store.getState();
  }

  signIn(user: U, opts: { ttlMs?: number; keepExpiry?: boolean } = {}): void {
    const ttl = opts.ttlMs ?? this.opts.ttlMs;
    const prevExpiry = this.store.getState().expiresAt;
    const expiresAt = opts.keepExpiry && prevExpiry ? prevExpiry : ttl ? Date.now() + ttl : null;
    this.lastActivity = Date.now();
    this.store.setState({ status: 'authenticated', user, expiresAt });
    this.startWatchers();
  }

  async signOut(reason: EndReason = 'signout'): Promise<void> {
    await this.end(reason, true);
  }

  /** Mark activity manually (e.g. after an API call) if you don't want DOM listeners. */
  touch(): void {
    this.lastActivity = Date.now();
  }

  hasRole(role: string): boolean {
    return !!this.store.getState().user?.roles.includes(role);
  }

  hasAnyRole(roles: string[]): boolean {
    return roles.some((r) => this.hasRole(r));
  }

  get isAuthenticated(): boolean {
    return this.store.getState().status === 'authenticated';
  }

  destroy(): void {
    this.stopWatchers();
    this.channel?.close();
    this.channel = null;
  }

  // ---- internals ----

  private setAnonymous(): void {
    this.stopWatchers();
    this.store.setState({ status: 'anonymous', user: null, expiresAt: null });
  }

  private async end(reason: EndReason, broadcast: boolean): Promise<void> {
    this.setAnonymous();
    if (broadcast) this.channel?.postMessage('end');
    await this.opts.onEnd?.(reason);
  }

  private startWatchers(): void {
    const { idleTimeoutMs } = this.opts;
    if (!this.timer && (idleTimeoutMs || this.store.getState().expiresAt)) {
      this.timer = setInterval(() => this.check(), 5_000);
    }
    if (idleTimeoutMs && !this.activityBound && typeof window !== 'undefined') {
      ACTIVITY_EVENTS.forEach((e) => window.addEventListener(e, this.onActivity, { passive: true }));
      this.activityBound = true;
    }
  }

  private stopWatchers(): void {
    if (this.timer) clearInterval(this.timer);
    this.timer = null;
    if (this.activityBound && typeof window !== 'undefined') {
      ACTIVITY_EVENTS.forEach((e) => window.removeEventListener(e, this.onActivity));
    }
    this.activityBound = false;
  }

  private onActivity = (): void => {
    const now = Date.now();
    if (now - this.lastTouch > 1_000) {
      this.lastTouch = now;
      this.lastActivity = now;
    }
  };

  private check(): void {
    const { expiresAt, status } = this.store.getState();
    if (status !== 'authenticated') return;
    const now = Date.now();
    if (expiresAt !== null && now >= expiresAt) void this.end('expired', true);
    else if (this.opts.idleTimeoutMs && now - this.lastActivity >= this.opts.idleTimeoutMs) {
      void this.end('idle', true);
    }
  }
}
