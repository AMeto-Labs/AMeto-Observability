import { CanActivateFn, Router } from '@angular/router';
import { inject } from '@angular/core';
import { AuthService } from '../services/auth.service';
import { ViewPermission } from '../models/auth.model';

/** Ordered fallbacks: a blocked user is redirected to the first page they *can* see. */
const FALLBACKS: { perm: ViewPermission; path: string }[] = [
  { perm: ViewPermission.Logs,    path: '/events' },
  { perm: ViewPermission.Stats,   path: '/stats' },
  { perm: ViewPermission.Traces,  path: '/traces' },
  { perm: ViewPermission.Metrics, path: '/metrics' },
];

/** The first page the user can see: Alerts, which is never scope-gated, when no scoped one is theirs. */
export function firstPageOf(auth: AuthService): string {
  return FALLBACKS.find(f => auth.can(f.perm))?.path ?? '/signals';
}

/**
 * Route guard for a per-view scope. Allows navigation when the user holds the
 * scope, or one of several (admin always does); otherwise redirects to the first page they can see.
 */
export function permGuard(...scopes: readonly ViewPermission[]): CanActivateFn {
  return () => {
    const auth   = inject(AuthService);
    const router = inject(Router);
    return auth.canAny(...scopes) || router.createUrlTree([firstPageOf(auth)]);
  };
}
