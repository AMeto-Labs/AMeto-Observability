import { describe, it, expect } from 'vitest';

import { splitLevels } from './events-filter.util';

/**
 * The count behind the chart is asked WITHOUT the filter's level picks: it comes back split by
 * level, so one count answers every chip. That is only the same question when what is set aside
 * is a condition on every row — a top-level AND conjunct testing `@l` against level names — and
 * everything else is left in the filter for the server to read as it reads it.
 */
describe('splitLevels — a filter with its level picks set aside', () => {
  const split = (expr: string) => splitLevels(expr);

  it('has nothing to set aside in a filter that tests no level', () => {
    expect(split('')).toEqual({ rest: '', levels: null });
    expect(split("  contains(@mt, 'x')  ")).toEqual({ rest: "contains(@mt, 'x')", levels: null });
  });

  it('takes a level pick out of the filter and keeps the rest word for word', () => {
    expect(split("@l = 'Error'")).toEqual({ rest: '', levels: ['Error'] });
    expect(split("@l = 'Error' and contains(@mt, 'x')"))
      .toEqual({ rest: "contains(@mt, 'x')", levels: ['Error'] });
    expect(split("Elapsed > 5 and @l in ['Warning', 'Error'] and (Region = 'eu' or Region = 'us')"))
      .toEqual({ rest: "Elapsed > 5 and (Region = 'eu' or Region = 'us')", levels: ['Warning', 'Error'] });
  });

  it('reads every form the level picker writes, and parentheses around one', () => {
    expect(split("@l <> 'Debug'").levels).toEqual(['Verbose', 'Information', 'Warning', 'Error', 'Fatal']);
    expect(split("@l != 'Debug'").levels).toEqual(['Verbose', 'Information', 'Warning', 'Error', 'Fatal']);
    expect(split("@l not in ['Verbose', 'Debug']").levels).toEqual(['Information', 'Warning', 'Error', 'Fatal']);
    expect(split("@l IN ['Fatal', 'Error',]").levels).toEqual(['Error', 'Fatal']);   // the scale's order; a trailing comma
    expect(split("((@l = 'Error')) and A = 1")).toEqual({ rest: 'A = 1', levels: ['Error'] });
  });

  it('spells the levels as the scale does, whatever case the filter used', () => {
    expect(split("@l = 'error'").levels).toEqual(['Error']);
    expect(split("@l in ['WARNING', 'fatal']").levels).toEqual(['Warning', 'Fatal']);
  });

  it('admits what every pick admits when there are two', () => {
    expect(split("@l in ['Error', 'Fatal'] and @l <> 'Fatal' and A = 1")).toEqual({ rest: 'A = 1', levels: ['Error'] });
    expect(split("@l = 'Error' and @l = 'Fatal'")).toEqual({ rest: '', levels: [] });
  });

  it('cuts at the lexer\u2019s tokens, so an "and" inside a string is text', () => {
    expect(split("@l = 'Error' and @mt = 'a and b'")).toEqual({ rest: "@mt = 'a and b'", levels: ['Error'] });
    expect(split("@l = 'Error'and A = 1")).toEqual({ rest: 'A = 1', levels: ['Error'] });
  });

  it.each([
    ["@l = 'Error' or A = 1", 'beside a top-level or it constrains no row by itself'],
    ["(@l = 'Error' or A = 1) and B = 2", 'inside an or'],
    ["not @l = 'Debug' and A = 1", 'under a not'],
    ["@l = 'Info' and A = 1", 'an alias the server matches nothing with'],
    ["@l = 'Trace'", 'a name that is no level'],
    ["Level = 'Error' and A = 1", 'the other spelling of the field'],
    ["@L = 'Error'", 'another property: the field is matched by case'],
    ["Error and A = 1", 'a bare level word'],
    ["'Error' = @l", 'the literal on the left'],
    ['@l in []', 'an empty list'],
    ["@l in ['Error', 5]", 'a list holding something that is no name'],
    ["@l = 'Error' extra", 'text after the test'],
    ["@l = 'Err", 'a string still open'],
    ["@l > 'Error'", 'an ordering, not a pick'],
  ])('leaves %s in the filter (%s)', (expr) => {
    expect(split(expr)).toEqual({ rest: expr, levels: null });
  });

  it('sets a pick aside and still leaves the tests it cannot read', () => {
    expect(split("@l = 'Error' and Level = 'Error' and not @l = 'Debug'"))
      .toEqual({ rest: "Level = 'Error' and not @l = 'Debug'", levels: ['Error'] });
  });
});
