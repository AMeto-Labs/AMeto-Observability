/**
 * Settings → AI / MCP: the shapes of the settings API under `/api/mcp` (docs/MCP.md).
 * Names are the server's; nothing here is derived on the client.
 */

/** The ceilings no profile can raise (Connection → Server limits). */
export interface McpLimits {
  responseBudgetTokens: number;
  maxWindowMinutes: number;
  maxEvents: number;
  callsPerMinute: number;
  maxConcurrent: number;
}

/** A value detector; `id` is also what a call's masking breakdown counts its finds under. */
export interface McpDetector {
  id: string;
  name: string;
  on: boolean;
}

/** The stores a tool reads and a rule applies to. */
export type McpSignal = 'logs' | 'traces' | 'metrics';

/** What a tool, or one call of it, reads: a store, or the alerts — which are no store, and nothing a masking rule is for. */
export type McpReads = McpSignal | 'alerts';

/**
 * What a built-in tool is listed under: the signal it reads, or — for one about what is kept here for people, and not about
 * what was logged — a group of its own.
 */
export type McpToolGroup = McpReads | 'queries';

export interface McpBuiltInTool {
  name: string;
  title: string;
  description: string;
  /** True for the tools that take a filter the assistant writes: withdrawn by a profile's Free-form filters switch. */
  takesFreeFilter: boolean;
  /** What the tool reads. */
  signal: McpReads;
  /** What it is listed under; its signal when the server does not say. */
  group?: McpToolGroup;
  /** True for a tool that saves something for people: off in every profile until it is switched on there by itself. */
  writes?: boolean;
  /** True for the tools a new profile is given: the log tools. */
  defaultOn: boolean;
  /** False when the server keeps nothing of the tool's signal (tracing, or the alerts, switched off): offered to no profile. */
  available: boolean;
  /** False: switched off for the whole server, so offered to no profile. */
  enabled: boolean;
}

/** `GET /api/mcp`. */
export interface McpOverview {
  /** The endpoint's path below the deployment prefix: `/mcp`. */
  path: string;
  enabled: boolean;
  /** The signals this server keeps: `logs`, and `traces` and `metrics` unless they are switched off. */
  signals: McpSignal[];
  /**
   * False while the server cannot read the secret the tokens are made with: it was made with
   * another master key, or is damaged. The endpoint is then closed, whatever `enabled` says.
   */
  secretReadable: boolean;
  secretCreatedAt: string;
  limits: McpLimits;
  detectors: McpDetector[];
  tools: McpBuiltInTool[];
}

export type McpToolsMode = 'builtInAndPublished' | 'publishedOnly';
export type McpMaskingMode = 'standard' | 'strict';

export interface McpProfile {
  id: string;
  name: string;
  description: string;
  /** Eight characters of the key's hash: enough to tell two keys apart, useless as a key. */
  keyPreview: string;
  toolsMode: McpToolsMode;
  /** Built-in tools switched on for the profile, by name. */
  tools: string[];
  /** Empty: every service. */
  services: string[];
  maskingMode: McpMaskingMode;
  freeFilters: boolean;
  maxEvents: number;
  maxWindowMinutes: number;
  callsPerMinute: number;
  /** Ids of the saved tools that name this profile, drafts included. */
  publishedTools: string[];
  createdBy: string;
  createdAt: string;
  lastCallAt: string | null;
}

/** What `POST /api/mcp/profiles` takes. */
export interface McpProfileInput {
  name: string;
  description: string;
  toolsMode: McpToolsMode;
  tools: string[];
  services: string[];
  maskingMode: McpMaskingMode;
  freeFilters: boolean;
  maxEvents: number;
  maxWindowMinutes: number;
  callsPerMinute: number;
  /**
   * The saved tools the profile is granted, as one list. Left out, the server keeps the grants
   * as they are — which is what a save that did not touch them wants: a tool's editor may have
   * changed them since the card was filled.
   */
  publishedTools?: string[];
}

/**
 * What `PUT /api/mcp/profiles/{id}` takes: any of the fields above. The server keeps every
 * field the body leaves out, so a change sends what it changes and nothing else.
 */
export type McpProfilePatch = Partial<McpProfileInput>;

export type McpMaskAction = 'hash' | 'remove' | 'keepLast4' | 'keep';

export interface McpRule {
  id: string;
  field: string;
  /** Empty: every service. */
  services: string[];
  action: McpMaskAction;
  /** The signals the rule applies to; on `@name`, `traces` is the span name and `logs` the log property of that name. */
  signals: McpSignal[];
}

/** What `POST` / `PUT /api/mcp/rules` take. The page always sends the signals: the server takes them as given. */
export interface McpRuleInput {
  field: string;
  services: string[];
  action: McpMaskAction;
  signals: McpSignal[];
}

/** `GET /api/mcp/rules/packs`: a pack of ordinary rules, added by a button. */
export interface McpRulePack {
  id: string;
  name: string;
  description: string;
  action: McpMaskAction;
  signals: McpSignal[];
  fields: string[];
  /** The fields whose rule is not there yet: what adding the pack would add. */
  missing: string[];
}

export type McpParameterType = 'string' | 'number' | 'boolean' | 'enum';

export interface McpToolParameter {
  name: string;
  type: McpParameterType;
  required: boolean;
  description: string;
  /** The allowed values of an `enum`. */
  values: string[];
  default: string | null;
}

/** A JSON Schema object as the tool list carries it: only what Settings reads. */
export interface McpInputSchema {
  properties?: Record<string, unknown>;
  required?: string[];
}

export interface McpPublishedTool {
  id: string;
  name: string;
  description: string;
  parameters: McpToolParameter[];
  filter: string;
  /** The properties an answer returns; empty: all of them. */
  fields: string[];
  defaultWindowMinutes: number;
  maxEvents: number;
  order: 'newest' | 'oldest';
  /** False: a draft, saved and offered to nobody. */
  published: boolean;
  /** Ids of the profiles that may call it. */
  profiles: string[];
  createdBy: string;
  createdAt: string;
  updatedAt: string;
  inputSchema: McpInputSchema;
  /**
   * True for a tool saved under a name a built-in tool has had since: the profiles granted it
   * are offered it in place of the built-in one. Absent from an older server.
   */
  sharesBuiltInName?: boolean;
}

/** What `POST` / `PUT /api/mcp/tools` take. */
export interface McpToolInput {
  name: string;
  description: string;
  parameters: McpToolParameter[];
  filter: string;
  fields: string[];
  defaultWindowMinutes: number;
  maxEvents: number;
  order: 'newest' | 'oldest';
  published: boolean;
  profiles: string[];
}

/** `GET /api/mcp/tools`. */
export interface McpToolList {
  builtIn: McpBuiltInTool[];
  published: McpPublishedTool[];
}

/** One entry of `GET /api/mcp/profiles/{id}/tools`: a tool as the profile's key is offered it. */
export interface McpOfferedTool {
  name: string;
  description: string;
  builtIn: boolean;
  inputSchema: McpInputSchema;
}

/**
 * What an answer hid, by what hid it. `rules` and `strict` count by field path, `detectors` by
 * detector id; `ruleIds` — in a call's record only — counts the rules' own hits.
 */
export interface McpMaskedBy {
  rules?: Record<string, number>;
  strict?: Record<string, number>;
  detectors?: Record<string, number>;
  ruleIds?: Record<string, number>;
}

/** `POST /api/mcp/tools/test`: the editor's test run. */
export interface McpToolTestResult {
  text: string;
  isError: boolean;
  status: string;
  /** The template with the test's arguments in place; null when they did not bind. */
  filter: string | null;
  events: number;
  masked: number;
  maskedBy: McpMaskedBy;
  tokens: number;
  elapsedMs: number;
  definition: { name: string; description: string; inputSchema: McpInputSchema };
}

/** One call from the record (`GET /api/mcp/activity`). */
export interface McpCall {
  id: string;
  at: string;
  /** The cursor to continue after this call: UtcTicks as text. */
  afterTs: string;
  tool: string | null;
  /**
   * What the call read: of one about a rule, what that rule is over. A record written before there
   * were other signals carries none and was a log call: the server answers `logs` for it.
   */
  signal?: McpReads | null;
  /** The published tool's id; null for a built-in tool, for a name no tool had, and on an earlier build's record. */
  toolId?: string | null;
  /** True for a built-in tool, false for a published one or a name no tool had; null on an earlier build's record. */
  builtIn?: boolean | null;
  profile: string | null;
  profileId: string | null;
  status: string | null;
  events: number | null;
  masked: number | null;
  tokens: number | null;
  elapsedMs: number | null;
  /** The arguments as the assistant sent them: JSON text. */
  arguments: string | null;
  refusal: string | null;
  /** `input`, `limit`, `masking`, `scope` or `unavailable`. */
  refusalKind: string | null;
  /** The filter as written; for a published tool, its template with the arguments bound in. */
  filter: string | null;
  /** What the call saved for people: `query “Slow payments”`, `draft “Payment errors”`. Null for one that saved nothing. */
  saved?: string | null;
  client: string | null;
  maskedBy: McpMaskedBy | null;
  /**
   * How many refusals past the limit the profile's minute has had so far, this one included. A
   * profile over its calls-per-minute limit has only its 1st, 2nd, 4th, 8th… such refusal of a
   * minute recorded, and each of those records carries the count — `1` on the first. Null or
   * absent for every other call.
   */
  repeats?: number | null;
}

export interface McpActivityPage {
  calls: McpCall[];
  more: boolean;
}

export interface McpActivityQuery {
  profile?: string;
  tool?: string;
  status?: string;
  /** Only the calls that read this; `logs` takes in the records written before there were other signals. */
  signal?: McpReads;
  /** ISO-8601; the server's default is the last 24 hours. */
  from?: string;
  count?: number;
  afterTs?: string;
  afterId?: string;
}

/** `GET /api/mcp/summary`: the calls of a window added up. */
export interface McpSummary {
  hours: number;
  /** True when the window holds more calls than one summary reads: the figures are of the newest only. */
  partial: boolean;
  /** The calls of the record. Past a profile's limit not every call is in it: see `unrecorded`. */
  calls: number;
  /**
   * At least this many more calls were refused past a profile's calls-per-minute limit without
   * being recorded one by one: such a refusal is recorded only as the 1st, 2nd, 4th, 8th… of its
   * minute. `refusals.limit` counts them already; `calls` and `statuses` do not. Absent from an
   * older server.
   */
  unrecorded?: number;
  /**
   * True when any refusal past a profile's limit is in the window. The counts it is part of are
   * then floors even when `unrecorded` is 0: a minute whose last record is its 2nd refusal may
   * have had a 3rd that no record holds. Absent from an older server.
   */
  thinned?: boolean;
  profiles: number;
  events: number;
  /** Of the calls that returned any event; null when none did. */
  medianEvents: number | null;
  masked: number;
  maskedBy: { rules: number; strict: number; detectors: number };
  statuses: Record<string, number>;
  /** The calls by the signal they read. Absent from an older server. */
  signals?: Partial<Record<McpReads, number>>;
  /** Refusals by kind. */
  refusals: Record<string, number>;
  /** Hidden values by the id of the rule that hid them. */
  rules: Record<string, number>;
  /** Hidden values by detector id. */
  detectors: Record<string, number>;
}

/** `GET /api/mcp/tools/usage`. */
export interface McpUsage {
  days: number;
  partial: boolean;
  /**
   * By name alone, as an earlier build counted them: for a name a published tool and a built-in
   * one share, both together.
   */
  calls: Record<string, number>;
  /** By the built-in tool's name. Absent from an older server. */
  builtIn?: Record<string, number>;
  /** By the published tool's id. Absent from an older server. */
  published?: Record<string, number>;
}

/** One event as stored, in the Logs page's own shape. */
export interface McpStoredEvent {
  '@t': string;
  '@mt': string;
  '@l'?: string;
  '@service'?: string;
  '@x'?: { type: string; message?: string; stack?: string };
  props?: Record<string, unknown>;
}

/**
 * One property of an event as an answer carries it. `name` is what the AI gets; `stored` is the
 * name the property is stored under — the same, unless the name itself held a value and was
 * replaced by its token. Absent from an older server, which sends every name as it is stored.
 */
export interface McpSentProperty {
  name: string;
  value: string;
  stored?: string;
}

/**
 * `POST /api/mcp/preview`: one event as stored and as an answer would carry it. A whole number
 * of the stored event past what a double holds is read with its digits kept (`JsonDigits`).
 */
export interface McpPreview {
  /** Absent from an older server, which previews events alone. */
  signal?: 'logs';
  found: boolean;
  /**
   * True when the time budget stopped the read before its end: `found: false` is then no answer
   * that there is no such event. Absent from an older server.
   */
  partial?: boolean;
  stored?: McpStoredEvent;
  sent?: {
    template: string;
    properties: McpSentProperty[];
    exception?: { type: string; message?: string; stack?: string };
  };
  masked?: {
    total: number;
    rules: Record<string, number>;
    strict: Record<string, number>;
    detectors: Record<string, number>;
  };
}

/** A span's name, or one of its attributes, as stored and as an answer would carry it. */
export interface McpSpanValue {
  stored: string;
  /** Null for an attribute an answer leaves out (a remove rule). */
  sent: string | null;
  /** What hid what was sent, each once: `rule:<id>`, `rule`, `strict`, `detector:<id>`. Empty: sent as stored. */
  by: string[];
}

export interface McpSpanAttribute extends McpSpanValue {
  key: string;
  /** The name the attribute is sent under — its token, where the key itself held a value; null when it is left out. */
  name: string | null;
}

/**
 * `POST /api/mcp/preview` with `signal: "traces"`: one span as stored and as a trace answer would
 * carry it. `startTimeUnixNano` passes what a double holds, so it is read with its digits kept.
 */
export interface McpSpanPreview {
  signal: 'traces';
  found: boolean;
  /**
   * True when the read stopped before its end — the time budget, a millisecond holding more spans
   * than a page reads, a stored file that would not read: `found: false` is then no answer that
   * there is no such span.
   */
  partial: boolean;
  traceId?: string;
  spanId?: string;
  service?: string;
  /** Nanoseconds since the epoch: a number, or its digits where a double would change them. */
  startTimeUnixNano?: unknown;
  durationNanos?: unknown;
  kind?: string;
  status?: string;
  name?: McpSpanValue;
  attributes?: McpSpanAttribute[];
  /** True when the stored attributes could not be read: only the name is shown. */
  attributesUnreadable?: boolean;
  masked?: {
    total: number;
    rules: Record<string, number>;
    strict: Record<string, number>;
    detectors: Record<string, number>;
  };
}

/** What `POST /api/mcp/preview` takes. */
export interface McpPreviewRequest {
  profileId?: string;
  mode?: string;
  /** `logs` (the default) or `traces`. */
  signal?: 'logs' | 'traces';
  /** Logs: the filter that picks the event. */
  filter?: string;
  /** Traces: TraceQL that picks the span; braces may be left out. */
  query?: string;
  /** Traces: a trace id (32 hex digits) in place of a query, and the span of it (16). */
  trace?: string;
  span?: string;
}

/** The body of a `400` from this API: the sentence, and the field it is about. */
export interface McpFieldError {
  error: string;
  field?: string;
}
