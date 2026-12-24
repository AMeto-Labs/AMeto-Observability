import { describe, expect, it } from 'vitest';

import { collectPropPaths } from '../../../pages/events/store/events-filter.util';
import { currentPrefix } from '../../utils/filter-prefix';
import { jvJoinIndex, jvJoinKey, jvLiteral } from './json-viewer.actions';

/** Every name the client writes into a filter goes through here: the menus, the JSON tab, the suggestions. */
describe('the path of a property', () => {
  it('stands bare where the language reads it so', () => {
    expect(jvJoinKey('', 'Elapsed')).toBe('Elapsed');
    expect(jvJoinKey('Order', 'Amount')).toBe('Order.Amount');
    expect(jvJoinKey('Headers', 'Api-Id')).toBe("Headers['Api-Id']");
    expect(jvJoinIndex('Items', 0)).toBe('Items[0]');
  });

  it('is said with @Properties when its first name is no identifier', () => {
    expect(jvJoinKey('', '1')).toBe("@Properties['1']");
    expect(jvJoinKey(jvJoinKey('', '1'), 'ServiceId')).toBe("@Properties['1'].ServiceId");
    expect(jvJoinKey(jvJoinKey('', '1'), '$type')).toBe("@Properties['1']['$type']");
    expect(jvJoinKey('', 'http.request.method')).toBe("@Properties['http.request.method']");
    expect(jvJoinKey('', "it's a \\ path")).toBe("@Properties['it\\'s a \\\\ path']");
  });

  it('has brackets round a word of the language, but not where it is a part of a name', () => {
    expect(jvJoinKey('', 'Length')).toBe("@Properties['Length']");
    expect(jvJoinKey(jvJoinKey('', 'Values'), 'Id')).toBe("@Properties['Values'].Id");
    expect(jvJoinKey("Headers['Api-Id']", 'now')).toBe("Headers['Api-Id']['now']");
    expect(jvJoinKey('Order', 'Length')).toBe('Order.Length');
    expect(jvJoinKey('', 'Limit')).toBe('Limit');
  });

  it('is compared with a number the language reads', () => {
    expect([7, -0.5, 1e21, 1.25e22, 1e-7, -1.5e-10].map(jvLiteral))
      .toEqual(['7', '-0.5', '1000000000000000000000.0', '12500000000000000000000.0', '0.0000001', '-0.00000000015']);
  });

  it('keeps a property that is itself called @Properties', () => {
    expect(jvJoinKey('', '@Properties')).toBe("@Properties['@Properties']");
    expect(jvJoinKey('A', '@Properties')).toBe('A.@Properties');
  });

  it('is suggested as it is written', () => {
    const paths = new Set<string>();
    collectPropPaths({ 0: 'pay', 1: { ServiceId: 9, Items: [{ Sku: 'a' }] }, Elapsed: 3 }, '', paths, 0);
    expect([...paths].sort()).toEqual([
      "@Properties['0']", "@Properties['1']", "@Properties['1'].Items", "@Properties['1'].Items[0].Sku", "@Properties['1'].ServiceId", 'Elapsed',
    ]);
  });
});

/** What a suggestion takes the place of: the whole path, or a pick would be written after half of it. */
describe('the path under the caret', () => {
  const typed = (text: string) => currentPrefix(text, text.length);

  it('is the name being typed', () => {
    expect(typed("@l = 'Error' and Ela")).toBe('Ela');
    expect(typed('has(Request.Pa')).toBe('Request.Pa');
    expect(typed("Region = 'x' ")).toBe('');
    expect(typed("@l in ['Err")).toBe('Err');
  });

  it('goes back through the brackets of @Properties', () => {
    for (const path of ['@Prop', '@Properties', '@Properties[', "@Properties['", "@Properties['1", "@Properties['1'", "@Properties['1']",
                        "@Properties['1'].", "@Properties['1'].Serv", '@Properties[1].Serv', '@Properties.1.Serv', "@Properties['1']['$ty", '@Properties[Ela'])
      expect(typed(`@l = 'Error' and ${path}`), path).toBe(path);
  });

  it('ends with the path', () => {
    expect(typed("@Properties['1'].ServiceId = 9 and Ela")).toBe('Ela');
    expect(typed("@Properties['1'].ServiceId = '")).toBe('');
    expect(typed("@Properties['0'] = 'pay")).toBe('pay');
  });
});
