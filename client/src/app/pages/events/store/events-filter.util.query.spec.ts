import { LEVELS } from '../../../core/models/event.model';
import {
  composeFilter, excludeLikeFilter, parseLevelsFromFilter, parseServicesFromFilter, setLevelsClause, setServicesClause,
} from './events-filter.util';

/**
 * The query language has two forms the page's own clauses meet: `from events where …` in front of a
 * filter, and a subquery inside one. What a subquery asks is asked of OTHER events than the ones on
 * the page, so its conditions are neither the page's selection nor the page's to rewrite.
 */
const ERRORS = "@tr in (select @tr where @l = 'Error' and @service = 'api')";
const all = () => new Set<string>(LEVELS);

describe('a subquery in the filter', () => {
  it('selects no level: the page asks for every level of the traces it finds', () => {
    expect(parseLevelsFromFilter(ERRORS)).toEqual(all());
    expect(parseLevelsFromFilter(`@l = 'Warning' and ${ERRORS}`)).toEqual(new Set(['Warning']));
    expect(parseLevelsFromFilter(`${ERRORS} and @l = 'Warning'`)).toEqual(new Set(['Warning']));
  });

  it('selects no service', () => {
    expect(parseServicesFromFilter(ERRORS)).toEqual(new Set());
  });

  it('keeps its own conditions when a level is picked, and when it is let go', () => {
    const picked = setLevelsClause(ERRORS, new Set(['Warning']));
    expect(picked).toBe(`@l = 'Warning' and ${ERRORS}`);
    expect(setLevelsClause(picked, new Set(['Fatal']))).toBe(`@l = 'Fatal' and ${ERRORS}`);
    expect(setLevelsClause(picked, all())).toBe(ERRORS);
  });

  it('keeps them when a service is picked', () => {
    expect(setServicesClause(ERRORS, new Set(['web']))).toBe(`@service = 'web' and ${ERRORS}`);
  });

  it('is read to its own parenthesis, whatever stands inside', () => {
    const nested = "@tr in (select @tr where (A = ')' or @l = 'Error') and B in (select B where @l = 'Fatal')) and C = 1";
    expect(parseLevelsFromFilter(nested)).toEqual(all());
    expect(setLevelsClause(nested, new Set(['Debug']))).toBe(`@l = 'Debug' and ${nested}`);
  });

  it('is left alone while it is still being typed', () => {
    const open = "@tr in (select @tr where @l = 'Error'";
    expect(parseLevelsFromFilter(open)).toEqual(all());
    expect(setLevelsClause(open, all())).toBe(open);
  });
});

describe('a filter that starts with its source', () => {
  it('takes the picked clauses after its where', () => {
    expect(setLevelsClause("from events where Region = 'eu'", new Set(['Error'])))
      .toBe("from events where @l = 'Error' and Region = 'eu'");
    expect(setServicesClause("from events where @l = 'Error' and Region = 'eu'", new Set(['api'])))
      .toBe("from events where @l = 'Error' and @service = 'api' and Region = 'eu'");
    expect(excludeLikeFilter('Paid {Sum}', "FROM stream WHERE A = 1 or B = 2"))
      .toBe("FROM stream WHERE (A = 1 or B = 2) and @mt <> 'Paid {Sum}'");
  });

  it('keeps its source in front when a condition is added to it', () => {
    expect(composeFilter("from events where A = 1 or B = 2", 'and', 'C = 3')).toBe('from events where (A = 1 or B = 2) and C = 3');
    expect(composeFilter('A = 1', 'or', 'C = 3')).toBe('(A = 1) or C = 3');
    expect(composeFilter('  ', 'and', 'C = 3')).toBe('C = 3');
  });

  it('is read for the services it selects', () => {
    expect(parseServicesFromFilter("from events where @service = 'api'")).toEqual(new Set(['api']));
  });

  it('is gone with its last condition, as a where needs one', () => {
    expect(setLevelsClause("from events where @l = 'Error'", all())).toBe('');
    expect(setServicesClause("from events where @service = 'api'", new Set())).toBe('');
  });

  it('is only what the server takes for one', () => {
    expect(setLevelsClause('from stream closed', new Set(['Error']))).toBe("@l = 'Error' and from stream closed");
  });
});
