import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, afterEach } from 'vitest';

import { TRACEQL_TOKENS } from '../../shared/utils/traceql';
import { ReferenceComponent } from './reference';

function section(id: string): HTMLElement {
  TestBed.configureTestingModule({
    providers: [
      provideZonelessChangeDetection(),
      { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
    ],
  });
  const fixture = TestBed.createComponent(ReferenceComponent);
  fixture.detectChanges();
  return (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('#' + id)!;
}

/** The text as a reader sees it: each run of white space one space. */
const words = (el: Element) => el.textContent!.replace(/\s+/g, ' ').trim();

afterEach(() => TestBed.resetTestingModule());

/** The property paths of the logs' filter, `[%]` among them in the words of the approved board. */
describe('the handbook on the logs\' property paths', () => {
  it('names [%], any element of a list, after the element by index', () => {
    const paths = [...section('logs').querySelectorAll('.path-list li')].map(words);
    expect(paths.slice(-2)).toEqual([
      'Tags[0] — array element by index',
      "Items[%].Sku — any element of a list: Items[%].Sku = 'A-1' holds when some item has it",
    ]);
  });
});

describe('the handbook on alerts', () => {
  it('says what a silence and a maintenance window let through', () => {
    const silences = [...section('alerts').querySelectorAll('li')].map(words).find(t => t.startsWith('Silences'));
    expect(silences).toBe('Silences & maintenance windows mute dispatch for a day/time range and severity scope. '
      + 'The resolve of an incident announced before it still goes out.');
  });
});

/**
 * The handbook's TraceQL section, as the server's parser reads a query. It used to say that `=~`
 * is `=`, its pattern never evaluated: `=~` and `!~` are regular expressions now, and
 * `nestedSetParent < 0` is the root test.
 */
describe('the handbook on TraceQL', () => {
  const tracesSection = () => section('traces');

  it('says =~ and !~ are regular expressions, anchored and blind to case, and no longer that =~ is =', () => {
    const section = tracesSection();
    expect(words(section)).not.toContain('treated as');
    const items = [...section.querySelectorAll('li')];
    const operators = items.find(li => words(li).startsWith('Operators:'))!;
    expect([...operators.querySelectorAll('code')].map(words)).toEqual(expect.arrayContaining(['=~', '!~']));
    const patterns = words(items.find(li => words(li).startsWith('Regular expressions:'))!);
    expect(patterns).toContain('against a pattern anchored at both ends');
    expect(patterns).toContain(`{ name =~ '.*checkout.*' } is "contains"`);
    expect(patterns).toContain('ignoring case ((?-i) in the pattern turns case back on); !~ is its negation');
    expect(patterns).toContain('A string with none of \\ . * + ? | ( ) [ ] { } ^ $ is not a pattern');
  });

  it('lists the root test with its example, and =~ and !~ on the name and the service', () => {
    const rows = [...tracesSection().querySelectorAll('tbody tr')]
      .map(r => [...r.querySelectorAll('td')].map(words));
    expect(rows.find(r => r[0] === 'nestedSetParent')?.[2]).toBe('{ nestedSetParent < 0 }');
    expect(rows.find(r => r[0] === 'name · span.name')?.[1]).toContain('=~ !~');
    expect(rows.find(r => r[0] === 'service · service.name')?.[1]).toContain('=~ !~');
  });

  // `http.status_code` without its dot is no intrinsic the parser knows: it reads the attribute of that
  // name, which a .NET 8+ service, sending `http.response.status_code`, never has. The promoted status
  // is `.http.status_code`, in the row, in every example and in the hints.
  it('writes the promoted HTTP status with its dot, in its row, its examples and the hints', () => {
    const section = tracesSection();
    const rows = [...section.querySelectorAll('tbody tr')].map(r => [...r.querySelectorAll('td')].map(words));
    const status = rows.find(r => r[0] === '.http.status_code');
    expect(status?.[2]).toBe('{ .http.status_code >= 500 }');
    expect(status?.[1]).toContain('with its dot: without one it is only the attribute of that name');
    const code = [...section.querySelectorAll('code')].map(words);
    expect(code.filter(c => c.includes('http.status_code')).length).toBeGreaterThan(2);
    expect(code.filter(c => /(^|[^.\w])http\.status_code/.test(c))).toEqual([]);
    expect(TRACEQL_TOKENS).toContain('.http.status_code');
    expect(TRACEQL_TOKENS).not.toContain('http.status_code');
  });

  it('lists what a span says besides its attributes: its events and the text of its status', () => {
    const section = tracesSection();
    const rows = [...section.querySelectorAll('tbody tr')].map(r => [...r.querySelectorAll('td')].map(words));
    const names = rows.map(r => r[0]);
    expect(names.slice(names.indexOf('nestedSetParent'))).toEqual(
      ['nestedSetParent', 'statusMessage', 'event:name · event.name', 'event.any.attribute', '.any.attribute']);
    expect(rows.find(r => r[0] === 'event.any.attribute')?.[2]).toBe("{ event.exception.type =~ '.*Timeout.*' }");
    const items = [...section.querySelectorAll('li')].map(words);
    expect(items.find(text => text.startsWith('Events:'))).toBe('Events: one is enough. != and !~ hold when some event has the attribute and none has the value, '
      + 'event:name = nil when the span has no events. Two conditions may be met by two different events.');
    expect(items.find(text => text.startsWith('Presence:'))).toContain('Of the intrinsics only statusMessage and those of an event can be missing; '
      + 'the others are on every span, so nil does not apply to them.');
    expect([...section.querySelectorAll('code.ex.block')].map(words)).toEqual(expect.arrayContaining(
      ["{ service = 'payments' && event.exception.type = 'System.TimeoutException' }", "{ event:name = 'exception' && status != error }"]));
  });

  // Strings are read as Tempo reads them, a backslash in quotes beginning an escape (#214); and a
  // query's matches are bounded all together, as each one is.
  it('says what a backslash is in quotes and in backticks, and that a query\'s matches have 5 s in all', () => {
    const items = [...tracesSection().querySelectorAll('li')].map(words);
    const item = (start: string) => items.find(text => text.startsWith(start));
    expect(item('Strings:')).toContain('In quotes a backslash begins an escape, as in Tempo: '
      + '\\" is a quote, \\\\ a backslash, \\n a line break.');
    const patterns = item('Regular expressions:');
    expect(patterns).toContain('Write a pattern with a backslash in backticks: `a\\.b` is a literal dot. In quotes it is "a\\\\.b"');
    expect(patterns).toContain("A match that runs longer than 250 ms on one value, or a query's matches longer than 5 s "
      + 'all together, ends the query with an error naming the pattern.');
  });
});
