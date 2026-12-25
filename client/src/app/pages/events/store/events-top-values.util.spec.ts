import { AggregationDto } from '../../../core/models/event.model';
import {
  TOP_VALUES_DRAWER, TOP_VALUES_SHEET, topValueCondition, topValueLiteral, topValuesFooter,
  topValuesHint, topValuesQuery, topValuesScope, topValuesTable, topValuesView,
} from './events-top-values.util';

/** The board's numbers ("LogsNext-top-values"): fourteen providers and the events that name none. */
const BOARD: [string | null, number][] = [
  ['halyk', 1961], ['kaspi', 1294], ['visa-direct', 566], ['forte', 370], ['jusan', 162], ['bcc', 85],
  ['freedom', 39], ['eurasian', 21], ['rbk', 14], ['altyn', 9], ['nurbank', 3], ['otbasy', 2], ['home', 2], ['zaman', 1],
  [null, 7902],
];

function answer(rows: [string | null, number | null][], more: Partial<AggregationDto> = {}): AggregationDto {
  return {
    from: '2026-12-13T00:00:00.0000000Z', to: '2026-12-14T00:00:00.0000000Z',
    keyColumns: ['Provider'], valueColumns: ['count'],
    rows: rows.map(([key, n]) => ({ key: [key], values: [n] })),
    scanned: 0, groupsFound: rows.length, partial: false,
    ...more,
  };
}

const line = (v: { rows: { text: string; count: string; share: string }[] }) =>
  v.rows.map(r => `${r.text} ${r.count} ${r.share}`).join(' | ');

describe('the query "Top values" runs', () => {
  it('counts the page\u2019s filter by the property', () => {
    expect(topValuesQuery("@l = 'Error'", 'Provider')).toBe("select count(*) where @l = 'Error' group by Provider");
    expect(topValuesQuery("  @l = 'Error' or Elapsed > 5  ", "Headers['X-Id']"))
      .toBe("select count(*) where @l = 'Error' or Elapsed > 5 group by Headers['X-Id']");
  });

  it('has no where for no filter', () => {
    expect(topValuesQuery('', '@service')).toBe('select count(*) group by @service');
    expect(topValuesQuery('   ', 'Provider')).toBe('select count(*) group by Provider');
  });

  it('takes a filter said as a query for the filter it is', () => {
    expect(topValuesQuery("from events where has(UserId)", 'Provider')).toBe('select count(*) where has(UserId) group by Provider');
    expect(topValuesQuery("FROM stream WHERE has(UserId)", 'Provider')).toBe('select count(*) where has(UserId) group by Provider');
    expect(topValuesQuery("select * from events where has(UserId)", 'Provider')).toBe('select count(*) where has(UserId) group by Provider');
    expect(topValuesQuery('from events', 'Provider')).toBe('select count(*) group by Provider');
  });

  it('leaves free text as the words it is', () => {
    expect(topValuesQuery('payment failed', 'Provider')).toBe('select count(*) where payment failed group by Provider');
    // "from" in front of other words is a word.
    expect(topValuesQuery('from eventsource', 'Provider')).toBe('select count(*) where from eventsource group by Provider');
  });

  it('is not asked of an aggregation', () => {
    expect(topValuesQuery('select count(*) group by @l', 'Provider')).toBeNull();
    expect(topValuesQuery('from events where select avg(Elapsed) group by @l', 'Provider')).toBeNull();
  });

  it('is hinted at without its filter', () => {
    expect(topValuesHint('Provider')).toBe('select count(*) \u2026 group by Provider');
  });
});

describe('a value as a filter literal', () => {
  it.each([
    ['halyk', "'halyk'"],
    ["O'Neil", "'O''Neil'"],
    ['DOMAIN\\svc', "'DOMAIN\\\\svc'"],
    ['', "''"],
    ['318', '318'],
    ['-2.5', '-2.5'],
    ['0', '0'],
    // A number written another way than a number is written is a text: the literal must equal it as it is.
    ['007', "'007'"],
    ['1.50', "'1.50'"],
    ['1e5', "'1e5'"],
    ['+5', "'+5'"],
    [' 5', "' 5'"],
    ['12345678901234567890', "'12345678901234567890'"],
    ['Infinity', "'Infinity'"],
    ['NaN', "'NaN'"],
    ['true', "'true'"],
    ['false', "'false'"],
  ])('%s is %s', (text, literal) => {
    expect(topValueLiteral(text)).toBe(literal);
  });

  it('is put into a condition either way', () => {
    expect(topValueCondition('Provider', 'kaspi', false)).toBe("Provider = 'kaspi'");
    expect(topValueCondition('Provider', 'kaspi', true)).toBe("Provider <> 'kaspi'");
    expect(topValueCondition('Elapsed', '318', false)).toBe('Elapsed = 318');
  });
});

describe('the answer as the view shows it', () => {
  it('is the board\u2019s ten rows, the folded values and the events with none', () => {
    const view = topValuesView(answer(BOARD), TOP_VALUES_DRAWER);

    expect(line(view).replace(/\u202F/g, ' ')).toBe(
      'halyk 1 961 15.8 % | kaspi 1 294 10.4 % | visa-direct 566 4.6 % | forte 370 3.0 % | jusan 162 1.3 % | bcc 85 0.7 % | '
      + 'freedom 39 0.3 % | eurasian 21 0.2 % | rbk 14 0.1 % | altyn 9 0.1 % | 4 other values 8 0.1 % | no such property 7 902 63.6 %');
    expect(view.total).toBe(12431);
    expect(view.distinct).toBe(14);
    expect(view.partial).toBe('');
    expect(topValuesScope(view).replace(/\u202F/g, ' ')).toBe('in 12 431 events of the current filter and range');
    expect(topValuesFooter(view)).toBe('14 distinct values');
  });

  it('is the phone\u2019s six rows with the rest folded', () => {
    const view = topValuesView(answer(BOARD), TOP_VALUES_SHEET);

    expect(view.rows.map(r => r.text)).toEqual(['halyk', 'kaspi', 'visa-direct', 'forte', 'jusan', 'bcc', '8 other values', 'no such property']);
    expect(view.rows[6].count).toBe('91');
    expect(view.distinct).toBe(14);
  });

  it('scales the bars to the largest value, and gives a muted row none', () => {
    const view = topValuesView(answer(BOARD), TOP_VALUES_DRAWER);

    expect(view.rows[0].bar).toBe(100);
    expect(view.rows[1].bar).toBe(66);              // 1294 of 1961
    expect(view.rows[9].bar).toBe(1);               // 9 of 1961 is under half a percent: a bar all the same
    expect(view.rows.slice(10).map(r => [r.muted, r.bar, r.value])).toEqual([[true, 0, null], [true, 0, null]]);
    expect(view.rows.slice(0, 10).every(r => !r.muted && r.value === r.text)).toBe(true);
  });

  it('orders by count whatever order the answer came in, and equal counts by the value', () => {
    const view = topValuesView(answer([[null, 4], ['b', 2], ['zed', 7], ['a', 2]]), 10);

    expect(view.rows.map(r => r.text)).toEqual(['zed', 'a', 'b', 'no such property']);
  });

  it('has no row for what there is none of', () => {
    const all = topValuesView(answer([['a', 3], ['b', 1]]), 10);
    expect(all.rows.map(r => r.text)).toEqual(['a', 'b']);
    expect(all.distinct).toBe(2);

    const none = topValuesView(answer([[null, 5]]), 10);
    expect(none.rows.map(r => `${r.text} ${r.count} ${r.share}`)).toEqual(['no such property 5 100.0 %']);
    expect(none.distinct).toBe(0);
    expect(topValuesFooter(none)).toBe('0 distinct values');

    const empty = topValuesView(answer([]), 10);
    expect(empty).toEqual({ total: 0, distinct: 0, rows: [], partial: '' });
    expect(topValuesScope(empty)).toBe('in 0 events of the current filter and range');
  });

  it('says one of each in the singular', () => {
    const view = topValuesView(answer([['a', 1], ['b', 0]]), 1);

    expect(view.rows.map(r => r.text)).toEqual(['a', '1 other value']);
    expect(topValuesScope(view)).toBe('in 1 event of the current filter and range');
    expect(topValuesFooter(topValuesView(answer([['a', 1]]), 1))).toBe('1 distinct value');
  });

  it('shows the empty text as a value of its own, with its key kept', () => {
    const view = topValuesView(answer([['', 3], [null, 1]]), 10);

    expect(view.rows.map(r => [r.text, r.value, r.muted])).toEqual([['(empty)', '', false], ['no such property', null, true]]);
  });

  it('counts a group with no number as none', () => {
    const view = topValuesView(answer([['a', null], ['b', 2]]), 10);

    expect(view.total).toBe(2);
    expect(view.rows.map(r => `${r.text} ${r.count}`)).toEqual(['b 2', 'a 0']);
  });

  it('names the absent as the caller says', () => {
    expect(topValuesView(answer([[null, 1]]), 10, 'no service').rows[0].text).toBe('no service');
  });

  it('carries the server\u2019s reason for a count that is not whole', () => {
    expect(topValuesView(answer([['a', 1]], { partial: true, partialReason: ' The scan stopped at 2,000,000 events. ' }), 10).partial)
      .toBe('The scan stopped at 2,000,000 events.');
    expect(topValuesView(answer([['a', 1]], { partial: true }), 10).partial).toBe('The count is not complete.');
  });

  it('is copied as a table: tabs, a header, numbers without their grouping', () => {
    const view = topValuesView(answer([['halyk', 1961], ['a\tb\nc', 30], [null, 7902]]), 1);

    expect(topValuesTable('Provider', view)).toBe(
      'Provider\tEvents\tShare\nhalyk\t1961\t19.8 %\n1 other value\t30\t0.3 %\nno such property\t7902\t79.9 %');
    expect(topValuesTable('Provider', topValuesView(answer([['a\tb\nc', 30]]), 5))).toBe('Provider\tEvents\tShare\na b c\t30\t100.0 %');
  });
});
