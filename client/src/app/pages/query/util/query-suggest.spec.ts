import { describe, expect, it } from 'vitest';

import { QueryField } from '../../../core/models/query.model';
import { suggest } from './query-suggest';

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

/** `|` is the caret. */
function at(typed: string) {
  const caret = typed.indexOf('|');
  const text  = typed.replace('|', '');
  const found = suggest(text, caret, FIELDS);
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

describe('what is suggested inside a document', () => {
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
