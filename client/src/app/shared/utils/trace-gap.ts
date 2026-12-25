import { SpanDto, TraceGap } from '../../core/models/span.model';

/** Over the spans of a trace that was not read whole. */
export function gapNote(gap: TraceGap): string {
  return gap === 'retry'
    ? 'Some spans may be missing: a storage file did not open this time'
    : 'Some spans may be missing: a storage file could not be read. The server log names it';
}

/** In place of the spans of such a trace when none was found. */
export function noSpansGapNote(gap: TraceGap): string {
  return gap === 'retry'
    ? 'No spans found, but a storage file did not open: the trace may be in it'
    : 'No spans found, but a storage file could not be read: the trace may be in it';
}

/** What a span is told by, as the server tells it: its id, or its start when it came with none. */
function keyOf(s: SpanDto): string {
  return /[^0]/.test(s.spanId) ? s.spanId : `0|${s.startTimeUnixNano}`;
}

/**
 * The spans to show after a trace on screen was read again. An answer that says it lacks some adds to
 * those shown `before`: the ones it lacks may be in a file that opened then and did not now. One of the
 * whole trace stands alone, but for an empty one: what is on screen then is all there is to show.
 */
export function spansAfterReading(spans: SpanDto[], gap: TraceGap | null, before: SpanDto[]): SpanDto[] {
  if (!spans.length) return before;
  let all = [...spans];
  if (gap) {
    const had = new Set(before.map(keyOf)), came = new Map(spans.map(s => [keyOf(s), s]));
    const added = spans.filter(s => !had.has(keyOf(s)));
    if (!added.length) return before;   // nothing new
    all = [...before.map(s => came.get(keyOf(s)) ?? s), ...added];   // of one start: those shown first
  }
  return all.sort((a, b) => a.startTimeUnixNano - b.startTimeUnixNano);
}
