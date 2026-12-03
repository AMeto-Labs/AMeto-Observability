import { describe, it, expect } from 'vitest';

import { AlertRule } from '../../core/models/alert.model';
import { blankDraft, definitionOnly, draftToRequest, fmtThreshold, fmtValue, newChannel, ruleToRequest, secondsOf } from './rule-draft';

/** One stored channel of every kind, as GET answers it — secrets masked, each with its place. */
const EVERY_KIND = [
  { type: 'webhook', ref: 0, url: 'https://hooks.example/x', headers: { Authorization: '********' }, escalationOnly: false, minSeverity: 'Critical' },
  { type: 'smtp', ref: 1, host: 'smtp.example', port: 465, useSsl: true, username: 'ops', password: '********', from: 'a@example', to: 'b@example', escalationOnly: true },
  { type: 'telegram', ref: 2, botToken: '********', chatId: '42', escalationOnly: false },
  { type: 'slack', ref: 3, webhookUrl: '********', escalationOnly: false },
  { type: 'discord', ref: 4, webhookUrl: '********', escalationOnly: false },
  { type: 'teams', ref: 5, webhookUrl: '********', escalationOnly: false },
  { type: 'pagerduty', ref: 6, routingKey: '********', escalationOnly: false },
  {
    type: 'httpflow', ref: 7, escalationOnly: false,
    steps: [{ name: 'post', method: 'POST', url: 'https://flow.example/{{secret.TOKEN}}', headers: [{ key: 'X-Id', value: '{{alert.name}}' }],
              bodyType: 'json', body: '{"v":{{alert.value}}}', extracts: [{ var: 'id', source: 'json', expr: '$.id' }] }],
    secrets: { TOKEN: '********' },
  },
] as unknown as AlertRule['channels'];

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

  it('sends every kind of channel back whole — each field, its masked secrets and its place in the stored rule', () => {
    const req = ruleToRequest({ ...base, channels: EVERY_KIND });
    const sent = req.channels as unknown as Record<string, unknown>[];
    expect(sent.map(c => c['type'])).toEqual(['webhook', 'smtp', 'telegram', 'slack', 'discord', 'teams', 'pagerduty', 'httpflow']);
    expect(sent.map(c => c['ref'])).toEqual([0, 1, 2, 3, 4, 5, 6, 7]);
    expect(sent[0]).toMatchObject({ url: 'https://hooks.example/x', headers: { Authorization: '********' }, minSeverity: 'Critical' });
    expect(sent[1]).toMatchObject({ host: 'smtp.example', port: 465, useSsl: true, username: 'ops', password: '********', from: 'a@example', to: 'b@example', escalationOnly: true });
    expect(sent[2]).toMatchObject({ botToken: '********', chatId: '42' });
    expect(sent.slice(3, 6).map(c => c['webhookUrl'])).toEqual(['********', '********', '********']);
    expect(sent[6]).toMatchObject({ routingKey: '********' });
    expect(sent[7]).toMatchObject({
      secrets: { TOKEN: '********' },
      steps: [{ name: 'post', method: 'POST', url: 'https://flow.example/{{secret.TOKEN}}', headers: [{ key: 'X-Id', value: '{{alert.name}}' }],
                bodyType: 'json', body: '{"v":{{alert.value}}}', extracts: [{ var: 'id', source: 'json', expr: '$.id' }] }],
    });
  });

  it('marks a channel added in the editor as matching no stored one', () => {
    const req = draftToRequest({ ...blankDraft(), name: 'n', channels: [newChannel('slack')] });
    expect((req.channels![0] as unknown as { ref: number }).ref).toBe(-1);
  });

  it('sends validate and the preview the definition only: no channel, no template', () => {
    const req = definitionOnly(ruleToRequest({ ...base, channels: EVERY_KIND, template: '{{name}}' }));
    expect([req.channels, req.template]).toEqual([[], undefined]);
  });

  it('writes a threshold as it is, and a small value with the digits it needs', () => {
    expect([fmtThreshold(0.005), fmtThreshold(1.2345), fmtThreshold(1500)]).toEqual(['0.005', '1.2345', '1,500']);
    expect([fmtValue(0.0042), fmtValue(12.345), fmtValue(null)]).toEqual(['0.0042', '12.35', '—']);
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
