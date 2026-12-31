import { renderMessageHtml, renderMessageRowHtml, renderTemplateHtml } from './clef-renderer';

describe('property colours in rows and details', () => {
  for (const render of [renderMessageHtml, renderMessageRowHtml]) {
    it('keeps numeric and boolean strings separate from typed values in ' + render.name, () => {
      const html = render('{0} {Flag} {Name} {Code} {@Data}', {
        0: 0, Flag: false, Name: 'true', Code: '007', Data: { values: [true, -2.5, null] },
      });
      expect(html).toContain('<span class="msg-num">0</span>');
      expect(html).toContain('<span class="msg-bool">false</span>');
      expect(html).toContain('<span class="msg-str">true</span>');
      expect(html).toContain('<span class="msg-str">007</span>');
      expect(html).toContain('<span class="msg-bool">true</span>');
      expect(html).toContain('<span class="msg-val-num">-2.5</span>');
      expect(html).toContain('<span class="msg-null">null</span>');
    });
  }
});

/**
 * What the page takes for a hole of a message template, and which property fills it.
 *
 * The server reads the same grammar when it decides whether an OTLP record's `{OriginalFormat}`
 * may stand for its rendered body (`OtlpMessageTemplate`, src/Ameto.Otel): it takes the template
 * only when every hole the PAGE would see is filled by one attribute. A change here that makes
 * the page see another hole, or another name in one, has to be made there too — these cases are
 * the page's half of that agreement (the server's half: tests/Ameto.Perf,
 * OtlpLogTemplateAttributeTests).
 */
describe('the message template renderer — what a hole is', () => {
  /** The property names the renderer looked up, in order: each one answers with its own name. */
  function names(template: string): string[] {
    const asked: string[] = [];
    const props = new Proxy({}, {
      has: (_t, key) => { asked.push(String(key)); return true; },
      get: (_t, key) => `<${String(key)}>`,
    });
    renderMessageHtml(template, props as Record<string, unknown>);
    return asked;
  }

  const text = (html: string) => html.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&amp;/g, '&');

  it('is a brace, one character or more that is no closing brace, and a closing brace', () => {
    expect(names('Order {OrderId} moved to {State}')).toEqual(['OrderId', 'State']);
    expect(names('no hole here')).toEqual([]);
    expect(names('an empty pair {} is text')).toEqual([]);
    expect(names('a lone { is text, and so is a lone')).toEqual([]);
    expect(names('prose in { braces } is a hole all the same')).toEqual(['braces']);
    expect(names('{a}{b}')).toEqual(['a', 'b']);
  });

  it('names its property by what stands before a colon or a comma, trimmed, without one leading @ or $', () => {
    expect(names('{Elapsed:0.00}')).toEqual(['Elapsed']);
    expect(names('{Count,10}')).toEqual(['Count']);
    expect(names('{Count,10:000}')).toEqual(['Count']);
    expect(names('{ Name }')).toEqual(['Name']);
    expect(names('{@Order}')).toEqual(['Order']);
    expect(names('{$Order}')).toEqual(['Order']);
    expect(names('{@@Order}')).toEqual(['@Order']);
    expect(names('{ @Order }')).toEqual(['Order']);
    expect(names('{@ Order}')).toEqual([' Order']);
    expect(names("{http.method}")).toEqual(['http.method']);
  });

  it('trims every white space the language calls one, the wide ones included', () => {
    // The server's trim is of ASCII alone, so it leaves a template with such a name to the body.
    for (const space of ['\u00A0', '\u2003', '\u2028', '\uFEFF', '\t'])
      expect(names(`{${space}Name${space}}`)).toEqual(['Name']);
    // U+0085 is no white space to the language, though it is one to the server, which only makes
    // the server leave one more template to the body.
    expect(names('{\u0085Name}')).toEqual(['\u0085Name']);
  });

  it('does not read a doubled brace as one brace', () => {
    // `{{Name}}`: the hole is `{{Name}` and its name `{Name`; the last brace is text.
    expect(names('{{Name}}')).toEqual(['{Name']);
    expect(text(renderMessageHtml('{{Name}}', { Name: 'x' }))).toBe('{{Name}}');
    expect(text(renderMessageHtml('{{Name}}', { '{Name': 'x' }))).toBe('x}');
  });

  it('fills a hole with its property and leaves one with no property as it is written', () => {
    const html = renderMessageHtml('Paid {Amount:0.00} {Currency} by {Buyer}', { Amount: 12.5, Currency: 'KZT' });
    expect(text(html)).toBe('Paid 12.5 KZT by {Buyer}');
    expect(html).toContain('<span class="tmpl-token">{Buyer}</span>');
    // How the sender formatted a value is not kept: the value is shown as it is stored.
    expect(html).toContain('>12.5</span>');
  });

  it('shows a null, a number, a text and an object each in its own way, and escapes what it shows', () => {
    expect(text(renderMessageHtml('{A}', { A: null }))).toBe('null');
    expect(text(renderMessageHtml('{A}', { A: undefined }))).toBe('null');   // a property that is there with no value
    expect(text(renderMessageHtml('{A}', { A: 0 }))).toBe('0');
    expect(text(renderMessageHtml('{A}', { A: false }))).toBe('false');
    expect(text(renderMessageHtml('{A}', { A: '' }))).toBe('');
    expect(text(renderMessageHtml('{A}', { A: { b: [1, 'c'] } }))).toBe('{"b":[1,"c"]}');
    expect(renderMessageHtml('<b>{A}</b>', { A: '<i>&"' })).not.toMatch(/<b>|<i>/);
    expect(text(renderMessageHtml('<b>{A}</b>', { A: '<i>&"' }))).toBe('<b><i>&"</b>');
  });

  it('has nothing to show for no template, and shows a template with no properties as written', () => {
    expect(renderMessageHtml('', { A: 1 })).toBe('');
    expect(renderMessageHtml(null, { A: 1 })).toBe('');
    expect(text(renderMessageHtml('Order {OrderId}', null))).toBe('Order {OrderId}');
  });

  it('draws the holes of a bare template as the keys they are', () => {
    const html = renderTemplateHtml('Paid {Amount:0.00} by {@Buyer}');
    expect(text(html)).toBe('Paid {Amount:0.00} by {@Buyer}');
    expect(parts(html)).toEqual([['key', '{Amount:0.00}'], ['key', '{@Buyer}']]);
  });
});

/** The coloured parts of a rendered message, in order: the role each class names, and its text. */
function parts(html: string): [string, string][] {
  const el = document.createElement('div');
  el.innerHTML = html;
  return Array.from(el.querySelectorAll('[class^="msg-"]:not(.msg-pair)'))
    .map(s => [s.className.slice(4), s.textContent!]);
}

/** What the reader sees of it. */
function seen(html: string): string {
  const el = document.createElement('div');
  el.innerHTML = html;
  return el.textContent!;
}

/** Colour says what a thing is, never which property it is. */
describe('the message template renderer — a colour is a role', () => {
  it('gives a text, a number, a yes or no and a null each its own, whatever the property is called', () => {
    const html = renderMessageHtml('{A} {B} {C} {D}', { A: 'x', B: 7, C: true, D: null });
    expect(parts(html)).toEqual([['str', 'x'], ['num', '7'], ['bool', 'true'], ['null', 'null']]);
    expect(html).not.toContain('style=');
  });

  it('tells keys, values and structure apart in a JSON object, and changes none of its text', () => {
    const value = { a: 'x "y"', n: -1.5, no: false, nil: null, list: [1, 'c'] };
    const html = renderMessageHtml('{O}', { O: value });
    expect(seen(html)).toBe(JSON.stringify(value));
    expect(parts(html).filter(([role]) => role !== 'punct')).toEqual([
      ['key', '"a"'], ['val', '"x \\"y\\""'], ['key', '"n"'], ['val-num', '-1.5'], ['key', '"no"'], ['bool', 'false'],
      ['key', '"nil"'], ['null', 'null'], ['key', '"list"'], ['val-num', '1'], ['val', '"c"'],
    ]);
  });

  it('lets a rule of dashes that opens the message recede, and leaves a dash inside it alone', () => {
    expect(parts(renderMessageHtml('----- Command {N} -- done', { N: 1 }))).toEqual([['punct', '-----'], ['num', '1']]);
    expect(parts(renderMessageHtml('-5 degrees', {}))).toEqual([]);
    expect(parts(renderMessageHtml('{N}--', { N: 1 }))).toEqual([['num', '1']]);
  });
});

/** A list row is scanned, not copied: an object in it is "Key value" pairs. */
describe('the message template renderer — a list row', () => {
  const row = (value: unknown, cut?: boolean) => renderMessageRowHtml('{V}', { V: value }, cut);

  it('is the message itself where it holds no object', () => {
    const props = { A: 'x', B: 7, C: null };
    expect(renderMessageRowHtml('Paid {A} {B} {C} {D}', props)).toBe(renderMessageHtml('Paid {A} {B} {C} {D}', props));
    expect(renderMessageRowHtml('', props)).toBe('');
  });

  it('writes an object as keys and values, without quotes, braces or commas', () => {
    const html = row({ Id: 42, State: 'paid', Ok: true, Note: null });
    expect(seen(html)).toBe('Id 42 State paid Ok true Note null');
    expect(parts(html)).toEqual([
      ['key', 'Id'], ['val-num', '42'], ['key', 'State'], ['val', 'paid'], ['key', 'Ok'], ['bool', 'true'],
      ['key', 'Note'], ['null', 'null'],
    ]);
  });

  it('names a nested field by its path, as the filter language does', () => {
    expect(seen(row({ Field: { Account: '000100200300' }, Locales: [{ Title: 'Bonus' }, { Title: 'Sale' }] })))
      .toBe('Field.Account 000100200300 Locales[0].Title Bonus Locales[1].Title Sale');
    expect(seen(row([{ Id: 1 }, 5]))).toBe('[0].Id 1 [1] 5');
  });

  it('writes a list of plain values as one value', () => {
    expect(seen(row({ Ids: [1, 2, 3], Tag: 'x' }))).toBe('Ids 1, 2, 3 Tag x');
    expect(seen(row([1, 'b', null]))).toBe('1, b, null');
  });

  it('shows what is empty as empty, never as a key with nothing after it', () => {
    expect(seen(row({ A: '', B: [], C: {} }))).toBe('A "" B [] C {}');
    expect(seen(row({}))).toBe('{}');
    expect(seen(row([]))).toBe('[]');
  });

  it('cuts a long token inside an object, and neither a sentence, nor a GUID, nor a value of the message', () => {
    const token = 'a1b2'.repeat(20), words = 'one two three '.repeat(6).trim(), guid = '0f8fad5b-d9cb-469f-a165-70867728950e';
    expect(seen(row({ Sign: token, Text: words, Id: guid }))).toBe(`Sign ${token.slice(0, 24)}… Text ${words} Id ${guid}`);
    expect(seen(row(token))).toBe(token);
    const jwt = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJl';
    expect(seen(row({ Jwt: jwt }))).toBe(`Jwt ${jwt.slice(0, 24)}…`);
    // What is read stays whole, however long and without a space.
    for (const text of [
      'Contoso.Payments.Processing.Events.CaptureFailedV2', 'https://api.example.com/v1/merchant/customers/42/orders',
      '/var/lib/contoso/payments/2026/11/capture-failed', '支付网关在三十秒内没有响应因此交易被自动取消并且已经通知了商户系统管理员请稍后重试一次谢谢合作',
      'ThePaymentGatewayDidNotAnswerWithinThirtySeconds',
    ]) expect(seen(row({ Text: text }))).toBe(`Text ${text}`);
    // A row that shows the whole message shows the whole token.
    expect(seen(row({ Sign: token }, false))).toBe(`Sign ${token}`);
  });

  it('escapes keys and values alike', () => {
    const html = row({ '<b>': '<i>&"' });
    expect(html).not.toMatch(/<b>|<i>/);
    expect(seen(html)).toBe('<b> <i>&"');
  });
});
