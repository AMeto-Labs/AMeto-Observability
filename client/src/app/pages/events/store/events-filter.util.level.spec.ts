import { LEVELS } from '../../../core/models/event.model';
import {
  composeFilter, excludeLikeFilter, levelsParam, parseLevelsFromFilter, setLevelsClause,
} from './events-filter.util';

/**
 * The level picker owns top-level AND conjuncts only, as the service picker does. What it reads is
 * sent as `levels=`, which the server applies to EVERY row: a level test beside an `or`, or under a
 * `not`, restricts no row by itself, and read as a selection it hid rows the filter had asked for.
 */
const all = () => new Set<string>(LEVELS);
const but = (...out: string[]) => new Set<string>(LEVELS.filter(l => !out.includes(l)));

describe('the levels a filter selects', () => {
  it('are all of them when the level test does not constrain every row', () => {
    for (const f of [
      "@l = 'Error' or Elapsed > 1000",
      "Elapsed > 1000 or @l in ['Error', 'Fatal']",
      "@l <> 'Debug' or Elapsed > 1000",
      "@l not in ['Debug', 'Verbose'] or Elapsed > 1000",
      "Region = 'eu' and @l = 'Error' or Elapsed > 1000",      // `and` binds tighter than `or`
      "@l = 'Error' and A = 'eu'or B = 'us'",                  // the lexer needs no space before `or`
      "not @l = 'Error'",
      "not (@l = 'Error') and Region = 'eu'",
      "not @l in ['Error', 'Fatal']",
      "(@l = 'Error' or Elapsed > 1000) and Region = 'eu'",
      "(Region = 'eu' and (@l = 'Error' or Elapsed > 1000)) and A = 1",
      "not (@l = 'Error' and Region = 'eu') and A = 1",
      "from events where @l = 'Error' or Elapsed > 1000",
    ]) {
      expect(parseLevelsFromFilter(f), f).toEqual(all());
      expect(levelsParam(parseLevelsFromFilter(f)), f).toBeUndefined();
    }
  });

  it('are read from a top-level conjunct, wherever it stands', () => {
    for (const [f, levels] of [
      ["@l = 'Error'", new Set(['Error'])],
      ["Region = 'eu' and @l = 'Error'", new Set(['Error'])],
      ["(A = 1 or B = 2) and @l in ['Error', 'Fatal']", new Set(['Error', 'Fatal'])],
      ["from events where @l = 'Error' and Region = 'eu'", new Set(['Error'])],
      ["@l <> 'Debug'", but('Debug')],
      ["@l != 'Debug' and Region = 'eu'", but('Debug')],
      ["@l not in ['Debug', 'Verbose']", but('Debug', 'Verbose')],
    ] as const) expect(parseLevelsFromFilter(f), f).toEqual(levels);
  });

  it('are read as the server reads the clause: parentheses, the literal first, any case of a value', () => {
    for (const f of [
      "(@l = 'Error')", "'Error' = @l", "@l='Error'and Region = 'eu'", "@l = 'error'", "@l IN ['ERROR',]",
    ]) expect(parseLevelsFromFilter(f), f).toEqual(new Set(['Error']));
    expect(parseLevelsFromFilter("'debug' <> @l")).toEqual(but('Debug'));
  });

  it('are read inside brackets that hold only `and`s, as the page writes them when it adds a condition', () => {
    for (const f of [
      composeFilter("@l = 'Error' and Region = 'eu'", 'and', 'UserId = 5'),
      excludeLikeFilter('Tick {N}', "Region = 'eu' and Level = 'Error'"),
      "((A = 1 and (@l = 'Error' and B = 2)) and C = 3) and D = 4",
      "from events where (@l = 'Error' and Region = 'eu') and UserId = 5",
    ]) expect(parseLevelsFromFilter(f), f).toEqual(new Set(['Error']));
  });

  it('are read from brackets as deep as the server takes them, and a deeper draft costs no time', () => {
    const nested = (n: number) => '('.repeat(n) + "@l = 'Error'" + ' and A = 1)'.repeat(n);
    expect(parseLevelsFromFilter(nested(100))).toEqual(new Set(['Error']));
    expect(parseLevelsFromFilter(nested(20_000))).toEqual(all());
  });

  it('are those that pass every clause when there are several', () => {
    expect(parseLevelsFromFilter("@l <> 'Debug' and @l <> 'Verbose'")).toEqual(but('Debug', 'Verbose'));
    expect(parseLevelsFromFilter("@l in ['Error', 'Fatal'] and @l <> 'Fatal'")).toEqual(new Set(['Error']));
  });

  it('are none when no level can pass', () => {
    // The server compares the text: 'Info' is no level's name there, and an empty list holds none.
    for (const f of ["@l = 'Info'", '@l in []', "@l = 'Error' and @l = 'Fatal'"])
      expect(parseLevelsFromFilter(f), f).toEqual(new Set());
  });

  it('are read under both names the server answers for the field, and under no other', () => {
    for (const field of ['@l', 'Level', "['@l']", "['Level']"])
      expect(parseLevelsFromFilter(`${field} = 'Error'`), field).toEqual(new Set(['Error']));
    // Matched ordinally there: these are user properties, and a string may hold anything.
    for (const f of [
      "@level = 'Error'", "@L = 'Error'", "level = 'Error'", "Level.Name = 'Error'", "@mt = '@l = ''Error'''",
      "@l like 'Err%'", '@l = Other', "@l >= 'Warning'", "@l = 'Err",
    ]) expect(parseLevelsFromFilter(f), f).toEqual(all());
  });
});

describe('the level clause the events page writes', () => {
  it('replaces its own conjuncts, under either name, and no other text', () => {
    expect(setLevelsClause("@l = 'Error' and Region = 'eu'", new Set(['Fatal']))).toBe("@l = 'Fatal' and Region = 'eu'");
    expect(setLevelsClause("Region = 'eu' and Level = 'Error'", new Set(['Fatal']))).toBe("@l = 'Fatal' and Region = 'eu'");
    expect(setLevelsClause("@l <> 'Debug' and A = 1 and @l <> 'Verbose'", all())).toBe('A = 1');
    expect(setLevelsClause("@mt = '@l = ''Error''' and @l = 'Error'", all())).toBe("@mt = '@l = ''Error'''");
    expect(setLevelsClause('@l in []', all())).toBe('');
  });

  it('stands beside a whole top-level or, which keeps its own level test', () => {
    const either = "@l = 'Error' or Elapsed > 1000";
    expect(setLevelsClause(either, new Set(['Fatal']))).toBe(`@l = 'Fatal' and (${either})`);
    expect(setLevelsClause(either, all())).toBe(either);
    expect(setLevelsClause(`@l = 'Fatal' and (${either})`, new Set(['Debug']))).toBe(`@l = 'Debug' and (${either})`);
    expect(setLevelsClause(`@l = 'Fatal' and (${either})`, all())).toBe(`(${either})`);
    expect(setLevelsClause(`from events where ${either}`, new Set(['Fatal'])))
      .toBe(`from events where @l = 'Fatal' and (${either})`);
  });

  it('is replaced after a condition was added to the filter, by either way the page adds one', () => {
    const filter = "@l = 'Error' and Region = 'eu'";
    const and = composeFilter(filter, 'and', 'UserId = 5');                 // the property menu's And
    const excluded = excludeLikeFilter('Tick {N}', filter);                 // Exclude these
    expect(setLevelsClause(and, new Set(['Fatal']))).toBe("@l = 'Fatal' and (Region = 'eu') and UserId = 5");
    expect(setLevelsClause(excluded, new Set(['Fatal']))).toBe("@l = 'Fatal' and (Region = 'eu') and @mt <> 'Tick {N}'");
    expect(setLevelsClause(and, all())).toBe("(Region = 'eu') and UserId = 5");
    const either = composeFilter(filter, 'or', 'UserId = 5');               // its Or: one branch of two
    expect(parseLevelsFromFilter(either)).toEqual(all());
    expect(setLevelsClause(either, new Set(['Fatal']))).toBe(`@l = 'Fatal' and (${either})`);
  });

  it('is taken out of its brackets alone: what else they hold stays as written, and empty ones go', () => {
    for (const [f, rest] of [
      ["((A = 1 and (@l = 'Error' and B = 2)) and C = 3) and D = 4", '((A = 1 and (B = 2)) and C = 3) and D = 4'],
      ["((A = 1 and B = 2) and @l = 'Error') and (C = 3 and D = 4)", '((A = 1 and B = 2)) and (C = 3 and D = 4)'],
      ["( ( Region  =  'eu' and Level = 'Error' ) ) and A = 1", "( ( Region  =  'eu' ) ) and A = 1"],
      ["((@l = 'Error') and (@l <> 'Debug')) and A = 1", 'A = 1'],
      ["(@l = 'Error' and (A = 1 or @l = 'Fatal')) and B = 2", "((A = 1 or @l = 'Fatal')) and B = 2"],
      ["(@l = 'Error' and not (@l = 'Fatal' and A = 1)) and B = 2", "(not (@l = 'Fatal' and A = 1)) and B = 2"],
      ["(@l = 'Error' and @tr in (select @tr where A = 1 and @l = 'Fatal')) and B = 2",
        "(@tr in (select @tr where A = 1 and @l = 'Fatal')) and B = 2"],
    ]) {
      expect(parseLevelsFromFilter(f), f).toEqual(new Set(['Error']));
      expect(setLevelsClause(f, all()), f).toBe(rest);
      expect(setLevelsClause(f, new Set(['Fatal'])), f).toBe(`@l = 'Fatal' and ${rest}`);
    }
  });

  it('leaves a level test under a not or beside an or in brackets as the user wrote it', () => {
    for (const f of [
      "not @l = 'Error' and Region = 'eu'",
      "(@l = 'Error' or Elapsed > 1000) and Region = 'eu'",
      "(Region = 'eu' and (@l = 'Error' or Elapsed > 1000)) and A = 1",
      "not (@l = 'Error' and Region = 'eu') and A = 1",
      "(@tr in (select @tr where A = 1 and @l = 'Error') and Region = 'eu') and B = 2",
    ]) {
      expect(parseLevelsFromFilter(f), f).toEqual(all());
      expect(setLevelsClause(f, but('Debug'))).toBe(`@l <> 'Debug' and ${f}`);
      expect(setLevelsClause(f, all())).toBe(f);
    }
  });

  it('reads back as what was picked', () => {
    for (const levels of [new Set(['Error']), new Set(['Error', 'Fatal']), but('Debug'), new Set<string>(), all()])
      for (const f of ['', "Region = 'eu'", "@l = 'Error' or Elapsed > 1000", "not @l = 'Error'"])
        expect(parseLevelsFromFilter(setLevelsClause(f, levels)), f).toEqual(levels);
  });
});
