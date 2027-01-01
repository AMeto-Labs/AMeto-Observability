import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of, throwError } from 'rxjs';
import { describe, it, expect, afterEach, vi } from 'vitest';

import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { AlertRule, AlertStateSnapshot } from '../../core/models/alert.model';
import { SignalsPageComponent } from './signals';

const base: AlertRule = {
  id: 'r', name: 'rule', enabled: true, severity: 'Warning', source: 'Log',
  comparator: 'GreaterOrEqual', threshold: 3, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [],
};

const split: AlertRule = { ...base, id: 'split', name: 'Errors by service', filter: "@l = 'Error'", groupBy: ['@service'], perGroup: true };
const small: AlertRule = { ...base, id: 'small', name: 'Latency share', threshold: 0.005, measure: { kind: 'Avg', property: 'Share' } };

function firing(groups: AlertStateSnapshot['groups'], at = new Date().toISOString()): AlertStateSnapshot {
  return {
    ruleId: 'split', state: 'Firing', lastValue: 5, evaluatedAt: at, groups,
    groupsTotal: groups!.length, groupsFiring: groups!.filter(g => g.state === 'Firing').length, groupsPending: 0,
  };
}
const payments = { id: 'g1', key: ['payments'], label: 'payments', state: 'Firing' as const, value: 5, firingSince: new Date().toISOString() };

/**
 * The rule list: a split rule's groups with their own acknowledgement and silence, what each role
 * may do, an action the server refuses said rather than swallowed, a rule the checks pass by, and
 * the fold the user chose kept as chosen.
 */
describe('the alert rules list', () => {
  afterEach(() => { TestBed.resetTestingModule(); vi.restoreAllMocks(); });

  function setup(opts: { role?: 'admin' | 'manager' | 'viewer'; rules?: AlertRule[]; states?: AlertStateSnapshot[]; api?: Partial<ApiService> } = {}) {
    const role = opts.role ?? 'admin';
    let states = opts.states ?? [];
    const api: Partial<ApiService> = {
      getAlerts: () => of(opts.rules ?? [split]),
      getProposedRules: () => of([]),
      getAlertState: () => of(states),
      ackAlert: vi.fn(() => of(undefined as void)),
      unackAlert: vi.fn(() => of(undefined as void)),
      createAlertSilence: vi.fn(() => of({ id: 's', ruleId: 'split', until: '', createdAt: '' })),
      ...opts.api,
    };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: AuthService, useValue: { isAdmin: signal(role === 'admin'), isManager: signal(role !== 'viewer') } },
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(SignalsPageComponent);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const button = (title: string) => el.querySelector<HTMLButtonElement>(`button[title="${title}"]`);
    return { fixture, page: fixture.componentInstance, el, api, button, setStates: (s: AlertStateSnapshot[]) => { states = s; } };
  }

  it('shows a firing split rule\'s groups, each acknowledged and silenced on its own', () => {
    const prompt = vi.spyOn(window, 'prompt').mockReturnValue('30');
    const { el, api, button } = setup({ states: [firing([payments])] });

    expect(el.querySelector('.groups .g-key')?.textContent).toContain('payments');
    // The cell cuts a long label at its width; the tooltip holds it whole — a cut key's "… #hash" tail tells two groups apart.
    expect(el.querySelector('.groups .g-key')?.getAttribute('title')).toBe('payments');
    button('Acknowledge payments')!.click();
    expect(api.ackAlert).toHaveBeenCalledWith('split', 'g1');

    button('Silence payments')!.click();
    expect(prompt).toHaveBeenCalled();
    expect(api.createAlertSilence).toHaveBeenCalledWith('split', 30, undefined, 'g1');
  });

  it('counts the groups the rule saw and has no room for, past the threshold or quiet', () => {
    const { el, fixture, setStates, page } = setup({ states: [{ ...firing([payments]), groupsOverLimit: 1, groupsNotTracked: 3 }] });
    const note = () => el.querySelector('.groups-note')!.textContent!.replace(/\s+/g, ' ');
    expect(note()).toContain('+1 past the threshold not tracked');
    expect(note()).toContain('2 more seen, not tracked');

    // Every group it does not track is past the threshold: nothing quiet to add.
    setStates([{ ...firing([payments]), groupsOverLimit: 1, groupsNotTracked: 1 }]);
    page.reload();
    fixture.detectChanges();
    expect(note()).toContain('+1 past the threshold not tracked');
    expect(note()).not.toContain('more seen');
  });

  it('says which channels of a rule get nothing, beside what its checks say, and only to an admin how to go and fix it', () => {
    const rules: AlertRule[] = [
      { ...base, id: 'one', name: 'One', channels: [{ type: 'telegram', unreadableSecrets: ['botToken'] }, { type: 'slack' }] },
      { ...base, id: 'two', name: 'Two', channels: [{ type: 'telegram', unreadableSecrets: ['botToken'] }, { type: 'smtp', unreadableSecrets: ['password'] }] },
      { ...base, id: 'fine', name: 'Fine', channels: [{ type: 'telegram' }] },
    ];
    const skipped = { ruleId: 'one', state: 'Ok' as const, lastValue: 0, evaluatedAt: new Date().toISOString(), skipped: { reason: 'busy' as const, since: new Date().toISOString() } };
    const lines = (el: HTMLElement) => [...el.querySelectorAll('.rule-error')].map(e => e.textContent!.replace(/\s+/g, ' ').trim());

    const admin = lines(setup({ rules, states: [skipped] }).el);
    expect(admin).toHaveLength(3);
    expect(admin[0]).toContain('every search slot of the server is busy');
    expect(admin[1]).toBe('Nothing is sent to the rule\'s channel, Telegram: its secret cannot be read. It was encrypted with another master key, '
      + 'or is damaged. Start the server with the old key, or enter it again. Edit to fix');
    expect(admin[2]).toContain('Nothing is sent to the rule\'s channels, Telegram and Email: their secrets cannot be read.');
    TestBed.resetTestingModule();

    const viewer = lines(setup({ rules, role: 'viewer' }).el);
    expect(viewer).toHaveLength(2);
    expect(viewer[0]).not.toContain('Edit to fix');
  });

  it('says what the server refused instead of doing nothing', () => {
    const { fixture, el, button } = setup({
      states: [firing([payments])],
      api: { ackAlert: () => throwError(() => new HttpErrorResponse({ status: 403, error: { error: 'Naming one group of a rule takes the permission to view the rule\'s source.' } })) },
    });
    button('Acknowledge payments')!.click();
    fixture.detectChanges();
    expect(el.querySelector('.action-error')?.textContent?.trim())
      .toBe('The acknowledgement was refused: Naming one group of a rule takes the permission to view the rule\'s source.');
  });

  it('gives each role its own buttons: a viewer opens a rule and nothing more', () => {
    const viewer = setup({ role: 'viewer', states: [firing([payments])] });
    expect(viewer.button('Acknowledge payments')).toBeNull();
    expect(viewer.button('Silence')).toBeNull();
    expect(viewer.button('Delete')).toBeNull();
    expect(viewer.button('Open')).not.toBeNull();
    TestBed.resetTestingModule();

    const manager = setup({ role: 'manager', states: [firing([payments])] });
    expect(manager.button('Acknowledge payments')).not.toBeNull();
    expect(manager.button('Delete')).toBeNull();
    expect(manager.button('Edit')).toBeNull();
  });

  it('says what a silence and a maintenance window let through, to every role, with nothing muted yet', () => {
    for (const role of ['admin', 'viewer'] as const) {
      const { fixture, page, el } = setup({ role, api: { getAlertSilences: () => of([]), getMaintenance: () => of([]) } });
      page.setTab('silences');
      fixture.detectChanges();
      expect([...el.querySelectorAll('.mute-hint')].map(p => [p.previousElementSibling?.classList.contains('sub-hdr'), p.textContent])).toEqual([
        [true, 'A silence mutes a rule\'s notifications. The resolve of an incident announced before it still goes out.'],
        [role === 'viewer', 'Times are UTC. While a window is active, matching rules\' notifications are muted. The resolve of an incident announced before it still goes out.'],
      ]);
      TestBed.resetTestingModule();
    }
  });

  it('tells a viewer with no rules who creates them, rather than to press buttons it does not have', () => {
    const { el } = setup({ role: 'viewer', rules: [] });
    expect(el.querySelector('.panel-empty')?.textContent).toContain('Rules are created by an admin');
    expect(el.querySelector('.panel-empty')?.textContent).not.toContain('New rule');
  });

  it('says that a rule the checks pass by is not checked, and why', () => {
    const since = new Date(Date.now() - 3 * 60_000).toISOString();
    const { el } = setup({ rules: [small], states: [{ ruleId: 'small', state: 'Ok', lastValue: 0, evaluatedAt: since, skipped: { reason: 'busy', since } }] });
    expect(el.querySelector('.rule-error')?.textContent).toContain('Not checked for 3 min: every search slot of the server is busy');
  });

  it('writes the threshold as it was saved', () => {
    const { el } = setup({ rules: [small] });
    expect(el.querySelector('.cond-op')?.textContent?.trim()).toBe('≥ 0.005');
  });

  it('keeps the groups open or folded as the user left them when a group starts to fire', () => {
    const calm = { ...payments, state: 'Ok' as const, firingSince: null };
    const { fixture, page, el, setStates } = setup({ states: [{ ...firing([calm]), state: 'Ok', groupsFiring: 0 }] });
    expect(el.querySelector('.groups')).toBeNull();   // nothing fires: folded

    page.toggleGroups('split');                        // the user opens it
    fixture.detectChanges();
    expect(el.querySelector('.groups')).not.toBeNull();

    setStates([firing([payments])]);                   // a group starts to fire
    page.reload();
    fixture.detectChanges();
    expect(el.querySelector('.groups')).not.toBeNull();

    page.toggleGroups('split');                        // folded by the user while it fires: it stays folded
    fixture.detectChanges();
    expect(el.querySelector('.groups')).toBeNull();
  });
  it('writes a TraceQL rule as its measure over its filter, with its unit; a metric rule with its label filter; an old trace rule as it was', () => {
    const tql: AlertRule = {
      ...base, id: 't', name: 'Slow payments', source: 'Trace', filter: '{ status = error }',
      measure: { kind: 'P95', property: null }, groupBy: ['.http.route'], perGroup: true, threshold: 500,
    };
    // Saved before TraceQL rules, with keys the API took and never read.
    const legacy: AlertRule = { ...base, id: 'l', name: 'Old', source: 'Trace', service: 'checkout', traceMetric: 'P95Ms', groupBy: ['service'], perGroup: true, threshold: 300 };
    const metric: AlertRule = {
      ...base, id: 'm', name: 'Latency', source: 'Metric', metric: 'http_latency', aggregation: 'max',
      labels: { env: 'prod|staging' }, groupBy: ['route'], perGroup: true, threshold: 50,
    };
    const { el } = setup({ rules: [tql, legacy, metric] });
    const cards = [...el.querySelectorAll('.rule-card')];
    const cond = (i: number) => cards[i].querySelector('.rule-cond')!.textContent!.replace(/\s+/g, ' ').trim();

    expect(cond(0)).toContain('p95(duration) where { status = error }');
    expect(cond(0)).toContain('by .http.route');
    expect(cards[0].querySelector('.rule-cond [data-kind="literal"]')?.textContent).toBe('error');
    expect(cards[0].querySelector('.cond-op')?.textContent?.trim()).toBe('≥ 500 ms');
    expect(cards[0].querySelector('.split-pill')).not.toBeNull();

    expect(cond(1)).toContain('checkout · P95Ms');
    expect(cards[1].querySelector('.by')).toBeNull();
    expect(cards[1].querySelector('.cond-op')?.textContent?.trim()).toBe('≥ 300');
    expect(cards[1].querySelector('.split-pill')).toBeNull();

    expect(cond(2)).toContain('max(http_latency) where env=prod|staging');
    expect(cond(2)).toContain('by route');
    expect(cards[2].querySelector('.rule-cond [data-kind="string"]')?.textContent).toBe('prod');
    expect(cards[2].querySelector('.split-pill')).not.toBeNull();
  });

  it('writes a rule that counts traces as the search whose traces it counts', () => {
    const count: AlertRule = {
      ...base, source: 'Trace', threshold: 10, measure: { kind: 'Count', property: null },
      filter: '{ service = "checkout" && status = error && name =~ ".*pay.*" && duration >= 200ms }',   // stored beside the search
      traceSearch: { service: 'checkout', name: 'pay', status: 'Error', minDurationMs: 200, maxDurationMs: null, httpStatus: null },
    };
    const { el, page } = setup({ rules: [{ ...count, id: 'c' }, { ...count, id: 'every', filter: '', traceSearch: {} }] });
    expect(page.condition({ ...count, traceSearch: {} }).what).toBe('traces');
    expect([...el.querySelectorAll('.rule-cond')].map(c => [...c.children].map(part => part.textContent!.trim()))).toEqual([
      ['traces “pay” · checkout · Error · ≥ 200 ms', '≥ 10', 'window 5m'],
      ['traces', '≥ 10', 'window 5m'],
    ]);
    expect(el.querySelector('.split-pill')).toBeNull();
  });

  it('says a trace rule is passed by when reading its spans outruns its share of a check, and what reads fewer', () => {
    const since = new Date(Date.now() - 2 * 60_000).toISOString();
    const tql: AlertRule = { ...base, id: 't', source: 'Trace', filter: '{ status = error }', measure: { kind: 'Count', property: null } };
    const { el } = setup({ rules: [tql], states: [{ ruleId: 't', state: 'Ok', lastValue: 0, evaluatedAt: since, skipped: { reason: 'budget', since } }] });
    const text = el.querySelector('.rule-error')?.textContent?.replace(/\s+/g, ' ') ?? '';
    expect(text).toContain('Not checked for 2 min: reading its spans takes longer than a check may spend on one rule');
    expect(text).toContain('a narrower filter or a shorter window reads fewer');
  });

  it('says a rule whose check fails is passed by, and that the server log says why — not that its store is closed', () => {
    const since = new Date(Date.now() - 3 * 60_000).toISOString();
    const metric: AlertRule = { ...base, id: 'm', source: 'Metric', metric: 'http_latency', aggregation: 'max' };
    const { el } = setup({ rules: [metric], states: [{ ruleId: 'm', state: 'Firing', lastValue: 9, evaluatedAt: since, skipped: { reason: 'failed', since } }] });
    const text = el.querySelector('.rule-error')?.textContent?.replace(/\s+/g, ' ') ?? '';
    expect(text).toContain("Not checked for 3 min: its check fails each time — the server's log says why.");
    expect(text).toContain('The rule keeps its state and cannot fire until it is checked again.');
    expect(text).not.toContain('closed');
    // Nothing the list knows of to fix in the rule.
    expect(el.querySelector('.rule-error .words')).toBeNull();
    expect(el.querySelector('.rule-error .link')).toBeNull();
  });

  describe('a rule its own filter stops', () => {
    const words = 'The regular expression "(.{0,30}){30}timeout" ran longer than 250 ms on one value of 4812 characters, and the query was stopped. '
      + 'A counted repetition inside another one makes a pattern slow; write it without them';
    const tql: AlertRule = { ...base, id: 't', source: 'Trace', filter: '{ .m =~ "(.{0,30}){30}timeout" }', measure: { kind: 'Count', property: null } };
    // The time is the test's own: taken once for all of them, it would be 26 minutes ago by the time a slow run gets to the last.
    const state = (error: string | null): AlertStateSnapshot => {
      const since = new Date(Date.now() - 25 * 60_000).toISOString();
      return { ruleId: 't', state: 'Firing', lastValue: 9, evaluatedAt: since, skipped: { reason: 'failed', since, error } };
    };
    const line = (el: HTMLElement) => el.querySelector('.rule-error')?.textContent?.replace(/\s+/g, ' ').trim();

    it('says why in the filter\'s words, whole, and opens the rule to fix it', () => {
      const { el, page } = setup({ rules: [tql], states: [state(words)] });
      expect(line(el)).toBe(`Not checked for 25 min: its filter stops the check each time. ${words}. `
        + 'The rule keeps its state and cannot fire until it is checked again. Edit to fix');
      expect(el.querySelector('.rule-error .words')?.textContent).toBe(words + '.');
      expect(el.querySelector('.rule-error')?.getAttribute('role')).toBe('status');
      // The minutes grow at every read of the states: the words are not read out again with them.
      expect(el.querySelector('.rule-error')?.getAttribute('aria-atomic')).toBe('false');

      const edit = vi.spyOn(page, 'edit').mockImplementation(() => {});
      el.querySelector<HTMLButtonElement>('.rule-error .link')!.click();
      expect(edit).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ id: 't' }));
    });

    it('offers no edit to a user who may not write rules, and shows the words all the same', () => {
      const { el } = setup({ role: 'manager', rules: [tql], states: [state(words)] });
      expect(line(el)).toBe(`Not checked for 25 min: its filter stops the check each time. ${words}. `
        + 'The rule keeps its state and cannot fire until it is checked again.');
      expect(el.querySelector('.rule-error .link')).toBeNull();
    });

    it('sends a user the server gives no words to the server\'s log', () => {
      const { el } = setup({ role: 'viewer', rules: [tql], states: [state(null)] });
      expect(line(el)).toBe("Not checked for 25 min: its check fails each time — the server's log says why. "
        + 'The rule keeps its state and cannot fire until it is checked again.');
    });
  });

  it('says since when the checks read a rule in part and could not decide it, and that it keeps its state', () => {
    const since = new Date(Date.now() - 5 * 60_000).toISOString();
    const skipped = { reason: 'partial' as const, since };
    const tql: AlertRule = { ...base, id: 't', source: 'Trace', filter: '{ status = error }', measure: { kind: 'Count', property: null }, threshold: 20_000 };
    const log: AlertRule = { ...base, id: 'l', filter: "@l = 'Error'" };
    const count: AlertRule = { ...tql, id: 'c', traceSearch: { status: 'Error' } };
    const { el } = setup({ rules: [tql, log, count], states: [
      { ruleId: 't', state: 'Firing', lastValue: 30_000, evaluatedAt: since, skipped },
      { ruleId: 'l', state: 'Ok', lastValue: 0, evaluatedAt: since, skipped },
      { ruleId: 'c', state: 'Ok', lastValue: 0, evaluatedAt: since, skipped },
    ] });
    const [trace, logs, traces] = [...el.querySelectorAll('.rule-error')].map(e => e.textContent?.replace(/\s+/g, ' ').trim() ?? '');
    expect(trace).toBe('No verdict for 5 min: each check read only part of the window, and that part cannot decide this rule. '
      + 'It keeps its state until a check reads the window whole. A narrower filter or a shorter window reads fewer spans.');
    expect(logs).toBe('No verdict for 5 min: each check read only part of the window, and that part cannot decide this rule. '
      + 'It keeps its state until a check reads the window whole.');
    // The fields do not make the list of a window any shorter to read.
    expect(traces).toBe(`${logs} A shorter window reads fewer traces.`);
  });

  it('says how many of its groups a rule\'s checks leave with no verdict while they decide the others', () => {
    const since = new Date(Date.now() - 5 * 60_000).toISOString();
    const dead: AlertRule = { ...base, id: 'd', source: 'Trace', filter: '{ name = "GET /pay" }', measure: { kind: 'Count', property: null },
      comparator: 'LessThan', threshold: 1, groupBy: ['service'], perGroup: true };
    const state = (ruleId: string, groups: number, groupsTotal?: number): AlertStateSnapshot =>
      ({ ruleId, state: 'Ok', lastValue: 0, evaluatedAt: since, groupsTotal, skipped: { reason: 'partial', since, groups } });
    const { el } = setup({ rules: [dead, { ...dead, id: 'm', name: 'many' }, { ...dead, id: 'u', name: 'untold' }],
      states: [state('d', 1, 10), state('m', 3, 10), state('u', 1)] });
    const texts = [...el.querySelectorAll('.rule-error')].map(e => e.textContent?.replace(/\s+/g, ' ').trim() ?? '');
    const read = 'for 5 min each check has read only part of the window, and that part cannot decide';
    const fewer = ' A narrower filter or a shorter window reads fewer spans.';
    expect(texts).toHaveLength(3);
    expect(texts).toContain(`No verdict on 1 of 10 groups: ${read} it. It keeps its state until a check reads the window whole.${fewer}`);
    expect(texts).toContain(`No verdict on 3 of 10 groups: ${read} them. They keep their state until a check reads the window whole.${fewer}`);
    // A state without the number of groups the rule tracks: how many it left, and no "of".
    expect(texts).toContain(`No verdict on 1 group: ${read} it. It keeps its state until a check reads the window whole.${fewer}`);
  });
});
