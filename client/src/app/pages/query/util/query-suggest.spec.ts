import { describe, expect, it } from 'vitest';

import { QueryField } from '../../../core/models/query.model';
import { KnownFields, suggest } from './query-suggest';

const REPLY = '<Reply Version="2.0"><ErrorCode>13</ErrorCode><Rows><Row>1</Row><Row>2</Row></Rows></Reply>';
const field = (path: string, more: Partial<QueryField> = {}): QueryField =>
  ({ path, type: 'text', share: 0.5, document: null, samples: null, ...more });
const FIELDS = [
  field("@Properties['1'].ServiceId", { type: 'number' }),
  field('Body', { document: 'xml', samples: [REPLY] }),
  field('Payload', { document: 'json', samples: ['{"order":{"id":7,"amount":"25.0"}}'] }),
  field("@Properties['2'].Reply", { document: 'xml', samples: [REPLY] }),
  field('duration', { type: 'number' }),
];
const SPAN_FIELDS = [
  field('http.route', { of: 'spans' }),
  field('Payload', { of: 'spans', share: 0.25, document: 'json', samples: ['{"attempt":3}'] }),
];
const KNOWN: KnownFields = { events: FIELDS, spans: SPAN_FIELDS };

/** `|` is the caret. */
function at(typed: string, known = KNOWN) {
  const caret = typed.indexOf('|');
  const text  = typed.replace('|', '');
  const found = suggest(text, caret, known);
  return {
    texts: found?.items.map(i => i.text) ?? null,
    pick:  (item: string) => found && text.slice(0, found.start) + item + text.slice(found.end),
    note:  (item: string) => found?.items.find(i => i.text === item)?.note,
    done:  found?.done,
  };
}

describe('what is suggested at the caret', () => {
  it('is the fields that start with what is typed, then those that have it', () => {
    expect(at('select du|').texts).toEqual(['duration']);
    expect(at('select serviceid|').texts).toEqual(["@Properties['1'].ServiceId"]);
    expect(at('select Serv| from events').pick("@Properties['1'].ServiceId")).toBe("select @Properties['1'].ServiceId from events");
  });

  it('takes the place of a name with brackets, however it was begun', () => {
    for (const typed of ["@Prop|", "@Properties['1'|", "@Properties['1'].Se|", "['1'].Se|"])
      expect(at(`where ${typed}`).pick("@Properties['1'].ServiceId"), typed).toBe("where @Properties['1'].ServiceId");
  });

  it('is nothing inside a text, and nothing for a word that is written out', () => {
    expect(at("where Region = 'du|").texts).toBeNull();
    expect(at('where duration|').texts).toBeNull();
    expect(at('limit 1|').texts).toBeNull();
  });
});

describe('a word that may stand as it is', () => {
  it('is not taken for the start of another', () => {
    for (const typed of ['from events|', 'group by|', 'where A = 1 and|', 'order by @t|', 'SELECT|'])
      expect(at(typed).done ?? true, typed).toBe(true);
    expect(at('select Bod|').done).toBe(false);
    expect(at('select body|').done).toBe(false);
  });

  it('is one that others only have somewhere in them', () => {
    expect([at('select uratio|').texts, at('select uratio|').done]).toEqual([['duration'], true]);
  });

  it('is the name given to a column', () => {
    expect(at('select fromXml(Body, \'/Reply/ErrorCode\') as du|').texts).toBeNull();
    expect(at('select A as du|').texts).toBeNull();
    expect(at('select Alias du|').texts).toEqual(['duration']);
  });
});

describe('what is suggested by the source', () => {
  it('is the fields of what the query reads, and of its subquery inside one', () => {
    expect(at('select @d| from spans').texts).toEqual(['@duration']);
    expect(at('select @d| from events').texts).toBeNull();
    expect(at('select route| from spans').pick('http.route')).toBe('select http.route from spans');
    expect(at('select @l| from spans').texts).toBeNull();
    expect(at('from spans where @tr in (select @tr from events where @m|)').texts).toEqual(['@mt']);
    expect(at('from events where @tr in (select @tr from spans where @st|) and x').texts).toEqual(['@status']);
    // One that does not say reads what the query around it does.
    expect(at('from spans where @tr in (select @tr where @st|').texts).toEqual(['@status']);
    expect(at('from spans where @tr in (select @tr from events) and @st|').texts).toEqual(['@status']);
  });

  it('is both for a query that reads both, a field of both once', () => {
    const both = at('select @| from events, spans');
    expect(both.texts).toEqual(['@t', '@tr', '@service', '@l', '@mt', '@x', '@name', '@duration', '@status', '@kind', '@sp', '@parent', "@Properties['1'].ServiceId", "@Properties['2'].Reply"]);
    expect(at('select Payl| from events, spans').texts).toEqual(['Payload']);
    expect(at('select Payl| from spans').note('Payload')).toBe('25% of spans');
    expect(at('select Payl| from events').note('Payload')).toBe('50% of events');
  });

  it('is the sources themselves after from, those that are not named yet', () => {
    expect(at('select A from |').texts).toEqual(['events', 'spans']);
    expect(at('select A\nfrom s|').pick('spans')).toBe('select A\nfrom spans');
    expect(at('from events, |').texts).toEqual(['spans']);
    expect(at('from spans, e|').pick('events')).toBe('from spans, events');
    expect(at('from spans|').texts).toBeNull();
    expect(at('fro|').texts!.filter(t => t.startsWith('from '))).toEqual(['from events', 'from spans']);
  });

  it('is only what the reader may see', () => {
    const logs: KnownFields = { events: FIELDS, spans: null }, traces: KnownFields = { events: null, spans: SPAN_FIELDS };
    expect([at('from |', logs).texts, at('from |', traces).texts]).toEqual([['events'], ['spans']]);
    expect([logs, traces].map(k => at('fro|', k).texts!.filter(t => t.startsWith('from ')))).toEqual([['from events'], ['from spans']]);
    // Before it says what it reads, a query is taken to read what there is.
    expect(at('select @du|', traces).texts).toEqual(['@duration']);
  });

  it('has the percentiles among the functions', () => {
    expect(at('select p|').texts).toEqual(expect.arrayContaining(['p50(', 'p90(', 'p95(', 'p99(']));
  });
});

describe('what is suggested inside a document', () => {
  it('is that of the source the query reads', () => {
    expect(at('select fromJson(Payload).| from spans').texts).toEqual(['.attempt']);
  });

  it('is the paths of the samples, with what was found there', () => {
    const inBody = at("select fromXml(Body, |) from events");
    expect(inBody.texts).toEqual(["'/Reply'", "'/Reply/@Version'", "'/Reply/ErrorCode'", "'/Reply/Rows'", "'/Reply/Rows/Row'"]);
    expect(inBody.note("'/Reply/ErrorCode'")).toBe('13');
    expect(inBody.note("'/Reply/Rows/Row'")).toBe('1, 2');
  });

  it('replaces the path with both of its quotes', () => {
    expect(at("select fromXml(Body, '/Reply/Err|') from events").pick("'/Reply/ErrorCode'")).toBe("select fromXml(Body, '/Reply/ErrorCode') from events");
    expect(at("select fromJson(Payload).ord|").pick('.order.amount')).toBe('select fromJson(Payload).order.amount');
  });

  it('finds the field under any spelling of its name', () => {
    for (const name of ["@Properties['2'].Reply", "['2'].Reply", "@properties['2'].reply"])
      expect(at(`select fromXml(${name}, '/Reply/E|`).texts, name).toEqual(["'/Reply/ErrorCode'"]);
  });
});
