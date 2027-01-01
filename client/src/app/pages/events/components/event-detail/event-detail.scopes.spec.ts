import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { ViewPermission } from '../../../../core/models/auth.model';
import { EventDto } from '../../../../core/models/event.model';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { EventDetailComponent } from './event-detail';

/** The ways from a log to its trace, to others and to the metrics around it: for those who may read them. Whoever may not has the rest of the details. */
describe('Event detail — the ways to traces and metrics', () => {
  let fixture: ComponentFixture<EventDetailComponent>;
  const has = signal(0);

  const EVENT = { '@t': '2026-10-01T09:00:00.0000000Z', '@mt': 'x', '@l': 'Information', '@tr': 'ab'.repeat(16), '@sp': 'cd'.repeat(8), id: '1',
                  props: { Region: 'north', Order: { Id: 5 }, Body: '<Reply><Code>13</Code></Reply>' } } as unknown as EventDto;

  const ALL = ViewPermission.Logs | ViewPermission.Traces | ViewPermission.Metrics;
  const boot = async (scopes: number, touch: boolean, phone = false) => {
    has.set(scopes);
    TestBed.configureTestingModule({
      providers: [
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: AuthService, useValue: { can: (p: number) => (has() & p) === p } },
        { provide: ApiService, useValue: new Proxy({}, { get: (_, name) => () => of(name === 'getTrace' ? { spans: [], gap: null } : []) }) },
      ],
    });
    fixture = TestBed.createComponent(EventDetailComponent);
    fixture.componentRef.setInput('event', EVENT);
    fixture.componentRef.setInput('touch', touch);
    fixture.componentRef.setInput('phone', phone);
    await fixture.whenStable();
  };
  /** The items of the menu of a property, or of the root of the document in it. */
  const items = async (property: string, button = '.d-menu-btn') => {
    const row = [...(fixture.nativeElement as HTMLElement).querySelectorAll('.d-prop')].find(p => p.querySelector('.d-prop-k')!.textContent === property)!;
    row.querySelector<HTMLElement>(button)!.click();
    await fixture.whenStable();
    return all('.prop-menu .pm-item, .as-sheet .bs-act');
  };
  const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
  const words = (list: HTMLElement[]) => list.map(i => i.textContent!.trim());
  const find = (list: HTMLElement[]) => list.find(i => i.textContent!.trim() === 'Find in traces');

  beforeEach(() => vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }));
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  });

  for (const touch of [false, true]) {
    const where = touch ? 'the sheet' : 'the menu';

    it(`opens the traces with the value, from ${where}`, async () => {
      const opened: string[] = [];
      vi.stubGlobal('open', (address: string) => { opened.push(decodeURIComponent(address)); return null; });
      await boot(ALL, touch);
      find(await items('Region'))!.click();
      expect(opened).toEqual(['/traces?ql={ .Region = "north" }']);
    });

    it(`is not in ${where} of whoever may not read traces, which has the rest`, async () => {
      await boot(ViewPermission.Logs, touch);
      const list = await items('Region');
      expect([list.length > 2, find(list)]).toEqual([true, undefined]);
    });
  }

  it('is not offered for an object, or for a node of a document', async () => {
    await boot(ALL, false);
    for (const list of [await items('Order'), await items('Body', '.dv-menu')])
      expect([list.length > 2, find(list)]).toEqual([true, undefined]);
  });

  /** The tabs, and the items of the menus of TraceId and of SpanId. */
  const ways = async () => {
    const menus = [];
    for (const name of ['TraceId', 'SpanId']) {
      all(`[aria-label="${name} actions"]`)[0].click();
      await fixture.whenStable();
      menus.push(words(all('.ctx-menu button')));
    }
    return [words(all('.ev-tabs button')), ...menus];
  };

  for (const touch of [false, true]) {
    const where = touch ? 'on a touch screen' : 'on a desktop';

    it(`are the tab of the trace and an item of both ids ${where}`, async () => {
      await boot(ALL, touch);
      expect(await ways()).toEqual([
        ['Overview', 'JSON', 'Trace', 'Metrics'],
        ['Find this TraceId', 'Open in Traces page', 'Copy TraceId'],
        ['Find this SpanId', 'Open parent trace', 'Copy SpanId'],
      ]);
    });

    it(`are not there for whoever may not read traces ${where}: the ids are still found by and copied`, async () => {
      await boot(ViewPermission.Logs | ViewPermission.Metrics, touch);
      expect(await ways()).toEqual([
        ['Overview', 'JSON', 'Metrics'],
        ['Find this TraceId', 'Copy TraceId'],
        ['Find this SpanId', 'Copy SpanId'],
      ]);
    });
  }

  it('have no tab of the metrics for whoever may not read metrics', async () => {
    await boot(ViewPermission.Logs | ViewPermission.Traces, false);
    expect((await ways())[0]).toEqual(['Overview', 'JSON', 'Trace']);
  });

  for (const [name, left] of [['Trace', ViewPermission.Logs | ViewPermission.Metrics], ['Metrics', ViewPermission.Logs | ViewPermission.Traces]] as const)
    it(`give way to the overview when the scope is taken away with the tab open: ${name}`, async () => {
      await boot(ALL, false);
      all('.ev-tabs button').find(b => b.textContent!.trim() === name)!.click();
      await fixture.whenStable();
      expect([words(all('.ev-tabs .active')), all('.ev-card--single').length]).toEqual([[name], 1]);
      has.set(left);
      await fixture.whenStable();
      expect([words(all('.ev-tabs .active')), all('.ev-card--single').length]).toEqual([['Overview'], 0]);
    });

  it('are the TraceId itself on a phone, which is a text for whoever may not read traces', async () => {
    const id = () => all('.d-id').map(e => [e.tagName, e.textContent!.trim()])[0];
    await boot(ALL, true, true);
    expect(id()).toEqual(['A', 'ab'.repeat(16)]);
    TestBed.resetTestingModule();
    await boot(ViewPermission.Logs, true, true);
    expect(id()).toEqual(['SPAN', 'ab'.repeat(16)]);
  });
});
