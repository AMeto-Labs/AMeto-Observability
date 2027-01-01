import { describe, it, expect } from 'vitest';

import { AlertMeasureKind, AlertRule } from '../../core/models/alert.model';
import {
  QUANTILES, RuleDraft, blankDraft, definitionOnly, draftToRequest, fmtCover, fmtThreshold, fmtValue, isTraceCount, isTraceQuery, metricQueryText, newChannel,
  quantileLabel, ruleToDraft, ruleToRequest, secondsOf, traceMeasureText, traceMeasureUnit,
} from './rule-draft';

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

  it('says that its filter is written with escapes, which a page opened before they came does not', () => {
    const rule: AlertRule = { ...base, source: 'Trace', filter: '{ name =~ `\\d+` }', measure: { kind: 'Count' } };
    expect(ruleToRequest(rule)).toMatchObject({ filter: '{ name =~ `\\d+` }', stringEscapes: true });
    expect(definitionOnly(draftToRequest(ruleToDraft(rule))).stringEscapes).toBe(true);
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

/**
 * A trace rule is a TraceQL rule — a filter, a measure and keys — unless it was saved before them:
 * then it keeps its service and statistic, and goes back as it came. A metric rule keeps its
 * label filter and split.
 */
describe('a trace or metric rule as a request', () => {
  const traceql: AlertRule = {
    ...base, source: 'Trace', filter: '{ status = error }', measure: { kind: 'P95', property: null },
    groupBy: ['service', '.http.route'], perGroup: true, maxGroups: 30,
  };

  it('sends a TraceQL rule its filter, measure and keys, and none of the old kind\'s fields', () => {
    const d = ruleToDraft(traceql);
    expect([d.legacyTrace, isTraceQuery(d)]).toEqual([false, true]);
    const req = draftToRequest(d);
    expect(req.filter).toBe('{ status = error }');
    expect(req.measure).toEqual({ kind: 'P95', property: null });
    expect([req.groupBy, req.perGroup, req.maxGroups]).toEqual([['service', '.http.route'], true, 30]);
    expect([req.service, req.traceMetric, req.noData]).toEqual([undefined, undefined, undefined]);
  });

  it('sends a trace rule saved before TraceQL rules back as it was: its service and statistic, nothing it never read', () => {
    // The API took a filter and a group-by on such a rule and never read them.
    const legacy: AlertRule = { ...base, source: 'Trace', service: 'checkout', traceMetric: 'P95Ms', filter: 'stale', groupBy: ['service'], perGroup: true };
    const d = ruleToDraft(legacy);
    expect([d.legacyTrace, isTraceQuery(d), d.groupBy]).toEqual([true, false, []]);
    const req = draftToRequest(d);
    expect([req.service, req.traceMetric]).toEqual(['checkout', 'P95Ms']);
    expect([req.measure, req.filter, req.groupBy, req.perGroup, req.maxGroups]).toEqual([undefined, undefined, undefined, undefined, undefined]);
  });

  it('sends a rule that counts traces its search, and nothing that reads spans', () => {
    const rule: AlertRule = {
      ...base, source: 'Trace', groupBy: [], perGroup: true, maxGroups: 30,
      // Stored beside the search for a release that knows no such rules.
      filter: '{ service = "checkout" && name =~ ".*pay .*" }', measure: { kind: 'Count', property: null },
      traceSearch: { service: 'checkout', name: 'pay ', status: 'Error', minDurationMs: 0.5, maxDurationMs: 900, httpStatus: '5xx' },
    };
    const d = ruleToDraft(rule);
    expect([d.legacyTrace, isTraceQuery(d), isTraceCount(d), d.filter]).toEqual([false, false, true, '']);
    expect(d.traceSearch).toEqual({ service: 'checkout', name: 'pay ', status: 'Error', minMs: 0.5, maxMs: 900, http: '5xx' });
    const req = ruleToRequest(rule);   // as the list's switch sends it
    expect(req.traceSearch).toEqual(rule.traceSearch);
    expect([req.groupBy, req.perGroup, req.maxGroups, req.service, req.traceMetric]).toEqual(Array(5).fill(undefined));
    // What is blank is not asked for, as on the page.
    expect(draftToRequest({ ...d, traceSearch: { service: ' ', name: '', status: '', minMs: null, maxMs: 0, http: '' } }).traceSearch)
      .toEqual({ service: null, name: null, status: null, minDurationMs: null, maxDurationMs: 0, httpStatus: null });
    // A minimum of 0 is one: it is in the address of the page and in the words of the rule.
    expect(draftToRequest({ ...d, traceSearch: { ...d.traceSearch!, minMs: 0 } }).traceSearch!.minDurationMs).toBe(0);
  });

  /**
   * THE PAGE WAS OPEN WHILE THE SERVER WENT BACK TO THE RELEASE BEFORE. That one passes over the search, and a trace rule with
   * neither a filter nor a measure is there an error rate of every service: the list's switch would have made one of it.
   */
  it('sends what is stored beside a search with it, as long as the search is the stored one', () => {
    const near = '{ service = "checkout" && duration >= 200ms }';
    const rule: AlertRule = {
      ...base, source: 'Trace', filter: near, measure: { kind: 'Count', property: null },
      traceSearch: { service: 'checkout', name: null, status: null, minDurationMs: 200, maxDurationMs: null, httpStatus: null },
    };
    const beside = (d: RuleDraft) => { const r = draftToRequest(d); return [r.filter, r.measure]; };
    const d = ruleToDraft(rule);
    expect(beside(d)).toEqual([near, { kind: 'Count', property: null }]);
    expect(beside({ ...d, threshold: 7, name: 'other', windowSeconds: 60 })).toEqual([near, { kind: 'Count', property: null }]);
    // Of every trace the text is empty, and it is the text all the same.
    expect(beside(ruleToDraft({ ...rule, filter: '', traceSearch: {} }))).toEqual(['', { kind: 'Count', property: null }]);

    // Another search: what is stored is not near to it. And given back what it was, it is the stored one again.
    const other = { ...d, traceSearch: { ...d.traceSearch!, minMs: 300 } };
    expect(beside(other)).toEqual([undefined, undefined]);
    expect(beside({ ...other, traceSearch: { ...other.traceSearch, minMs: 200 } })).toEqual([near, { kind: 'Count', property: null }]);
    // A rule that has never been saved has none, and one that measures spans sends its own.
    expect(beside({ ...blankDraft(), source: 'Trace', traceSearch: d.traceSearch })).toEqual([undefined, undefined]);
    expect(beside({ ...d, traceSearch: null, filter: '{ status = error }', measureKind: 'P95' })).toEqual(['{ status = error }', { kind: 'P95', property: null }]);
    expect(beside({ ...d, source: 'Metric' })).toEqual([undefined, undefined]);

    // What is asked about is the search alone.
    const asked = definitionOnly(draftToRequest(d));
    expect([asked.filter, asked.measure, asked.traceSearch]).toEqual([undefined, undefined, rule.traceSearch]);
    expect(definitionOnly(draftToRequest(ruleToDraft(traceql)))).toMatchObject({ filter: traceql.filter, measure: traceql.measure });
  });

  it('says of every other rule that it has no search: without the word, the server keeps the one it has stored', () => {
    const rules: AlertRule[] = [
      base, traceql, { ...base, source: 'Metric', metric: 'x' }, { ...base, source: 'Trace', service: 'checkout', traceMetric: 'P95Ms' },
    ];
    for (const rule of rules) expect([rule.source, JSON.parse(JSON.stringify(ruleToRequest(rule))).traceSearch]).toEqual([rule.source, null]);
    // Nor has a rule of another source one, whatever its draft still holds.
    const log = { ...blankDraft(), name: 'n', traceSearch: { service: 'checkout', name: '', status: '', minMs: null, maxMs: null, http: '' } };
    expect([draftToRequest(log).traceSearch, isTraceCount(log)]).toEqual([null, false]);
  });

  it('makes a new trace rule without a search a TraceQL rule that counts', () => {
    const req = draftToRequest({ ...blankDraft(), name: 'n', source: 'Trace' });
    expect(req.measure).toEqual({ kind: 'Count', property: null });
    expect(req.filter).toBe('');
    expect([req.service, req.traceMetric]).toEqual([undefined, undefined]);
  });

  it('never sends a trace measure a property, nor a TraceQL filter to a metric rule', () => {
    const req = draftToRequest({ ...blankDraft(), name: 'n', source: 'Trace', measureKind: 'Max', measureProperty: 'Elapsed' });
    expect(req.measure).toEqual({ kind: 'Max', property: null });
    const metric = draftToRequest({ ...blankDraft(), name: 'm', source: 'Metric', metric: 'x', filter: '{ status = error }', measureKind: 'Max' });
    expect([metric.filter, metric.measure]).toEqual([undefined, undefined]);
  });

  it('sends a metric rule its label filter and split, and a quantile only with a quantile', () => {
    const rule: AlertRule = {
      ...base, source: 'Metric', metric: 'http_latency', aggregation: 'max', quantile: 0.99,
      labels: { env: 'prod|staging' }, groupBy: ['route'], perGroup: true,
    };
    const req = ruleToRequest(rule);
    expect(req.labels).toEqual({ env: 'prod|staging' });
    expect([req.groupBy, req.perGroup]).toEqual([['route'], true]);
    expect(req.quantile).toBeUndefined();
    expect(ruleToRequest({ ...rule, aggregation: 'quantile' }).quantile).toBe(0.99);
  });

  it('writes a trace measure and its unit as the rule list and the notifications do', () => {
    const kinds: AlertMeasureKind[] = ['Count', 'ErrorRate', 'P95', 'Max', 'Avg'];
    expect(kinds.map(traceMeasureText)).toEqual(['count', 'error rate %', 'p95(duration)', 'max(duration)', 'avg(duration)']);
    expect(kinds.map(traceMeasureUnit)).toEqual(['', '%', 'ms', 'ms', 'ms']);
    expect([traceMeasureText(undefined), traceMeasureUnit(undefined)]).toEqual(['count', '']);
  });

  it('writes a metric rule\'s query as the Metrics page shows it', () => {
    expect(metricQueryText({ metric: 'http_latency', aggregation: 'quantile', quantile: 0.95, labels: { env: 'prod', route: '/a' }, groupBy: ['route'] }))
      .toBe('http_latency · p95 · env=prod, route=/a · group by route');
    expect(metricQueryText({ metric: 'q', aggregation: 'rate', quantile: 0.95, labels: null, groupBy: [] })).toBe('q · rate');
  });

  it('reads a stored aggregation in any case as the one the editor offers, and sends the metric trimmed', () => {
    const d = ruleToDraft({ ...base, source: 'Metric', metric: ' http_latency ', aggregation: 'Quantile', quantile: 0.999 });
    expect([d.aggregation, d.quantile]).toEqual(['quantile', 0.999]);
    expect(draftToRequest(d)).toMatchObject({ metric: 'http_latency', aggregation: 'quantile', quantile: 0.999 });
    expect(ruleToDraft({ ...base, source: 'Metric', metric: 'x' }).aggregation).toBe('last');
  });

  it('names a quantile by its percentile, not rounded to a whole one', () => {
    expect(QUANTILES.map(quantileLabel)).toEqual(['p50', 'p90', 'p95', 'p99']);
    expect([quantileLabel(0.999), quantileLabel(0.975)]).toEqual(['p99.9', 'p97.5']);
    expect(metricQueryText({ metric: 'lat', aggregation: 'quantile', quantile: 0.999, labels: null, groupBy: [] })).toBe('lat · p99.9');
  });

  it('writes how much of a window a span read covers as the notification does, rounded down', () => {
    expect([0.0004, 0.0405, 0.5, 4.25, 9.99, 42.9, 200, 3599.9, 7500, 7200].map(fmtCover))
      .toEqual(['1 ms', '40 ms', '500 ms', '4.2 s', '9.9 s', '42 s', '3 min 20 s', '59 min 59 s', '2 h 5 min', '2 h']);
  });
});
