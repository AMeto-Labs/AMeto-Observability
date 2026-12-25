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

/**
 * `POST /api/storage-limit/plan`: what a limit would remove if it were saved now. Nothing is saved
 * or removed to find it out.
 */
export interface StorageLimitPlan {
  /** The log files a pass would remove for the limit asked about. */
  files: number;
  bytes: number;
  /** The newest event among those files: events up to it would be gone. `null` when no file goes. */
  newestAt: string | null;
  /** The files the limit in force removes by itself now: the limit asked about removes more when `files` is the larger. */
  savedFiles: number;
  /** What the limit would still not be kept by with every file older than a day removed. */
  unkept: {
    /** The size is still passed (`true`) or the free space is still short (`false`). */
    size: boolean;
    leftLogBytes: number;
    /** What the disk would have free; -1 when it cannot say. */
    freeBytes: number;
  } | null;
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
