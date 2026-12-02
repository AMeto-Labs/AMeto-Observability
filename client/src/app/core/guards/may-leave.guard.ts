import { CanDeactivateFn } from '@angular/router';

/** A page that may hold work not saved yet: it says whether it may be left, asking first if need be. */
export interface MayLeave {
  mayLeave(): boolean;
}

/**
 * Asks the page before an in-app navigation leaves it — Cancel, the crumbs, the nav. A browser
 * refresh or close is the page's own `beforeunload` (as in Settings).
 */
export const mayLeaveGuard: CanDeactivateFn<MayLeave> = page => page.mayLeave();
