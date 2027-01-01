import { ComponentFixture, TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { ViewPermission } from '../../../../core/models/auth.model';
import { EventDto } from '../../../../core/models/event.model';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { EventDetailComponent } from './event-detail';

/** "Find in traces" of a property: in the menu, and in the sheet of a touch screen, for those who may read traces. */
describe('Event detail — Find in traces', () => {
  let fixture: ComponentFixture<EventDetailComponent>;

  const EVENT = { '@t': '2026-10-01T09:00:00.0000000Z', '@mt': 'x', '@l': 'Information', id: '1',
                  props: { Region: 'north', Order: { Id: 5 }, Body: '<Reply><Code>13</Code></Reply>' } } as unknown as EventDto;

  const boot = async (scopes: number, touch: boolean) => {
    TestBed.configureTestingModule({
      providers: [
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
        { provide: AuthService, useValue: { can: (p: number) => (scopes & p) === p } },
        { provide: ApiService, useValue: new Proxy({}, { get: () => () => of([]) }) },
      ],
    });
    fixture = TestBed.createComponent(EventDetailComponent);
    fixture.componentRef.setInput('event', EVENT);
    fixture.componentRef.setInput('touch', touch);
    await fixture.whenStable();
  };
  /** The items of the menu of a property, or of the root of the document in it. */
  const items = async (property: string, button = '.d-menu-btn') => {
    const row = [...(fixture.nativeElement as HTMLElement).querySelectorAll('.d-prop')].find(p => p.querySelector('.d-prop-k')!.textContent === property)!;
    row.querySelector<HTMLElement>(button)!.click();
    await fixture.whenStable();
    return [...document.querySelectorAll<HTMLElement>('.prop-menu .pm-item, .as-sheet .bs-act')];
  };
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
      await boot(ViewPermission.Logs | ViewPermission.Traces, touch);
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
    await boot(ViewPermission.Logs | ViewPermission.Traces, false);
    for (const list of [await items('Order'), await items('Body', '.dv-menu')])
      expect([list.length > 2, find(list)]).toEqual([true, undefined]);
  });
});
