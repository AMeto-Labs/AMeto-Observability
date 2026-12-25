/** A service's own days by level; `null` for a level that uses the retention policy's term. */
export interface ServiceTermsRow {
  service: string;
  verboseDays: number | null;
  debugDays: number | null;
  informationDays: number | null;
  warningDays: number | null;
  errorDays: number | null;
  fatalDays: number | null;
}

/** A listed service with what it has in the log files. */
export interface ServiceTermsStatusRow extends ServiceTermsRow {
  /** Events in segment files; what is still in memory is not counted. */
  storedEvents: number;
  /** The start of the quarter-hour its oldest stored event lies in; `null` with nothing stored. */
  oldestEvent: string | null;
}

/** What `GET` and `PUT /api/retention/services` answer. */
export interface ServiceTermsStatus {
  /** The saved table could not be read: until it is saved again nothing is removed for a term. */
  unreadable: boolean;
  services: ServiceTermsStatusRow[];
}
