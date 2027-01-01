import { inject } from '@angular/core';
import { CanDeactivateFn } from '@angular/router';
import { AuthService } from '../services/auth.service';

/** A page that may hold work not saved yet: it says whether it may be left, asking first if need be. */
export interface MayLeave {
  mayLeave(): boolean;
}

/**
 * Asks the page before an in-app navigation leaves it — Cancel, the crumbs, the nav. A browser
 * refresh or close is the page's own `beforeunload` (as in Settings). Signed out, the page is not
 * asked: nothing could be saved by staying.
 */
export const mayLeaveGuard: CanDeactivateFn<MayLeave> = page => !inject(AuthService).hasSession() || page.mayLeave();
