import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { describe, it, expect, afterEach } from 'vitest';

import { ReferenceComponent } from './reference';

/**
 * The handbook's TraceQL section, as the server's parser reads a query. It used to say that `=~`
 * is `=`, its pattern never evaluated: `=~` and `!~` are regular expressions now, and
 * `nestedSetParent < 0` is the root test.
 */
describe('the handbook on TraceQL', () => {
  afterEach(() => TestBed.resetTestingModule());

  function tracesSection(): HTMLElement {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider({ ...icons }) },
      ],
    });
    const fixture = TestBed.createComponent(ReferenceComponent);
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('#traces')!;
  }

  /** The text as a reader sees it: each run of white space one space. */
  const words = (el: Element) => el.textContent!.replace(/\s+/g, ' ').trim();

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
});
