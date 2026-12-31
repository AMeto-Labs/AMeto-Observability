import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { EventDto } from '../../../../core/models/event.model';
import { EventListRowComponent } from './event-list-row';

/**
 * The row is one line of a fixed height that clips what does not fit: a checkbox standing before
 * the line instead of in it pushed the time, the level and the message out of sight.
 */
describe('EventListRowComponent checkbox', () => {
  const event = { id: '1', '@t': '2026-12-30T08:47:08.984Z', '@mt': 'Order processed', '@l': 'Error' } as EventDto;

  function row(inputs: Record<string, unknown>) {
    TestBed.configureTestingModule({
      imports: [EventListRowComponent],
      providers: [{ provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) }],
    });
    const fixture = TestBed.createComponent(EventListRowComponent);
    fixture.componentRef.setInput('event', event);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  it('stands in the row\u2019s own line', () => {
    const { host } = row({ selectable: true });
    expect(host.querySelector('.ev-main > .ev-tick')).not.toBeNull();
    expect([...host.children].map(e => e.className)).toEqual(['ev-main']);
  });

  it('is not there unless asked for: the trace\u2019s Logs tab has nothing to do with it', () => {
    expect(row({}).host.querySelector('.ev-tick')).toBeNull();
  });

  it('ticks the row without opening it', () => {
    const { fixture, host } = row({ selectable: true });
    let ticks = 0, opened = 0;
    fixture.componentInstance.toggled.subscribe(() => ticks++);
    fixture.componentInstance.selectRequested.subscribe(() => opened++);
    host.querySelector<HTMLInputElement>('.ev-tick')!.click();
    expect([ticks, opened]).toEqual([1, 0]);
  });
});
