import { Component, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, it, expect, afterEach } from 'vitest';

import { SuggestInputDirective } from '../suggest/suggest-input.directive';
import { TRACEQL_KEYS, TRACEQL_TOKENS, TraceFilterFields, nameCondition, tqlString, traceqlFromFilters } from './traceql';

/** A TraceQL field with the Ctrl+Space popup, as the Traces page and a trace rule's editor have it. */
@Component({
  imports: [SuggestInputDirective],
  template: `<input [appSuggestInput]="tokens" />`,
})
class TraceqlField {
  readonly tokens = TRACEQL_TOKENS as string[];
}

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

  it('writes one HTTP code as an equality, a class in either case, and names what is neither as left out', () => {
    expect(traceqlFromFilters({ ...none, http: '404' }).query).toBe('{ .http.status_code = 404 }');
    expect(traceqlFromFilters({ ...none, http: '2XX' }).query).toBe('{ .http.status_code >= 200 && .http.status_code < 300 }');
    for (const http of ['teapot', '6xx', '5x', ' -1 '])
      expect(traceqlFromFilters({ ...none, http })).toEqual({ query: '', inexactName: null, dropped: ['http'] });
    expect(traceqlFromFilters({ ...none, minMs: 0.5, maxMs: 200, http: 'teapot' })).toEqual({ query: '{ duration <= 200ms }', inexactName: null, dropped: ['min', 'http'] });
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
    // Beside a bound it writes.
    expect(traceqlFromFilters({ ...none, minMs: 200, maxMs: 0.5 }))
      .toEqual({ query: '{ duration >= 200ms }', inexactName: null, dropped: ['max'] });
  });

  it('marks the name: the bar matched a part of it in any case, TraceQL compares it whole', () => {
    expect(traceqlFromFilters({ ...none, name: ' pay ' })).toEqual({ query: '{ name = "pay" }', inexactName: 'pay', dropped: [] });
    expect(nameCondition('say "hi"')).toBe('name = "say \\"hi\\""');
    expect(traceqlFromFilters({ ...none, service: 'web' }).inexactName).toBeNull();
  });

  // The table of the server's TraceQLStringTests.The_literal_of_a_text: it reads each back as the text.
  it('writes any text in double quotes, as the server does: a quote, a backslash and a control character escaped', () => {
    for (const [text, literal] of [
      ['plain',              '"plain"'],
      ['',                   '""'],
      ['say "hi"',           '"say \\"hi\\""'],
      ['it\'s `x`',          '"it\'s `x`"'],
      ['C:\\new',            '"C:\\\\new"'],
      ['a\\',                '"a\\\\"'],
      ['a\\"b',              '"a\\\\\\"b"'],
      ['one\r\n\ttwo',       '"one\\r\\n\\ttwo"'],
      ['\x00\x07\x1f\x7f',   '"\\x00\\x07\\x1f\\x7f"'],
      ['café 😀',            '"café 😀"'],
    ])
      expect([text, tqlString(text)]).toEqual([text, literal]);
    // A service and a name no quote could hold as they are: both go over.
    expect(traceqlFromFilters({ ...none, service: 'svc\\', name: 'a"b\'c`d' }))
      .toEqual({ query: '{ service = "svc\\\\" && name = "a\\"b\'c`d" }', inexactName: 'a"b\'c`d', dropped: [] });
  });

  it('offers the span\'s fields and attributes as split keys, not the duration a measure reads', () => {
    expect(TRACEQL_KEYS.slice(0, 4)).toEqual(['service', 'name', 'kind', 'status']);
    expect(TRACEQL_KEYS).toContain('.http.route');
    expect(TRACEQL_KEYS).not.toContain('duration');
    // The root test is a condition on a span, not a value it carries: nothing to split by.
    expect(TRACEQL_KEYS).not.toContain('nestedSetParent');
    expect(TRACEQL_KEYS.every(k => !['error', '&&', 'ms'].includes(k))).toBe(true);
  });
});

/**
 * The TraceQL vocabulary as the Ctrl+Space popup offers it. The popup completes the word under the
 * caret; an operator is no word, so it is offered only with nothing typed, among the first
 * candidates the popup shows — the regular-expression pair as much as `=`.
 */
describe('the TraceQL vocabulary in the Ctrl+Space popup', () => {
  afterEach(() => TestBed.resetTestingModule());

  /** The candidates the popup shows with the caret at the end of `text`. */
  async function offered(text: string): Promise<string[]> {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(TraceqlField);
    fixture.detectChanges();
    const input = (fixture.nativeElement as HTMLElement).querySelector('input')!;
    input.value = text;
    input.setSelectionRange(text.length, text.length);
    input.dispatchEvent(new KeyboardEvent('keydown', { ctrlKey: true, code: 'Space' }));
    await fixture.whenStable();
    fixture.detectChanges();
    return [...(fixture.nativeElement as HTMLElement).querySelectorAll('.suggest-item')].map(i => i.textContent!.trim());
  }

  it('offers every operator with nothing typed, =~ and !~ among them', async () => {
    const shown = await offered('{ name ');
    for (const op of ['=', '!=', '=~', '!~', '<', '<=', '>', '>=', '&&', '||'])
      expect(shown).toContain(op);
  });

  it('completes the root test from its first letters', async () => {
    expect(await offered('{ nes')).toEqual(['nestedSetParent']);
  });
});
