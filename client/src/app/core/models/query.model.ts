/** What a column of an answer is: a field of an event, a key grouped by, or an aggregate. */
export type QueryColumnRole = 'field' | 'key' | 'value';

export interface QueryColumn {
  readonly name: string;
  readonly role: QueryColumnRole;
}

/** The answer of GET /api/query: one shape for rows, groups and totals. */
export interface QueryTableDto {
  readonly kind: 'rows' | 'groups';
  readonly from: string;
  readonly to: string;
  readonly columns: readonly QueryColumn[];
  /** Values as they were logged: a text, a number, a map or a list; null where there was none. */
  readonly rows: readonly (readonly unknown[])[];
  /** Events read. */
  readonly scanned: number;
  /** There are more rows than the limit let through. */
  readonly more: boolean;
  readonly groupsFound?: number;
  /** Columns a `select *` left out. */
  readonly omittedColumns?: number;
  readonly partial: boolean;
  readonly partialReason?: string;
}

/** What a query reads from. */
export type QuerySourceName = 'events' | 'spans';

export type QueryFieldType = 'text' | 'number' | 'bool' | 'list' | 'time' | 'level' | 'trace' | 'span' | 'status' | 'ms';

/** A field the newest events or spans have, from GET /api/query/fields. */
export interface QueryField {
  /** As a query writes it. */
  readonly path: string;
  readonly type: QueryFieldType;
  /** The part of the sampled events or spans that have it, 0 to 1. */
  readonly share: number;
  /** What it is a field of; the events' when it is not said. */
  readonly of?: QuerySourceName;
  /** For a text that holds a document. */
  readonly document: 'xml' | 'json' | null;
  /** A few of those documents. */
  readonly samples: readonly string[] | null;
}

export interface QueryFieldsDto {
  readonly events: number;
  readonly fields: readonly QueryField[];
}

/** A query kept by name; each user has their own. */
export interface SavedQueryDto {
  readonly id: string;
  readonly name: string;
  readonly query: string;
  readonly updatedAt: string;
}

/** A query an AI profile saved for people over MCP: one list for everybody who may see what it reads. */
export interface AiQueryDto {
  readonly id: string;
  readonly name: string;
  readonly query: string;
  /** The name of the profile that saved it. */
  readonly profile: string;
  readonly savedAt: string;
}
