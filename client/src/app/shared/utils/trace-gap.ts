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

/**
 * The spans to show after a trace on screen was read again. An answer that says it lacks some adds to
 * those shown `before`: the ones it lacks are in a file that did not open since, and are not gone. One of
 * the whole trace stands alone, but for an empty one: what is on screen then is all there is to show.
 */
export function spansAfterReading(spans: SpanDto[], gap: TraceGap | null, before: SpanDto[]): SpanDto[] {
  if (!spans.length) return before;
  let all = [...spans];
  if (gap) {
    const key  = (s: SpanDto) => `${s.spanId}|${s.startTimeUnixNano}`;   // a span may have come with no id
    const came = new Set(spans.map(key));
    const lacked = before.filter(s => !came.has(key(s)));
    if (before.length && all.length + lacked.length === before.length) return before;   // nothing new
    all = [...all, ...lacked];
  }
  return all.sort((a, b) => a.startTimeUnixNano - b.startTimeUnixNano);
}
