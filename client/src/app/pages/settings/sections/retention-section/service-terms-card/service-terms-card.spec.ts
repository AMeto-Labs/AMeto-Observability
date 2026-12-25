import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, beforeEach, afterEach } from 'vitest';

import { AuthService } from '../../../../../core/services/auth.service';
import { RetentionDto } from '../../../../../core/models/retention.model';
import { ServiceTermsStatus, ServiceTermsStatusRow } from '../../../../../core/models/service-terms.model';
import { ServiceTermsCardComponent, daysOf } from './service-terms-card';

/** The policy of the approved board: Debug for 3 days, the other levels for 90. */
const POLICY: RetentionDto = {
  verboseDays: 90, debugDays: 3, informationDays: 90, warningDays: 90,
  errorDays: 90, fatalDays: 90, metricsDays: 30, tracesDays: 14,
};

/** A moment in the browser's own zone, as the server writes it. */
const at = (year: number, month: number, day: number): string => new Date(year, month - 1, day, 9, 15).toISOString();

function row(service: string, over: Partial<ServiceTermsStatusRow> = {}): ServiceTermsStatusRow {
  return {
    service, verboseDays: null, debugDays: null, informationDays: null, warningDays: null,
    errorDays: null, fatalDays: null, storedEvents: 0, oldestEvent: null, ...over,
  };
}

/** The table of the approved board. */
function board(): ServiceTermsStatus {
  return {
    unreadable: false,
    services: [
      row('payments-api', { informationDays: 365, warningDays: 365, errorDays: 365, fatalDays: 365,
                            storedEvents: 48_200_000, oldestEvent: at(2026, 9, 14) }),
      row('gateway', { verboseDays: 1, debugDays: 1, informationDays: 7, warningDays: 30,
                       storedEvents: 212_600_000, oldestEvent: at(2026, 12, 6) }),
      row('kiosk-operator', { debugDays: 1, informationDays: 14, storedEvents: 31_000_000, oldestEvent: at(2026, 11, 29) }),
      row('ameto-mcp', { informationDays: 365, warningDays: 365, errorDays: 365, fatalDays: 365,
                         storedEvents: 412, oldestEvent: at(2026, 11, 18) }),
    ],
  };
}

describe('Settings → Retention: the terms by service card', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<ServiceTermsCardComponent>;
  const admin = signal(true);

  const el = () => fixture.nativeElement as HTMLElement;
  const clean = (s: string | null | undefined) => (s ?? '').replace(/[ \n]+/g, ' ').trim();
  const text = (selector: string) => clean(el().querySelector(selector)?.textContent);
  const lines = () => [...el().querySelectorAll<HTMLElement>('.terms .row')];
  const cells = (line: number) => [...lines()[line].querySelectorAll<HTMLInputElement>('input.days')];
  const services = () => lines().map(l => clean(l.querySelector('.service')?.textContent));
  const saveButton = () => el().querySelector<HTMLButtonElement>('.card-footer .btn.primary')!;
  const addButton = () => el().querySelector<HTMLButtonElement>('.add .btn')!;
  const nameField = () => el().querySelector<HTMLInputElement>('#st-service')!;

  async function mount(answer: ServiceTermsStatus | 'fails' = board(), known: string[] | 'fails' = []): Promise<void> {
    fixture = TestBed.createComponent(ServiceTermsCardComponent);
    fixture.componentRef.setInput('policy', POLICY);
    await fixture.whenStable();
    const req = http.expectOne('/api/retention/services');
    expect(req.request.method).toBe('GET');
    if (answer === 'fails') req.flush('no', { status: 500, statusText: 'Server Error' });
    else req.flush(answer);
    const names = http.expectOne(r => r.url.startsWith('/api/events/services'));
    if (known === 'fails') names.flush('no', { status: 500, statusText: 'Server Error' });
    else names.flush(known);
    await fixture.whenStable();
  }

  async function type(field: HTMLInputElement, value: string): Promise<void> {
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  }

  async function click(target: HTMLElement): Promise<void> {
    target.click();
    await fixture.whenStable();
  }

  async function add(name: string): Promise<void> {
    await type(nameField(), name);
    await click(addButton());
  }

  /** The save the card has just sent. */
  const sent = () => {
    const req = http.expectOne('/api/retention/services');
    expect(req.request.method).toBe('PUT');
    return req;
  };

  beforeEach(() => {
    admin.set(true);
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthService, useValue: { isAdmin: admin } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  // ── What it shows ──────────────────────────────────────────────────────────

  it('shows each listed service with its days, what it has stored and its oldest event', async () => {
    await mount();

    expect(text('.section__title')).toBe('Terms by service');
    expect(text('.sublabel')).toBe(
      'A service listed here keeps its log events for its own number of days. An empty cell uses the term above.');
    expect([...el().querySelectorAll('.terms .head > span')].map(h => clean(h.textContent)))
      .toEqual(['Service', 'VRB', 'DBG', 'INF', 'WRN', 'ERR', 'FTL', 'Stored events', 'Oldest event', '']);
    expect(services()).toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp']);
    expect(cells(0).map(c => c.value)).toEqual(['', '', '365', '365', '365', '365']);
    expect(cells(1).map(c => c.value)).toEqual(['1', '1', '7', '30', '', '']);
    expect(cells(2).map(c => c.value)).toEqual(['', '1', '14', '', '', '']);
    expect(lines().map(l => clean(l.querySelector('.num')?.textContent))).toEqual(['48.2M', '212.6M', '31.0M', '412']);
    expect(lines().map(l => clean(l.querySelector('.muted')?.textContent)))
      .toEqual(['14 Sep 2026', '6 Dec 2026', '29 Nov 2026', '18 Nov 2026']);
    expect(text('.note')).toBe(
      'A shorter term also removes events that are already stored — within a day. ' +
      'A longer term keeps what is still there; it cannot bring back what was removed.');
    expect(el().querySelector('.banner')).toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it('an empty cell shows the term of its level in the policy, and follows it', async () => {
    await mount();

    expect(cells(0).map(c => c.placeholder)).toEqual(['90', '3', '90', '90', '90', '90']);
    expect(cells(1)[1].placeholder).toBe('3');   // a filled cell has it too: it shows once the cell is emptied

    fixture.componentRef.setInput('policy', { ...POLICY, verboseDays: 2, fatalDays: 400 });
    await fixture.whenStable();
    expect(cells(3).map(c => c.placeholder)).toEqual(['2', '3', '90', '90', '90', '400']);

    // Before the policy is loaded there is nothing to show.
    fixture.componentRef.setInput('policy', null);
    await fixture.whenStable();
    expect(cells(0).map(c => c.placeholder)).toEqual(['', '', '', '', '', '']);
  });

  it('names every cell and every row\'s button for somebody who does not see the table', async () => {
    await mount();

    expect(cells(1).map(c => c.getAttribute('aria-label'))).toEqual([
      'gateway: Verbose, days', 'gateway: Debug, days', 'gateway: Information, days',
      'gateway: Warning, days', 'gateway: Error, days', 'gateway: Fatal, days',
    ]);
    expect([...el().querySelectorAll('.remove')].map(b => b.getAttribute('aria-label')))
      .toEqual(['Remove payments-api', 'Remove gateway', 'Remove kiosk-operator', 'Remove ameto-mcp']);
    expect([...el().querySelectorAll('.head .lvl')].map(h => h.getAttribute('aria-label')))
      .toEqual(['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal']);
    expect(el().querySelector('label[for="st-service"]')!.textContent).toBe('Service name');
    expect(nameField().placeholder).toBe('Service name');
  });

  it('marks the service the server keeps its record of AI calls under, and no other', async () => {
    await mount();

    expect(lines().map(l => clean(l.querySelector('.tag')?.textContent))).toEqual(['', '', '', 'AI calls audit']);
  });

  it('a service with nothing stored has no oldest event', async () => {
    await mount({ unreadable: false, services: [row('gateway', { informationDays: 7 })] });

    expect(text('.terms .row .num')).toBe('0');
    expect(text('.terms .row .muted')).toBe('—');
  });

  it('says so when no service has a term of its own', async () => {
    await mount({ unreadable: false, services: [] });

    expect(lines()).toEqual([]);
    expect(text('.terms .none')).toBe('No service has a term of its own.');
    expect(el().querySelector('.terms .head')).not.toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it('says that the saved table could not be read, and what that means until it is saved again', async () => {
    await mount({ unreadable: true, services: [] });

    expect(text('.banner.err')).toBe(
      'The saved terms by service could not be read. Until the table is saved again no log events are removed ' +
      'for a term — the terms above included.');
    expect(el().querySelector('.banner')!.getAttribute('role')).toBe('alert');

    // Saving it again is what takes the sentence away.
    await click(saveButton());
    sent().flush({ unreadable: false, services: [] });
    await fixture.whenStable();
    expect(el().querySelector('.banner')).toBeNull();
  });

  it('says that the table could not be loaded', async () => {
    await mount('fails');

    expect(text('.sublabel.err')).toBe('The terms by service could not be loaded.');
    expect(el().querySelector('.terms')).toBeNull();
    expect(el().querySelector('.card-footer')).toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it('is loading until the table has come', async () => {
    fixture = TestBed.createComponent(ServiceTermsCardComponent);
    await fixture.whenStable();

    expect([...el().querySelectorAll('.sublabel')].map(s => clean(s.textContent)).at(-1)).toBe('Loading…');
    expect(el().querySelector('.terms')).toBeNull();

    http.expectOne('/api/retention/services').flush(board());
    http.expectOne(r => r.url.startsWith('/api/events/services')).flush([]);
    await fixture.whenStable();
    expect(el().querySelector('.terms')).not.toBeNull();
  });

  // ── Adding and removing ────────────────────────────────────────────────────

  it('adds a service at the end with every cell empty, and is unsaved', async () => {
    await mount();

    await add('  billing  ');

    expect(services()).toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp', 'billing']);
    expect(cells(4).map(c => c.value)).toEqual(['', '', '', '', '', '']);
    expect(clean(lines()[4].querySelector('.num')?.textContent)).toBe('—');
    expect(clean(lines()[4].querySelector('.muted')?.textContent)).toBe('—');
    expect(nameField().value).toBe('');
    expect(fixture.componentInstance.dirty()).toBe(true);

    // The name as it is saved: without the spaces typed around it.
    await click(saveButton());
    const req = sent();
    expect(req.request.body.services.map((s: { service: string }) => s.service))
      .toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp', 'billing']);
    req.flush(board());
    await fixture.whenStable();
  });

  it('adds on Enter in the name field', async () => {
    await mount();
    await type(nameField(), 'billing');

    const submit = new Event('submit', { cancelable: true });
    el().querySelector<HTMLFormElement>('form.add')!.dispatchEvent(submit);
    await fixture.whenStable();

    expect(services().at(-1)).toBe('billing');
    expect(submit.defaultPrevented).toBe(true);   // or the browser would load the page again
  });

  it('does not add a service that is already in the table', async () => {
    await mount();

    await add('gateway');

    expect(services()).toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp']);
    expect(text('.save-error')).toBe('gateway is already in the table.');
    expect(fixture.componentInstance.dirty()).toBe(false);

    // Another name is taken, and the sentence goes. A name is its letters as typed: case tells services apart.
    await add('Gateway');
    expect(services().at(-1)).toBe('Gateway');
    expect(el().querySelector('.save-error')).toBeNull();
  });

  it('has nothing to add until a name is typed', async () => {
    await mount();

    expect(addButton().disabled).toBe(true);
    await type(nameField(), '   ');
    expect(addButton().disabled).toBe(true);
    await type(nameField(), 'billing');
    expect(addButton().disabled).toBe(false);
  });

  it('offers the services seen lately that are not in the table yet', async () => {
    await mount(board(), ['billing', 'gateway', 'reports']);
    const offered = () => [...el().querySelectorAll<HTMLOptionElement>('#st-known option')].map(o => o.value);

    expect(nameField().getAttribute('list')).toBe('st-known');
    expect(offered()).toEqual(['billing', 'reports']);

    await add('reports');
    expect(offered()).toEqual(['billing']);
    await click(el().querySelectorAll<HTMLElement>('.remove')[1]);   // gateway leaves the table
    expect(offered()).toEqual(['billing', 'gateway']);
  });

  it('works with no list of services to offer', async () => {
    await mount(board(), 'fails');

    expect(el().querySelectorAll('#st-known option').length).toBe(0);
    await add('billing');
    expect(services().at(-1)).toBe('billing');
  });

  it('removes a row, and a row added and removed again is no edit', async () => {
    await mount();

    await click(el().querySelectorAll<HTMLElement>('.remove')[1]);
    expect(services()).toEqual(['payments-api', 'kiosk-operator', 'ameto-mcp']);
    expect(cells(1).map(c => c.value)).toEqual(['', '1', '14', '', '', '']);
    expect(fixture.componentInstance.dirty()).toBe(true);

    await mountAgain();
    await add('billing');
    expect(fixture.componentInstance.dirty()).toBe(true);
    await click(el().querySelectorAll<HTMLElement>('.remove')[4]);
    expect(services()).toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp']);
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it('takes one service put in the place of another, cell for cell, as an edit', async () => {
    await mount({
      unreadable: false,
      services: [row('gateway', { informationDays: 7, storedEvents: 5, oldestEvent: at(2026, 12, 6) })],
    });

    await click(el().querySelector<HTMLElement>('.remove')!);
    await add('billing');
    await type(cells(0)[2], '7');

    expect(services()).toEqual(['billing']);
    expect(cells(0).map(c => c.value)).toEqual(['', '', '7', '', '', '']);
    expect(fixture.componentInstance.dirty()).toBe(true);
  });

  async function mountAgain(): Promise<void> {
    fixture.destroy();
    await mount();
  }

  it('an edit taken back is no edit, and a space beside a number is none either', async () => {
    await mount();

    await type(cells(1)[2], '14');
    expect(fixture.componentInstance.dirty()).toBe(true);
    await type(cells(1)[2], '7');
    expect(fixture.componentInstance.dirty()).toBe(false);
    await type(cells(1)[2], ' 7 ');
    expect(fixture.componentInstance.dirty()).toBe(false);
    await type(cells(1)[4], '  ');
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  // ── Saving ─────────────────────────────────────────────────────────────────

  it('saves the whole table in its order, an empty cell as none, and shows what the server answers', async () => {
    await mount();
    await type(cells(1)[2], ' 14 ');
    await type(cells(0)[5], '');
    await add('billing');
    await type(cells(4)[1], '2');

    await click(saveButton());
    expect(saveButton().disabled).toBe(true);
    expect(clean(saveButton().textContent)).toBe('Saving…');
    const req = sent();
    expect(req.request.body).toEqual({
      services: [
        { service: 'payments-api', verboseDays: null, debugDays: null, informationDays: 365, warningDays: 365, errorDays: 365, fatalDays: null },
        { service: 'gateway', verboseDays: 1, debugDays: 1, informationDays: 14, warningDays: 30, errorDays: null, fatalDays: null },
        { service: 'kiosk-operator', verboseDays: null, debugDays: 1, informationDays: 14, warningDays: null, errorDays: null, fatalDays: null },
        { service: 'ameto-mcp', verboseDays: null, debugDays: null, informationDays: 365, warningDays: 365, errorDays: 365, fatalDays: 365 },
        { service: 'billing', verboseDays: null, debugDays: 2, informationDays: null, warningDays: null, errorDays: null, fatalDays: null },
      ],
    });

    const answer = board();
    answer.services[1].informationDays = 14;
    answer.services[0].fatalDays = null;
    answer.services.push(row('billing', { debugDays: 2, storedEvents: 1_500, oldestEvent: at(2026, 12, 20) }));
    req.flush(answer);
    await fixture.whenStable();

    expect(saveButton().disabled).toBe(false);
    expect(clean(saveButton().textContent)).toBe('Save');
    expect(cells(1)[2].value).toBe('14');
    expect(clean(lines()[4].querySelector('.num')?.textContent)).toBe('1.5K');
    expect(clean(lines()[4].querySelector('.muted')?.textContent)).toBe('20 Dec 2026');
    expect(el().querySelector('.save-error')).toBeNull();
    expect(fixture.componentInstance.dirty()).toBe(false);
  });

  it.each(['0', '36501', '1.5', '-3', 'a week', '123456', '1e2'])(
    'does not send a cell of "%s": it says which cell takes what, and marks it', async value => {
      await mount();
      await type(cells(2)[3], value);

      await click(saveButton());

      http.expectNone(r => r.method === 'PUT');
      expect(text('.save-error')).toBe('kiosk-operator: Warning takes 1–36 500 days, or nothing to use the term above.');
      expect(el().querySelector('.save-error')!.getAttribute('role')).toBe('alert');
      expect([...el().querySelectorAll('input[aria-invalid="true"]')]).toEqual([cells(2)[3]]);

      // Typing in the cell takes the mark off; the next save says whether it is right now.
      await type(cells(2)[3], '36500');
      expect(el().querySelector('input[aria-invalid="true"]')).toBeNull();
      await click(saveButton());
      expect(sent().request.body.services[2].warningDays).toBe(36_500);
    });

  it('sends the shortest and the longest term there is', async () => {
    await mount();
    await type(cells(0)[0], '1');
    await type(cells(0)[1], '36500');

    await click(saveButton());

    const body = sent().request.body;
    expect([body.services[0].verboseDays, body.services[0].debugDays]).toEqual([1, 36_500]);
  });

  it('names the first wrong cell of several, in the table\'s order', async () => {
    await mount();
    await type(cells(3)[0], '0');
    await type(cells(1)[5], 'x');
    await type(cells(1)[4], '99999');

    await click(saveButton());

    http.expectNone(r => r.method === 'PUT');
    expect(text('.save-error')).toBe('gateway: Error takes 1–36 500 days, or nothing to use the term above.');
    expect([...el().querySelectorAll('input[aria-invalid="true"]')]).toEqual([cells(1)[4]]);
  });

  it('shows why the server refused a save, marks the cell it names, and stays unsaved', async () => {
    await mount();
    await type(cells(1)[3], '45');

    await click(saveButton());
    sent().flush(
      { error: 'warningDays must be between 1 and 36500', field: 'services[1].warningDays' },
      { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(text('.save-error')).toBe('warningDays must be between 1 and 36500');
    expect([...el().querySelectorAll('input[aria-invalid="true"]')]).toEqual([cells(1)[3]]);
    expect(cells(1)[3].value).toBe('45');
    expect(saveButton().disabled).toBe(false);
    expect(fixture.componentInstance.dirty()).toBe(true);

    // A mark is its own cell's: typing in another leaves it.
    await type(cells(1)[2], '8');
    expect([...el().querySelectorAll('input[aria-invalid="true"]')]).toEqual([cells(1)[3]]);
    await type(cells(0)[3], '8');
    expect([...el().querySelectorAll('input[aria-invalid="true"]')]).toEqual([cells(1)[3]]);

    // Sent again as it is, the save takes the mark with it: it is the last answer's, not this one's.
    await click(saveButton());
    expect(el().querySelectorAll('input[aria-invalid="true"]').length).toBe(0);
    sent().flush(board());
    await fixture.whenStable();
  });

  it.each([
    ['services[1].service', 'a refusal that names a row and no cell'],
    ['services', 'a refusal of the whole table'],
    ['services[1].metricsDays', 'a refusal that names a cell the table does not have'],
    [undefined, 'a refusal that names nothing'],
  ])('marks no cell for %s — %s', async (field, _why) => {
    await mount();
    await type(cells(1)[3], '45');

    await click(saveButton());
    sent().flush({ error: 'the table is refused', field }, { status: 400, statusText: 'Bad Request' });
    await fixture.whenStable();

    expect(text('.save-error')).toBe('the table is refused');
    expect(el().querySelector('input[aria-invalid="true"]')).toBeNull();
  });

  it('says so when a save fails with no reason given', async () => {
    await mount();
    await type(cells(1)[3], '45');

    await click(saveButton());
    sent().flush('gone', { status: 502, statusText: 'Bad Gateway' });
    await fixture.whenStable();

    expect(text('.save-error')).toBe('Failed to save the terms by service.');
    expect(saveButton().disabled).toBe(false);
    expect(fixture.componentInstance.dirty()).toBe(true);
  });

  it('a save that goes through takes the last refusal away', async () => {
    await mount();
    await type(cells(1)[3], '0');
    await click(saveButton());
    expect(el().querySelector('.save-error')).not.toBeNull();

    await type(cells(1)[3], '45');
    await click(saveButton());
    expect(el().querySelector('.save-error')).toBeNull();   // gone as the save is sent, not when it answers
    const answer = board();
    answer.services[1].warningDays = 45;
    sent().flush(answer);
    await fixture.whenStable();

    expect(el().querySelector('.save-error')).toBeNull();
    expect(el().querySelector('input[aria-invalid="true"]')).toBeNull();
  });

  it('removing a row takes its mark and its sentence with it', async () => {
    await mount();
    await type(cells(1)[3], '0');
    await click(saveButton());
    expect(el().querySelector('input[aria-invalid="true"]')).not.toBeNull();

    await click(el().querySelectorAll<HTMLElement>('.remove')[1]);

    expect(el().querySelector('input[aria-invalid="true"]')).toBeNull();
    expect(el().querySelector('.save-error')).toBeNull();
  });

  // ── Somebody who may not change it ─────────────────────────────────────────

  it('shows the table to somebody who may not change it, with nothing to change', async () => {
    admin.set(false);
    await mount();

    expect(services()).toEqual(['payments-api', 'gateway', 'kiosk-operator', 'ameto-mcp']);
    expect(cells(1).map(c => c.value)).toEqual(['1', '1', '7', '30', '', '']);
    expect(lines().flatMap((_, i) => cells(i)).every(c => c.disabled)).toBe(true);
    expect(el().querySelector('.remove')).toBeNull();
    expect(el().querySelector('.add')).toBeNull();
    expect(el().querySelector('.card-footer')).toBeNull();
    expect(text('.note')).toContain('A shorter term also removes events that are already stored');
  });

  it('an administrator\'s cells can be typed in', async () => {
    await mount();

    expect(lines().flatMap((_, i) => cells(i)).some(c => c.disabled)).toBe(false);
  });

  // ── The days a cell means ──────────────────────────────────────────────────

  it('reads a cell as whole days of 1 to 36 500, nothing as none, and anything else as neither', () => {
    expect(daysOf('')).toBeNull();
    expect(daysOf('   ')).toBeNull();
    expect(daysOf('1')).toBe(1);
    expect(daysOf(' 365 ')).toBe(365);
    expect(daysOf('36500')).toBe(36_500);
    expect(daysOf('007')).toBe(7);
    for (const wrong of ['0', '00', '36501', '99999', '100000', '1.0', '1,5', '-1', '+1', '1e3', '0x10', '7d', '٣'])
      expect(daysOf(wrong), wrong).toBeUndefined();
  });
});
