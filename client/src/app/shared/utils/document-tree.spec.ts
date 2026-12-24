import { describe, expect, it } from 'vitest';

import { DocNode, documentFormat, readDocument } from './document-tree';

const REPLY = '<Reply Version="2.0"><ErrorCode>13</ErrorCode><Note>it\'s blocked</Note>'
  + '<Balance Currency="USD">25.00</Balance><Limits><Limit>1</Limit><Limit>2</Limit></Limits></Reply>';

/** The nodes from the root down the names given. */
function at(text: string, path: string, ...names: string[]): DocNode {
  let level = readDocument(text, path)!.roots;
  let node!: DocNode;
  for (const name of names) {
    node  = level.find(n => n.name === name)!;
    expect(node, `${name} of ${level.map(n => n.name).join(', ')}`).toBeDefined();
    level = node.children();
  }
  return node;
}

describe('A document in a text property', () => {
  it('is told by how the text starts, and only a whole one has a tree', () => {
    expect(documentFormat('  <Reply/>')).toBe('xml');
    expect(documentFormat('<?xml version="1.0"?><a/>')).toBe('xml');
    expect(documentFormat('{"a":1}')).toBe('json');
    expect(documentFormat('[{"a":1}]')).toBe('json');
    for (const text of ['', '  ', 'plain', '< 5', '<- back', '[INFO] started', '{0} of {1}', '5']) {
      expect(documentFormat(text), text).toBeNull();
      expect(readDocument(text, 'P'), text).toBeNull();
    }
    for (const text of ['<Reply><ErrorCode>13</Err', '{"a":1', '[1] of [2]', '{}', '[]', '<a>&e;</a>',
                        '<!DOCTYPE a [<!ENTITY e "x">]><a>&e;</a>']) {
      expect(readDocument(text, 'P'), text).toBeNull();
    }
  });

  it('an XML node knows the XPath the server finds it by', () => {
    expect(at(REPLY, 'Body', 'Reply', 'ErrorCode').target!.expr).toBe("fromXml(Body, '/Reply/ErrorCode')");
    expect(at(REPLY, 'Body', 'Reply', 'ErrorCode').target!.condition(false)).toBe("fromXml(Body, '/Reply/ErrorCode') = '13'");
    expect(at(REPLY, 'Body', 'Reply', 'ErrorCode').target!.condition(true)).toBe("fromXml(Body, '/Reply/ErrorCode') <> '13'");
    expect(at(REPLY, 'Body', 'Reply', '@Version').target!.condition(false)).toBe("fromXml(Body, '/Reply/@Version') = '2.0'");
    expect(at(REPLY, 'Body', 'Reply', 'Note').target!.condition(false)).toBe("fromXml(Body, '/Reply/Note') = 'it''s blocked'");
    expect(at(REPLY, 'Body', 'Reply', 'Balance', '#text').target!.expr).toBe("fromXml(Body, '/Reply/Balance')");
    expect(at(REPLY, 'Body', 'Reply', 'Limits').target!.condition(false)).toBe("fromXml(Body, 'count(/Reply/Limits)') > 0");
    expect(at(REPLY, 'Body', 'Reply', 'Limits').target!.condition(true)).toBe("fromXml(Body, 'count(/Reply/Limits)') = 0");
  });

  it('a repeated element has a number, and can be asked of all at once', () => {
    const second = at(REPLY, 'Body', 'Reply', 'Limits', 'Limit [2]');
    expect(second.target!.expr).toBe("fromXml(Body, '/Reply/Limits/Limit[2]')");
    expect(second.target!.any!(false)).toBe(`fromXml(Body, 'count(/Reply/Limits/Limit[.="2"])') > 0`);
    expect(second.target!.any!(true)).toBe(`fromXml(Body, 'count(/Reply/Limits/Limit[.!="2"])') > 0`);
    expect(at(REPLY, 'Body', 'Reply', 'ErrorCode').target!.any).toBeNull();
    expect(at(REPLY, 'Body', 'Reply', 'Limits').note).toBe('2 × Limit');
    expect(at(REPLY, 'Body', 'Reply').note).toBe('5 items');
  });

  it('a name in a namespace goes by its local part, and a declaration cannot be filtered by', () => {
    const soap = '<s:Envelope xmlns:s="urn:x"><s:Body><code xmlns="">7</code></s:Body></s:Envelope>';
    expect(at(soap, 'Soap', 's:Envelope', 's:Body', 'code', '#text').target!.condition(false))
      .toBe(`fromXml(Soap, '/*[local-name()="Envelope"]/*[local-name()="Body"]/code') = '7'`);
    expect(at(soap, 'Soap', 's:Envelope', '@xmlns:s').target).toBeNull();
  });

  it('text beside elements is counted as XPath counts it, a CDATA section with the text it touches', () => {
    const mixed = '<p>one<b>two</b>thr<![CDATA[ee]]></p>';
    const [one, , three] = at(mixed, 'P', 'p').children();
    expect([one.value, one.target!.expr]).toEqual(['one', "fromXml(P, '/p/text()[1]')"]);
    expect([three.value, three.target!.expr]).toEqual(['three', "fromXml(P, '/p/text()[2]')"]);
  });

  // The conditions here and in the two after it are asked of the server in DocumentTreeConditionTests.
  it('white space alone is no text, as the server reads it, unless the document says it is', () => {
    const note = at('<Note>\n <b>x</b> hello <i>y</i></Note>', 'P', 'Note');
    expect(note.children().map(n => n.name)).toEqual(['b', '#text', 'i']);
    expect(note.children()[1].target!.condition(false)).toBe("fromXml(P, '/Note/text()[1]') = ' hello '");
    expect(at('<R><A>  </A></R>', 'P', 'R', 'A').target!.condition(false)).toBe("fromXml(P, '/R/A') = ''");
    expect(at('<R><A> <![CDATA[ x]]></A></R>', 'P', 'R', 'A').target!.condition(false)).toBe("fromXml(P, '/R/A') = ' x'");
    expect(at('<R xml:space="preserve"><A>  </A></R>', 'P', 'R', 'A').target!.condition(false)).toBe("fromXml(P, '/R/A') = '  '");
  });

  it('two of one local name are told apart by their namespaces', () => {
    const xml = '<R xmlns:a="urn:a" xmlns:b="urn:b" type="1" a:type="2"><Code>7</Code><a:Code>8</a:Code><b:Code>9</b:Code><b:Other>5</b:Other></R>';
    const cond = (name: string) => at(xml, 'P', 'R', name).target!.condition(false);
    expect(cond('Code')).toBe("fromXml(P, '/R/Code') = '7'");
    expect(cond('a:Code')).toBe(`fromXml(P, '/R/*[local-name()="Code" and namespace-uri()="urn:a"]') = '8'`);
    expect(cond('b:Code')).toBe(`fromXml(P, '/R/*[local-name()="Code" and namespace-uri()="urn:b"]') = '9'`);
    expect(cond('b:Other')).toBe(`fromXml(P, '/R/*[local-name()="Other"]') = '5'`);
    expect(cond('@type')).toBe("fromXml(P, '/R/@type') = '1'");
    expect(cond('@a:type')).toBe(`fromXml(P, '/R/@*[local-name()="type" and namespace-uri()="urn:a"]') = '2'`);
  });

  it('a key that is a word of the language stands in brackets, and a number has no exponent', () => {
    const json = '{"length":5,"dateTime":"x","items":[{"replace":1}],"big":1e21,"small":-1.5e-7,"order":{"values":2}}';
    const cond = (...names: string[]) => at(json, 'P', ...names).target!.condition(false);
    expect(cond('length')).toBe("fromJson(P)['length'] = 5");
    expect(cond('dateTime')).toBe("fromJson(P)['dateTime'] = 'x'");
    expect(cond('items', '0', 'replace')).toBe("fromJson(P).items[0]['replace'] = 1");
    expect(cond('order', 'values')).toBe('fromJson(P).order.values = 2');
    expect(cond('big')).toBe('fromJson(P).big = 1000000000000000000000.0');
    expect(cond('small')).toBe('fromJson(P).small = -0.00000015');
  });

  it('may have a line break or a byte order mark before it, and no space the server does not know', () => {
    expect(at('\r\n<?xml version="1.0"?><R><A>1</A></R>', 'P', 'R', 'A').value).toBe('1');
    expect(at('\ufeff<?xml version="1.0"?><R><A>1</A></R>', 'P', 'R', 'A').value).toBe('1');
    expect(at('\n{"a":1}', 'P', 'a').value).toBe('1');
    for (const text of ['\u00a0<R><A>1</A></R>', '\u00a0{"a":1}', '\ufeff{"a":1}']) expect(readDocument(text, 'P'), JSON.stringify(text)).toBeNull();
  });

  it('nested deeper than the stack goes is shown as it was logged', () => {
    const deep = '{"a":'.repeat(20_000) + '1' + '}'.repeat(20_000);
    expect(readDocument(deep, 'P')?.pretty() ?? deep).toBe(deep);
  });

  it('a JSON node knows its path, its type and every digit of its number', () => {
    const json = '{"order":{"id":9007199254740993,"amount":"25.00","paid":true,"note":null,"x-key":1,"items":[{"sku":"A-1"}],"none":[]}}';
    const cond = (...names: string[]) => at(json, 'Payload', ...names).target!.condition(false);
    expect(cond('order', 'id')).toBe('fromJson(Payload).order.id = 9007199254740993');
    expect(cond('order', 'amount')).toBe("fromJson(Payload).order.amount = '25.00'");
    expect(cond('order', 'paid')).toBe('fromJson(Payload).order.paid = true');
    expect(cond('order', 'note')).toBe('fromJson(Payload).order.note = null');
    expect(cond('order', 'x-key')).toBe("fromJson(Payload).order['x-key'] = 1");
    expect(cond('order', 'items', '0', 'sku')).toBe("fromJson(Payload).order.items[0].sku = 'A-1'");
    expect(cond('order')).toBe('has(fromJson(Payload).order)');
    expect(cond('order', 'none')).toBe('has(fromJson(Payload).order.none)');
    expect(at(json, 'Payload', 'order').note).toBe('7 fields');
    expect(at(json, 'Payload', 'order', 'items').note).toBe('1 item');
    expect(at(json, 'Payload', 'order', 'amount').quoted).toBe(true);
  });

  it('is written with line breaks when it has none, and left as it is when it has', () => {
    expect(readDocument(REPLY, 'Body')!.pretty().split('\n').slice(0, 5)).toEqual([
      '<Reply Version="2.0">', '  <ErrorCode>13</ErrorCode>', "  <Note>it's blocked</Note>",
      '  <Balance Currency="USD">25.00</Balance>', '  <Limits>',
    ]);
    expect(readDocument(REPLY, 'Body')!.pretty().endsWith('  </Limits>\n</Reply>')).toBe(true);
    expect(readDocument('<p>one<b>two</b></p>', 'P')!.pretty()).toBe('<p>one<b>two</b></p>');
    expect(readDocument('{"a":[1,2]}', 'P')!.pretty()).toBe('{\n  "a": [\n    1,\n    2\n  ]\n}');
    expect(readDocument('{\n"a":1 }', 'P')!.pretty()).toBe('{\n"a":1 }');
  });
});
