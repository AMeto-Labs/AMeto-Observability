import { EventDto } from './event.model';

/**
 * What `POST /api/events/deletions/preview` takes: a filter and the range it is asked in — its two
 * ends, or everything stored.
 */
export interface LogDeletionPreviewRequest {
  filter: string;
  /** ISO-8601; with `to`, and without `allStored`. */
  from?: string;
  /** ISO-8601, inclusive; the server ends a range at now. */
  to?: string;
  allStored?: boolean;
}

/** What a preview counted. The server keeps it for a quarter of an hour, until the next preview. */
export interface LogDeletionPreview {
  /** Names the preview to its confirmation. */
  preview: number;
  filter: string;
  from: string;
  to: string;
  allStored: boolean;
  /** The events a reader is shown now that match: the number a confirmation repeats. */
  events: number;
  services: number;
  firstEvent: string | null;
  lastEvent: string | null;
  /** The files that hold a match, and their size on the disk. */
  files: number;
  bytes: number;
  /** About how long writing those files again takes. */
  seconds: number;
  /** Where the first of `counts` starts, and how long each lasts. */
  chartFrom: string;
  bucketSeconds: number;
  counts: number[];
  /** The newest matches, four at most. */
  samples: EventDto[];
}

/**
 * `running` while files are written again; `incomplete` when a file could not be — its events stay
 * hidden, and on the disk; `stopped` when the server could no longer read the filter.
 */
export type LogDeletionState = 'running' | 'done' | 'incomplete' | 'stopped';

/** One deletion, as `GET /api/events/deletions` lists it, newest first. */
export interface LogDeletionRow {
  id: number;
  at: string;
  user: string;
  filter: string;
  from: string;
  to: string;
  allStored: boolean;
  events: number;
  filesTotal: number;
  filesDone: number;
  filesLeft: number;
  state: LogDeletionState;
  finishedAt: string | null;
}
