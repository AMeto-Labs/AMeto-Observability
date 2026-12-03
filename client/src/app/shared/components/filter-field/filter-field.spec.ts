import { TestBed } from '@angular/core/testing';
import { Component, provideZonelessChangeDetection, signal, viewChild } from '@angular/core';
import { describe, it, expect, beforeEach, afterEach } from 'vitest';

import { FilterFieldComponent } from './filter-field';

@Component({
  imports: [FilterFieldComponent],
  template: `<app-filter-field [(value)]="value" [suggestions]="items" [phone]="phone()" (submitted)="submits = submits + 1" />`,
})
class Host {
  readonly value = signal("@l = 'Error' and Ela");
  readonly items = ['@service', 'Elapsed', 'ElapsedMs', 'and'];
  readonly phone = signal(false);
  submits = 0;
  readonly field = viewChild.required(FilterFieldComponent);
}

/**
 * The Logs page's filter field as one component — the Logs toolbar and the alert rule editor draw
 * the same one. What moved out of the toolbar with it: the highlighted mirror, Ctrl+Space with its
 * keys, Enter that submits, and the phone's way of offering words.
 */
describe('the filter field', () => {
  beforeEach(() => TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] }));
  afterEach(() => TestBed.resetTestingModule());

  function setup(phone = false) {
    const fixture = TestBed.createComponent(Host);
    fixture.componentInstance.phone.set(phone);
    fixture.detectChanges();
    const el: HTMLElement = fixture.nativeElement;
    const area = el.querySelector('textarea') as HTMLTextAreaElement;
    area.setSelectionRange(area.value.length, area.value.length);
    return { fixture, host: fixture.componentInstance, el, area };
  }

  function key(area: HTMLTextAreaElement, k: string, init: KeyboardEventInit = {}): void {
    area.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...init }));
  }

  it('mirrors its value into the textarea and highlights it', () => {
    const { el, area } = setup();
    expect(area.value).toBe("@l = 'Error' and Ela");
    expect(el.querySelector('.filter-hl .fh-str')?.textContent).toBe("'Error'");
    expect(el.querySelector('.filter-hl .fh-kw')?.textContent).toBe('and');
  });

  it('opens with Ctrl+Space on the word under the caret, and Enter takes the chosen one', () => {
    const { fixture, host, el, area } = setup();
    key(area, ' ', { ctrlKey: true, code: 'Space' });
    fixture.detectChanges();
    const shown = [...el.querySelectorAll('.suggest-item')].map(i => i.textContent?.trim());
    expect(shown).toEqual(['Elapsed', 'ElapsedMs']);

    key(area, 'ArrowDown');
    key(area, 'Enter');
    fixture.detectChanges();
    expect(host.value()).toBe("@l = 'Error' and ElapsedMs");
    expect(el.querySelector('.suggest-pop')).toBeNull();
    expect(host.submits).toBe(0);
  });

  it('submits on Enter when there is nothing to take', () => {
    const { host, area } = setup();
    key(area, 'Enter');
    expect(host.submits).toBe(1);
  });

  it('on a phone offers the words as they are typed, with no popup, and Enter submits and blurs', () => {
    const { fixture, host, el, area } = setup(true);
    area.focus();
    area.value = "@l = 'Error' and Elap";
    area.setSelectionRange(area.value.length, area.value.length);
    area.dispatchEvent(new Event('input'));
    fixture.detectChanges();

    expect(host.field().matches()).toEqual(['Elapsed', 'ElapsedMs']);
    expect(el.querySelector('.suggest-pop')).toBeNull();

    key(area, 'Enter');
    expect(host.submits).toBe(1);
    expect(document.activeElement).not.toBe(area);
  });
});
