import { renderMessageHtml, renderTemplateHtml } from './clef-renderer';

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

  it('colours the holes of a bare template by the same names', () => {
    const html = renderTemplateHtml('Paid {Amount:0.00} by {@Buyer}');
    expect(text(html)).toBe('Paid {Amount:0.00} by {@Buyer}');
    const colour = (hole: string) => new RegExp(`style="--prop:(#[0-9a-f]+)">${hole.replace(/[{}.$@]/g, '\\$&')}<`).exec(html)?.[1];
    const inMessage = (name: string) => /style="--prop:(#[0-9a-f]+)"/.exec(renderMessageHtml(`{${name}}`, { [name]: 'v' }))?.[1];
    expect(colour('{Amount:0.00}')).toBe(inMessage('Amount'));
    expect(colour('{@Buyer}')).toBe(inMessage('Buyer'));
    expect(colour('{Amount:0.00}')).toBeTruthy();
  });
});
