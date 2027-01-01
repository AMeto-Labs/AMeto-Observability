import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpDownloadProgressEvent, HttpErrorResponse, HttpEventType } from '@angular/common/http';
import { Observable, catchError, filter, from, map, switchMap, throwError } from 'rxjs';
import {
  EventDto, EventQueryParams, StatsDto, EventCountsDto, EventCountsFrameDto, AggregationDto, EventGroupsDto,
} from '../models/event.model';
import {
  AlertRule, AlertRuleUpsertRequest, AlertStateSnapshot, AlertHistoryEntry,
  AlertSilence, AlertPreviewResult, MaintenanceWindow, AlertDraft, AlertValidation, ProposedRule,
} from '../models/alert.model';
import { NodeDto } from '../models/node.model';
import { RetentionDto, RetentionRunResult } from '../models/retention.model';
import { StorageLimitPlan, StorageLimitRequest, StorageLimitStatus } from '../models/storage-limit.model';
import { ServiceTermsRow, ServiceTermsStatus } from '../models/service-terms.model';
import { LogDeletionPreview, LogDeletionPreviewRequest, LogDeletionRow } from '../models/log-deletion.model';
import { DiagnosticsDto } from '../models/diagnostics.model';
import { ApiKeyDto, CreatedApiKeyDto, OAuthDomainDto, UserDetailDto, UserDto } from '../models/auth.model';
import {
  CompareTracesDto, ComparedTraces, LatencyServiceDto, SpanDto, SpanMoreDto, SpanQueryParams, TRACE_GAP_HEADER, TraceGap, TraceQueryRequest, TraceRead,
  TraceRowDto, TraceStatsDto, traceGapOf,
} from '../models/span.model';
import {
  MetricSeriesDto, MetricCatalogDto, MetricQueryRequest, HeatmapDto, ExemplarDto, MetricExprRequest, MetricStatsDto,
} from '../models/metric.model';
import { SearchHistoryDto, SearchScope } from '../models/search-history.model';
import { StreamEndDto, StreamFrame } from '../models/stream.model';
import { UpdateStatusDto } from '../models/update.model';
import { AuthService } from './auth.service';
import { appPath } from '../../shared/utils/app-url';
import { SseFrameReader } from '../../shared/utils/sse-frames';

export type ExportFormat = 'json' | 'jsonl' | 'csv';

/** An export: the file, and how many events it holds — fewer than asked for when some are deleted by now. */
export interface ExportedEvents { blob: Blob; count: number }

/** The server's own sentence. A request for a blob gets its error as a blob too. */
async function exportFailure(e: unknown): Promise<string> {
  if (e instanceof HttpErrorResponse && e.error instanceof Blob) {
    try {
      const said = (JSON.parse(await e.error.text()) as { error?: unknown }).error;
      if (typeof said === 'string' && said.trim()) return said.trim();
    } catch { /* not the server's JSON: a proxy's page, or nothing */ }
  }
  return 'The export failed.';
}

@Injectable({ providedIn: 'root' })
export class ApiService {
  private http = inject(HttpClient);
  private auth = inject(AuthService);

  /**
   * Opens an SSE stream authorised by a single-use ticket instead of putting the
   * JWT in the URL (which would leak into proxy logs / history). Fetches the
   * ticket over the normal bearer-authenticated POST, then opens EventSource with
   * `?ticket=`. Returns a teardown that cancels the pending fetch and closes the
   * stream.
   */
  private openTicketedSse(
    path: string,
    params: URLSearchParams,
    wire: (es: EventSource) => void,
    onError: () => void,
  ): () => void {
    let es: EventSource | undefined;
    let cancelled = false;
    const sub = this.http.post<{ ticket: string }>('/api/auth/sse-ticket', {}).subscribe({
      next: ({ ticket }) => {
        if (cancelled) return;
        params.set('ticket', ticket);
        // EventSource is not an HttpClient call, so the interceptor never sees it — and a
        // relative URL would resolve against the current route, not against <base>.
        es = new EventSource(`${appPath(path)}?${params.toString()}`);
        wire(es);
      },
      error: () => { this.auth.verifySession(); onError(); },
    });
    return () => { cancelled = true; sub.unsubscribe(); es?.close(); };
  }

  /**
   * The shape every SSE-backed list on this client has: a ticketed EventSource, one JSON
   * object per `message` frame, a terminal `done`, and a terminal `query-error` carrying the
   * server's own sentence. Written once because the fourth copy is where copies start to
   * disagree — the third already differed only in its strings.
   *
   * <p>Emits {@link StreamFrame}s, not bare rows, because `done` is not only a signal to stop
   * listening: it carries WHY the stream ended (read out, or stopped at the row ceiling, and
   * whether part of the window was lost on the way). That payload used to be discarded here —
   * the `done` handler took no argument — so the same truncated window reached the user as a
   * red banner at one row ceiling and as nothing at all at another, purely because of which
   * limit the request happened to carry. A caller that only wants rows says so with
   * {@link rowsOnly}; a caller that must explain itself reads the ending frame.</p>
   *
   * @param opts.completeOnDone  false for an endless stream (the live tail never sends `done`).
   *        Such a stream never emits an `end` frame either — there is no ending to describe.
   * @param opts.explainSilentFailure
   *        Optional: consulted when the stream failed having delivered NOTHING, where the real
   *        reason is unreadable to the browser. Returns a canceller. Only the log streams have
   *        somewhere to ask.
   */
  private streamJson<T>(
    path: string,
    params: URLSearchParams,
    opts: {
      completeOnDone?: boolean;
      queryErrorMessage: string;
      connectionMessage: string;
      explainSilentFailure?: (report: (message: string) => void) => () => void;
    },
  ): Observable<StreamFrame<T>> {
    return new Observable<StreamFrame<T>>(subscriber => {
      // Copied per subscription: openTicketedSse writes `ticket` into it, and two
      // subscriptions to the same Observable must not share (or overwrite) one ticket.
      const p = new URLSearchParams(params);
      let delivered = false;
      let explain: (() => void) | undefined;
      const teardown = this.openTicketedSse(path, p,
        es => {
          es.onmessage = event => {
            delivered = true;
            try {
              subscriber.next({ kind: 'row', row: JSON.parse(event.data) as T });
            } catch { /* ignore parse errors */ }
          };
          if (opts.completeOnDone !== false)
            es.addEventListener('done', event => {
              es.close();
              // The ending goes out BEFORE the completion, so a subscriber reading it in its
              // `complete` handler has already been given it. Never inside a try around the
              // parse: a payload this client cannot read is an ending it cannot describe, not
              // an ending that did not happen, and the stream must still complete normally.
              subscriber.next({ kind: 'end', end: this.sseEndPayload(event) });
              subscriber.complete();
            });
          // Sent by the server when a query fails AFTER the stream opened (its budget ran
          // out, a segment could not be read). Not named 'error': EventSource dispatches
          // its own connection failures under that name.
          es.addEventListener('query-error', event => {
            es.close();
            subscriber.error(this.sseError(event, opts.queryErrorMessage));
          });
          es.onerror = () => {
            es.close();
            // SSE bypasses authInterceptor — re-check the session so a stale token logs out.
            this.auth.verifySession();
            if (delivered || !opts.explainSilentFailure) {
              subscriber.error(new Error(opts.connectionMessage));
              return;
            }
            // Nothing arrived: most likely the request was REFUSED (bad filter, bad date,
            // server saturated) — and EventSource cannot read the body of a non-200, so
            // ask instead of guessing.
            explain = opts.explainSilentFailure(msg => subscriber.error(new Error(msg)));
          };
        },
        () => subscriber.error(new Error(opts.connectionMessage)));
      return () => { explain?.(); teardown(); };
    });
  }

  /**
   * A list of events in ONE request: the same stream of frames, read by HttpClient. An EventSource
   * cannot send the bearer token, so it has to ask for a ticket first, and a client far from the
   * server waits for that answer before it may ask for the rows. The endless tail keeps its
   * EventSource; the text of a request grows for as long as the request runs.
   *
   * <p>A refusal comes with the server's own words here, so nobody has to ask again why
   * ({@link explainQueryFailure} says the same things in the same cases). An expired token is
   * renewed by the interceptor, as for any other request.</p>
   */
  private listEvents(params: URLSearchParams): Observable<EventDto> {
    return new Observable<EventDto>(subscriber => {
      const frames = new SseFrameReader();
      // What the last frame said. Told when the request is over, which is at once: ending the
      // subscription here would abort the request, and the browser then closes the connection
      // the next one would have used.
      let ending: (() => void) | null = null;
      const take = (text: string): void => {
        for (const { event, data } of frames.read(text)) {
          if (subscriber.closed || ending) return;
          if (event === 'done') { ending = () => subscriber.complete(); return; }
          if (event === 'query-error') {
            ending = () => subscriber.error(this.sseError(new MessageEvent(event, { data }), 'Search failed'));
            return;
          }
          if (event !== 'message') continue;
          let row: EventDto;
          try { row = JSON.parse(data) as EventDto; } catch { continue; }
          subscriber.next(row);
        }
      };
      return this.http.get(`/api/events?${params.toString()}`, {
        headers: { Accept: 'text/event-stream' }, responseType: 'text', observe: 'events', reportProgress: true,
      }).subscribe({
        next: e => {
          if (e.type === HttpEventType.DownloadProgress) take((e as HttpDownloadProgressEvent).partialText ?? '');
          else if (e.type === HttpEventType.Response) take(e.body ?? '');
        },
        // Ended by neither `done` nor `query-error`: cut on the way.
        complete: () => ending ? ending() : subscriber.error(new Error('Failed to load events')),
        error: (err: HttpErrorResponse) => {
          if (ending) { ending(); return; }
          // Cut without an answer: the server ends the streams of a session that is over, and
          // the interceptor hears only of a 401.
          if (err.status === 0) this.auth.verifySession();
          subscriber.error(new Error(this.refusal(err, 'Failed to load events')));
        },
      });
    });
  }

  /** What to say of a request for a stream that was refused, or never got through. */
  private refusal(err: HttpErrorResponse, connectionMessage: string): string {
    if (err.status === 0 || err.status === 401 || !this.auth.hasSession()) return connectionMessage;
    const said = typeof err.error === 'string'
      ? this.sseErrorMessage(new MessageEvent('error', { data: err.error }), '') : '';
    if (err.status === 400) return said || connectionMessage;
    // 403 with a reason: a subquery of the spans, for one who may not see the traces.
    return err.status === 403 && said ? said : 'The server is busy or unreachable. Try again in a moment.';
  }

  /** A list of historical events. Emits each EventDto as it arrives,
   *  completes when the server sends "event: done". */
  streamEvents(params: EventQueryParams = {}): Observable<EventDto> {
    const p = new URLSearchParams();
    if (params.filter) p.set('filter', params.filter);
    if (params.from) p.set('from', params.from);
    if (params.to) p.set('to', params.to);
    if (params.count) p.set('count', String(params.count));
    if (params.dir) p.set('dir', params.dir);
    if (params.afterId) p.set('afterId', params.afterId);
    if (params.afterTs !== undefined) p.set('afterTs', String(params.afterTs));
    if (params.levels) p.set('levels', params.levels);
    return this.listEvents(p);
  }

  /**
   * Reads the terminal `done` frame's payload. An empty object is the honest answer to every
   * way of not knowing — a frame with no data, a server old enough to send a bare `data: {}`
   * (which both log streams still do), a payload that is not JSON, or one that is JSON but not
   * an object. All four mean the same thing to a caller: this ending did not explain itself,
   * and every field is therefore absent rather than false.
   *
   * <p>An ARRAY is rejected with the rest, and not because reading one would throw — it would
   * not. `[1,2,3].reason` is simply undefined, so it would behave like an empty account while
   * being typed as something it is not, which is the kind of near-miss that survives until
   * someone adds a field and it stops being a near-miss.</p>
   */
  private sseEndPayload(event: Event): StreamEndDto {
    const data = (event as MessageEvent).data;
    if (typeof data !== 'string') return {};
    try {
      const parsed: unknown = JSON.parse(data);
      return parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed)
        ? parsed as StreamEndDto
        : {};
    } catch {
      return {};
    }
  }

  /**
   * Drops the ending frame, leaving the rows. For the log streams whose callers have
   * nowhere to put an ending: `streamEventCounts` still emits rows and completes on `done`, and
   * `streamLive` — which registers no `done` handler at all — still never completes.
   */
  private rowsOnly<T>(source: Observable<StreamFrame<T>>): Observable<T> {
    return source.pipe(
      filter((f): f is { kind: 'row'; row: T } => f.kind === 'row'),
      map(f => f.row),
    );
  }

  /** Reads the server's message out of a `query-error` frame, falling back to a default. */
  private sseErrorMessage(event: Event, fallback: string): string {
    const data = (event as MessageEvent).data;
    if (typeof data !== 'string') return fallback;
    try {
      const parsed = JSON.parse(data) as { error?: string };
      return parsed.error?.trim() || fallback;
    } catch {
      return fallback;
    }
  }

  /**
   * The error a `query-error` frame describes, with the server's machine-readable cause attached
   * when it sent one.
   *
   * The cause is what lets a page give one fault one treatment. Without it the error road offered
   * nothing but an English sentence, so every error had to be handled alike — and the same lost
   * segment arrived as a blocking banner or as a grey count suffix depending only on which
   * terminal frame it happened to come out on, which is to say on how many rows fitted above it.
   * Absent on older servers and on failures that genuinely have no cause to name, and every reader
   * treats absence as "no specific cause".
   */
  private sseError(event: Event, fallback: string): Error {
    const err = new Error(this.sseErrorMessage(event, fallback)) as Error & { truncatedBy?: string };
    const data = (event as MessageEvent).data;
    if (typeof data === 'string') {
      try {
        const parsed = JSON.parse(data) as { truncatedBy?: unknown };
        if (typeof parsed.truncatedBy === 'string') err.truncatedBy = parsed.truncatedBy;
      } catch { /* no cause to attach */ }
    }
    return err;
  }

  /**
   * Asks why a stream that delivered nothing failed. A browser cannot read the body of a
   * non-200 SSE response, so the reason — a filter typo, a bad date — is only reachable
   * by asking again over a normal request. When the query itself is fine the failure was
   * operational (the server refused it while at its search limit, or the connection
   * broke), and the message says so instead of blaming the query.
   *
   * <p>Skipped entirely once the session is gone: the GET would be a guaranteed 401 and
   * would trigger a second logout on top of the one verifySession already started.</p>
   *
   * @returns a canceller for the in-flight request, so a torn-down stream leaves nothing running.
   */
  private explainQueryFailure(
    params: { filter?: string; from?: string; to?: string; live?: boolean },
    connectionMessage: string,
    report: (message: string) => void,
  ): () => void {
    if (!this.auth.hasSession()) { report(connectionMessage); return () => {}; }

    const p = new URLSearchParams();
    if (params.filter) p.set('filter', params.filter);
    if (params.from)   p.set('from', params.from);
    if (params.to)     p.set('to', params.to);
    if (params.live)   p.set('live', 'true');   // the tail refuses filters a search takes

    const busy = 'The server is busy or unreachable. Try again in a moment.';
    const sub = this.http.get(`/api/events/validate?${p.toString()}`).subscribe({
      next:  () => report(busy),
      error: (err: { status?: number; error?: { error?: string } }) => {
        const said = err?.error?.error?.trim();
        // 403 with a reason: a subquery of the spans, for one who may not see the traces.
        report(err?.status === 400 ? said || connectionMessage : err?.status === 403 && said ? said : busy);
      },
    });
    return () => sub.unsubscribe();
  }

  getStats(): Observable<StatsDto> {
    return this.http.get<StatsDto>('/api/stats');
  }

  getPropertyNames(): Observable<string[]> {
    return this.http.get<string[]>('/api/events/props');
  }

  getServiceNames(days = 7): Observable<string[]> {
    return this.http.get<string[]>(`/api/events/services?days=${days}`);
  }

  /**
   * The given events as a file to download. Each goes with its own `@t`: an id is in no index, and
   * the server reads the event out of its millisecond. Fails with an Error that says why.
   */
  exportEvents(events: readonly { id: string; t: string }[], format: ExportFormat): Observable<ExportedEvents> {
    return this.http.post('/api/events/export', { events, format }, { responseType: 'blob', observe: 'response' }).pipe(
      map(r => ({ blob: r.body!, count: Number(r.headers.get('X-Ameto-Exported') ?? events.length) })),
      catchError(e => from(exportFailure(e)).pipe(switchMap(why => throwError(() => new Error(why))))),
    );
  }

  /**
   * Per-service and per-level event counts bucketed over time (Dashboard "Log events" chart).
   * The backend counts from event headers only, so the whole window is scanned cheaply — there
   * is no longer a `limit` to tune.
   */
  getEventCounts(params: { from?: string; to?: string; bucket?: number; service?: string } = {}): Observable<EventCountsDto> {
    const p = new URLSearchParams();
    if (params.from) p.set('from', params.from);
    if (params.to) p.set('to', params.to);
    if (params.bucket) p.set('bucket', String(params.bucket));
    if (params.service) p.set('service', params.service);
    return this.http.get<EventCountsDto>(`/api/events/counts?${p.toString()}`);
  }

  /**
   * Counts the events a filter matches, by time bucket and level (the chart above the log list).
   * Emits every frame the server sends — each is the whole answer so far, newest buckets first —
   * and completes on `done`. A count the server stopped at its budget still completes: its last
   * frame carries `partial`. One that could not start at all errors with the reason.
   */
  streamEventCounts(params: { filter?: string; from?: string; to?: string; bucket?: number }): Observable<EventCountsFrameDto> {
    const p = new URLSearchParams();
    if (params.filter) p.set('filter', params.filter);
    if (params.from) p.set('from', params.from);
    if (params.to) p.set('to', params.to);
    if (params.bucket) p.set('bucket', String(params.bucket));
    return this.rowsOnly(this.streamJson<EventCountsFrameDto>('/api/events/counts/stream', p, {
      queryErrorMessage:  'The count failed',
      connectionMessage:  'The connection was lost',
      explainSilentFailure: report =>
        this.explainQueryFailure(params, 'The connection was lost', report),
    }));
  }

  /**
   * The events a filter matches, counted by message template: the Groups view. One answer, which
   * says itself how far back it reaches (`countedFrom`, `partial`).
   */
  getEventGroups(params: { filter?: string; from?: string; to?: string; limit?: number; newOnly?: boolean }): Observable<EventGroupsDto> {
    const p = new URLSearchParams();
    if (params.filter) p.set('filter', params.filter);
    if (params.from) p.set('from', params.from);
    if (params.to) p.set('to', params.to);
    if (params.limit) p.set('limit', String(params.limit));
    if (params.newOnly) p.set('newOnly', 'true');
    return this.http.get<EventGroupsDto>(`/api/events/groups?${p.toString()}`);
  }

  /**
   * Runs a `select … group by …` query. Plain JSON rather than SSE: the answer is a table with
   * its own columns, which cannot arrive one event at a time.
   */
  aggregate(params: { filter: string; from?: string; to?: string }): Observable<AggregationDto> {
    const p = new URLSearchParams();
    p.set('filter', params.filter);
    if (params.from) p.set('from', params.from);
    if (params.to)   p.set('to',   params.to);
    return this.http.get<AggregationDto>(`/api/events/aggregate?${p.toString()}`);
  }

  // ── Alerts ───────────────────────────────────────────────────────────────
  getAlerts(): Observable<AlertRule[]> {
    return this.http.get<AlertRule[]>('/api/alerts');
  }
  getAlert(id: string): Observable<AlertRule> {
    return this.http.get<AlertRule>(`/api/alerts/${encodeURIComponent(id)}`);
  }
  createAlert(req: AlertRuleUpsertRequest): Observable<AlertRule> {
    return this.http.post<AlertRule>('/api/alerts', req);
  }
  updateAlert(id: string, req: AlertRuleUpsertRequest): Observable<AlertRule> {
    return this.http.put<AlertRule>(`/api/alerts/${id}`, req);
  }
  deleteAlert(id: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/${id}`);
  }
  /** The rules AI assistants propose, the newest first. An admin's to read and to decide. */
  getProposedRules(): Observable<ProposedRule[]> {
    return this.http.get<ProposedRule[]>('/api/alerts/drafts');
  }
  /** The rule as the editor shows it goes into force, and the draft is gone. */
  approveProposedRule(id: string, req: AlertRuleUpsertRequest): Observable<AlertRule> {
    return this.http.post<AlertRule>(`/api/alerts/drafts/${encodeURIComponent(id)}/approve`, req);
  }
  rejectProposedRule(id: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/drafts/${encodeURIComponent(id)}`);
  }
  getAlertState(): Observable<AlertStateSnapshot[]> {
    return this.http.get<AlertStateSnapshot[]>('/api/alerts/state');
  }
  getAlertHistory(limit = 200): Observable<AlertHistoryEntry[]> {
    return this.http.get<AlertHistoryEntry[]>(`/api/alerts/history?limit=${limit}`);
  }
  getAlertSilences(): Observable<AlertSilence[]> {
    return this.http.get<AlertSilence[]>('/api/alerts/silences');
  }
  /** A silence of the whole rule — or, with `group`, of that one group of a rule split by groups. */
  createAlertSilence(ruleId: string, minutes: number, reason?: string, group?: string): Observable<AlertSilence> {
    return this.http.post<AlertSilence>('/api/alerts/silences', { ruleId, minutes, reason, group });
  }
  deleteAlertSilence(id: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/silences/${id}`);
  }
  getMaintenance(): Observable<MaintenanceWindow[]> {
    return this.http.get<MaintenanceWindow[]>('/api/alerts/maintenance');
  }
  createMaintenance(w: MaintenanceWindow): Observable<MaintenanceWindow> {
    return this.http.post<MaintenanceWindow>('/api/alerts/maintenance', w);
  }
  deleteMaintenance(id: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/maintenance/${id}`);
  }
  previewAlert(req: AlertRuleUpsertRequest): Observable<AlertPreviewResult> {
    return this.http.post<AlertPreviewResult>('/api/alerts/preview', req);
  }
  /** The checks a save makes, with nothing read: `{ ok, query }`, or a 400 carrying {@link AlertRuleError}. */
  validateAlert(req: AlertRuleUpsertRequest): Observable<AlertValidation> {
    return this.http.post<AlertValidation>('/api/alerts/validate', req);
  }
  /** A Logs page query — a search or a `select` — taken apart into a rule's filter, measures and group-by. */
  draftAlert(query: string): Observable<AlertDraft> {
    return this.http.post<AlertDraft>('/api/alerts/draft', { query });
  }
  /** `unreadable`: the channels that were sent nothing, as a secret of theirs cannot be read. */
  testAlert(req: AlertRuleUpsertRequest): Observable<{ sent: number; unreadable?: number }> {
    return this.http.post<{ sent: number; unreadable?: number }>('/api/alerts/test', req);
  }
  /** Acknowledges the rule — or, with `group`, one group of it. */
  ackAlert(id: string, group?: string): Observable<void> {
    return this.http.post<void>(`/api/alerts/${id}/ack${group ? `?group=${encodeURIComponent(group)}` : ''}`, {});
  }
  unackAlert(id: string, group?: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/${id}/ack${group ? `?group=${encodeURIComponent(group)}` : ''}`);
  }
  /**
   * Forgets one group of a rule split by groups: it is tracked no more, and a firing one is resolved
   * by the rule's next check — "group forgotten by <user>". 404 when the rule does not track it.
   */
  forgetAlertGroup(id: string, group: string): Observable<void> {
    return this.http.delete<void>(`/api/alerts/${id}/groups/${encodeURIComponent(group)}`);
  }

  // ── Search history (per-user) ───────────────────────────────────────────────
  getSearchHistory(scope: SearchScope): Observable<SearchHistoryDto> {
    return this.http.get<SearchHistoryDto>(`/api/search-history?scope=${scope}`);
  }
  recordSearch(query: string, scope: SearchScope): Observable<void> {
    return this.http.post<void>('/api/search-history', { query, scope });
  }
  pinSearch(query: string, pinned: boolean, scope: SearchScope): Observable<void> {
    return this.http.put<void>('/api/search-history/pin', { query, pinned, scope });
  }
  deleteSearch(query: string, scope: SearchScope): Observable<void> {
    return this.http.delete<void>(`/api/search-history?query=${encodeURIComponent(query)}&scope=${scope}`);
  }

  /** The nodes of the cluster, the one that answers among them. Empty: the server runs without a cluster. */
  getNodes(): Observable<NodeDto[]> {
    return this.http.get<NodeDto[]>('/api/replication/nodes');
  }

  getRetention(): Observable<RetentionDto> {
    return this.http.get<RetentionDto>('/api/retention');
  }

  putRetention(dto: RetentionDto): Observable<RetentionDto> {
    return this.http.put<RetentionDto>('/api/retention', dto);
  }

  runRetention(): Observable<RetentionRunResult> {
    return this.http.post<RetentionRunResult>('/api/retention/run', null);
  }

  /** The services that keep their log events for their own number of days. */
  getServiceTerms(): Observable<ServiceTermsStatus> {
    return this.http.get<ServiceTermsStatus>('/api/retention/services');
  }

  /** Saves the whole table, in its order. */
  putServiceTerms(services: ServiceTermsRow[]): Observable<ServiceTermsStatus> {
    return this.http.put<ServiceTermsStatus>('/api/retention/services', { services });
  }

  getStorageLimit(): Observable<StorageLimitStatus> {
    return this.http.get<StorageLimitStatus>('/api/storage-limit');
  }

  putStorageLimit(limit: StorageLimitRequest): Observable<StorageLimitStatus> {
    return this.http.put<StorageLimitStatus>('/api/storage-limit', limit);
  }

  /** What `limit` would remove if it were saved now; nothing is saved or removed. */
  planStorageLimit(limit: StorageLimitRequest): Observable<StorageLimitPlan> {
    return this.http.post<StorageLimitPlan>('/api/storage-limit/plan', limit);
  }

  /** Counts what a filter matches in a range and holds the files that have a match, for a confirmation to name. */
  previewLogDeletion(request: LogDeletionPreviewRequest): Observable<LogDeletionPreview> {
    return this.http.post<LogDeletionPreview>('/api/events/deletions/preview', request);
  }

  /** Deletes what a preview counted; `events` repeats its count. */
  confirmLogDeletion(preview: number, events: number): Observable<LogDeletionRow> {
    return this.http.post<LogDeletionRow>('/api/events/deletions', { preview, events });
  }

  /** The deletions by a filter, newest first. */
  getLogDeletions(): Observable<{ deletions: LogDeletionRow[] }> {
    return this.http.get<{ deletions: LogDeletionRow[] }>('/api/events/deletions');
  }

  getDiagnostics(): Observable<DiagnosticsDto> {
    return this.http.get<DiagnosticsDto>('/api/diagnostics');
  }

  // ── Software updates (Settings → Updates, admin) ─────────────────────────
  getUpdateStatus(): Observable<UpdateStatusDto> {
    return this.http.get<UpdateStatusDto>('/api/system/update');
  }
  checkForUpdates(): Observable<UpdateStatusDto> {
    return this.http.post<UpdateStatusDto>('/api/system/update/check', {});
  }
  /** Phase 1: download + verify the installer (progress via getUpdateStatus polling). */
  downloadUpdate(): Observable<{ message: string }> {
    return this.http.post<{ message: string }>('/api/system/update/download', {});
  }
  /**
   * Phase 2 — explicit approval: run the verified installer (the server restarts).
   * In Docker the only phase: Watchtower replaces the container.
   */
  applyUpdate(): Observable<{ message: string }> {
    return this.http.post<{ message: string }>('/api/system/update/apply', {});
  }

  /**
   * Opens the live tail. `levels` is the same comma-separated list the search sends — the
   * level selector used to apply to the history and be dropped as soon as the tail started,
   * so switching to live quietly widened the view back to every level.
   *
   * <p>`from` is the instant the tail picks up at — ISO-8601, inclusive. Omitted, the server
   * tails from its own `UtcNow` and the page starts on a blank list; passing the newest row
   * already on screen is what lets a tail CONTINUE a list instead of replacing it. Inclusive
   * means the boundary event arrives again, so a caller that seeds must dedupe.</p>
   */
  streamLive(params: { filter?: string; levels?: string; from?: string } = {}): Observable<EventDto> {
    const { filter, levels, from } = params;
    const p = new URLSearchParams();
    if (filter) p.set('filter', filter);
    if (levels) p.set('levels', levels);
    if (from) p.set('from', from);
    return this.rowsOnly(this.streamJson<EventDto>('/api/events/live', p, {
      // The tail has no end: it never sends `done`, and must never complete on its own.
      completeOnDone:     false,
      // It reports failure the same way the search does: a poll that blew its budget, a
      // server too busy to keep the tail fed, a failure after the stream opened.
      queryErrorMessage:  'Live tail stopped',
      connectionMessage:  'SSE connection lost',
      explainSilentFailure: report =>
        this.explainQueryFailure({ filter, live: true }, 'SSE connection lost', report),
    }));
  }

  // ── Users ──────────────────────────────────────────────────────────────────
  getUsers(): Observable<UserDto[]> { return this.http.get<UserDto[]>('/api/users'); }
  getUser(id: string): Observable<UserDetailDto> { return this.http.get<UserDetailDto>(`/api/users/${encodeURIComponent(id)}`); }
  /** Blocks (ending every session at once) or unblocks an account. */
  setUserBlocked(id: string, blocked: boolean): Observable<void> {
    return this.http.patch<void>(`/api/users/${encodeURIComponent(id)}/blocked`, { blocked });
  }
  /** Signs a user out everywhere without blocking them. */
  endUserSessions(id: string): Observable<{ ended: number }> {
    return this.http.delete<{ ended: number }>(`/api/users/${encodeURIComponent(id)}/sessions`);
  }
  createUser(username: string, password: string, role: string): Observable<UserDto> {
    return this.http.post<UserDto>('/api/users', { username, password, role });
  }
  createOAuthUser(email: string, displayName: string, provider: string, role: string, permissions?: number): Observable<UserDto> {
    return this.http.post<UserDto>('/api/users/oauth', { email, displayName, provider, role, permissions });
  }
  updateUserRole(id: string, role: string): Observable<void> {
    return this.http.patch<void>(`/api/users/${id}/role`, { role });
  }
  updateUser(id: string, displayName: string, role: string, permissions?: number): Observable<void> {
    return this.http.patch<void>(`/api/users/${encodeURIComponent(id)}`, { displayName, role, permissions });
  }
  changeUserPassword(id: string, password: string): Observable<void> {
    return this.http.patch<void>(`/api/users/${encodeURIComponent(id)}/password`, { password });
  }
  deleteUser(id: string): Observable<void> { return this.http.delete<void>(`/api/users/${id}`); }

  // ── OAuth domain allowlist ──────────────────────────────────────────────────
  getOAuthDomains(): Observable<OAuthDomainDto[]> {
    return this.http.get<OAuthDomainDto[]>('/api/users/oauth-domains');
  }
  createOAuthDomain(domain: string, provider: string, role: string, permissions?: number): Observable<OAuthDomainDto> {
    return this.http.post<OAuthDomainDto>('/api/users/oauth-domains', { domain, provider, role, permissions });
  }
  updateOAuthDomain(id: string, role: string, permissions: number): Observable<void> {
    return this.http.patch<void>(`/api/users/oauth-domains/${encodeURIComponent(id)}`, { role, permissions });
  }
  deleteOAuthDomain(id: string): Observable<void> {
    return this.http.delete<void>(`/api/users/oauth-domains/${encodeURIComponent(id)}`);
  }

  // ── API Keys ───────────────────────────────────────────────────────────────
  getApiKeys(): Observable<ApiKeyDto[]> { return this.http.get<ApiKeyDto[]>('/api/auth/keys'); }
  createApiKey(name: string, description: string, permissions: number, key?: string): Observable<CreatedApiKeyDto> {
    return this.http.post<CreatedApiKeyDto>('/api/auth/keys', {
      name, description, permissions, key: key || null,
    });
  }
  updateApiKey(id: string, patch: { name?: string; description?: string; permissions?: number }): Observable<void> {
    return this.http.patch<void>(`/api/auth/keys/${encodeURIComponent(id)}`, patch);
  }
  deleteApiKey(id: string): Observable<void> { return this.http.delete<void>(`/api/auth/keys/${id}`); }

  // ── Traces ─────────────────────────────────────────────────────────────────
  /**
   * `buckets`: the sparklines' columns (the server's default is 20, the Traces page's tiles).
   * `store`: also the store's counters (one pass over the segment catalogue) — the Statistics page
   * asks for them; the Traces page's poll does not and so does not pay for them.
   */
  getTraceStats(from: string, to?: string, buckets?: number, store = false): Observable<TraceStatsDto> {
    const p = new URLSearchParams({ from });
    if (to) p.set('to', to);
    if (buckets) p.set('buckets', String(buckets));
    if (store) p.set('store', 'true');
    return this.http.get<TraceStatsDto>(`/api/traces/stats?${p.toString()}`);
  }

  /**
   * The filter-bar query string, shared by the buffered GET and the SSE stream so the two
   * cannot drift into disagreeing about what the same filter bar means. Note that `spanName`
   * goes over the wire as `name`, and that a duration bound goes whenever it is set, 0 and a
   * part of a millisecond included: the server applies it exactly — "at most 0 ms" is the traces
   * that took no time — and refuses one it cannot apply, which the stream reports as a
   * query-error (D7). The row limit is NOT set here; the two endpoints spell it differently
   * (`limit` vs `max`).
   */
  private traceListParams(params: SpanQueryParams): URLSearchParams {
    const p = new URLSearchParams();
    if (params.from) p.set('from', params.from);
    if (params.to) p.set('to', params.to);
    if (params.service) p.set('service', params.service);
    if (params.spanName) p.set('name', params.spanName);
    if (params.status) p.set('status', params.status);
    if (params.minDurationMs != null) p.set('minDurationMs', String(params.minDurationMs));
    if (params.maxDurationMs != null) p.set('maxDurationMs', String(params.maxDurationMs));
    if (params.httpStatus) p.set('httpStatus', params.httpStatus);
    return p;
  }

  searchTraces(params: SpanQueryParams = {}): Observable<TraceRowDto[]> {
    const p = this.traceListParams(params);
    if (params.limit) p.set('limit', String(params.limit));
    return this.http.get<TraceRowDto[]>(`/api/traces?${p.toString()}`);
  }

  /**
   * The filter-bar trace list, streamed row by row (newest first) instead of buffered into one
   * response. Same filters, same order, same rows as searchTraces — the list simply fills as
   * the server finds them rather than after it has found them all.
   *
   * <p>Keeps the ending frame (unlike the log streams): the list header has to say WHY it
   * stopped, and counting rows against the `max` it asked for cannot tell "I read the whole
   * window" from "your ceiling stopped me" from "your ceiling stopped me AND I could not read
   * part of the window".</p>
   */
  streamTraceList(params: SpanQueryParams & { max?: number } = {}): Observable<StreamFrame<TraceRowDto>> {
    const p = this.traceListParams(params);
    if (params.max) p.set('max', String(params.max));
    return this.streamJson<TraceRowDto>('/api/traces/stream', p, {
      queryErrorMessage: 'Search failed',
      connectionMessage: 'Failed to load traces',
    });
  }

  /**
   * Streams the rows of a TraceQL query. GET, with the query text in `?ql=`: EventSource
   * cannot POST and cannot carry a body, so the POST /api/traces/query shape is not available
   * here. A parse error arrives as a `query-error` frame on a 200 — a 400 would reach the
   * browser as an information-free connection failure with nothing to show the user.
   */
  streamTraceQuery(req: { query: string; from?: string; to?: string; max?: number })
    : Observable<StreamFrame<TraceRowDto>> {
    const p = new URLSearchParams();
    p.set('ql', req.query);
    if (req.from) p.set('from', req.from);
    if (req.to) p.set('to', req.to);
    if (req.max) p.set('max', String(req.max));
    return this.streamJson<TraceRowDto>('/api/traces/query/stream', p, {
      queryErrorMessage: 'Query error',
      connectionMessage: 'Failed to run query',
    });
  }

  getTrace(traceId: string): Observable<TraceRead> {
    return this.http.get<SpanDto[]>(`/api/traces/${encodeURIComponent(traceId)}`, { observe: 'response' }).pipe(
      map(r => ({ spans: r.body ?? [], gap: traceGapOf(r.headers.get(TRACE_GAP_HEADER)) })));
  }

  /** What one span says besides its attributes, whole: its trace brings only a brief of it. */
  getSpanMore(traceId: string, spanId: string): Observable<SpanMoreDto> {
    return this.http.get<SpanMoreDto>(`/api/traces/${encodeURIComponent(traceId)}/spans/${encodeURIComponent(spanId)}/events`);
  }

  queryTraces(req: TraceQueryRequest): Observable<TraceRowDto[]> {
    return this.http.post<TraceRowDto[]>('/api/traces/query', req);
  }

  getSpanLogs(spanId: string, from?: string, to?: string): Observable<EventDto[]> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    const qs = p.toString();
    return this.http.get<EventDto[]>(`/api/spans/${encodeURIComponent(spanId)}/logs${qs ? '?' + qs : ''}`);
  }

  /** The logs correlated to a trace (filtered on @tr), the earliest first, `count` at most: 2000 when it is not given. Primary trace↔logs view. */
  getTraceLogs(traceId: string, from?: string, to?: string, count?: number): Observable<EventDto[]> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    if (count) p.set('count', String(count));
    const qs = p.toString();
    return this.http.get<EventDto[]>(`/api/traces/${encodeURIComponent(traceId)}/logs${qs ? '?' + qs : ''}`);
  }

  getFlamegraph(traceId: string): Observable<{ root: any; gap: TraceGap | null }> {
    return this.http.get<any>(`/api/traces/${encodeURIComponent(traceId)}/flamegraph`, { observe: 'response' }).pipe(
      map(r => ({ root: r.body, gap: traceGapOf(r.headers.get(TRACE_GAP_HEADER)) })));
  }

  compareTraces(a: string, b: string): Observable<ComparedTraces> {
    return this.http.get<CompareTracesDto>(
      `/api/traces/compare?a=${encodeURIComponent(a)}&b=${encodeURIComponent(b)}`, { observe: 'response' }).pipe(
      map(r => {
        // "a=retry, b=unreadable": only those of the two that were not read whole.
        const said = r.headers.get(TRACE_GAP_HEADER) ?? '';
        const gap  = (which: 'a' | 'b') => traceGapOf(said.match(new RegExp(`\\b${which}=(\\w+)`))?.[1]);
        return { traceA: r.body?.traceA ?? [], traceB: r.body?.traceB ?? [], gapA: gap('a'), gapB: gap('b') };
      }));
  }

  getLatency(from?: string, to?: string, service?: string): Observable<LatencyServiceDto[]> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    if (service) p.set('service', service);
    return this.http.get<LatencyServiceDto[]>(`/api/traces/latency?${p.toString()}`);
  }

  getServiceGraph(from?: string, to?: string): Observable<{ nodes: any[]; edges: any[] }> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    return this.http.get<{ nodes: any[]; edges: any[] }>(`/api/traces/service-graph?${p.toString()}`);
  }

  // ── Metrics ────────────────────────────────────────────────────────────────
  getMetricNames(prefix?: string): Observable<string[]> {
    const p = prefix ? `?prefix=${encodeURIComponent(prefix)}` : '';
    return this.http.get<string[]>(`/api/metrics/names${p}`);
  }

  /** Full metric catalog with type/unit/labels/cardinality/last-seen. */
  getMetricCatalog(search?: string): Observable<MetricCatalogDto[]> {
    const p = search ? `?search=${encodeURIComponent(search)}` : '';
    return this.http.get<MetricCatalogDto[]>(`/api/metrics/catalog${p}`);
  }

  /**
   * The metric store for the Statistics page: the catalog by kind, the cold segments' bytes
   * bucketed over the window, the top metrics by bytes and the store's totals. `to` omitted
   * leaves the upper bound to the server's own "now", as the event counts do.
   */
  getMetricStats(params: { from: string; to?: string; bucket: number }): Observable<MetricStatsDto> {
    const p = new URLSearchParams({ from: params.from, bucket: String(params.bucket) });
    if (params.to) p.set('to', params.to);
    return this.http.get<MetricStatsDto>(`/api/metrics/stats?${p.toString()}`);
  }

  getMetricLabelKeys(name: string): Observable<string[]> {
    return this.http.get<string[]>(`/api/metrics/${encodeURIComponent(name)}/labels`);
  }

  getMetricLabelValues(name: string, key: string): Observable<string[]> {
    return this.http.get<string[]>(
      `/api/metrics/${encodeURIComponent(name)}/labels/${encodeURIComponent(key)}/values`);
  }

  /** Server-side typed aggregation (rate/quantile/sum-by/topk). */
  queryMetricAgg(req: MetricQueryRequest): Observable<MetricSeriesDto[]> {
    return this.http.post<MetricSeriesDto[]>('/api/metrics/query', req);
  }

  /** Binary metric expression (A op B → single series). */
  queryMetricExpr(req: MetricExprRequest): Observable<MetricSeriesDto> {
    return this.http.post<MetricSeriesDto>('/api/metrics/expr', req);
  }

  getMetricHeatmap(name: string, from?: string, to?: string, step?: string,
    filters?: Record<string, string>): Observable<HeatmapDto> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    if (step) p.set('step', step);
    if (filters) {
      const f = Object.entries(filters).map(([k, v]) => `${k}:${v}`).join(',');
      if (f) p.set('filters', f);
    }
    const qs = p.toString();
    return this.http.get<HeatmapDto>(`/api/metrics/${encodeURIComponent(name)}/heatmap${qs ? '?' + qs : ''}`);
  }

  /** Exemplars (sampled measurements linked to traces) for a metric. */
  getMetricExemplars(name: string, from?: string, to?: string,
    filters?: Record<string, string>, limit = 200): Observable<ExemplarDto[]> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    if (filters) {
      const f = Object.entries(filters).map(([k, v]) => `${k}:${v}`).join(',');
      if (f) p.set('filters', f);
    }
    p.set('limit', String(limit));
    return this.http.get<ExemplarDto[]>(`/api/metrics/${encodeURIComponent(name)}/exemplars?${p.toString()}`);
  }

  /** Raw series (no aggregation). */
  queryMetric(name: string, from?: string, to?: string, step?: string): Observable<MetricSeriesDto[]> {
    const p = new URLSearchParams();
    if (from) p.set('from', from);
    if (to) p.set('to', to);
    if (step) p.set('step', step);
    const qs = p.toString();
    return this.http.get<MetricSeriesDto[]>(`/api/metrics/${encodeURIComponent(name)}${qs ? '?' + qs : ''}`);
  }
}
