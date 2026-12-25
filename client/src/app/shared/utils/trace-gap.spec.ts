import { describe, expect, it } from 'vitest';
import { SpanDto, TraceGap } from '../../core/models/span.model';
import { spansAfterReading } from './trace-gap';

/** WHAT IS SHOWN OF A TRACE THAT WAS READ AGAIN, by what was on screen and by what the answer says it lacks. */
describe('the spans after a trace was read again', () => {
  const span = (id: string, at: number) => ({ spanId: id, startTimeUnixNano: at, name: id + at }) as SpanDto;
  const R = span('r', 1), A = span('a', 2), B = span('b', 3), C = span('c', 4);
  const after = (came: SpanDto[], gap: TraceGap | null, before: SpanDto[]) =>
    spansAfterReading(came, gap, before).map(s => s.name).join(' ');

  it('are the answer, in order, when it is of the whole trace', () => {
    expect(after([B, R], null, [])).toBe('r1 b3');
    expect(after([B, R], null, [R, A, B])).toBe('r1 b3');
    expect(after([C, A, B], null, [R, A, B])).toBe('a2 b3 c4');
  });

  it('are both, once each, when it lacks some', () => {
    for (const gap of ['retry', 'unreadable'] as const) {
      expect(after([C, B], gap, [R, A, B])).toBe('r1 a2 b3 c4');
      expect(after([B, A], gap, [])).toBe('a2 b3');
    }
  });

  it('are told apart by their ids, and by their starts when they came with none', () => {
    expect(after([span('a', 9), B], 'retry', [R, A])).toBe('r1 b3 a9');
    for (const none of ['', '0000000000000000'])
      expect(after([span(none, 5), span(none, 6)], 'retry', [span(none, 3), span(none, 5)]))
        .toBe([3, 5, 6].map(at => none + at).join(' '));
  });

  it('keep their places when they started at once', () => {
    const child = span('child', 1), sibling = span('sibling', 1);
    expect(after([child, sibling, C], 'retry', [R, child])).toBe('r1 child1 sibling1 c4');
  });

  it('take a span as it came last', () => {
    const longer = { ...A, name: 'a, ended' };
    expect(after([longer, B], 'retry', [R, A])).toBe('r1 a, ended b3');
  });

  it('are the very ones on screen when nothing new came', () => {
    const before = [R, A, B];
    expect(spansAfterReading([], null, before)).toBe(before);
    expect(spansAfterReading([], 'retry', before)).toBe(before);
    expect(spansAfterReading([A, R], 'retry', before)).toBe(before);
    expect(spansAfterReading([A, R, B], null, before)).not.toBe(before);
    expect(before).toEqual([R, A, B]);
  });
});
