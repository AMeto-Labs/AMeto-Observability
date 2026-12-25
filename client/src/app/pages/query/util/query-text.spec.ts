import { describe, expect, it } from 'vitest';

import { addColumn, addCondition, clausesOf, mistakeAt, onlyRowsWith, queryForField, selectItems, tokenize } from './query-text';

const TRACES = `select @tr, count(*) as events
from events
where @tr in (select @tr where @Properties['1'].ServiceId = 9)
group by @tr
order by events desc
limit 50`;

/** The page changes a query as text, so that what the reader wrote is still what they wrote. */
describe('the text of a query', () => {
  it('is cut into words that put together are the text again', () => {
    for (const text of [TRACES, '', 'select', "where Region = 'it''s' and Path = 'C:\\\\' -- x", "@Properties['0'] = 'unclosed"])
      expect(tokenize(text).map(t => t.text).join('')).toBe(text);
  });

  it('is cut in a time that grows with its length, not with its square', () => {
    const long = "select @t from events where X = '" + 'a'.repeat(200_000) + "' and ((((" + 'b '.repeat(50_000);
    const start = performance.now();
    expect(tokenize(long).map(t => t.text).join('')).toBe(long);
    expect(performance.now() - start).toBeLessThan(2_000);
  });

  it('has its clauses where they are its own, not a subquery\'s or a text\'s', () => {
    const { select, from, where, groupBy, orderBy, limit } = clausesOf(TRACES);
    const of = (c: { body: number; end: number } | null) => c && TRACES.slice(c.body, c.end).trim();
    expect(of(select)).toBe('@tr, count(*) as events');
    expect(of(from)).toBe('events');
    expect(of(where)).toBe("@tr in (select @tr where @Properties['1'].ServiceId = 9)");
    expect(of(groupBy)).toBe('@tr');
    expect(of(orderBy)).toBe('events desc');
    expect(of(limit)).toBe('50');
    expect(clausesOf("select A from events where B = ' group by x limit 5'").groupBy).toBeNull();
  });

  it('takes a property named as a clause for a property', () => {
    const text = "select Limit, From, Where, By as Order, first(Where where From = 1) as f\nfrom events\nwhere Limit is not null and From = 'x' and Where = 1\ngroup by From, Limit\norder by Limit desc\nlimit 100";
    const c  = clausesOf(text);
    const of = (s: { body: number; end: number } | null) => s && text.slice(s.body, s.end).trim();
    expect([of(c.select), of(c.from), of(c.where), of(c.groupBy), of(c.orderBy), of(c.limit)]).toEqual([
      'Limit, From, Where, By as Order, first(Where where From = 1) as f', 'events', "Limit is not null and From = 'x' and Where = 1", 'From, Limit', 'Limit desc', '100',
    ]);
    expect(selectItems(text).map(i => i.alias)).toEqual([null, null, null, 'Order', 'f']);
    // Its own word comes right after a name that looks like one.
    expect(tokenize('first(Where where From = 1)').filter(t => /^(?:where|from)$/i.test(t.text)).map(t => t.kind)).toEqual(['name', 'keyword', 'name']);
  });

  it('has its clauses while one of them is still to be written', () => {
    for (const text of ['select \nfrom events\nwhere \nlimit 100', 'select @t, \nfrom events\nwhere A = 1 and \norder by @t\nlimit 100']) {
      const c = clausesOf(text);
      expect([c.from !== null, c.where !== null, c.limit !== null], text).toEqual([true, true, true]);
    }
  });

  it('has a list of columns with the names given to them', () => {
    expect(selectItems("select @tr, first(Body where has(Url)) as request, fromXml(Body, '/a') from events").map(i => [i.expr, i.alias])).toEqual([
      ['@tr', null], ['first(Body where has(Url))', 'request'], ["fromXml(Body, '/a')", null],
    ]);
  });
});

describe('a column more', () => {
  it('goes at the end of the list, under a name of its own', () => {
    expect(addColumn('select @t from events limit 5', "fromXml(Body, '/Reply/ErrorCode')", 'ErrorCode'))
      .toBe("select @t, fromXml(Body, '/Reply/ErrorCode') as ErrorCode from events limit 5");
    expect(addColumn('select @t, A as Code from events', 'B', 'Code')).toBe('select @t, A as Code, B as Code2 from events');
  });

  it('is on a line of its own where the others are', () => {
    expect(addColumn('select @t,\n       Region\nfrom events', "fromJson(P).id", 'id'))
      .toBe('select @t,\n       Region,\n       fromJson(P).id as id\nfrom events');
  });

  it('takes the place of the star, and starts a list where there is none', () => {
    expect(addColumn('select * from events', 'fromJson(P).id', 'id')).toBe('select @t, fromJson(P).id as id from events');
    expect(addColumn('from events where has(P)', 'fromJson(P).id', 'id')).toBe('select @t, fromJson(P).id as id\nfrom events where has(P)');
  });

  it('is given no name that a query reads as something else', () => {
    expect(addColumn('select @t from events', "@Properties['1']", '1')).toContain(' as c_1 ');
    expect(addColumn('select @t from events', 'fromJson(P).limit', 'limit')).toContain(' as c_limit ');
    expect(addColumn('select @t from events', "fromXml(B, '/x/@a-b')", '@a-b')).toContain(' as a_b ');
  });

  it('needs no second name when it is called what it is', () => {
    expect(addColumn('select @t from events', 'Elapsed', 'Elapsed')).toBe('select @t, Elapsed from events');
  });
});

describe('a condition more', () => {
  it('joins the one there is, whole', () => {
    expect(addCondition("select A from events where B = 1 or C = 2\nlimit 5", 'D = 3'))
      .toBe('select A from events where (B = 1 or C = 2) and D = 3\nlimit 5');
  });

  it('comes before the clauses that follow a where', () => {
    expect(addCondition('select @l, count(*) from events group by @l', 'D = 3')).toBe('select @l, count(*) from events\nwhere D = 3\ngroup by @l');
    expect(addCondition('', 'D = 3')).toBe('from events\nwhere D = 3');
  });

  it('of a group asks for the groups that have such an event, and keeps their other events', () => {
    expect(onlyRowsWith('select @tr, count(*) from events group by @tr', "Code = '13'", null))
      .toBe("select @tr, count(*) from events\nwhere @tr in (select @tr where Code = '13')\ngroup by @tr");
    expect(onlyRowsWith("select @tr from events group by @tr", "Code = '13'", 'has(Url) or has(Status)'))
      .toContain("(select @tr where (has(Url) or has(Status)) and Code = '13')");
    expect(onlyRowsWith('select @tr, @l, count(*) from events group by @tr, @l', 'X = 1', null)).toBeNull();
  });

  it('of a group says its key by the field, whatever name the query has for it', () => {
    const asked = (text: string) => /where (.*)/.exec(onlyRowsWith(text, 'X = 1', null) ?? '')?.[1];
    expect(asked('select ServiceId as s, count(*) from events group by s')).toBe('ServiceId in (select ServiceId where X = 1)');
    expect(asked("select ServiceId as 'my svc', count(*) from events group by ['my svc']")).toBe('ServiceId in (select ServiceId where X = 1)');
    expect(asked("select count(*) from events group by ServiceId as 'my svc'")).toBe('ServiceId in (select ServiceId where X = 1)');
    expect(asked('select fromJson(P).id as s, count(*) from events group by s')).toBeUndefined();
  });
});

describe('a mistake', () => {
  const marked = (message: string, text: string) => {
    const at = mistakeAt(message, text);
    return at && text.slice(at.start, at.end);
  };

  it('is marked at the word the answer names', () => {
    expect(marked("Invalid query: Unknown source 'logs' at pos 14: …", 'select A from logs')).toBe('logs');
  });

  it('at the end of the text is marked at its last word', () => {
    expect(marked("Expected a value at pos 26", 'select A from events where  ')).toBe('where');
  });

  it('with no place in it is not marked', () => {
    expect(mistakeAt('The server is busy.', 'select A')).toBeNull();
  });
});

/** What "Open in Query" of an event's property asks. */
describe('the first query for a field', () => {
  it('shows the field in the events that have it', () => {
    expect(queryForField('Elapsed', 'Elapsed')).toBe('select @t, @service, Elapsed\nfrom events\nwhere Elapsed is not null\nlimit 100');
    expect(queryForField("@Properties['1'].ServiceId", "@Properties['1'].ServiceId"))
      .toBe("select @t, @service, @Properties['1'].ServiceId as ServiceId\nfrom events\nwhere @Properties['1'].ServiceId is not null\nlimit 100");
  });

  it('takes a condition and a column more when the field is named as a clause', () => {
    for (const name of ['Limit', 'From', 'Where']) {
      const text = queryForField(name, name);
      expect(addCondition(text, 'A = 1'), name).toBe(`select @t, @service, ${name} as c_${name}\nfrom events\nwhere (${name} is not null) and A = 1\nlimit 100`);
      expect(addColumn(text, 'Amount', 'Amount'), name).toContain(`${name} as c_${name}, Amount\nfrom events`);
    }
  });

  it('calls it by the last name of its path', () => {
    const name = (expr: string, path = expr) => / as (\S+)/.exec(queryForField(expr, path))?.[1];
    expect(name("@Properties['0']")).toBe('c_0');
    expect(name('Items[0].Sku')).toBe('Sku');
    expect(name('Tags[0]')).toBe('Tags');
    expect(name("Headers['Api-Id']")).toBe('Api_Id');
    expect(name("fromXml(Body, '/Reply/@Version')", "fromXml(Body, '/Reply/@Version')")).toBe('Version');
    expect(name('fromJson(Payload).order.items[0].sku')).toBe('sku');
  });
});
