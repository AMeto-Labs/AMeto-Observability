/** One row in the trace list — represents a single trace via its root span. */
export interface TraceRowDto {
  traceId:           string;
  spanId:            string;
  name:              string;
  serviceName:       string;
  services:          string[];
  status:            string;
  httpMethod:        string;
  httpPath:          string;
  httpStatusCode:    number | null;
  startTimeUnixNano: number;
  durationNanos:     number;
  spanCount:         number;
  /**
   * False: the list read no root span of this trace, so its name and its duration are not known —
   * `name` is empty and `durationNanos` 0 for want of one. Only ever compare with `false`: a TraceQL
   * row of a trace whose root did not match is `null`, its duration that of the span it is of, and
   * a server older than the field sends none.
   */
  hasRoot?:          boolean | null;
  /**
   * On a TraceQL row that may lack spans of its trace: `retry` and `unreadable` as {@link TraceGap},
   * `limit` when there are more than the server reads for a row. Absent on a row of the whole trace.
   */
  partial?:          TraceGap | 'limit';
}

/**
 * Why the spans of a trace may not be all the store holds of it: a storage file did not open this time
 * (`retry` — the same read later may find them), or cannot be read at all (`unreadable`).
 */
export type TraceGap = 'retry' | 'unreadable';

/** The response header that says it (GET /api/traces/{traceId}; of the compare view, for either trace). */
export const TRACE_GAP_HEADER = 'X-Ameto-Trace-Incomplete';

/** The gap a word of {@link TRACE_GAP_HEADER} names; null — none: the trace was read whole. */
export function traceGapOf(word: string | null | undefined): TraceGap | null {
  return word === 'retry' || word === 'unreadable' ? word : null;
}

/** A trace as the server read it. */
export interface TraceRead {
  spans: SpanDto[];
  gap:   TraceGap | null;
}

/** All spans within a single trace (returned by GET /api/traces/{traceId}). */
export interface SpanDto {
  traceId:           string;
  spanId:            string;
  parentSpanId:      string;
  name:              string;
  serviceName:       string;
  kind:              string;
  status:            string;
  httpStatusCode:    number | null;
  startTimeUnixNano: number;
  durationNanos:     number;
  attributes:        Record<string, string>;
}

/** The trace's root span, the one with no parent, or undefined when it is not among `spans`. */
export function rootSpanOf(spans: readonly SpanDto[]): SpanDto | undefined {
  return spans.find(s => !s.parentSpanId || /^0+$/.test(s.parentSpanId));
}

export interface TraceQueryRequest {
  query: string;
  from?:  string;
  to?:    string;
  limit?: number;
}

/** Aggregate stats for the stats cards and the Statistics page's Traces band (GET /api/traces/stats). */
export interface TraceStatsDto {
  totalTraces:    number;
  errorRate:      number;
  p50LatencyMs:   number;
  p95LatencyMs:   number;
  p99LatencyMs:   number;
  throughputRps:  number;
  /** `buckets` equal columns of the window `from` … `to` (the server's reading of the request). */
  totalSparkline: number[];
  errorSparkline: number[];
  from:           string;
  to:             string;
  maxLatencyMs:   number;
  /** Spans and distinct services in the window. */
  spanCount:      number;
  serviceCount:   number;
  /** The window's spans by duration: 19 buckets, `boundsMs` the upper bounds of the first 18. */
  histogram:      { boundsMs: number[]; counts: number[] };
  /** The store as a whole — null when the host registers no store statistics. */
  store:          TraceStoreDto | null;
}

export interface TraceStoreDto {
  spans:         number;
  hotSpans:      number;
  segments:      number;
  fileBytes:     number;
  services:      number;
  oldestStartMs: number | null;
  newestStartMs: number | null;
}

export interface SpanQueryParams {
  from?:          string;
  to?:            string;
  service?:       string;
  spanName?:      string;
  status?:        string;
  minDurationMs?: number;
  maxDurationMs?: number;
  httpStatus?:    string;
  limit?:         number;
}

export const SPAN_STATUSES = ['Unset', 'Ok', 'Error'] as const;
export type  SpanStatus    = (typeof SPAN_STATUSES)[number];

export interface LatencyBucketDto {
  upperMs: number;
  count:   number;
}

export interface LatencyServiceDto {
  service:    string;
  spanCount:  number;
  errorCount: number;
  p50Ms:      number;
  p95Ms:      number;
  p99Ms:      number;
  p999Ms:     number;
  buckets:    LatencyBucketDto[];
}

export interface CompareTracesDto {
  traceA: SpanDto[];
  traceB: SpanDto[];
}

/** Two traces as the server read them. */
export interface ComparedTraces extends CompareTracesDto {
  gapA: TraceGap | null;
  gapB: TraceGap | null;
}

