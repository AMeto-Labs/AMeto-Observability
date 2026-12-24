/** What `PUT /api/storage-limit` takes; sizes in bytes. */
export interface StorageLimitRequest {
  enabled: boolean;
  maxLogBytes: number;
  minFreeBytes: number;
}

/** The disk that holds the log files; the six parts add up to `totalBytes`. */
export interface StorageLimitDisk {
  /** The server's data directory. */
  path?: string;
  /** 0 when the disk cannot say. */
  totalBytes: number;
  /** -1 when the disk cannot say. */
  freeBytes: number;
  logsBytes: number;
  tracesBytes: number;
  metricsBytes: number;
  databaseBytes: number;
  otherBytes: number;
}

/** A level whose events the limit removed before their retention term. */
export interface StorageLimitShortenedTerm {
  level: string;
  keptDays: number;
  termDays: number;
}

/**
 * Why the limit could not be kept at the last pass: no file with an event of the last day is
 * removed for it — or, the free space alone, the disk has not given back what was removed.
 */
export interface StorageLimitUnkept {
  at: string;
  /** The size is passed (`true`) or the free space is short (`false`). */
  size: boolean;
  leftLogBytes: number;
  freeBytes: number;
  /** `false` when part of what is left is older events in a file kept for its newest ones, or damaged files. */
  onlyLastDay: boolean;
  /** Log files removed for the free space that the disk has not given back; 0 or absent when it owes none. */
  unfreedBytes?: number;
}

/** `GET /api/storage-limit`: the limit, what the disk holds now, and what the limit has done. */
export interface StorageLimitStatus extends StorageLimitRequest {
  logBytes: number;
  /** Of `logBytes`, the damaged files set aside: counted, and never removed for the limit. */
  quarantinedBytes?: number;
  disk: StorageLimitDisk;
  lastRemoval: { at: string; files: number; bytes: number } | null;
  shortened: StorageLimitShortenedTerm[];
  unkept: StorageLimitUnkept | null;
}
