import { CanActivateFn, Router } from '@angular/router';
import { inject } from '@angular/core';
import { AuthService } from '../services/auth.service';
import { firstPageOf } from './perm.guard';

/**
 * Route guard for the pages of a role (docs/ROLES.md). Lets the role and those above it through;
 * anybody else goes to `otherwise`, or to the first page they can see. The page behind it is not
 * opened then, so it asks the server for nothing. Its code is no secret: IdlePreloadStrategy fetches
 * it ahead for everybody.
 */
export function roleGuard(role: 'manager' | 'admin', otherwise?: string): CanActivateFn {
  return () => {
    const auth   = inject(AuthService);
    const router = inject(Router);
    return auth.atLeast(role) || router.createUrlTree([otherwise ?? firstPageOf(auth)]);
  };
}
