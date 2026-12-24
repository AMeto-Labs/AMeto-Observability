export interface ExceptionInfoDto {
  type: string;
  message?: string;
  stack?: string;
  inner?: ExceptionInfoDto;
}

export interface EventDto {
  /**
   * ISO-8601 timestamp, as a STRING. The server writes `Timestamp.ToString("O")` and
   * `JSON.parse` never produces a Date, so declaring this one was a fiction the compiler
   * believed: `ng build` failed on the one call that passed it where a string was wanted, and
   * two other call sites carried `as unknown as string` to get past it. The `date` pipe and
   * `new Date(…)` both take the string directly.
   */
  '@t': string;
  '@mt': string;
  '@l': string;
  '@x'?: ExceptionInfoDto;
  '@tr'?: string;
  '@sp'?: string;
  /** The service the event came from — the server's built-in `@service` field. */
  '@service'?: string;
  id: string;
  props?: Record<string, unknown>;
}

export interface EventQueryResult {
  events: EventDto[];
  count: number;
  cursor?: string;
}

export interface EventQueryParams {
  filter?: string;
  from?: string;
  to?: string;
  count?: number;
  dir?: 'forward' | 'backward';
  afterId?: string;
  /** UtcTicks of the cursor event (paired with afterId). A string carries full 100 ns
   *  precision — ticks exceed Number.MAX_SAFE_INTEGER, so a number is only ms-accurate. */
  afterTs?: number | string;
  /** Comma-separated level names to filter by (omit = all levels). */
  levels?: string;
}

/** The log store's counters (GET /api/stats): the segment catalogue summed, with the span it covers. */
export interface StatsDto {
  segments: number;
  totalEvents: number;
  compressedBytes: number;
  uncompressedBytes: number;
  /** The earliest and latest event any segment holds, ISO-8601; null while there are no segments. */
  oldestTimestamp: string | null;
  newestTimestamp: string | null;
}

/** Per-service event counts bucketed over time (GET /api/events/counts). */
export interface EventCountService {
  service: string;
  count: number;
  /** One value per bucket, aligned with <see cref="EventCountsDto.buckets"/>. */
  points: number[];
}

/** Per-level event counts bucketed over time (GET /api/events/counts). */
export interface EventCountLevel {
  level: string;
  count: number;
  /** One value per bucket, aligned with <see cref="EventCountsDto.buckets"/>. */
  points: number[];
}

export interface EventCountsDto {
  from: string;
  to: string;
  bucketSeconds: number;
  total: number;
  sampled: number;
  truncated: boolean;
  /** Bucket start timestamps (unix milliseconds). */
  buckets: number[];
  services: EventCountService[];
  /**
   * Per-level breakdown. Optional for backward compatibility; the header-scan
   * backend always populates it (only levels that actually occurred are present).
   */
  levels?: EventCountLevel[];
}

/**
 * One frame of GET /api/events/counts/stream: the events a FILTER matches, by time bucket and
 * level, as far as they are counted. Every frame is the whole answer so far; the last one before
 * the stream ends is the answer.
 */
export interface EventCountsFrameDto {
  bucketSeconds: number;
  /** Bucket start timestamps (unix milliseconds). The first holds the window's start, the last its end. */
  buckets: number[];
  /**
   * The start (unix milliseconds) of the oldest bucket that is counted. Every bucket from it on is
   * final; every bucket before it holds zeros that are not a count yet — or, in a frame that
   * carries `partial`, never will be.
   */
  countedFrom: number;
  /** The events counted so far. */
  total: number;
  /** Only the levels that have an event so far. */
  levels: EventCountLevel[];
  /** Why the count stopped before the start of the window; the frame is then the last one. */
  partial?: string;
}

/** One message template of the Groups view (GET /api/events/groups). */
export interface EventGroupDto {
  /** The message template, or its beginning (`templateCut`). */
  template: string;
  /** True when the template is longer than `template` shows. */
  templateCut?: boolean;
  count: number;
  /** The level most of the events have, by its full name. */
  level: string;
  /** The services the events came from, the one with most events first. */
  services: string[];
  /** True when there were more services than `services` names. */
  moreServices?: boolean;
  /** When the server first saw the template (unix milliseconds); it may be long before the range. */
  firstSeen: number;
  /** The latest event counted (unix milliseconds). */
  lastSeen: number;
  /** True when the server first saw the template inside the range. */
  isNew?: boolean;
  /** The events of each of the range's 24 bars, the oldest first. */
  trend: number[];
}

/** The events a filter matches, counted by message template (GET /api/events/groups). */
export interface EventGroupsDto {
  from: string;
  to: string;
  /** Every event counted, whatever "new only" leaves out. */
  total: number;
  /** The groups that answer the request; `rows` are the largest of them. */
  groups: number;
  /** The groups of the range, new or not. */
  allGroups: number;
  rows: EventGroupDto[];
  /** The groups `rows` leaves out, and their events. */
  moreGroups: number;
  moreEvents: number;
  /** Events of templates past what one answer keeps apart; they are in `total`. */
  otherEvents?: number;
  /** Since when (unix milliseconds) the server has kept when it first saw a template. */
  trackedSince: number;
  /** The start (unix milliseconds) of what was counted; the range's own start unless `partial`. */
  countedFrom: number;
  /** Why the answer is not the whole of what was asked. */
  partial?: string;
}

/** One row of an aggregation table (GET /api/events/aggregate). */
export interface AggregationRowDto {
  /** Group key values, aligned with `keyColumns`. Null = the event carried no such value. */
  key: (string | null)[];
  /** Computed values, aligned with `valueColumns`. Null = nothing to compute from — not 0. */
  values: (number | null)[];
}

/** Answer to `select … group by …` — a table, not a list of events. */
export interface AggregationDto {
  from: string;
  to: string;
  keyColumns: string[];
  valueColumns: string[];
  rows: AggregationRowDto[];
  /** Events read to produce this. Not the number matched. */
  scanned: number;
  /** Distinct groups seen, which exceeds `rows.length` when a `limit` applied. */
  groupsFound: number;
  /**
   * The numbers are floors, not totals — the scan hit its time budget, its event budget or
   * the cap on distinct groups. Unlike a truncated list of events, which is visibly short, a
   * truncated total looks exactly like a complete one, so this has to be shown.
   */
  partial: boolean;
  /** Why, in a sentence. Present only when `partial`. */
  partialReason?: string;
}

export const LEVELS = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'] as const;
export type Level = (typeof LEVELS)[number];

/** The three-letter badge for a level, keyed by the lowercased name (`error` → `ERR`). */
export const LEVEL_SHORT: Readonly<Record<string, string>> = {
  verbose: 'VRB', debug: 'DBG', information: 'INF',
  warning: 'WRN', error: 'ERR', fatal: 'FTL',
};

/** `ERR` for `Error`; the first three letters, upper-cased, for a level the table does not name. */
export function levelShort(level: string | undefined): string {
  const key = (level ?? 'information').toLowerCase();
  return LEVEL_SHORT[key] ?? key.slice(0, 3).toUpperCase();
}
