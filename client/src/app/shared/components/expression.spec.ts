import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { FormsModule } from '@angular/forms';
import { afterEach, describe, expect, it } from 'vitest';

import { ExpressionComponent } from './expression';
import { expressionParts } from '../utils/filter-highlight';

@Component({
  imports: [ExpressionComponent, FormsModule],
  template: `<app-expression dialect="traceql" [text]="query()"><input [(ngModel)]="query"></app-expression>`,
})
class Host {
  readonly query = signal('{ status = error && duration > 250ms }');
}

describe('query highlighting', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('keeps function names, clauses and quoted keywords distinct in log filters', () => {
    const text = "SeLeCt count(*) from events where Order.Id > 1 and contains(Name, 'it''s select')";
    const parts = expressionParts(text, 'logs');
    expect(parts.map(p => p.text).join('')).toBe(text);
    expect(parts.filter(p => p.kind === 'clause').map(p => p.text)).toEqual(['SeLeCt', 'from', 'where']);
    expect(parts.filter(p => p.kind === 'function').map(p => p.text)).toEqual(['count', 'contains']);
    expect(parts.find(p => p.kind === 'string')?.text).toBe("'it''s select'");
  });

  it('distinguishes TraceQL intrinsics, attributes and durations while typing', () => {
    const query = '{ .status != nil && duration >= 0.5s && name =~ "GET /status';
    const parts = expressionParts(query, 'traceql');
    expect(parts.map(p => p.text).join('')).toBe(query);
    expect(parts).toContainEqual({ text: '.status', kind: 'name' });
    expect(parts).toContainEqual({ text: 'duration', kind: 'clause' });
    expect(parts).toContainEqual({ text: '0.5s', kind: 'number' });
    expect(parts).toContainEqual({ text: '"GET /status', kind: 'string' });
  });

  it('keeps TraceQL event names distinct from event attributes', () => {
    const parts = expressionParts("{ event:name = 'exception' && event.exception.type != nil }", 'traceql');
    expect(parts).toContainEqual({ text: 'event:name', kind: 'clause' });
    expect(parts).toContainEqual({ text: 'event.exception.type', kind: 'name' });
  });

  it('recognises unquoted metric label values, alternatives and alert aggregation', () => {
    const text = 'http.calls · rate · service=api|web,code=503,active=false · group by route';
    const parts = expressionParts(text, 'metrics');
    expect(parts.map(p => p.text).join('')).toBe(text);
    const kind = (value: string) => parts.find(p => p.text.trim() === value)?.kind;
    expect(kind('rate')).toBe('function');
    expect(kind('api')).toBe('string');
    expect(kind('web')).toBe('string');
    expect(kind('503')).toBe('number');
    expect(kind('false')).toBe('literal');
    expect(kind('group by')).toBe('clause');
  });

  it('tracks typing, horizontal scroll and model replacement without interpreting markup', async () => {
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const field = root.querySelector('input')!;
    const paint = root.querySelector<HTMLElement>('.expression-paint')!;
    expect(paint.getAttribute('aria-hidden')).toBe('true');
    expect(paint.textContent).toBe(field.value);
    field.value = '{ name = "<img src=x>" }';
    field.dispatchEvent(new Event('input'));
    await fixture.whenStable();
    expect(paint.textContent).toBe(field.value);
    expect(paint.querySelector('img')).toBeNull();
    field.scrollLeft = 47;
    field.dispatchEvent(new Event('scroll'));
    expect(paint.scrollLeft).toBe(47);
    fixture.componentInstance.query.set('');
    await fixture.whenStable();
    expect(paint.textContent).toBe('');
  });
});
