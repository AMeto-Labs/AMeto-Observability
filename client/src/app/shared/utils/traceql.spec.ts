import { describe, it, expect } from 'vitest';

import { TRACEQL_KEYS, TraceFilterFields, nameCondition, tqlString, traceqlFromFilters } from './traceql';

const none: TraceFilterFields = { service: '', name: '', status: '', minMs: null, maxMs: null, http: '' };

/**
 * The Traces page's Filter mode, handed to an alert rule as TraceQL: each field in TraceQL's words,
 * or named as left out when this spelling cannot write it. Not the page's set: the page lists traces
 * — by their root span, and a service or an error on any span — and the query matches spans; the
 * editor says so.
 */
describe('a Traces filter as TraceQL', () => {
  it('is empty for no field: every span', () => {
    expect(traceqlFromFilters(none)).toEqual({ query: '', inexactName: null, dropped: [] });
    expect(traceqlFromFilters({ ...none, service: '  ', name: ' ', http: ' ' })).toEqual({ query: '', inexactName: null, dropped: [] });
  });

  it('writes every field in the bar\'s order, joined by &&: durations inclusive, an HTTP class as its range', () => {
    const r = traceqlFromFilters({ service: ' checkout ', name: 'GET /pay', status: 'Error', minMs: 200, maxMs: 900, http: '5xx' });
    expect(r.query).toBe(
      '{ service = "checkout" && status = error && name = "GET /pay" && duration >= 200ms && duration <= 900ms'
      + ' && .http.status_code >= 500 && .http.status_code < 600 }');
  });

  it('writes one HTTP code as an equality, a class in either case, and leaves out what is neither', () => {
    expect(traceqlFromFilters({ ...none, http: '404' }).query).toBe('{ .http.status_code = 404 }');
    expect(traceqlFromFilters({ ...none, http: '2XX' }).query).toBe('{ .http.status_code >= 200 && .http.status_code < 300 }');
    expect(traceqlFromFilters({ ...none, http: 'teapot' }).query).toBe('');
  });

  it('writes a duration in whole milliseconds above 0, and names a bound it cannot write yet: the query is wider by it', () => {
    expect(traceqlFromFilters({ ...none, minMs: 1, maxMs: 2500 }))
      .toEqual({ query: '{ duration >= 1ms && duration <= 2500ms }', inexactName: null, dropped: [] });
    // A minimum of 0 bounds nothing: left out, and the query is exact.
    expect(traceqlFromFilters({ ...none, minMs: 0 })).toEqual({ query: '', inexactName: null, dropped: [] });
    // The search applies "at most 0 ms" and a part of a millisecond (D7) and refuses a negative bound;
    // this spelling writes none of them until the alerts' hand-over does: each is left out, and named.
    expect(traceqlFromFilters({ ...none, maxMs: 0 })).toEqual({ query: '', inexactName: null, dropped: ['max'] });
    for (const ms of [-5, 0.5, 12.5])
      expect(traceqlFromFilters({ ...none, minMs: ms, maxMs: ms })).toEqual({ query: '', inexactName: null, dropped: ['min', 'max'] });
    // Beside a field no quote can hold, in the bar's order, and beside a bound it writes.
    expect(traceqlFromFilters({ ...none, service: 'a"b\'c`d', minMs: 200, maxMs: 0.5 }))
      .toEqual({ query: '{ duration >= 200ms }', inexactName: null, dropped: ['service', 'max'] });
  });

  it('marks the name: the bar matched a part of it in any case, TraceQL compares it whole', () => {
    expect(traceqlFromFilters({ ...none, name: ' pay ' })).toEqual({ query: '{ name = "pay" }', inexactName: 'pay', dropped: [] });
    expect(nameCondition('say "hi"')).toBe(`name = 'say "hi"'`);
    expect(traceqlFromFilters({ ...none, service: 'web' }).inexactName).toBeNull();
  });

  it('quotes a text with the first quote that holds it as the lexer reads it, and none for a text no quote holds', () => {
    expect(tqlString('plain')).toBe('"plain"');
    expect(tqlString('say "hi"')).toBe(`'say "hi"'`);
    expect(tqlString(`it's "x"`)).toBe('`it\'s "x"`');
    expect(tqlString('a"b\'c`d')).toBeNull();
    // A quote after a backslash is the character the backslash keeps, in the value as written: it
    // does not close the string — so a text whose every double quote follows one is held in them.
    expect(tqlString('say \\"hi\\"')).toBe('"say \\"hi\\""');
    expect(tqlString('a\\"b\'c`d')).toBe('"a\\"b\'c`d"');
    expect(tqlString('a"b\\\'c`d')).toBe('\'a"b\\\'c`d\'');
    // After two backslashes it is a quote of its own again: they are one pair.
    expect(tqlString('a\\\\"b')).toBe(`'a\\\\"b'`);
    // A backslash keeps the character after it: inside a text it is the text's own; at its end it
    // takes the closing quote, and the string never closes — unless it is one of a pair.
    expect(tqlString('a\\b')).toBe('"a\\b"');
    expect(tqlString('a\\\\')).toBe('"a\\\\"');
    for (const odd of ['\\', 'a\\', 'a\\\\\\', 'say "hi"\\'])
      expect(tqlString(odd)).toBeNull();
    // A name or a service no quote can hold is left out, not written wrong — and the fields left out are said.
    expect(traceqlFromFilters({ ...none, name: 'a"b\'c`d', status: 'Ok' })).toEqual({ query: '{ status = ok }', inexactName: null, dropped: ['name'] });
    expect(traceqlFromFilters({ ...none, service: 'svc\\', name: 'x' })).toEqual({ query: '{ name = "x" }', inexactName: 'x', dropped: ['service'] });
  });

  it('offers the span\'s fields and attributes as split keys, not the duration a measure reads', () => {
    expect(TRACEQL_KEYS.slice(0, 4)).toEqual(['service', 'name', 'kind', 'status']);
    expect(TRACEQL_KEYS).toContain('.http.route');
    expect(TRACEQL_KEYS).not.toContain('duration');
    expect(TRACEQL_KEYS.every(k => !['error', '&&', 'ms'].includes(k))).toBe(true);
  });
});
