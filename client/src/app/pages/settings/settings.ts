import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  HostListener,
  OnInit,
  computed,
  effect,
  inject,
  signal,
} from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { LucideAngularModule } from 'lucide-angular';
import { PageHeaderComponent } from '../../shared/components/ui';
import { AuthService } from '../../core/services/auth.service';
import { firstPageOf } from '../../core/guards/perm.guard';
import { SettingsDirtyService } from './settings-dirty.service';
import { SETTINGS_TABS, SettingsTabId } from './settings-tab';
import { DashboardsSectionComponent } from './sections/dashboards-section/dashboards-section';
import { EventsSectionComponent } from './sections/events-section/events-section';
import { RetentionSectionComponent } from './sections/retention-section/retention-section';
import { UsersSectionComponent } from './sections/users-section/users-section';
import { ApiKeysSectionComponent } from './sections/api-keys-section/api-keys-section';
import { UpdatesSectionComponent } from './sections/updates-section/updates-section';
import { McpSectionComponent } from './sections/mcp-section/mcp-section';

@Component({
  selector: 'app-settings',
  imports: [
    LucideAngularModule,
    PageHeaderComponent,
    DashboardsSectionComponent,
    EventsSectionComponent,
    RetentionSectionComponent,
    UsersSectionComponent,
    ApiKeysSectionComponent,
    UpdatesSectionComponent,
    McpSectionComponent,   // used inside @defer only, so it ships as a chunk of its own
  ],
  providers: [SettingsDirtyService],
  templateUrl: './settings.html',
  styleUrl: './settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SettingsComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly auth = inject(AuthService);
  private readonly dirtyService = inject(SettingsDirtyService);

  /** The tabs of the current user's role. */
  readonly availableTabs = computed(() => SETTINGS_TABS.filter(t => this.auth.atLeast(t.role)));

  /** The tab asked for, by a click or by the address, whether or not the user has it. */
  private readonly requestedTab = signal<SettingsTabId | null>(null);

  /** The tab shown: the one asked for, or the user's first when that one is not theirs. */
  readonly activeTab = computed(() => {
    const requested = this.requestedTab();
    return requested && this.has(requested) ? requested : this.availableTabs()[0]?.id;
  });

  /** Aggregated dirty flag, exposed for the canDeactivate route guard. */
  readonly isDirty = this.dirtyService.dirty;
  readonly dirtyTabsList = this.dirtyService.dirtyTabsList;

  constructor() {
    // A role can fall while the page is open, and no guard runs then; nor does the guard of Settings
    // on the way back from a user's page, which is under the same route. Signed out is not this case:
    // the sign-out leads to the login page by itself.
    effect(() => {
      if (this.auth.hasSession() && this.availableTabs().length === 0)
        void this.router.navigateByUrl(firstPageOf(this.auth), { replaceUrl: true });
    });
  }

  ngOnInit(): void {
    // Restore the active tab from the URL (?tab=...) so an F5 / refresh keeps
    // the user on the same tab. Also reacts to back/forward navigation.
    this.route.queryParamMap
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(params => {
        const requested = params.get('tab') as SettingsTabId | null;
        if (requested) this.requestedTab.set(requested);
      });
  }

  selectTab(id: SettingsTabId): void {
    if (this.activeTab() === id) return;
    this.requestedTab.set(id);
    // Persist the active tab into the URL query string (no reload).
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { tab: id },
      queryParamsHandling: 'merge',
    });
  }

  /** Whether the tab is the user's. A section that is not is not mounted, so it asks the server for nothing. */
  has(id: SettingsTabId): boolean {
    return this.availableTabs().some(t => t.id === id);
  }

  /**
   * F5 / refresh / tab-close protection: when any section has unsaved
   * changes the browser shows its native "leave site?" confirmation.
   */
  @HostListener('window:beforeunload', ['$event'])
  onBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.dirtyService.dirty()) {
      event.preventDefault();
      event.returnValue = '';
    }
  }
}
