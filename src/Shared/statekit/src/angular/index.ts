import {
  DestroyRef,
  EnvironmentProviders,
  Injectable,
  InjectionToken,
  OnDestroy,
  Signal,
  computed,
  inject,
  makeEnvironmentProviders,
  provideAppInitializer,
  signal,
} from '@angular/core';
import type { CanActivateFn } from '@angular/router';
import { Router } from '@angular/router';
import type { HttpInterceptorFn } from '@angular/common/http';
import { catchError, throwError } from 'rxjs';
import {
  AppState,
  type AppStateOptions,
  type EndReason,
  type QueryState,
  type SessionOptions,
  SessionManager,
  type SessionUser,
  type Store,
} from '../core';

/* ------------------------------------------------------------------ */
/* Bridge: any core Store -> Angular Signal                            */
/* ------------------------------------------------------------------ */

/** Must be called in an injection context (constructor/field initialiser) unless destroyRef is passed. */
export function fromStore<T extends object, S>(
  store: Store<T>,
  selector: (s: T) => S,
  destroyRef: DestroyRef = inject(DestroyRef),
): Signal<S> {
  const sig = signal(selector(store.getState()));
  const unsub = store.subscribe(() => sig.set(selector(store.getState())));
  destroyRef.onDestroy(unsub);
  return sig.asReadonly();
}

/* ------------------------------------------------------------------ */
/* Session                                                             */
/* ------------------------------------------------------------------ */

export const SESSION_OPTIONS = new InjectionToken<SessionOptions<any>>('STATEKIT_SESSION_OPTIONS');
export const APP_STATE_OPTIONS = new InjectionToken<AppStateOptions>('STATEKIT_APP_STATE_OPTIONS');

/**
 * app.config.ts:
 *   providers: [provideStateKit({ session: { loader: () => fetch('/api/me').then(r => r.ok ? r.json() : null) } })]
 * Requires Angular 19+ for provideAppInitializer (use APP_INITIALIZER on older versions).
 */
export function provideStateKit(config: {
  session?: SessionOptions<any>;
  appState?: AppStateOptions;
} = {}): EnvironmentProviders {
  return makeEnvironmentProviders([
    { provide: SESSION_OPTIONS, useValue: config.session ?? {} },
    { provide: APP_STATE_OPTIONS, useValue: config.appState ?? {} },
    provideAppInitializer(() => inject(SessionService).init()),
  ]);
}

@Injectable({ providedIn: 'root' })
export class SessionService<U extends SessionUser = SessionUser> implements OnDestroy {
  readonly manager = new SessionManager<U>(inject(SESSION_OPTIONS, { optional: true }) ?? {});
  private readonly state = fromStore(this.manager.store, (s) => s);

  readonly status = computed(() => this.state().status);
  readonly user = computed(() => this.state().user);
  readonly roles = computed(() => this.state().user?.roles ?? []);
  readonly isAuthenticated = computed(() => this.state().status === 'authenticated');
  readonly isReady = computed(() => this.state().status !== 'unknown');

  /** Signal that is true when the user has the role: `isAdmin = session.hasRole('Admin')` */
  hasRole(role: string): Signal<boolean> {
    return computed(() => this.roles().includes(role));
  }
  hasAnyRole(roles: string[]): Signal<boolean> {
    return computed(() => roles.some((r) => this.roles().includes(r)));
  }

  init() { return this.manager.init(); }
  signIn(user: U, opts?: { ttlMs?: number }) { this.manager.signIn(user, opts); }
  signOut(reason?: EndReason) { return this.manager.signOut(reason); }

  ngOnDestroy() { this.manager.destroy(); }
}

/** Route guard: requires sign-in. */
export const authGuard = (redirectTo = '/login'): CanActivateFn => (_route, state) => {
  const session = inject(SessionService);
  const router = inject(Router);
  return (
    session.isAuthenticated() ||
    router.createUrlTree([redirectTo], { queryParams: { returnUrl: state.url } })
  );
};

/** Route guard: requires sign-in plus any one of `roles`. UI-only; enforce on the API too. */
export const roleGuard = (
  roles: string[],
  opts: { loginUrl?: string; forbiddenUrl?: string } = {},
): CanActivateFn => (_route, state) => {
  const session = inject(SessionService);
  const router = inject(Router);
  if (!session.isAuthenticated()) {
    return router.createUrlTree([opts.loginUrl ?? '/login'], { queryParams: { returnUrl: state.url } });
  }
  return roles.some((r) => session.roles().includes(r)) || router.createUrlTree([opts.forbiddenUrl ?? '/forbidden']);
};

/**
 * Sends cookies with API calls and ends the session on 401.
 * provideHttpClient(withInterceptors([sessionInterceptor({ apiPrefix: '/api' })]))
 */
export const sessionInterceptor = (opts: { apiPrefix?: string; loginUrl?: string } = {}): HttpInterceptorFn =>
  (req, next) => {
    const session = inject(SessionService);
    const router = inject(Router);
    const isApi = req.url.startsWith(opts.apiPrefix ?? '/api');
    const request = isApi ? req.clone({ withCredentials: true }) : req;
    return next(request).pipe(
      catchError((err) => {
        if (isApi && err?.status === 401 && session.isAuthenticated()) {
          void session.signOut('expired').then(() => router.navigate([opts.loginUrl ?? '/login']));
        }
        return throwError(() => err);
      }),
    );
  };

/* ------------------------------------------------------------------ */
/* Application state                                                   */
/* ------------------------------------------------------------------ */

@Injectable({ providedIn: 'root' })
export class AppStateService {
  readonly core = new AppState(inject(APP_STATE_OPTIONS, { optional: true }) ?? {});

  /** Signal for one key. Call in an injection context (component/service) or pass a DestroyRef. */
  select<T>(key: string, destroyRef: DestroyRef = inject(DestroyRef)): Signal<QueryState<T>> {
    const sig = signal(this.core.snapshot<T>(key));
    destroyRef.onDestroy(this.core.subscribe(key, () => sig.set(this.core.snapshot<T>(key))));
    return sig.asReadonly();
  }

  /** Shared client-side value as a signal pair. */
  value<T>(key: string, initial?: T, destroyRef: DestroyRef = inject(DestroyRef)) {
    const state = this.select<T>(key, destroyRef);
    return {
      value: computed(() => (state().status === 'idle' ? initial : state().data)),
      set: (v: T) => this.core.set(key, v),
    };
  }

  /**
   * Cached, de-duplicated, stale-while-revalidate server data.
   * Fetches on first use and again whenever the key is invalidated.
   *   readonly actors = this.appState.query('actors', () => firstValueFrom(this.http.get<Actor[]>('/api/actors')), { ttlMs: 60_000 });
   */
  query<T>(
    key: string,
    fetcher: () => Promise<T>,
    opts: { ttlMs?: number } = {},
    destroyRef: DestroyRef = inject(DestroyRef),
  ) {
    const sig = signal(this.core.snapshot<T>(key));
    const run = (force = false) => this.core.fetch<T>(key, fetcher, { ttlMs: opts.ttlMs, force });
    const maybeFetch = () => {
      const s = this.core.snapshot<T>(key);
      const stale = s.status === 'success' && !this.core.isFresh(s);
      if (s.status === 'idle' || stale) run().catch(() => undefined); // errors excluded: no retry loop
    };
    destroyRef.onDestroy(
      this.core.subscribe(key, () => {
        sig.set(this.core.snapshot<T>(key));
        maybeFetch();
      }),
    );
    maybeFetch();

    return {
      state: sig.asReadonly(),
      data: computed(() => sig().data),
      isLoading: computed(() => sig().status === 'loading'),
      error: computed(() => sig().error),
      refetch: () => run(true),
    };
  }

  invalidate(prefix = '') { this.core.invalidate(prefix); }
  set<T>(key: string, value: T, opts?: { ttlMs?: number }) { this.core.set(key, value, opts); }
  get<T>(key: string) { return this.core.get<T>(key); }
}
