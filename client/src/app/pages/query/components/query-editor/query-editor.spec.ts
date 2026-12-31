import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';

import { QueryField } from '../../../../core/models/query.model';
import { QueryEditorComponent } from './query-editor';

const field = (path: string): QueryField => ({ path, type: 'text', share: 1, document: null, samples: null });

/** The keys of the editor while something is offered: a pick must not cost the reader what they typed. */
describe('typing in the query editor', () => {
  let fixture: ComponentFixture<QueryEditorComponent>;
  const area   = () => fixture.nativeElement.querySelector('textarea') as HTMLTextAreaElement;
  const rows   = () => Array.from(fixture.nativeElement.querySelectorAll('.qe-item') as NodeListOf<HTMLElement>);
  const picked = () => rows().find(r => r.getAttribute('aria-selected') === 'true')?.querySelector('.qe-name')!.textContent;

  const type = async (text: string) => {
    for (const letter of text) {
      area().setRangeText(letter, area().selectionStart, area().selectionEnd, 'end');
      area().dispatchEvent(new InputEvent('input', { inputType: 'insertText', data: letter }));
      await fixture.whenStable();
    }
  };
  /** A key as the browser has it: what the page does not take for itself, the textarea does. */
  const press = async (key: string) => {
    const e = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
    area().dispatchEvent(e);
    if (key === 'Enter' && !e.defaultPrevented) {
      area().setRangeText('\n', area().selectionStart, area().selectionEnd, 'end');
      area().dispatchEvent(new InputEvent('input', { inputType: 'insertLineBreak' }));
    }
    await fixture.whenStable();
  };

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(QueryEditorComponent);
    fixture.componentRef.setInput('text', '');
    fixture.componentRef.setInput('fields', { events: ['Description', 'Android', 'Order.Id', 'AmountTotal', 'Amount'].map(field), spans: null });
    fixture.componentInstance.textChange.subscribe(text => fixture.componentRef.setInput('text', text));
    await fixture.whenStable();
  });
  afterEach(() => TestBed.resetTestingModule());

  it('highlights clauses without changing the spelling or treating field names as SQL', async () => {
    const sql = "SeLeCt Order.Id, count(*) as Total\nfrom events where Enabled = true and Label = 'SELECT' limit 10";
    fixture.componentRef.setInput('text', sql);
    await fixture.whenStable();
    const paint = fixture.nativeElement.querySelector('.qe-paint') as HTMLElement;
    const words = (kind: string) => Array.from(paint.querySelectorAll(`[data-kind="${kind}"]`), span => span.textContent);
    expect(paint.textContent).toBe(sql + ' ');
    expect(words('clause')).toEqual(['SeLeCt', 'from', 'where', 'limit']);
    expect(words('name')).toContain('Order');
    expect(words('function')).toEqual(['count']);
    expect(words('keyword')).toEqual(['as', 'and']);
    expect(words('literal')).toEqual(['true']);
    expect(words('string')).toEqual(["'SELECT'"]);
    expect(words('number')).toEqual(['10']);
  });

  it('leaves a word that is written out, and Enter after it is a line break', async () => {
    for (const line of ['select @t, Amount', 'from events', 'where Amount = 1 and', 'Amount = 2 or', 'Amount = 3', 'order by @t desc']) {
      await type(line);
      await press('Enter');
    }
    expect(area().value).toBe('select @t, Amount\nfrom events\nwhere Amount = 1 and\nAmount = 2 or\nAmount = 3\norder by @t desc\n');
    expect(rows()).toEqual([]);
  });

  it('has its suggestions outside of what scrolls: an editor of two lines would show one of them', async () => {
    await type('select A');
    expect(rows().length).toBeGreaterThan(1);
    expect(rows()[0].closest('.qe-scroll')).toBeNull();
  });

  it('completes a word that is not, with Enter and with Tab', async () => {
    await type('select Desc');
    expect(picked()).toBeUndefined();   // desc is a word of its own
    await press('Tab');
    expect(area().value).toBe('select Description');
    await type(', Andr');
    expect(picked()).toBe('Android');
    await press('Enter');
    expect(area().value).toBe('select Description, Android');
  });

  it('takes the row the arrows chose, a written-out word or not', async () => {
    await type('select Amount');
    await press('ArrowDown');
    expect(picked()).toBe('AmountTotal');
    await press('Enter');
    expect(area().value).toBe('select AmountTotal');
  });
});
