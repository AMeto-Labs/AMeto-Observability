import { describe, expect, it } from 'vitest';

import { QueryColumnRole, QueryTableDto } from '../../../core/models/query.model';
import { parseExactJson } from '../../../shared/utils/exact-json';
import { cellOf, chartOf, countOf, csvOf, isNumber, layoutOf, textOf } from './query-cells';

const table = (columns: readonly (string | [string, QueryColumnRole])[], rows: unknown[][], more: Partial<QueryTableDto> = {}): QueryTableDto => ({
  from: '', to: '', kind: 'rows', scanned: rows.length, more: false, partial: false, rows,
  columns: columns.map(c => typeof c === 'string' ? { name: c, role: 'field' as const } : { name: c[0], role: c[1] }),
  ...more,
});

describe('a value in the table', () => {
  it('tells what was not there from what was empty', () => {
    expect(cellOf(null)).toMatchObject({ text: '—', absent: true });
    expect(cellOf('')).toMatchObject({ text: '(empty)', absent: true });
    expect(cellOf(0)).toMatchObject({ text: '0', absent: false });
    expect(cellOf(false)).toMatchObject({ text: 'false', absent: false });
  });

  it('is a trace when it has the form of one', () => {
    const id = 'ab12'.repeat(8);
    expect(cellOf(id)).toMatchObject({ text: 'ab12ab12…ab12', trace: id });
    expect(cellOf(id.slice(1)).trace).toBeNull();
  });

  it('says that a text is a document, and shows it on one line', () => {
    expect(cellOf('<Reply>\n  <Code>13</Code>\n</Reply>')).toMatchObject({ badge: 'xml', text: '<Reply> <Code>13</Code> </Reply>' });
    expect(cellOf('{"a":1}').badge).toBe('json');
    expect(cellOf({ a: 1 })).toMatchObject({ badge: 'json', text: '{"a":1}' });
    expect(cellOf('a < b').badge).toBeNull();
  });

  it('keeps every digit of a number JSON.parse would round', () => {
    const [value] = parseExactJson('[9007199254740993]') as unknown[];
    expect(textOf(value)).toBe('9007199254740993');
    expect(cellOf(value)).toMatchObject({ text: '9007199254740993', badge: null });
    expect(isNumber(value)).toBe(true);
  });
});

describe('a column', () => {
  it('goes to the right when all it has are numbers', () => {
    const layout = layoutOf(table(['n', 'code', 'mixed', 'none'], [[1, '00', 1, null], [2.5, '13', 'x', null], [null, '00', null, null]]));
    expect(layout.map(l => l.numeric)).toEqual([true, false, false, false]);
  });

  it('has amounts for numbers that were logged as texts', () => {
    expect(layoutOf(table(['a'], [['25.000000'], ['-3']]))[0].numeric).toBe(true);
  });
});

describe('the count of an answer', () => {
  it('is in the words of what was grouped by', () => {
    const groups = (key: string, n: number, more: Partial<QueryTableDto> = {}) =>
      countOf(table([[key, 'key'], ['count', 'value']], Array.from({ length: n }, () => ['x', 1]), { kind: 'groups', ...more }));
    expect(groups('@tr', 1)).toBe('1 trace');
    expect(groups('@tr', 2)).toBe('2 traces');
    expect(groups('@service', 2)).toBe('2 services');
    expect(groups('Region', 2)).toBe('2 groups');
    expect(groups('@tr', 2, { groupsFound: 5 })).toBe('2 of 5 traces');
    expect(countOf(table(['a'], [[1], [2]], { more: true }))).toBe('first 2 rows');
  });
});

describe('the CSV of an answer', () => {
  const lines = (t: QueryTableDto) => csvOf(t).replace('\ufeff', '').trimEnd().split('\r\n');

  it('holds every value whole, in quotes where it needs them', () => {
    const long = 'x'.repeat(5_000);
    expect(lines(table(['a', 'b,c'], [[long, 'say "hi", you'], [null, 1.5]]))).toEqual(['a,"b,c"', `${long},"say ""hi"", you"`, ',1.5']);
  });

  it('has no formula a stranger could have logged', () => {
    expect(lines(table(['a'], [['=HYPERLINK("x")'], ['@SUM(A1)'], ['+1'], ['-1'], ['-1+2'], [-5]])).slice(1))
      .toEqual([`"'=HYPERLINK(""x"")"`, `'@SUM(A1)`, `'+1`, '-1', `'-1+2`, '-5']);
  });
});

describe('the chart of an answer', () => {
  it('has a bar for each row, as long as its number is of the largest', () => {
    const chart = chartOf(table([['@service', 'key'], ['count', 'value']], [['api', 10], ['web', 5], ['db', 0]]));
    expect(chart).toMatchObject({ kind: 'bars', label: '@service', value: 'count', left: 0 });
    expect(chart.kind === 'bars' && chart.bars.map(b => b.part)).toEqual([1, 0.5, 0]);
  });

  it('says what it is missing', () => {
    expect(chartOf(table(['a'], []))).toMatchObject({ kind: 'missing' });
    expect(chartOf(table(['a', 'b'], [['x', 'y']]))).toMatchObject({ kind: 'missing', why: expect.stringContaining('numbers') });
    expect(chartOf(table([['count', 'value']], [[5]]))).toMatchObject({ kind: 'missing', why: expect.stringContaining('name its bars') });
  });
});
