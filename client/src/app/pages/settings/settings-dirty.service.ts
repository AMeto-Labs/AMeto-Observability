import { DestroyRef, Injectable, computed, effect, inject, signal } from '@angular/core';
import { SettingsTabId } from './settings-tab';

/**
 * Component-scoped service shared between the Settings container and its
 * section components. Each section reports its own "dirty" (unsaved) state
 * here so the container can drive the F5 `beforeunload` warning and the
 * `canDeactivate` route guard from a single aggregated signal.
 *
 * Provided at the SettingsComponent level (not root) so every section created
 * inside it shares the same instance.
 */
@Injectable()
export class SettingsDirtyService {
  private readonly dirtyTabs = signal<ReadonlySet<SettingsTabId>>(new Set());

  /** True when ANY section has unsaved changes. */
  readonly dirty = computed(() => this.dirtyTabs().size > 0);

  /** Human-readable list of dirty tab ids (for confirm dialogs). */
  readonly dirtyTabsList = computed(() => [...this.dirtyTabs()]);

  /**
   * Reports a section's unsaved state for as long as the section is on the page: a role can fall
   * and take the section with it, and its form is gone then. Called from the section's constructor.
   */
  track(tab: SettingsTabId, isDirty: () => boolean): void {
    effect(() => this.mark(tab, isDirty()));
    inject(DestroyRef).onDestroy(() => this.clear(tab));
  }

  mark(tab: SettingsTabId, isDirty: boolean): void {
    this.dirtyTabs.update(current => {
      const next = new Set(current);
      if (isDirty) next.add(tab);
      else next.delete(tab);
      return next;
    });
  }

  clear(tab: SettingsTabId): void {
    this.mark(tab, false);
  }
}
