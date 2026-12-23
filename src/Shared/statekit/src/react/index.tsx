import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useSyncExternalStore,
  type ReactNode,
} from 'react';
import {
  AppState,
  type QueryState,
  type SessionManager,
  type SessionState,
  type SessionUser,
  type Store,
} from '../core';

/* ------------------------------------------------------------------ */
/* Generic store hook                                                  */
/* ------------------------------------------------------------------ */

/**
 * Subscribe to a store slice. Selector must return a stable value (primitive or existing
 * reference), not a freshly-built object, or React will re-render on every store update.
 */
export function useStore<T extends object, S>(store: Store<T>, selector: (s: T) => S): S {
  const get = () => selector(store.getState());
  return useSyncExternalStore(store.subscribe, get, get);
}

/* ------------------------------------------------------------------ */
/* Session                                                             */
/* ------------------------------------------------------------------ */

interface SessionContextValue<U extends SessionUser> extends SessionState<U> {
  isAuthenticated: boolean;
  isReady: boolean;
  hasRole(role: string): boolean;
  hasAnyRole(roles: string[]): boolean;
  signIn: SessionManager<U>['signIn'];
  signOut: SessionManager<U>['signOut'];
  manager: SessionManager<U>;
}

const SessionContext = createContext<SessionContextValue<any> | null>(null);

export function SessionProvider<U extends SessionUser>({
  manager,
  children,
}: {
  manager: SessionManager<U>;
  children: ReactNode;
}) {
  const state = useSyncExternalStore(manager.store.subscribe, manager.store.getState, manager.store.getState);

  useEffect(() => {
    void manager.init();
    return () => manager.destroy();
  }, [manager]);

  const value = useMemo<SessionContextValue<U>>(
    () => ({
      ...state,
      isAuthenticated: state.status === 'authenticated',
      isReady: state.status !== 'unknown',
      hasRole: (r) => !!state.user?.roles.includes(r),
      hasAnyRole: (rs) => rs.some((r) => !!state.user?.roles.includes(r)),
      signIn: manager.signIn.bind(manager),
      signOut: manager.signOut.bind(manager),
      manager,
    }),
    [state, manager],
  );

  return <SessionContext.Provider value={value}>{children}</SessionContext.Provider>;
}

export function useSession<U extends SessionUser = SessionUser>(): SessionContextValue<U> {
  const ctx = useContext(SessionContext);
  if (!ctx) throw new Error('useSession must be used inside <SessionProvider>');
  return ctx as SessionContextValue<U>;
}

/**
 * Gate UI by auth/role. UI-only: the API must enforce the same rule.
 * With react-router: <RequireRole roles={['Admin']} fallback={<Navigate to="/login" />}>.
 */
export function RequireRole({
  roles,
  children,
  fallback = null,
  loading = null,
}: {
  /** Omit to require only authentication. Any one matching role is enough. */
  roles?: string[];
  children: ReactNode;
  fallback?: ReactNode;
  loading?: ReactNode;
}) {
  const s = useSession();
  if (!s.isReady) return <>{loading}</>;
  if (!s.isAuthenticated) return <>{fallback}</>;
  if (roles && !s.hasAnyRole(roles)) return <>{fallback}</>;
  return <>{children}</>;
}

/* ------------------------------------------------------------------ */
/* Application state                                                   */
/* ------------------------------------------------------------------ */

const AppStateContext = createContext<AppState | null>(null);

export function AppStateProvider({ appState, children }: { appState?: AppState; children: ReactNode }) {
  const instance = useMemo(() => appState ?? new AppState(), [appState]);
  return <AppStateContext.Provider value={instance}>{children}</AppStateContext.Provider>;
}

export function useAppState(): AppState {
  const ctx = useContext(AppStateContext);
  if (!ctx) throw new Error('useAppState must be used inside <AppStateProvider>');
  return ctx;
}

/** Read/write one shared client-side value: [value, setValue]. */
export function useAppValue<T>(key: string, initial?: T): [T | undefined, (v: T) => void] {
  const app = useAppState();
  const sub = useCallback((cb: () => void) => app.subscribe(key, cb), [app, key]);
  const snap = useSyncExternalStore(sub, () => app.snapshot<T>(key), () => app.snapshot<T>(key));
  const set = useCallback((v: T) => app.set(key, v), [app, key]);
  return [snap.status === 'idle' ? initial : snap.data, set];
}

/**
 * Cached, de-duplicated, stale-while-revalidate server data.
 * Refetches automatically when the entry is invalidated via appState.invalidate(prefix).
 */
export function useAppQuery<T>(
  key: string,
  fetcher: () => Promise<T>,
  opts: { ttlMs?: number; enabled?: boolean } = {},
): QueryState<T> & { isLoading: boolean; refetch: () => Promise<T> } {
  const app = useAppState();
  const fetcherRef = useRef(fetcher);
  fetcherRef.current = fetcher;

  const sub = useCallback((cb: () => void) => app.subscribe(key, cb), [app, key]);
  const snap = useSyncExternalStore(sub, () => app.snapshot<T>(key), () => app.snapshot<T>(key));
  const stale = snap.status === 'success' && !app.isFresh(snap);
  const { ttlMs, enabled = true } = opts;

  useEffect(() => {
    if (!enabled) return;
    // 'error' is intentionally excluded so a failing endpoint doesn't retry in a loop.
    if (snap.status === 'idle' || stale) {
      app.fetch(key, () => fetcherRef.current(), { ttlMs }).catch(() => undefined);
    }
  }, [app, key, snap.status, stale, ttlMs, enabled]);

  const refetch = useCallback(
    () => app.fetch<T>(key, () => fetcherRef.current(), { ttlMs, force: true }),
    [app, key, ttlMs],
  );

  return { ...snap, isLoading: snap.status === 'loading', refetch };
}
