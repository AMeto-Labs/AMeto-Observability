import { describe, expect, it } from 'vitest';

import { QueryTableDto } from '../../../core/models/query.model';
import { columnFor, readableField, sourceOf } from './query-source';

const table = (...names: string[]): QueryTableDto => ({
  from: '', to: '', kind: 'rows', columns: names.map(name => ({ name, role: 'field' as const })), rows: [], scanned: 0, more: false, partial: false,
});

/** Where a column came from decides what can be asked of a value in it, so it is told from the query's own text. */
describe('the field behind a column', () => {
  it('is found by the name the answer gives it', () => {
    const text = "select @tr, Order.Amount, first(Body where has(Url)) as request from events group by @tr";
    expect(sourceOf(text, table('@tr', 'Order.Amount', 'request'), 1)).toEqual({ field: 'Order.Amount', call: null });
    expect(sourceOf(text, table('@tr', 'Order.Amount', 'request'), 2)?.field).toBe('Body');
    expect(sourceOf(text, table('@tr', 'Order.Amount', 'request'), 2)?.call?.where).toBe('has(Url)');
  });

  it('is found under a heading with no brackets, however the query writes the name', () => {
    for (const path of ["@Properties['1'].ServiceId", "['1'].ServiceId", '@Properties.1.ServiceId'])
      // One column more than the select list: only the name can tell.
      expect(sourceOf(`select max(Elapsed), ${path} from events group by ${path}`, table('x', '1.ServiceId', 'y'), 1)?.field, path).toBe(path);
    expect(sourceOf("select max(@Properties['1'].Sum) from events group by @l", table('@l', 'max(1.Sum)'), 1)?.field).toBe("@Properties['1'].Sum");
    expect(sourceOf("select count(*) from events group by @Properties['0']", table('0', 'count'), 0)).toEqual({ field: "@Properties['0']", call: null });
  });

  it('of select * is the property of that name', () => {
    expect(sourceOf('select * from events', table('@t', '1', 'Body'), 1)?.field).toBe("@Properties['1']");
    expect(sourceOf('from events', table('@t', '1', 'Body'), 2)?.field).toBe('Body');
  });

  it('is told of a percentile as of any aggregate', () => {
    const text = 'select @name, p95(@duration where @status = \'Error\') as slow from spans group by @name';
    expect(sourceOf(text, table('@name', 'slow'), 1)).toEqual({ field: '@duration', call: { name: 'p95', field: '@duration', where: "@status = 'Error'" } });
  });

  it('is not one a node can be read from when it is itself read out of a document', () => {
    expect(readableField({ field: "fromXml(Body, '/a')", call: null }, '<b/>')).toBeNull();
    expect(readableField({ field: 'fromJson(P).a', call: null }, { b: 1 })).toBe('fromJson(P).a');
    expect(readableField({ field: 'Body', call: { name: 'list', field: 'Body', where: null } }, ['a'])).toBeNull();
  });

  it('is taken in a grouped query the way the column takes it', () => {
    const text = 'select @tr, last(Body where has(Url)) as request from events group by @tr';
    const source = sourceOf(text, table('@tr', 'request'), 1)!;
    expect(columnFor(text, source, "fromXml(Body, '/a')")).toBe("last(fromXml(Body, '/a') where has(Url))");
    expect(columnFor('select Body from events', { field: 'Body', call: null }, "fromXml(Body, '/a')")).toBe("fromXml(Body, '/a')");
  });
});
