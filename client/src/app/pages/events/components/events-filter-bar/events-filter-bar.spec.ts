import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { NEVER, Subject, of } from 'rxjs';
import { describe, it, expect, beforeEach, afterEach } from 'vitest';

import { EventsFilterBarComponent } from './events-filter-bar';
import { EventsStore } from '../../store/events.store';
import { ApiService } from '../../../../core/services/api.service';
import { EventDto } from '../../../../core/models/event.model';

/**
 * The filter bar's level chips and its Chart button (design canvas, page "logs-calm"). The chips
 * say by their classes what the stylesheet draws: which are on, which count nothing, and whether
 * only a few are left on.
 */
describe('the Logs filter bar', () => {
  let store: InstanceType<typeof EventsStore>;
  let el: HTMLElement;
  let counts: Subject<never>;
  let settle: () => Promise<void>;

  const row = (id: string, level: string): EventDto => ({ id, '@t': '2026-10-01T09:00:00Z', '@mt': 'm', '@l': level });
  const chip = (name: string) => [...el.querySelectorAll<HTMLElement>('.lc-chip')].find(c => c.textContent!.trim().startsWith(name))!;
  const chart = () => el.querySelector<HTMLButtonElement>('.fb-chart')!;

  beforeEach(async () => {
    localStorage.clear();
    counts = new Subject<never>();
    const api: Partial<ApiService> = {
      streamEvents: () => of(row('1', 'Information'), row('2', 'Information'), row('3', 'Error')),
      streamLive: () => NEVER,
      aggregate: () => NEVER,
      streamEventCounts: () => counts,
      getServiceNames: () => of([]),
      recordSearch: () => of(undefined as void),
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        EventsStore,
      ],
    });
    store = TestBed.inject(EventsStore);
    const fixture = TestBed.createComponent(EventsFilterBarComponent);
    el = fixture.nativeElement;
    settle = async () => { fixture.detectChanges(); await fixture.whenStable(); };
    store.loadEvents();
    await settle();
  });

  afterEach(() => { TestBed.resetTestingModule(); localStorage.clear(); });

  it('marks the levels that count nothing, and presses every chip while every level is on', () => {
    expect(chip('ALL').classList.contains('active')).toBe(true);
    expect(chip('INF').textContent!.replace(/\s+/g, ' ').trim()).toBe('INF 2');
    expect(['VRB', 'DBG', 'INF', 'WRN', 'ERR', 'FTL'].filter(l => chip(l).classList.contains('zero')))
      .toEqual(['VRB', 'DBG', 'WRN', 'FTL']);
    expect([...el.querySelectorAll('.lc-chip')].every(c => c.getAttribute('aria-pressed') === 'true')).toBe(true);
    expect(el.querySelector('.lc-chips')!.classList.contains('few')).toBe(false);
  });

  it('switches one level off without lighting the five that stay, and lights a few that are picked', async () => {
    chip('INF').click();
    await settle();
    expect(chip('INF').getAttribute('aria-pressed')).toBe('false');
    expect(chip('INF').classList.contains('active')).toBe(false);
    expect(chip('ALL').classList.contains('active')).toBe(false);
    expect(el.querySelector('.lc-chips')!.classList.contains('few')).toBe(false);

    store.setLevels(new Set(['Warning', 'Error']));
    await settle();
    expect(el.querySelector('.lc-chips')!.classList.contains('few')).toBe(true);
    expect(['VRB', 'DBG', 'INF', 'WRN', 'ERR', 'FTL'].filter(l => chip(l).classList.contains('active'))).toEqual(['WRN', 'ERR']);
  });

  it('opens and closes the chart, and says when there is no count to draw', async () => {
    expect(chart().getAttribute('aria-expanded')).toBe('false');
    chart().click();
    await settle();
    expect(store.chartOpen()).toBe(true);
    expect(chart().getAttribute('aria-expanded')).toBe('true');
    expect(chart().title).toBe('Hide the count over time');
    chart().click();
    await settle();
    expect(store.chartOpen()).toBe(false);

    counts.error(new Error('down'));
    await settle();
    expect(chart().classList.contains('failed')).toBe(true);
    expect(chart().title).toBe('Could not count the events');
  });

  it('has neither chips nor a chart for an aggregation', async () => {
    store.applyFilter('select count(*) group by @l');
    await settle();
    expect(el.querySelector('.lc-chip, .fb-chart')).toBeNull();
  });
});
