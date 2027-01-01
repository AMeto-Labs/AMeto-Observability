import { Component, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { DefaultUrlSerializer, convertToParamMap } from '@angular/router';
import { describe, it, expect, afterEach } from 'vitest';

import { SuggestInputDirective } from '../suggest/suggest-input.directive';
import {
  NO_FILTERS as none, TRACEQL_KEYS, TRACEQL_TOKENS, TRACEQL_WORD, boundNanos, eventAttribute, filtersFromParams, filtersToParams, listRefuses,
  nameCondition, ruleNameFromFilters, searchWords, tqlPatternString, tqlString, traceqlFromFilters, windowForMinimum,
} from './traceql';
import spellings from './traceql-filter-spellings.json';

/** A TraceQL field with the Ctrl+Space popup, as the Traces page and a trace rule's editor have it. */
@Component({
  imports: [SuggestInputDirective],
  template: `<input [appSuggestInput]="tokens" [suggestPrefixRe]="word" />`,
})
class TraceqlField {
  readonly tokens = TRACEQL_TOKENS as string[];
  readonly word = TRACEQL_WORD;
}

/**
 * The Traces page's Filter mode written as TraceQL: in the history of searches, and where a rule goes on in
 * TraceQL from its fields. The page lists TRACES — by their root span's name, duration and HTTP code, and by a
 * service or an error on any of their spans — and a query matches SPANS: the root's fields go over with the
 * root test, one span a trace; a service goes over without it.
 */
describe('a Traces filter as TraceQL', () => {
  // The table the server's AlertFromTracesMatchTests reads: what the client writes here is what the
  // server is shown to read as the list reads the fields.
  it('writes every row of the table the server reads', () => {
    for (const row of spellings.rows)
      expect([row.fields, traceqlFromFilters({ ...none, ...row.fields })]).toEqual([row.fields, row.query]);
  });

  it('is empty for no field: every span', () => {
    expect(traceqlFromFilters(none)).toBe('');
    expect(traceqlFromFilters({ ...none, service: '  ', name: ' ', http: ' ' })).toBe('');
  });

  it('puts the root test first for a root field, in the bar\'s order after it: durations inclusive, an HTTP class as its range', () => {
    expect(traceqlFromFilters({ ...none, name: 'GET /pay', status: 'Error', minMs: 200, maxMs: 900, http: ' 5xx ' })).toBe(
      '{ nestedSetParent < 0 && status = error && name =~ ".*GET /pay.*" && duration >= 200ms && duration <= 900ms'
        + ' && .http.status_code >= 500 && .http.status_code < 600 }');
    expect(traceqlFromFilters({ ...none, http: '2XX' })).toBe('{ nestedSetParent < 0 && .http.status_code >= 200 && .http.status_code < 300 }');
  });

  it('leaves the root test out beside a service: a service deep in its traces has no root span', () => {
    for (const f of [{ name: 'pay' }, { minMs: 200 }, { maxMs: 0 }, { http: '500' }, { status: 'Error' }, {}])
      expect(traceqlFromFilters({ ...none, ...f, service: 'checkout' })).not.toContain('nestedSetParent');
    expect(traceqlFromFilters({ ...none, service: 'checkout', name: 'pay' })).toBe('{ service = "checkout" && name =~ ".*pay.*" }');
  });

  // The list trims neither a service nor a name (the server's NullIfEmpty): `pay ` lists the roots whose
  // name holds "pay ", not GET /pay. A blank one is none; a status and an HTTP status it trims.
  it('takes a service and a name as the list reads them: spaces around them kept, a blank one none', () => {
    expect(traceqlFromFilters({ ...none, name: 'pay ' })).toBe('{ nestedSetParent < 0 && name =~ ".*pay .*" }');
    expect(traceqlFromFilters({ ...none, name: ' GET /pay ' })).toBe('{ nestedSetParent < 0 && name =~ ".* GET /pay .*" }');
    expect(traceqlFromFilters({ ...none, service: ' checkout ', name: 'pay' })).toBe('{ service = " checkout " && name =~ ".*pay.*" }');
    expect(traceqlFromFilters({ ...none, service: '  ', name: '   ', minMs: 200 })).toBe('{ nestedSetParent < 0 && duration >= 200ms }');
    expect(ruleNameFromFilters({ ...none, service: ' checkout', name: 'pay ' })).toBe('Traces: “pay ”,  checkout');
    expect(ruleNameFromFilters({ ...none, service: '  ', name: '   ', http: ' 5xx ' })).toBe('Traces: 5xx');
  });

  it('writes a status alone as it is, without the root test', () => {
    expect(traceqlFromFilters({ ...none, status: 'Ok' })).toBe('{ status = ok }');
  });

  it('writes a duration as the page sends it — a part of a millisecond, 0, an exponent — and a minimum of 0 as no bound', () => {
    expect(traceqlFromFilters({ ...none, maxMs: 0 })).toBe('{ nestedSetParent < 0 && duration <= 0ms }');
    expect(traceqlFromFilters({ ...none, minMs: 0.000249 })).toBe('{ nestedSetParent < 0 && duration >= 0.000249ms }');
    expect(traceqlFromFilters({ ...none, minMs: 1e-7 })).toBe('{ nestedSetParent < 0 && duration >= 1e-7ms }');
    // At any bound the list leaves out a trace whose root it has not read: the root test stays.
    expect(traceqlFromFilters({ ...none, minMs: 0 })).toBe('{ nestedSetParent < 0 }');
    expect(traceqlFromFilters({ ...none, minMs: 0, maxMs: 12.5 })).toBe('{ nestedSetParent < 0 && duration <= 12.5ms }');
  });

  it('matches a part of the name in any case, with every sign a pattern reads escaped', () => {
    for (const [name, condition] of [
      ['pay',       'name =~ ".*pay.*"'],
      ['a.b',       'name =~ `.*a\\.b.*`'],
      ['1+1=2?',    'name =~ `.*1\\+1=2\\?.*`'],
      ['^(a|b)$',   'name =~ `.*\\^\\(a\\|b\\)\\$.*`'],
      ['{x}',       'name =~ `.*\\{x\\}.*`'],
      ['[v2]*',     'name =~ `.*\\[v2\\]\\*.*`'],
      ['C:\\new',   'name =~ `.*C:\\\\new.*`'],
      // No sign to escape: double quotes, a quote escaped.
      ['say "hi"',  'name =~ ".*say \\"hi\\".*"'],
      // A backtick no backtick string can hold: double quotes, the pattern's backslash escaped.
      ['x`y.z',     'name =~ ".*x`y\\\\.z.*"'],
      ['it\'s',     'name =~ ".*it\'s.*"'],
    ])
      expect([name, nameCondition(name)]).toEqual([name, condition]);
  });

  it('writes a pattern in backticks only when it has a backslash and nothing a backtick string loses', () => {
    expect(tqlPatternString('.*a.*')).toBe('".*a.*"');
    expect(tqlPatternString('a\\.b')).toBe('`a\\.b`');
    expect(tqlPatternString('a\\.`b')).toBe('"a\\\\.`b"');
    expect(tqlPatternString('a\\.\rb')).toBe('"a\\\\.\\rb"');
    // A line feed too: the editor's one-line filter field drops it on its first edit, and the name with it.
    expect(tqlPatternString('a\\.\nb')).toBe('"a\\\\.\\nb"');
    expect(nameCondition('a.\nb')).toBe('name =~ ".*a\\\\.\\nb.*"');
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
    expect(traceqlFromFilters({ ...none, service: 'svc\\', name: 'a"b\'c`d' })).toBe('{ service = "svc\\\\" && name =~ ".*a\\"b\'c`d.*" }');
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
 * THE SEARCH THE LIST REFUSES (D7) goes into no rule — it would count 0 for ever — and into no history
 * entry, where it would replay as an empty list. A bound is read as the server reads the text the page
 * sends (`DurationBound`): in whole nanoseconds, a minimum up and a maximum down.
 */
describe('a Traces filter the list refuses', () => {
  it('reads a bound in whole nanoseconds, as the server does, from the text the page sends', () => {
    expect(boundNanos(0)).toEqual({ atLeast: 0n, atMost: 0n });
    expect(boundNanos(-0)).toEqual({ atLeast: 0n, atMost: 0n });
    expect(boundNanos(0.5)).toEqual({ atLeast: 500_000n, atMost: 500_000n });
    expect(boundNanos(0.000249)).toEqual({ atLeast: 249n, atMost: 249n });
    expect(boundNanos(1.5e-6)).toEqual({ atLeast: 2n, atMost: 1n });
    expect(boundNanos(1e-7)).toEqual({ atLeast: 1n, atMost: 0n });
    expect(boundNanos(1.0000001)).toEqual({ atLeast: 1_000_001n, atMost: 1_000_000n });
    expect(boundNanos(9_223_372_036_854.775)).toEqual({ atLeast: 9_223_372_036_854_775_000n, atMost: 9_223_372_036_854_775_000n });
    expect(boundNanos(9_223_372_036_855)).toBe('too-large');
    expect(boundNanos(1e21)).toBe('too-large');
    expect(boundNanos(-1)).toBe('negative');
    expect(boundNanos(-1e-7)).toBe('negative');
    expect(boundNanos(NaN)).toBeNull();
    expect(boundNanos(Infinity)).toBeNull();
  });

  it('refuses what the list refuses, each in the page\'s own words', () => {
    for (const f of [
      { minMs: 500, maxMs: 200 },                 // a minimum above the maximum
      { minMs: 1.0000001, maxMs: 1.0000002 },     // both inside one nanosecond: no span lasts that long
      { minMs: -5 }, { maxMs: -0.5 },             // negative
      { maxMs: 9_223_372_036_855 },               // past the longest a span can last
      { minMs: NaN },                             // text in the field that is no number
      { status: 'Eror' }, { status: 'warning' },  // off the page's address
      { http: '6xx' }, { http: '600' }, { http: '099' }, { http: 'teapot' }, { http: '5x' },
    ])
      expect([f, listRefuses({ ...none, ...f })]).toEqual([f, true]);
  });

  it('takes the searches the list takes', () => {
    for (const f of [
      {}, { minMs: 200, maxMs: 200 }, { minMs: 0.5, maxMs: 0.5 }, { maxMs: 0 }, { minMs: 0, maxMs: 0 }, { minMs: 1e-7, maxMs: 1e-6 },
      { status: 'unset' }, { status: 'ERROR' }, { http: '5Xx' }, { http: '100' }, { http: '599' }, { name: 'a(', service: 'x' },
      { maxMs: 9_223_372_036_854.775 },
    ])
      expect([f, listRefuses({ ...none, ...f })]).toEqual([f, false]);
  });
});

/**
 * What a link to the page's search says: the button that makes a rule of it, the rule's link back to the traces
 * it counted, and the page's own address.
 */
describe('a Traces filter in the page\'s address', () => {
  const read = (params: Record<string, string>) => filtersFromParams(convertToParamMap(params));

  it('has a name for each field, and null for one that is not set', () => {
    expect(filtersToParams({ service: 'checkout', name: 'pay', status: 'Error', minMs: 200, maxMs: 900.5, http: '5xx' }))
      .toEqual({ svc: 'checkout', name: 'pay', status: 'Error', http: '5xx', min: '200', max: '900.5' });
    expect(filtersToParams(none)).toEqual({ svc: null, name: null, status: null, http: null, min: null, max: null });
  });

  it('carries every bound that bounds something, 0 and a part of a millisecond too, and no text that is no number', () => {
    for (const [ms, text] of [[0, '0'], [0.5, '0.5'], [1e-7, '1e-7'], [NaN, null], [Infinity, null]] as const)
      expect([ms, filtersToParams({ ...none, minMs: ms, maxMs: ms })]).toEqual([ms, { ...filtersToParams(none), min: text, max: text }]);
  });

  it('comes back as the fields it was made of, spaces around a service and a name too', () => {
    for (const fields of [
      none,
      { service: ' checkout', name: 'pay ', status: 'Error', minMs: 0, maxMs: 0.000249, http: '503' },
      { service: 'a"b\'c`d', name: 'GET /pay?x=1&y=%20#z', status: 'Unset', minMs: 1e-7, maxMs: null, http: '5xx' },
    ]) {
      const { svc, name, status, http, min, max } = filtersToParams(fields);
      const sent = Object.fromEntries(Object.entries({ svc, name, status, http, min, max }).filter(([, v]) => v !== null)) as Record<string, string>;
      expect(read(sent)).toEqual(fields);
    }
  });

  // What a notification links to is written by the server, and by the same table its AlertFromTracesMatchTests holds it to.
  it('reads the address of every row of the table as the fields, as a notification has it', () => {
    for (const { fields, address } of spellings.rows) {
      const { queryParamMap } = new DefaultUrlSerializer().parse(`/traces?${address}&range=custom`);
      const blankIsNone = Object.fromEntries(Object.entries(fields).filter(([, v]) => typeof v !== 'string' || v.trim()));
      expect([fields, filtersFromParams(queryParamMap)]).toEqual([fields, { ...none, ...blankIsNone }]);
      expect(queryParamMap.get('range')).toBe('custom');
    }
  });

  it('is read leniently where somebody typed it: a status in any case, a bound that is no number as none', () => {
    expect(read({ status: ' eRROR ', http: ' 5xx ', min: ' 1e3 ', max: 'abc' })).toEqual({ ...none, status: 'Error', http: '5xx', minMs: 1000 });
    for (const blank of ['', ' ', 'NaN', 'Infinity', '5e']) expect([blank, read({ min: blank }).minMs]).toEqual([blank, null]);
    // What the list does not know stands, for the list to refuse in its own words.
    expect(read({ status: 'Eror', http: 'teapot' })).toEqual({ ...none, status: 'Eror', http: 'teapot' });
  });
});

/**
 * The fields in words: in a rule's name, which is the title of its notifications, in the list of rules, and
 * beside the traces it counted.
 */
describe('a rule\'s name from a Traces filter', () => {
  // The words of AlertFromTracesMatchTests and AlertRuleStoreTests, which hold the server's spelling of the same.
  it('says the fields that are set, in the bar\'s order', () => {
    expect(searchWords({ service: 'checkout', name: 'pay', status: 'Error', minMs: 200, maxMs: null, http: '5xx' }))
      .toEqual(['“pay”', 'checkout', 'Error', '≥ 200 ms', '5xx']);
    expect(searchWords({ ...none, status: 'ok', minMs: 200, maxMs: 500 })).toEqual(['OK', '200–500 ms']);
    expect(searchWords(none)).toEqual([]);
  });

  it('names the fields, the span name in quotes', () => {
    expect(ruleNameFromFilters({ ...none, name: 'pay', minMs: 200, http: '5xx' })).toBe('Traces: “pay”, ≥ 200 ms, 5xx');
    expect(ruleNameFromFilters({ ...none, name: 'pay', status: 'Error' })).toBe('Traces: “pay”, Error');
    expect(ruleNameFromFilters({ ...none, service: 'checkout', name: 'pay', status: 'Error' })).toBe('Traces: “pay”, checkout, Error');
    expect(ruleNameFromFilters({ ...none, status: 'Ok' })).toBe('Traces: OK');
    expect(ruleNameFromFilters({ ...none, maxMs: 0.5 })).toBe('Traces: ≤ 0.5 ms');
    expect(ruleNameFromFilters({ ...none, minMs: 1, maxMs: 2.5 })).toBe('Traces: 1–2.5 ms');
    expect(ruleNameFromFilters(none)).toBe('All traces');
  });
});

/**
 * THE WINDOW FOR A LONG MINIMUM. A trace is counted by the start of its root span, which arrives once it has
 * ended: one longer than the window is never counted (AlertTraceRuleTests' trap test). Past half of the 5
 * minutes a new rule watches, the window is twice the minimum, up to a whole minute.
 */
describe('the window for a Traces filter\'s minimum duration', () => {
  it('is twice the minimum, up to a whole minute, past half of 5 minutes', () => {
    expect(windowForMinimum(null)).toBeNull();
    expect(windowForMinimum(150_000)).toBeNull();
    expect(windowForMinimum(150_001)).toBe(360);
    expect(windowForMinimum(200_000)).toBe(420);
    expect(windowForMinimum(600_000)).toBe(1200);
    expect(windowForMinimum(3_600_000)).toBe(7200);
  });

  it('is none past the longest window a rule can hold', () => {
    expect(windowForMinimum(1_073_741_820_000)).toBe(2_147_483_640);
    expect(windowForMinimum(1_073_741_820_001)).toBeNull();
    expect(windowForMinimum(9_223_372_036_854)).toBeNull();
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
    return (await typed(text)).shown;
  }

  async function typed(text: string) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(TraceqlField);
    fixture.detectChanges();
    const input = (fixture.nativeElement as HTMLElement).querySelector('input')!;
    input.value = text;
    input.setSelectionRange(text.length, text.length);
    input.dispatchEvent(new KeyboardEvent('keydown', { ctrlKey: true, code: 'Space' }));
    await fixture.whenStable();
    fixture.detectChanges();
    return { input, shown: [...(fixture.nativeElement as HTMLElement).querySelectorAll('.suggest-item')].map(i => i.textContent!.trim()) };
  }

  it('offers every operator with nothing typed, =~ and !~ among them', async () => {
    const shown = await offered('{ name ');
    for (const op of ['=', '!=', '=~', '!~', '<', '<=', '>', '>=', '&&', '||'])
      expect(shown).toContain(op);
  });

  it('completes the root test from its first letters', async () => {
    expect(await offered('{ nes')).toEqual(['nestedSetParent']);
  });

  it('offers what a span says besides its attributes with nothing typed, and the less common attributes once they are begun', async () => {
    const shown = await offered('{ ');
    expect(shown.length).toBe(40);
    expect(shown.slice(6, 10)).toEqual(['event:name', 'event.exception.type', 'event.exception.message', 'statusMessage']);
    expect(shown).not.toContain('.http.target');
    TestBed.resetTestingModule();
    expect(await offered('{ .http.t')).toEqual(['.http.target']);
  });

  // The colon is in the name: behind `event:` there would be a second one otherwise.
  it('completes event:name from either side of its colon', async () => {
    for (const begun of ['{ event:na', '{ event:', '{ status = error && EVENT:N']) {
      const { input, shown } = await typed(begun);
      expect([begun, shown]).toEqual([begun, ['event:name']]);
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
      expect(input.value).toBe(begun.replace(/event:\w*$/i, 'event:name'));
      TestBed.resetTestingModule();
    }
  });

  it('offers nothing for what stands behind a hyphen in a name: it is no word of its own', async () => {
    expect(await offered('{ event.retry-name')).toEqual([]);
  });
});

/** As the server's lexer reads what stands behind `event.`: letters, digits, underscores, hyphens and dots. */
describe('an attribute of an event as TraceQL', () => {
  it('is named by its key, as its sender writes it', () => {
    for (const key of ['exception.type', 'retry-after', 'attempt', 'Names', 'messaging.batch_id', '2nd', '_x', '-x', 'сумма', 'a..b'])
      expect(eventAttribute(key)).toBe('event.' + key);
  });

  it('cannot be asked for under a key that is no name, nor under the one of the event itself', () => {
    for (const key of ['', 'two words', 'a/b', '.hidden', 'a:b', 'a"b', 'name', 'Name'])
      expect([key, eventAttribute(key)]).toEqual([key, null]);
  });
});
