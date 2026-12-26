import {
  Component, computed, inject, signal, HostListener, ChangeDetectionStrategy,
} from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

import { DropdownService, OverlayPanelRef } from '../../../../shared/services/overlay';
import {
  LevelsDropdownComponent, LevelsDropdownData, LevelsDropdownResult,
} from '../../dropdowns/levels-dropdown';
import {
  ServicesDropdownComponent, ServicesDropdownData, ServicesDropdownResult,
} from '../../dropdowns/services-dropdown';
import {
  DateRangeDropdownComponent, DateDropdownController,
} from '../../../../shared/components/date-range-dropdown/date-range-dropdown';
import { EventsStore } from '../../store/events.store';
import { EventsViewSwitchComponent } from '../events-view-switch/events-view-switch';
import { LOGS_QUICK_RANGES, PRESET_LABELS } from '../../store/events-filter.util';
import { fmtShort } from '../../store/events-volume.util';

/**
 * Filter options bar: date-range / levels / services dropdown triggers, the
 * per-level count chips, the chart's button and the page-size selector. Each dropdown is a CDK
 * overlay opened via {@link DropdownService}; results are written back through
 * the shared {@link EventsStore}.
 */
@Component({
  selector: 'app-events-filter-bar',
  imports: [LucideAngularModule, EventsViewSwitchComponent],
  templateUrl: './events-filter-bar.html',
  styleUrl: './events-filter-bar.scss',
  host: { style: 'display: contents' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsFilterBarComponent {
  readonly store = inject(EventsStore);
  private dropdown = inject(DropdownService);

  private levelsRef?: OverlayPanelRef<LevelsDropdownResult, LevelsDropdownData>;
  private servicesRef?: OverlayPanelRef<ServicesDropdownResult, ServicesDropdownData>;
  private dateRef?: OverlayPanelRef<void, DateDropdownController>;

  levelsDropdownOpen  = signal(false);
  serviceDropdownOpen = signal(false);
  dateDropdownOpen    = signal(false);

  readonly levelItems = [
    { key: 'Verbose',     short: 'VRB' },
    { key: 'Debug',       short: 'DBG' },
    { key: 'Information', short: 'INF' },
    { key: 'Warning',     short: 'WRN' },
    { key: 'Error',       short: 'ERR' },
    { key: 'Fatal',       short: 'FTL' },
  ];
  readonly datePresets = LOGS_QUICK_RANGES.map(value => ({ label: PRESET_LABELS[value], value }));
  readonly pageSizeOptions = [50, 100, 150, 300, 500];

  /** A count on a chip: `412`, `12.4K`, `2.0M` — a range holds more than a page does. */
  readonly fmtCount = fmtShort;

  isLevelActive(level: string): boolean {
    return this.store.activeLevels().has(level);
  }

  /** Half the levels or fewer are on: the ones that are, are what the reader picked. */
  readonly fewLevels = computed(() => this.store.activeLevels().size * 2 <= this.levelItems.length);

  async openDate(origin: HTMLElement): Promise<void> {
    if (this.dateDropdownOpen()) { this.dateRef?.close(); return; }
    this.closeAllDropdowns();
    this.dateDropdownOpen.set(true);
    this.dateRef = this.dropdown.open<DateRangeDropdownComponent, void, DateDropdownController>(
      DateRangeDropdownComponent,
      { origin, data: this.buildDateController() },
    );
    await this.dateRef.closed;
    this.dateDropdownOpen.set(false);
    this.dateRef = undefined;
  }

  async openLevels(origin: HTMLElement): Promise<void> {
    if (this.levelsDropdownOpen()) { this.levelsRef?.close(); return; }
    this.closeAllDropdowns();
    this.levelsDropdownOpen.set(true);
    this.levelsRef = this.dropdown.open<LevelsDropdownComponent, LevelsDropdownResult, LevelsDropdownData>(
      LevelsDropdownComponent,
      { origin, data: { active: this.store.activeLevels(), counts: this.store.levelCounts(), total: this.store.allLevelsCount() } },
    );
    const result = await this.levelsRef.closed;
    this.levelsDropdownOpen.set(false);
    this.levelsRef = undefined;
    if (result) this.store.setLevels(result);
  }

  async openServices(origin: HTMLElement): Promise<void> {
    if (this.serviceDropdownOpen()) { this.servicesRef?.close(); return; }
    this.closeAllDropdowns();
    await this.store.loadBackendServices();
    this.serviceDropdownOpen.set(true);
    this.servicesRef = this.dropdown.open<ServicesDropdownComponent, ServicesDropdownResult, ServicesDropdownData>(
      ServicesDropdownComponent,
      { origin, data: {
        selected: this.store.selectedServices(),
        services: this.store.availableServices(),
        counts: this.store.serviceCounts(),
        total: this.store.loadedCount(),   // the services are counted over the rows on the page
      } },
    );
    const result = await this.servicesRef.closed;
    this.serviceDropdownOpen.set(false);
    this.servicesRef = undefined;
    if (result) this.store.setServices(result);
  }

  /** The applied window shares state with the toolbar/URL, so it stays store-owned; the
   *  popover reads it here and writes it back only through these two actions. */
  private buildDateController(): DateDropdownController {
    const s = this.store;
    return {
      presets: this.datePresets,
      timePreset: s.timePreset,
      customFrom: s.customFrom,
      customTo: s.customTo,
      setPreset: (p) => s.setTimePreset(p),
      applyRange: (from, to) => s.applyRange(from, to),
    };
  }

  @HostListener('document:keydown.escape')
  closeDropdownsOnEscape(): void {
    this.closeAllDropdowns();
  }

  private closeAllDropdowns(): void {
    this.levelsRef?.close();
    this.servicesRef?.close();
    this.dateRef?.close();
  }
}
