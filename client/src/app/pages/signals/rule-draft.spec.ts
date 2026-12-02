import { describe, it, expect } from 'vitest';

import { AlertRule } from '../../core/models/alert.model';
import { blankDraft, draftToRequest, ruleToRequest, secondsOf } from './rule-draft';

const base: AlertRule = {
  id: 'r1', name: 'rule', enabled: true, severity: 'Warning', source: 'Log',
  comparator: 'GreaterOrEqual', threshold: 5, window: '00:05:00', for: '00:00:00', cooldown: '00:15:00',
  noData: false, traceMetric: 'ErrorRatePct', channels: [],
};

/**
 * A rule goes back as it came: the editor's form, and the list's enable switch, used to build the
 * request from the fields the form had — and a save erased the rest.
 */
describe('a rule as a request', () => {
  it('keeps what the form does not show: a webhook its headers, a metric rule its labels and group-by', () => {
    const rule: AlertRule = {
      ...base, source: 'Metric', metric: 'kafka.consumer.lag', aggregation: 'max',
      groupBy: ['partition'], labels: { topic: 'payments' },
      channels: [{ type: 'webhook', url: 'https://hooks.example/x', headers: { Authorization: '********' } } as AlertRule['channels'][number]],
    };
    const req = ruleToRequest(rule);
    expect(req.labels).toEqual({ topic: 'payments' });
    expect(req.groupBy).toEqual(['partition']);
    expect((req.channels![0] as unknown as { headers: Record<string, string> }).headers).toEqual({ Authorization: '********' });
  });

  it('sends a log rule that counts with no groups as every log rule went before: no measure, no split', () => {
    const req = ruleToRequest({ ...base, filter: "@l = 'Error'" });
    expect(req.filter).toBe("@l = 'Error'");
    expect(req.measure).toBeUndefined();
    expect(req.groupBy).toBeUndefined();
    expect(req.perGroup).toBeUndefined();
  });

  it('sends a measure and a split when the rule has them', () => {
    const req = draftToRequest({
      ...blankDraft(), name: 'slow', filter: "@service = 'checkout'",
      measureKind: 'Avg', measureProperty: ' Elapsed ', groupBy: ['RequestPath'], perGroup: true, maxGroups: 500,
    });
    expect(req.measure).toEqual({ kind: 'Avg', property: 'Elapsed' });
    expect(req.groupBy).toEqual(['RequestPath']);
    expect(req.perGroup).toBe(true);
    expect(req.maxGroups).toBe(100);   // the server's limit
  });

  it('says Count for a split count: on a log rule a group-by takes effect with a measure', () => {
    const worst = draftToRequest({ ...blankDraft(), name: 'worst', groupBy: ['@service'], perGroup: false });
    expect(worst.measure).toEqual({ kind: 'Count', property: null });
    expect(worst.groupBy).toEqual(['@service']);
  });

  it('does not show a legacy rule\'s unread group-by as a split, and sends it back as the count it is', () => {
    // Saved before measures existed: the API took a group-by on a log rule and never read it.
    const legacy: AlertRule = { ...base, filter: "@l = 'Error'", groupBy: ['@service'] };
    const req = ruleToRequest(legacy);
    expect(req.measure).toBeUndefined();
    expect(req.groupBy).toBeUndefined();
    expect(req.perGroup).toBeUndefined();
  });

  it('reads a TimeSpan as the API writes it', () => {
    expect(secondsOf('00:05:00', 0)).toBe(300);
    expect(secondsOf('1.02:03:04', 0)).toBe(93_784);
    expect(secondsOf(undefined, 42)).toBe(42);
  });
});
