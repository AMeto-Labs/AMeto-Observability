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
    expect(after([span('0', 5)], 'retry', [span('0', 3)])).toBe('03 05');   // two that came with no id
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
  });
});
