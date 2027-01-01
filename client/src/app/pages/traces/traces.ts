import { ExpressionComponent } from '../../shared/components/expression';
import {
  Component, signal, computed, inject, OnInit, ElementRef,
  OnDestroy, HostListener, ChangeDetectionStrategy, ChangeDetectorRef,
  viewChild, viewChildren, afterNextRender, afterRenderEffect, effect, untracked, Injector,
} from '@angular/core';
import { injectVirtualizer, measureElement as measureRenderedElement, type Virtualizer } from '@tanstack/angular-virtual';
import { Observable, Subscription } from 'rxjs';
import { Router, ActivatedRoute, Params, RouterLink } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import { format } from 'date-fns';
import { ApiService } from '../../core/services/api.service';
import { UserPreferencesService } from '../../core/services/user-preferences.service';
import { chartServiceColor } from '../../shared/utils/service-color';
import { copyToClipboard } from '../../shared/utils/clipboard';
import { gapNote, noSpansGapNote, spansAfterReading } from '../../shared/utils/trace-gap';
import { ReadAgainComponent } from '../../shared/components/read-again/read-again';
import { EventDto } from '../../core/models/event.model';
import { SpanDto, SpanLinkDto, TraceGap, TraceRowDto, TraceStatsDto, rootSpanOf, sentStartNano } from '../../core/models/span.model';
import { StreamEndDto, StreamFrame } from '../../core/models/stream.model';
import { subHours, formatISO } from 'date-fns';
import { ServiceGraphComponent } from './service-graph/service-graph';
import { FlamegraphComponent } from './flame-graph/flame-graph';
import { LatencyComponent } from './latency/latency';
import { CompareTraceComponent } from './compare-trace/compare-trace';
import { EventValueAsked, SpanMoreComponent, SpanMoreTab, isException, offsetLabel } from './span-more/span-more';
import { WholeSpanStore, goesOn } from './span-more/whole-span';
import { SuggestInputDirective } from '../../shared/suggest/suggest-input.directive';
import { ModalComponent } from '../../shared/components/ui';
import { EventDetailComponent } from '../events/components/event-detail/event-detail';
import { TRACE_LOGS_SHOWN, TraceLogsComponent, TraceLogsOutcome } from './trace-logs/trace-logs';
import { PropertyMenuComponent } from '../../shared/components/property-menu/property-menu';
import { SearchHistoryComponent } from '../../shared/components/search-history/search-history';
import { SearchHistoryService } from '../../core/services/search-history.service';
import { AuthService } from '../../core/services/auth.service';
import { ViewPermission } from '../../core/models/auth.model';
import { fmtDateInput, localFromUrl, msToLocal } from '../../shared/utils/time-range';
import {
  TRACEQL_TOKENS, TRACEQL_WORD, TRACE_HTTP_STATUSES, TRACE_STATUSES, TraceFilterFields, eventAttribute, filtersFromParams, filtersToParams, listRefuses,
  tqlString, traceqlFromFilters,
} from '../../shared/utils/traceql';

/** The tabs of an open trace, as its address has them (`dtab`). */
const TRACE_TABS = ['timeline', 'flamegraph', 'details', 'logs'] as const;
export type TraceTab = typeof TRACE_TABS[number];

/**
 * How long before the first span of a trace and after its last its logs are looked for. A minute is enough for what its
 * processes wrote just before and after, and for clocks that are apart, however short it was. How long one without its
 * root went on is not known: the spans that did not come may have logs, earlier and later than those that did.
 */
const LOGS_AROUND_MS = 60_000, LOGS_AROUND_ROOTLESS_MS = 600_000;

/**
 * Who asked for a load of the trace list.
 *
 * It answers ONE question — may this stream own the failure? — and it is deliberately not the
 * answer to "may this stream paint as it goes?", which is a question about the rows on screen.
 * The two were once the same expression (`inPlace && traces().length > 0`), and an empty list
 * made them disagree: the 15 s poll took the user's branch, so one flaky tick raised a banner
 * for a search nobody ran, offered Stop on an unattended refresh, kept the background failure
 * counter (and its backoff) at zero, and froze the list for the life of the page.
 *
 * 'background' is the poll's silent refresh and the return to the Traces tab — both re-run the
 * query the list is ALREADY showing. Everything else is 'user': Apply, Run, Refresh, Clear, a
 * range chip, a seek from the property menu, and the page's first load.
 */
export type LoadOrigin = 'user' | 'background';

/**
 * The cadences the Live control offers, in milliseconds — 0 is off.
 *
 * <p>One list, used three ways: it fills the menu, it is what a restored URL or a stored
 * preference is checked against, and it is the only place a new cadence has to be added. A
 * value that is not on it never reaches {@link TracesComponent.liveMs} — the page would poll
 * happily at ?live=7000 from a hand-edited URL, but the menu could not show what it was doing,
 * and a control that cannot describe its own state is worse than a fixed cadence.</p>
 */
export const LIVE_INTERVALS: readonly { ms: number; label: string }[] = [
  { ms: 0,      label: 'Off' },
  { ms: 1_000,  label: '1s'  },
  { ms: 3_000,  label: '3s'  },
  { ms: 5_000,  label: '5s'  },
  { ms: 10_000, label: '10s' },
  { ms: 15_000, label: '15s' },
  { ms: 30_000, label: '30s' },
];

/**
 * The row ceilings the list control offers — what one stream may deliver before the server
 * ends it, sent as `?max=`.
 *
 * <p>Same contract as {@link LIVE_INTERVALS} and for the same reason: this list fills the menu,
 * it is what a restored URL or a stored preference is checked against, and a value that is not
 * on it never reaches {@link TracesComponent.streamMax}. A hand-edited `?rows=1234` would stream
 * happily and the menu could not say what it was showing.</p>
 *
 * <p>The ceiling stops at 5000 because that is where the server clamps ({@code max} is clamped
 * to 1…5000 and enforced by ending the stream), so an entry above it would be a menu promising
 * something the server refuses.</p>
 */
export const ROW_LIMITS: readonly { rows: number; label: string }[] = [
  { rows: 100,  label: '100'  },
  { rows: 250,  label: '250'  },
  { rows: 500,  label: '500'  },
  { rows: 1000, label: '1000' },
  { rows: 2000, label: '2000' },
  { rows: 5000, label: '5000' },
];

/**
 * How the last stream that owned the list ended, in the only vocabulary the header speaks.
 *
 * <p>It is the SERVER's account, normalised — not a re-derivation of it. The client used to
 * decide this by counting its own rows against the `max` it had asked for, which can answer
 * exactly one of the cases below and answers it by coincidence: a list of exactly `max` rows is
 * capped, and everything else is silently called complete.</p>
 *
 * <p>THE ENDING IS THE CEILING AXIS ONLY. Whether part of the window went missing on the way is
 * a SEPARATE fact ({@link SegmentLoss}), held in a separate signal, because the server holds it
 * separately too — `reason` and `truncatedBy` are two fields precisely because "your row ceiling
 * stopped me" and "I could not read part of the window" are both true at once, routinely. This
 * page used to fold them into one `capped-lost` value, and folding is what let the frame that
 * happened to carry the loss decide how loud it was: the loss rides `truncatedBy` when the
 * ceiling bit first and rides a `query-error` sentence when the walk reached the end of the
 * window, and the two produced two different screens for one dead file. Unfolded, the loss is
 * rendered by the loss and the ceiling by the ceiling.</p>
 *
 * <p>`null` is the absence of an ending — no stream has finished yet, or the list was emptied —
 * and is deliberately NOT the same value as `read-out`, which is a positive claim by the server
 * that the whole window was read. The header renders both as a bare count; only one of them
 * means it.</p>
 */
export type ListEnding =
  /** `complete: true` — the whole requested window was read out. */
  | { kind: 'read-out' }
  /** `max-rows` — the row ceiling stopped it. */
  | { kind: 'capped' }
  /** The server denied completeness for a reason this client cannot name. */
  | { kind: 'short' };

/**
 * Part of the queried window is not in the answer, and never was — the `truncatedBy` vocabulary.
 *
 * <p>The two differ in ONE thing that matters to the reader, and it is not severity: it is
 * whether asking again can help. A file that did not open this time is read again by the next
 * list; one that will not open comes back for no window the user can pick — by itself, if the
 * server's background retry reads it (a file held at startup), or not at all.</p>
 */
export type SegmentLoss = 'unread-segment' | 'unreadable-segment';

/**
 * WHAT THE SERVER WOULD HAVE SAID, held here for the frame that cannot say it.
 *
 * <p>These are the server's own two truncation sentences, copied verbatim from
 * `TraceQueryEndpointMapper.FinishStreamAsync`. They exist on this side because the server can
 * only spell a loss out in prose on the ending where it has prose to spell: a `query-error`.
 * When the row ceiling bites first the SAME loss rides the terminal `done` frame as a
 * `truncatedBy` code with no sentence attached — and a code the page renders as a grey footnote
 * while the sentence gets a banner is one dead file wearing two faces.</p>
 *
 * <p>So the page writes the sentence itself in that case, and writes the SAME one, so that what
 * the operator sees is decided by which segment vanished and not by how many rows happened to
 * fit above it. The copy is the cost: a re-worded sentence on the server drifts from this one
 * until someone copies it across — and the server's tests fail until they do
 * (`TraceStreamPagingFloorTests` reads both entries here and the spec's copies).
 * That is a wording drift, not a treatment drift — the loud
 * screen is raised by the `truncatedBy` code either way — and the only thing that would remove
 * it is a machine-readable cause on the `query-error` frame, which is server work.</p>
 */
const LOSS_SENTENCE: Readonly<Record<SegmentLoss, string>> = {
  'unreadable-segment':
    'Results are truncated: a storage segment inside this window could not be read, so the '
    + 'traces it holds are missing from this list. The file may be held open by another process '
    + '(an antivirus, a backup agent) or sit on a volume that is not reachable — the server then '
    + 'retries it in the background, and the traces come back by themselves — or it was deleted, '
    + 'damaged, or written by a newer version of the server. Narrowing the time window will not '
    + 'bring them back; the server log names the file and the cause.',
  'unread-segment':
    'Results are truncated: a storage file in this window did not open this time, so the traces '
    + 'it holds are missing from this list. Refresh to read it again.',
};

@Component({
  selector: 'app-traces',
  imports: [ExpressionComponent, FormsModule, LucideAngularModule, ReadAgainComponent, ServiceGraphComponent, FlamegraphComponent, LatencyComponent, CompareTraceComponent, SpanMoreComponent, SuggestInputDirective, ModalComponent, EventDetailComponent, PropertyMenuComponent, SearchHistoryComponent, RouterLink, TraceLogsComponent],
  templateUrl: './traces.html',
  styleUrls: ['./traces.scss', './traces.responsive.scss'],
  providers: [WholeSpanStore],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TracesComponent implements OnInit, OnDestroy {
  private api    = inject(ApiService);
  private cdr    = inject(ChangeDetectorRef);
  private router = inject(Router);
  private route  = inject(ActivatedRoute);
  private auth   = inject(AuthService);
  private injector = inject(Injector);
  private host   = inject<ElementRef<HTMLElement>>(ElementRef);
  /** Public: the template reads spanDetailHeight() to size the span panel. */
  readonly prefs = inject(UserPreferencesService);
  /** This page's slice of the shared per-user search history (scope keeps it apart
   *  from the Events/Metrics lists — see SearchHistoryService.forScope). */
  private history = inject(SearchHistoryService).forScope('traces');
  /** Rules are an admin's to write: the Alert button is theirs. */
  readonly canCreateAlert = this.auth.isAdmin;
  /** Logs are for those who may open the Logs page: for anyone else there is no tab of them here, no request, and no way to that page. */
  readonly canReadLogs = computed(() => this.auth.can(ViewPermission.Logs));
  /** What the open span says besides its attributes; its trace brought only a brief of that. */
  readonly wholeSpan = inject(WholeSpanStore);

  // ── Loading / data ────────────────────────────────────────────────────────
  statsLoading  = signal(false);
  stats         = signal<TraceStatsDto | null>(null);
  loading       = signal(false);
  traces        = signal<TraceRowDto[]>([]);

  selectedTraceId = signal<string | null>(null);
  traceSpans      = signal<SpanDto[]>([]);
  traceLoading    = signal(false);
  /** The open trace has no spans to show because its read failed, not because it has none. */
  traceUnread     = signal(false);
  /** Why the open trace may have spans that are not shown; null — it was read whole. */
  readonly traceGap     = signal<TraceGap | null>(null);
  /** The same of its flame graph, which is read apart from the spans. */
  readonly graphGap     = signal<TraceGap | null>(null);
  /** Counts the answers: the same words after another read are said to a screen reader again. */
  readonly traceAnswers = signal(0);
  /** The open trace is being read, its spans on screen or not. */
  readonly traceReading = signal(false);
  selectedSpan    = signal<SpanDto | null>(null);
  private traceSub: Subscription | null = null;
  private logsSub: Subscription | null = null;
  /** The open trace was read again because the list has its root (readLateRoot). */
  private lateRootRead = false;
  /** Counts the times the open trace was read again, for the flame graph to be read again too. */
  readonly traceReads = signal(0);

  activeMainTab:  'traces' | 'graph' | 'latency' | 'compare' = 'traces';
  activeTraceTab: TraceTab = 'timeline';
  activeSpanTab:  SpanMoreTab | 'tags' | 'logs' = 'tags';

  // Trace logs (correlated by @tr — primary trace↔logs view), for the trace's Logs tab and for
  // that of a span, which narrows them client-side. Read once for a read of the trace's spans, when
  // the first of the two is opened.
  traceLogs    = signal<EventDto[]>([]);
  /** The trace has more logs than {@link traceLogs} holds. */
  readonly traceLogsCut = signal(false);
  readonly logsOutcome  = signal<TraceLogsOutcome>(null);
  readonly logsReading  = signal(false);
  onlyThisSpan = signal(false);

  /** Log opened in the full-detail modal (the same renderer the Events page uses); null = closed. */
  logModalEvent    = signal<EventDto | null>(null);

  /** Logs shown in the span's Logs tab: all trace logs, or only those of the selected span. */
  visibleLogs = computed(() => {
    const all = this.traceLogs();
    if (!this.onlyThisSpan()) return all;
    const sp = this.selectedSpan()?.spanId;
    if (!sp) return all;
    return all.filter(l => l['@sp'] === sp);
  });

  /** How many logs belong to the currently selected span (for the badge). */
  spanLogCount = computed(() => {
    const sp = this.selectedSpan()?.spanId;
    if (!sp) return 0;
    return this.traceLogs().reduce((n, l) => n + (l['@sp'] === sp ? 1 : 0), 0);
  });

  // ── Filters ───────────────────────────────────────────────────────────────
  traceIdInput       = '';
  filterName         = '';
  filterService      = '';
  filterStatus       = '';
  filterMinDurationMs: number | null = null;
  filterMaxDurationMs: number | null = null;
  filterHttpStatus   = '';
  readonly httpStatuses = TRACE_HTTP_STATUSES;
  private readonly minMs = viewChild<ElementRef<HTMLInputElement>>('minMs');
  private readonly maxMs = viewChild<ElementRef<HTMLInputElement>>('maxMs');
  private readonly phoneSearch = viewChild<ElementRef<HTMLElement>>('phoneSearch');
  /**
   * The bound that stopped a search the user asked for, until the list is read again: the rows are the
   * search's before it till then, whatever the range chip and the field say. An object for each
   * refusal, so that a stream can tell the one it answers from one that came while it ran.
   */
  readonly refusal = signal<{ readonly bound: 'Min ms' | 'Max ms' } | null>(null);
  preset             = '1h';
  /** Custom [from,to] as datetime-local strings — used when preset === 'custom'. */
  customFrom         = '';
  customTo           = '';

  /** Stable query window driving the Graph / Latency panels. Set on user action only, so the
   *  live poll never changes it → those panels don't re-fetch/re-layout (no jumping). */
  readonly winFrom     = signal<string>('');
  readonly winTo       = signal<string | undefined>(undefined);
  /** Full service list from the backend (not just services present in loaded traces). */
  readonly allServices = signal<string[]>([]);

  // TraceQL
  traceqlInput   = '';
  readonly traceqlExamples = [
    '{ status = error }', "{ event:name = 'exception' }", '{ duration > 500ms }', '{ .http.status_code = 500 }',
    "{ service = 'api' && duration > 200ms }",
  ].map(query => ({ query, label: query.replaceAll("'", '"') }));
  traceqlMode    = signal(false);
  /** The SERVER'S OWN SENTENCE for a search the USER ran that ended in an error — '' when none
   *  did. Despite the name it is not TraceQL-specific: the filter-bar path streams too, and dies
   *  the same ways. A failing BACKGROUND refresh must never set it: see the error branch of
   *  startStream.
   *
   *  It is no longer read directly by anything that RENDERS. Everything downstream — the banner
   *  strip, the header suffix, the hold — goes through {@link listBanner}, because this is only
   *  one of the two ways the same news arrives: a vanished segment reported at the end of the
   *  window lands here as a sentence, and the identical segment reported at the row ceiling
   *  lands in {@link listLoss} as a code with no sentence at all. Anything reading this signal
   *  alone renders one of those and not the other, which is exactly how one dead file came to
   *  look like an error at max=1000 and like a footnote at max=50. */
  traceqlError   = signal('');
  /** Candidates for the TraceQL Ctrl+Space autocomplete. */
  readonly traceqlSuggestions = TRACEQL_TOKENS as string[];
  readonly traceqlWord = TRACEQL_WORD;

  /** Right-hand search-history panel — mounted under @if so opening reloads. */
  historyOpen = signal(false);

  /**
   * The phone's filter sheet (traces.scss, `.hdr-sheet` below 640px). The range chips, the
   * Live / Rows controls and the whole search area live inside it there, so this is also what
   * the header's range button and the "Filters · N" button open. Wider than a phone the sheet
   * is `display: contents` and this signal changes nothing visible — which is why every search
   * run from inside it may close it unconditionally (see {@link applyFilters}).
   */
  readonly filtersOpen = signal(false);

  private _poll: ReturnType<typeof setInterval> | null = null;

  // ── Streaming ─────────────────────────────────────────────────────────────
  // The list arrives over SSE, one row at a time. There is no request epoch here and no
  // page bookkeeping: the epoch counter existed only because a slow response from an
  // ABANDONED search could splice itself into the list of the search that replaced it, and
  // unsubscribing the previous stream before starting the next one is that same guarantee
  // made structural — a cancelled EventSource has no callbacks left to fire. Deleted, not
  // forgotten.

  /** The one stream that may own the list. Non-null exactly while rows can still arrive. */
  private streamSub: Subscription | null = null;
  /** Publishes the current stream's buffer into `traces`, or null while the stream has
   *  nothing it may hand over yet (a silent refresh — see startStream). */
  private flushPending: (() => void) | null = null;
  /** True while ANY stream is open: the poll stands back (never two at once) and the Refresh
   *  icon spins, which is the whole visible footprint of a background refresh. */
  readonly streaming = signal(false);
  /** True while the open stream is one the USER asked for. The "streaming…" hint and the Stop
   *  button belong to this one: a background refresh has nothing the user needs to interrupt,
   *  and offering Stop twice a minute is just flicker — including over an empty list, which is
   *  a fact about the rows and never about who asked. What it is NOT is "this stream reaches
   *  the rows": a background refresh of an empty list does paint into it (streamPaints), and
   *  that is the flag stopStream reads. */
  readonly streamPublishing = signal(false);
  /** Whether the open stream may put rows on screen at all — true for every user-initiated
   *  search and for a background refresh that found the list empty. Read by stopStream: only
   *  a stream that was painting can leave a PARTIAL list behind, and only then may the header
   *  call it partial. Not a signal: nothing renders it, it only qualifies the stamp. */
  private streamPaints = false;
  /** How the last stream to own the list ended — the server's own account of it, normalised by
   *  {@link endingOf}. Null until a stream has finished, and again whenever the list is emptied:
   *  an ending describes rows, and outlives nothing else. */
  readonly listEnding = signal<ListEnding | null>(null);
  /**
   * Part of the window on screen is MISSING, and which kind of missing — null when nothing is.
   *
   * <p>Separate from {@link listEnding} because it is a fact about the STORAGE, not about how one
   * read ended — but a read reports it, and it belongs to the rows it arrived with: whichever
   * stream publishes the rows on screen sets it, to null included (see the `complete` handler).
   * The server is what keeps a real loss on screen: it remembers the holes it knows of (vanished
   * segments, the ranges of files it could not read) and reports them on every read that covers
   * them, so a permanent hole comes back with the very next answer. And a loss is not always
   * permanent: a file held at startup is read again by the server's background retry (#183), and
   * the first read after that reports the window whole, which takes the banner away.</p>
   *
   * <p>It is also set by a stream that dies on a NAMED loss (the error branch of startStream),
   * and cleared where the user empties the list — a search the USER ran, and the TraceQL ✕.
   * It used to be raise-only, and why it no longer is: see the `complete` handler.</p>
   */
  readonly listLoss = signal<SegmentLoss | null>(null);
  /** The `max` the request behind the rows on screen actually carried, so the header names the
   *  ceiling that was asked for rather than the one this page would ask for next. Identical
   *  today (every caller sends {@link streamMax}); it stops being identical the first time a
   *  caller passes anything else, and a hint that reads "newest 2000" over a 500-row ask is a
   *  wrong number, not a stale one. */
  readonly listMax = signal(2000);
  /** True when the last stream ended because it hit its row ceiling, so older traces exist
   *  beyond what is on screen and the header must say so rather than imply completeness.
   *  Derived rather than stored, so it cannot disagree with the ending it is a fact about. */
  readonly streamCapped = computed(() => this.listEnding()?.kind === 'capped');
  /**
   * The one sentence that goes above the filter bar — '' when there is none.
   *
   * <p>Two sources, one strip, and deliberately so. The server sends its own sentence when the
   * ending it reached has one (a `query-error`); when the row ceiling bit first, the very same
   * loss arrives as a `truncatedBy` code on a `done` frame with no sentence at all, and the page
   * supplies the one the server would have sent ({@link LOSS_SENTENCE}). Rendering only the
   * first of those is how one vanished segment came to look like an error at max=1000 and like a
   * footnote at max=50.</p>
   *
   * <p>A failure the page could not classify wins over a loss it could: `traceqlError` means a
   * search the user ran did not finish, which is a bigger claim about the rows than a hole in
   * them, and the server's own words are always the better sentence when there are any. In
   * practice the two never coexist — a stream that ends in an error reports no `truncatedBy`,
   * and a user's stream clears both before it starts.</p>
   */
  readonly listBanner = computed<string>(() => {
    const spoke = this.traceqlError();
    if (spoke) return spoke;
    const loss = this.listLoss();
    return loss ? LOSS_SENTENCE[loss] : '';
  });
  /**
   * The list header's account of an ending, with the long version in its tooltip — or null when
   * there is nothing to add to the count (nothing has ended, or the server said it read the
   * whole window out).
   *
   * <p>The two losses keep different ADVICE, which is the whole reason `truncatedBy` is carried
   * this far: a file that did not open this time is read again when the list is, and one that
   * will not open does not come back at all — telling the second user to refresh sends them
   * round a loop that cannot help them. That advice now
   * leads with {@link listBanner}, where it is a sentence rather than a tooltip, and the suffix
   * echoes it in its `title`. The suffix itself says only what every road to it can support.</p>
   */
  readonly listEndHint = computed<{ text: string; title: string } | null>(() => {
    const loss   = this.listLoss();
    const spoke  = this.listBanner() !== '';
    const end    = this.listEnding();
    const capped = end?.kind === 'capped';

    // ── THE FRAME CATEGORY DOES NOT APPEAR IN THIS BRANCH, AND THAT IS THE POINT ───────────
    //
    // One vanished segment reaches this page down two different roads. Walk the window to its
    // floor with a hole in it and the server ends the stream with a `query-error` sentence;
    // reach the row ceiling on the way and the SAME hole rides the terminal `done` frame as
    // `truncatedBy`. streamJson routes the first to `subscriber.error` and the second to an
    // ending value — two categories, and the page used to read the category as the severity:
    // red banner and a frozen list at max=1000, a grey count suffix and a live list at max=50,
    // for one and the same dead file, chosen by how many rows happened to fit above it.
    //
    // So the LOSS picks the treatment and the ceiling is only ever a clause on top of it. Both
    // roads now end here: a standing sentence above the filter bar, a list held off the poll,
    // and a suffix that calls the rows partial and points at the sentence. What the two roads
    // still do not share is DETAIL — only one of them knows the ceiling also bit — and detail
    // the page has is not a reason to withhold it. Detail it does NOT have is the other half:
    // a `query-error` arrives as prose, so this page cannot tell a lost segment from a spent
    // deadline there, and refuses to guess by pattern-matching an English sentence. Saying
    // "partial, and the message says why" is true of every ending that reaches this branch.
    if (loss || spoke) {
      if (!this.traces().length)
        // No rows at all — a parse error, or a refusal before the first one. An empty list is
        // not a partial one, so this does not call it that.
        return {
          text:  '· the search failed — see the message above',
          title: 'The message above the filter bar is the server\'s own account of why nothing '
               + 'came back.',
        };
      return {
        text:  capped
          ? `· newest ${this.listMax()}, partial list — see the message above`
          : '· partial list — see the message above',
        title: loss
          ? (loss === 'unreadable-segment'
              ? 'Part of this window sits in a storage segment that would not open — the traces '
              + 'it held are missing from the list entirely, and narrowing the time window will '
              + 'NOT bring them back. The message above the filter bar says so in full.'
              : 'A storage file in this window did not open this time — the traces it holds are '
              + 'missing from the list entirely. Refresh to read it again.')
          : 'The rows below are a prefix of the answer. The message above the filter bar is the '
          + 'server\'s own account of why it is short.',
      };
    }

    switch (end?.kind) {
      case 'capped':
        return {
          text:  `· newest ${this.listMax()} — narrow the range or the query for older traces`,
          title: 'The search stopped at the row ceiling it was given. Older traces inside this '
               + 'window exist and are not in the list.',
        };
      case 'short':
        return {
          text:  '· partial list — the server stopped before the end of the window',
          title: 'The server reported that it did not read the whole window out, for a reason '
               + 'this page does not recognise. The rows below are a prefix of the answer.',
        };
      default:
        return null;
    }
  });
  /** True when the last stream was cut short — Stop, or leaving the list mid-flight. The rows
   *  on screen are then a PREFIX of the answer, and the header has to say so: stopped at 300
   *  of a window holding 2000 must not read like a search that genuinely found 300. */
  readonly streamStopped = signal(false);
  /** The list is the user's, not the poll's: they stopped it, or a search THEY ran died and
   *  left them the rows it found plus the banner explaining why that is all there is. Either
   *  way the 15 s refresh leaves both alone until the user runs something — taking the rows
   *  back mid-read is the same theft whichever way the stream ended.
   *
   *  Both halves are things the user did and can see. A BACKGROUND refresh that fails is
   *  neither, and deliberately does not reach here: it would freeze the list over a query the
   *  user never ran, with nothing on screen saying so. It backs off instead (nextBgListAt) and
   *  says so in the list header (bgRefreshFailing).
   *
   *  The failure half reads the BANNER rather than a flag of its own, so the reason on screen
   *  and the reason the list is frozen cannot drift apart: whatever clears the banner is exactly
   *  what thaws the list.
   *
   *  A LOSS IS NOT ONE OF THE HALVES, and it was, which cost the page its refresh. Both halves
   *  above are things the USER did — they stopped the stream, or a search they ran ended badly —
   *  and holding protects that from being overwritten unread. A lost or skipped segment is neither:
   *  it is a fact about the storage, and freezing the list over it stopped the rows updating for
   *  the life of the page with nothing on screen saying so, because the staleness hint is itself
   *  suppressed while held and the failure counter cannot grow behind an early return. It bit
   *  hardest where it mattered least: `unread-segment` is not even permanent — the server's own
   *  sentence for it is that a file did not open this time, which the very next refresh may well
   *  get past.
   *
   *  Nothing is lost by letting the list stay live. A permanent hole is re-reported by the server
   *  on every request — that is exactly what the engine-level memory of vanished segments
   *  guarantees — so the banner comes back on its own for as long as it is true, and stops when it
   *  stops being true. That is a better contract than a page that froze once and could not tell
   *  the difference afterwards.
   *
   *  The reason this could be demoted now and not before: the treatment used to have to be decided
   *  from an English sentence, because only the `done` road carried a machine-readable cause. Both
   *  roads carry it now (see `truncatedBy` on the error frame), so one fault gets one treatment
   *  whichever frame it arrived on — which is also what stopped the same dead file rendering as a
   *  blocking banner or a grey suffix depending on how many rows fitted above it. */
  private readonly listHeld = computed(() =>
    this.streamStopped() || this.traceqlError() !== '');
  /** The ceiling an untouched page asks for. 100 rather than the 2000 this shipped with:
   *  2000 was chosen when the ceiling was not choosable, so it had to be high enough for the
   *  widest search anyone might run, and every ordinary one paid for that. It is now the menu's
   *  first entry and the rest are one click away, so the default can be the size that answers
   *  fastest instead of the size nothing outgrows. */
  private static readonly DefaultStreamMax = 100;
  /** Where the chosen ceiling outlives the URL — same split as {@link LiveKey}: the URL is the
   *  authority, this is only what a URL that says nothing falls back to. */
  private static readonly RowsKey = 'ameto-traces-rows';
  /** Rows one stream will deliver before the server stops — sent as `?max=` (which the server
   *  clamps to 1…5000 and enforces by ending the stream), and the number the header names.
   *
   *  It bounds the ARRAY, not the DOM. A trace row is 13 elements before its second service
   *  chip, so 2000 of them rendered flat is ~26k — a bill the old 200-row page cap never sent
   *  the browser. What bounds the DOM is the virtualizer below: at a 600px viewport and ~62px
   *  a row, a 2000-row answer stands at 18 rendered rows / ~235 elements behind a spacer 2000
   *  rows tall (measured, traces.background-intent.spec.ts). That is also what makes the live
   *  refresh affordable: re-streaming 2000 rows re-diffs 2000 array entries but touches ~250
   *  elements. Raising this costs memory and wire time, not paint — which is why it is safe to
   *  put on a menu at all. */
  readonly streamMax = signal(TracesComponent.DefaultStreamMax);
  /** Consecutive failures of the BACKGROUND refresh (the live poll). A user-initiated search
   *  never lands here — it gets the banner instead. Zeroed by any complete stream and by any
   *  search the user runs, so it only ever counts an unbroken run. */
  private readonly bgFailures = signal(0);
  /** The cadence the page falls back to when nothing has been chosen — what the poll ran at
   *  unconditionally before the Live control existed, so an untouched page behaves exactly as
   *  it always did (and the two poll specs still tick at 15 s). */
  private static readonly DefaultLiveMs = 15_000;
  /** Where the chosen cadence outlives the URL. The URL stays the authority — a link may hand
   *  someone a paused page on purpose — and this is only what a URL that says nothing falls
   *  back to, so a 30 s choice survives clicking Traces in the sidebar again. */
  private static readonly LiveKey = 'ameto-traces-live-ms';
  /**
   * The live-refresh cadence in ms, and the WHOLE of the Live control's state: 0 is off.
   *
   * <p>One signal, not a boolean beside a number, because the pair can hold states the page has
   * no behaviour for: "live on at 0 ms" and "live off at 15 s" are both expressible and neither
   * means anything. The toggle is therefore a shortcut between two values of this one signal
   * (see {@link toggleLive}), and the menu's Off entry IS the toggle's off — two controls over
   * one signal cannot drift apart, which is the only reason it is safe to ship both.</p>
   */
  readonly liveMs = signal(TracesComponent.DefaultLiveMs);
  /** Whether anything refreshes itself at all. Read by poll() — both its callers land there —
   *  and by the header, which may not say the refresh is failing when there is no refresh. */
  readonly liveOn = computed(() => this.liveMs() > 0);
  /** The cadence the toggle switches back ON to: the last one that was actually live. Kept off
   *  {@link liveMs} because pausing must not destroy the choice underneath it — resuming a 30 s
   *  page at 15 s would be the control changing a setting the user never touched. */
  private lastLiveMs = TracesComponent.DefaultLiveMs;
  /** No two background refreshes closer together than this, whoever asked. poll() has TWO
   *  callers and only one of them is a clock: the timer paces itself, the visibility handler
   *  fires as fast as the user alt-tabs. A floor on BURSTS, not a second schedule — which is
   *  exactly why {@link bgFloorMs} caps it by the cadence in force: a fixed 5 s floor over a
   *  1 s cadence is not a burst guard, it is a 1 s menu entry that quietly runs at 5 s, i.e. a
   *  page lying about what it is doing. Without any floor, eight returns to the tab in five
   *  seconds were eight stats queries. */
  private static readonly BgFloorMs = 5_000;
  /** The burst floor as it applies to the cadence in force — never longer than the interval
   *  the user asked for, so every scheduled tick gets through and only the EXTRA callers are
   *  throttled. (Live off: no tick to let through, and the constant is as good as any.) */
  private bgFloorMs(): number {
    const live = this.liveMs();
    return live > 0 ? Math.min(TracesComponent.BgFloorMs, live) : TracesComponent.BgFloorMs;
  }
  /** Earliest epoch-ms at which poll() may do any background work at all (see BgFloorMs). */
  private nextBgPollAt = 0;
  /** A load the USER asked for that the list could not run, because the list was not the panel
   *  on screen — the range chips and the filter bar render above the tab strip, so both stay
   *  live while Service Graph / Latency / Compare is showing.
   *
   *  It is what lets {@link loadAll} stop retiring a held list's warning in advance of an
   *  outcome. The old code released the hold there and then, so that returning to the tab would
   *  find an unheld list and refresh it; the cost was a banner cleared by a click that started
   *  no query. Remembering the ASK instead keeps both: the banner stands over the rows it
   *  describes until something replaces them, and {@link setMainTab} runs the load on return as
   *  what it always was — the user's own search, which empties the list and retires the marker
   *  in the same step. */
  private pendingUserLoad = false;
  /** Earliest epoch-ms at which the background LIST refresh may be attempted again after a
   *  failure. Grows 1 → 2 → 4 → 8 backoff units with the failure count (see
   *  {@link backoffUnitMs} — 15 s → 2 min at the default cadence): re-firing a doomed query
   *  every tick for as long as the page is open is not a retry policy.
   *
   *  A TIMESTAMP, not a countdown of ticks, and that is the whole point. A counter spent one
   *  unit per CALL to poll(), and poll() has two callers — so every hidden→visible transition
   *  burned a tick of a backoff it never waited out. Alt-tab eight times in five seconds and
   *  the ninth return re-ran the same doomed month-wide scan immediately: a backoff that made
   *  the failing query arrive FASTER than no backoff at all. Wall time cannot be spent by
   *  being asked, so it no longer matters who calls poll(), or how often.
   *
   *  Gates the list only. Stats are a different query, and the one that failed is the list's. */
  private nextBgListAt = 0;
  /** When the list last took delivery of a COMPLETE answer. Read only by bgRefreshHint(), to
   *  date the rows on screen when the refresh behind them has stopped working. */
  private readonly listLoadedAt = signal<number | null>(null);
  /** The unit the backoff above is counted in: the cadence in force, but never shorter than
   *  the default. Counting purely in poll intervals was right while there was only one
   *  interval; at 1 s it becomes a 1 → 8 s ladder, i.e. a doomed query re-fired eight times a
   *  minute for as long as the page is open — the hammering the backoff exists to stop.
   *  Flooring it at 15 s leaves the shipped 15 s → 2 min ladder untouched and lets the slower
   *  cadences go on counting in their own intervals. */
  private backoffUnitMs(): number {
    return Math.max(this.liveMs(), TracesComponent.DefaultLiveMs);
  }
  /** A background refresh has failed three times running (~45 s at the default cadence), so
   *  the list is no longer live and the user is owed that fact. Three, not one: a single
   *  dropped tick is noise. Suppressed while the list is held, where the header is already
   *  explaining itself — and while Live is off, where there is no refresh to be failing and
   *  the rows are frozen because the user froze them. */
  readonly bgRefreshFailing = computed(() =>
    this.bgFailures() >= 3 && !this.listHeld() && this.liveOn());
  /** Rows buffered before a new array is pushed into `traces`. One array per frame would
   *  re-render the whole list a thousand times over a full stream; one per 25 keeps the
   *  count visibly moving without the churn (the Events store does the same at 10). */
  private static readonly FlushEvery = 25;

  /** Refresh when the tab is re-shown after being hidden. poll() decides whether anything is
   *  actually due — this handler is one more caller, not a privileged one. */
  private _onVisibility = () => { if (!document.hidden) this.poll(); };

  // ── Computed ──────────────────────────────────────────────────────────────
  services = computed(() => {
    const set = new Set(this.traces().map(t => t.serviceName).filter(Boolean));
    return [...set].sort();
  });

  filteredTraces = computed(() => this.traces());

  /** The list spinner may only show when there is no list. The spinner and the rows are the
   *  two arms of one @if, so letting it win while rows are on screen UNMOUNTS the scroll
   *  container — and the rows come back in a brand-new element at scrollTop 0. */
  readonly listLoading = computed(() => this.loading() && this.traces().length === 0);

  // ── Virtual list ──────────────────────────────────────────────────────────
  // `.trace-rows` is the scroll element; it only exists in the rows arm of the list's @if, so
  // both queries are legitimately empty while the spinner or the empty state is showing and
  // the virtualizer takes `undefined` for its scroll element until the arm mounts.
  private readonly traceScroll = viewChild<ElementRef<HTMLElement>>('traceScroll');
  private readonly traceRowEls = viewChildren<ElementRef<HTMLElement>>('traceRowEl');

  /**
   * Renders only the rows in view. @tanstack/angular-virtual is already a dependency and
   * already drives the Events list, so this is the house pattern rather than a new one.
   *
   * MEASURED, not fixed-height, which is where it differs from Events: a trace row is a
   * timestamp line, a path that wraps to a second line when the method badge crowds it, and a
   * service-chip row that wraps once per ~3 services — in a panel that itself narrows from
   * 360px to 300px when a trace is open (and is the whole screen on a phone). Events could pin
   * 29px because its rows are one line by construction; pinning a height here would mean
   * clipping the service chips, and hiding which services a trace touched to save a measurement
   * is not a trade worth making on this page. `estimateSize` is the common case — the three
   * lines of the dense row at one line each, 62px with its padding and border (design canvas,
   * "Traces — плотно"; it was 82 when the badge, the duration and the span count stood in a
   * column beside the body) — and every rendered row corrects itself; the correction is a no-op
   * once measured, since resizeItem ignores a zero delta.
   */
  /**
   * A measurement, unless there is nothing to measure — in which case KEEP WHAT WE KNEW.
   *
   * The list lives inside `.main-content`, which the Graph / Latency / Compare tabs hide with
   * `display: none` (see setMainTab). A `display: none` subtree has no CSS box at all, so every
   * measurement inside it is exactly 0 — not approximately, 0 — and @tanstack/virtual has no
   * guard of its own: `resizeItem` writes whatever it is handed into `itemSizeCache`, keyed by
   * traceId. A row measured at 0 and then scrolled out of the rendered window keeps that 0 until
   * it is rendered again, and `getTotalSize()` sums the cache — so every row after it is placed
   * at the wrong offset, and the list comes back collapsed or showing the wrong slice.
   *
   * THIS HOOK AND NOT THE afterRender PASS BELOW, because our call is not the only writer:
   * ResizeObserver fires with a 0×0 box the instant the panel is hidden, for every row already
   * being observed, so guarding the call would leave that path writing zeros. Both paths route
   * through `options.measureElement`, so one override covers them — and it self-heals, because
   * showing the panel fires the observer again with the real box.
   *
   * NOT `@if` instead of `display: none`, which would make the question moot by unmounting the
   * subtree: `.trace-rows` IS the scroll container, and unmounting it returns the user to
   * scrollTop 0 every time they glance at the Graph tab. That is the trade already reasoned out
   * for the spinner on `listLoading` above, and it comes out the same way here.
   *
   * Declared BEFORE rowVirtualizer, and an arrow property rather than a method: field
   * initialisers run in source order, and the virtualizer stores the option and calls it unbound.
   */
  private readonly measureOnlyWhenRendered = (
    el:       Element,
    entry:    ResizeObserverEntry | undefined,
    instance: Virtualizer<HTMLElement, Element>,
  ): number => {
    // getClientRects() is empty exactly when the element has no CSS box — the direct test, where
    // `offsetHeight === 0` would also be true of a row that is merely empty.
    if (el.getClientRects().length > 0) return measureRenderedElement(el, entry, instance);

    const i = instance.indexFromElement(el);
    return instance.itemSizeCache.get(instance.options.getItemKey(i))
        ?? instance.options.estimateSize(i);
  };

  readonly rowVirtualizer = injectVirtualizer(() => ({
    count:          this.filteredTraces().length,
    scrollElement:  this.traceScroll(),
    estimateSize:   () => 62,
    overscan:       8,
    getItemKey:     (i: number) => this.filteredTraces()[i]?.traceId ?? i,
    measureElement: this.measureOnlyWhenRendered,
  }));

  constructor() {
    // Drops the row elements the virtualizer still holds by key but that are no longer in the
    // document — what measureElement(null) is for. Keyed on traceId, those entries survive the
    // answer that produced them, so without this a page left open across many searches keeps a
    // detached node alive for every trace it has ever rendered. Tracks the ROW ARRAY, not the
    // rendered elements, so scrolling does not pay for a sweep on every frame.
    afterRenderEffect(() => {
      this.filteredTraces();
      this.rowVirtualizer.measureElement(null);
    });
    // Hands each rendered row to the virtualizer to be measured and observed. afterRender, not
    // effect: the elements have to exist and be laid out before their height means anything.
    // measureElement is idempotent per node — it re-observes only when the element behind a
    // key changed, and notifies only when the height actually moved — so this cannot spin.
    afterRenderEffect(() => {
      for (const el of this.traceRowEls()) this.rowVirtualizer.measureElement(el.nativeElement);
    });
    // The open trace came without its root, and the list has heard of one since.
    effect(() => {
      const id = this.selectedTraceId();
      if (!id || !this.rootless()) return;
      if (this.traces().find(t => t.traceId === id)?.hasRoot) untracked(() => this.readLateRoot(id));
    });
    // The scope of logs may be taken away while a tab of them is open.
    effect(() => { if (!this.canReadLogs()) untracked(() => this.leaveLogs()); });
  }

  /** Services offered in the filter — backend list ∪ services seen in loaded traces. */
  serviceOptions = computed(() => {
    const set = new Set<string>(this.allServices());
    for (const s of this.services()) set.add(s);
    return [...set].sort();
  });

  // ── Waterfall computed helpers ────────────────────────────────────────────
  private traceRange = computed<{ minNs: number; totalNs: number }>(() => {
    const spans = this.traceSpans();
    if (!spans.length) return { minNs: 0, totalNs: 1 };
    let minNs = spans[0].startTimeUnixNano;
    for (const s of spans) if (s.startTimeUnixNano < minNs) minNs = s.startTimeUnixNano;
    // From the offset, not from the end: a start in nanoseconds is a number only to the nearest 256,
    // and a duration added to it would be too.
    let totalNs = 1;
    for (const s of spans) totalNs = Math.max(totalNs, s.startTimeUnixNano - minNs + s.durationNanos);
    return { minNs, totalNs };
  });

  spanDepthMap = computed(() => {
    const spans = this.traceSpans();
    const byId  = new Map(spans.map(s => [s.spanId, s]));
    const map   = new Map<string, number>();
    for (const span of spans) {
      let depth = 0, cur: SpanDto | undefined = span;
      while (cur?.parentSpanId && !isZeroId(cur.parentSpanId)) {
        cur = byId.get(cur.parentSpanId);
        if (++depth > 20) break;
      }
      map.set(span.spanId, depth);
    }
    return map;
  });

  /** Where a span has events, on its bar: places over the whole trace in percent, an exception over what is about it. */
  readonly eventMarks = computed(() => {
    const { minNs, totalNs } = this.traceRange();
    const marks = new Map<SpanDto, EventMark[]>();
    for (const span of this.traceSpans()) {
      const at = new Map<number, EventMark>();
      for (const event of span.events ?? []) {
        if (event.at === null) continue;
        const left  = Math.min(100, Math.max(0, (span.startTimeUnixNano - minNs + event.at) / totalNs * 100));
        const place = Math.round(left * 4);   // a mark is as wide as a quarter of a percent: more at one place are one
        const thrown = isException(event);
        if (thrown || !at.has(place)) at.set(place, { left, thrown, title: `${event.name} ${offsetLabel(event.at)}` });
      }
      if (at.size) marks.set(span, [...at.values()].sort((a, b) => +a.thrown - +b.thrown));
    }
    return marks;
  });

  uniqueServices = computed(() => {
    const set = new Set(this.traceSpans().map(s => s.serviceName));
    return [...set];
  });

  selectedSpanTags = computed(() => {
    const span = this.selectedSpan();
    if (!span?.attributes) return [];
    return Object.entries(span.attributes).map(([key, value]) => ({ key, value }));
  });

  // ── Lifecycle ─────────────────────────────────────────────────────────────
  ngOnInit() {
    this.restoreFromUrl();
    this.setWindow();
    this.loadAllServices();
    this.loadAll();
    this.restartLive();
    document.addEventListener('visibilitychange', this._onVisibility);
  }

  /** Periodic live refresh. Does nothing while Live is off or the tab is hidden, and only
   *  restarts the (heavier) trace list while the Traces tab is actually on screen. */
  private poll() {
    // Live off means nothing refreshes itself. The timer is already gone by then — but the
    // visibility handler is the other caller, and it has no timer to be gone.
    if (!this.liveOn() || document.hidden) return;
    // One clock for both callers. Everything below this line is background work, and how much
    // of it is due is a question about elapsed TIME — never about how many times poll() was
    // asked. A run of hidden→visible transitions is one refresh, not eight.
    const now = Date.now();
    if (now < this.nextBgPollAt) return;
    this.nextBgPollAt = now + this.bgFloorMs();
    const from = this.fromIso();
    const to   = this.toIso();
    this.loadStats(from, to);
    // Stats refresh on every tick that gets this far; the list does not while a stream is
    // still delivering into it —
    // restarting mid-stream would throw away the rows already on screen and re-run the same
    // query from the top every 15 s, a list that never finishes arriving — and not while the
    // list is HELD, i.e. the user stopped it or it failed. 'background' is what makes the rest
    // of this tick invisible: nobody asked, so it may not raise a banner, may not offer Stop,
    // and — when there are rows to protect — buffers and swaps once so nothing the user is
    // reading moves under them.
    if (this.activeMainTab !== 'traces' || this.streaming() || this.listHeld()) return;
    // Back off after a background refresh fails. A held list stops polling outright because
    // the user owns it; a failing background refresh keeps trying, because the failure may be
    // a passing one (a spent budget on a busy server) and nobody asked for the list to go
    // stale — but it tries at a widening interval instead of hammering the same query.
    // The window is a deadline, so coming back to the tab does not shorten it.
    if (now < this.nextBgListAt) return;
    this.loadTraces(from, to, 'background');
  }

  private loadAllServices() {
    this.api.getServiceNames(30).subscribe({
      next: s => { this.allServices.set(s); this.cdr.markForCheck(); },
      error: () => { /* keep empty — falls back to services seen in loaded traces */ },
    });
  }

  // ── URL state sync (survives F5 / deep-link) ──────────────────────────────
  private restoreFromUrl() {
    const q = this.route.snapshot.queryParamMap;

    const tab = q.get('tab');
    if (tab === 'graph' || tab === 'latency' || tab === 'compare' || tab === 'traces')
      this.activeMainTab = tab;

    const range = q.get('range');
    if (range) this.preset = range;
    if (this.preset === 'custom') {
      this.customFrom = localFromUrl(q.get('cfrom'));
      this.customTo   = localFromUrl(q.get('cto'));
    }

    const dtab = q.get('dtab');
    this.activeTraceTab = TRACE_TABS.find(t => t === dtab && (t !== 'logs' || this.canReadLogs())) ?? 'timeline';

    const fields = filtersFromParams(q);
    this.filterService       = fields.service;
    this.filterName          = fields.name;
    this.filterStatus        = fields.status;
    this.filterHttpStatus    = fields.http;
    this.filterMinDurationMs = fields.minMs;
    this.filterMaxDurationMs = fields.maxMs;

    const ql = q.get('ql');
    if (ql) { this.traceqlInput = ql; this.traceqlMode.set(true); }

    // The Live cadence, in the order of who is entitled to decide it: this URL (a link can
    // hand someone a paused page, or a 1 s one, on purpose), then what this browser last
    // chose, then the cadence the page has always had. Anything not on the menu is ignored
    // rather than honoured — see LIVE_INTERVALS.
    const live = q.get('live') ?? this.storedLiveMs();
    if (live !== null) {
      const ms = Number(live);
      if (LIVE_INTERVALS.some(o => o.ms === ms)) {
        this.liveMs.set(ms);
        if (ms > 0) this.lastLiveMs = ms;
      }
    }

    // The row ceiling, by the same rule and in the same order of authority as the cadence
    // above. `rows`, not `max`: that key is already the duration filter's upper bound, and
    // two meanings on one query parameter is a bug waiting for whichever reader runs second.
    const rows = q.get('rows') ?? this.storedStreamMax();
    if (rows !== null) {
      const n = Number(rows);
      if (ROW_LIMITS.some(o => o.rows === n)) this.streamMax.set(n);
    }

    const trace = q.get('trace');
    if (trace) this.openTrace(trace);
  }

  /** The stored cadence, or null when there is none / storage is unavailable. */
  private storedLiveMs(): string | null {
    try { return localStorage.getItem(TracesComponent.LiveKey); }
    catch { return null; }
  }

  /** The stored row ceiling, or null when there is none / storage is unavailable. */
  private storedStreamMax(): string | null {
    try { return localStorage.getItem(TracesComponent.RowsKey); }
    catch { return null; }
  }

  /** Reflect the current page state into the URL query string (replaceUrl — no history spam). */
  private syncUrl() {
    const qp: Record<string, string | null> = {
      tab:    this.activeMainTab === 'traces'    ? null : this.activeMainTab,
      trace:  this.selectedTraceId() ?? null,
      dtab:   this.activeTraceTab === 'timeline' ? null : this.activeTraceTab,
      range:  this.preset === '1h'               ? null : this.preset,
      cfrom:  this.preset === 'custom' && this.customFrom ? this.customFrom : null,
      cto:    this.preset === 'custom' && this.customTo   ? this.customTo   : null,
      ...filtersToParams(this.filterFields()),
      ql:     this.traceqlMode() && this.traceqlInput.trim() ? this.traceqlInput.trim() : null,
      // Omitted at the default so the common URL stays clean, and so a shared link only
      // imposes a cadence when its sender actually chose one.
      live:   this.liveMs() === TracesComponent.DefaultLiveMs ? null : String(this.liveMs()),
      rows:   this.streamMax() === TracesComponent.DefaultStreamMax ? null : String(this.streamMax()),
    };
    this.router.navigate([], {
      relativeTo:          this.route,
      queryParams:         qp,
      queryParamsHandling: 'merge',
      replaceUrl:          true,
    });
  }

  // ── State setters that also persist to URL ────────────────────────────────
  setMainTab(tab: 'traces' | 'graph' | 'latency' | 'compare') {
    // Selecting the tab that is ALREADY selected is not navigation, and must not be mistaken
    // for it. The template binds every tab button unconditionally, so a click on the active
    // one used to fall straight through to the "returning to the list" branch below and re-run
    // the query — which goes through startStream, whose first act is to cancel whatever is
    // streaming. A user watching 437 rows of their own month-wide search arrive lost the rest
    // of it to a click on the tab they were already on, and the replacement was a BACKGROUND
    // stream, so nothing on screen said the rows had been cut short. Nothing below has any
    // effect when the tab does not change, so the guard costs a click and closes the path.
    if (tab === this.activeMainTab) return;
    this.activeMainTab = tab;
    this.syncUrl();
    // Leaving the list cancels its stream: nobody is watching the rows land, and an open
    // EventSource holds a server connection open for a panel that is off screen.
    if (tab !== 'traces') { this.stopStream(); return; }
    // Returning refreshes it — the poll leaves the list alone while it is off screen — unless
    // the list is held. Coming back to a tab is navigation, not a new search: the rows a Stop
    // (or a failure) left behind are still the answer the user was reading, and Refresh sits
    // right next to the header that says the list is partial. 'background' for the same
    // reason: the panel is only class-hidden, never unmounted, so the list is still scrolled
    // where they left it and a glance at Service Graph must not cost them that place — nor
    // hand them a banner about a query they did not run, if the re-run happens to fail.
    //
    // Except when the user asked for a load while the list was off screen (a range chip, a
    // filter Clear — both live above the tab strip). That is not a poll tick and must not be
    // disguised as one: it outranks the hold, exactly as it would have if the list had been on
    // screen when they clicked, and it owns its own failure. Running it as the user's is also
    // what retires a held list's marker honestly — by replacing the rows the marker is about,
    // rather than by clearing it back when the click happened and hoping something followed.
    if (this.pendingUserLoad) {
      this.loadTraces(this.fromIso(), this.toIso(), 'user');
      return;
    }
    if (!this.listHeld()) this.loadTraces(this.fromIso(), this.toIso(), 'background');
  }

  setTraceTab(tab: TraceTab) {
    this.activeTraceTab = tab;
    this.syncUrl();
    if (tab === 'logs') this.askLogs();
  }

  setPreset(p: string) {
    this.preset = p;
    this.syncUrl();
    // 'custom' just reveals the date inputs; the query runs on Apply — so the phone sheet stays
    // open for them, and closes for a chip that runs the search there and then.
    if (p !== 'custom') { this.setWindow(); this.loadAll(); this.leaveSheet(); }
  }

  /** Apply a custom range. `from` is required; `to` optional (empty → open-ended / now). */
  applyCustom() {
    if (!this.customFrom) return;
    this.syncUrl();
    this.setWindow();
    this.loadAll();
    this.leaveSheet();
  }

  /** The range button's label on a phone: the chip that is active, or "Custom". */
  presetLabel(): string {
    return this.preset === 'custom' ? 'Custom' : this.preset;
  }

  // ── Phone filter sheet ────────────────────────────────────────────────────
  openFilters(): void  { this.filtersOpen.set(true); }
  closeFilters(): void { this.filtersOpen.set(false); }
  /**
   * The sheet goes once its search runs. A refused one keeps it: the field and the words are in it. Not
   * the words alone: a list that is off screen leaves them standing, its search run when it is back.
   */
  private leaveSheet(): void { if (!this.refusal() || !this.unreadBound()) this.filtersOpen.set(false); }

  /** The sheet's Apply: whichever search the mode means. Both paths close the sheet themselves. */
  applySheet(): void {
    if (this.traceqlMode()) this.runTraceQLUser();
    else this.applyFilters();
  }

  /** The sheet's Clear: the mode's own reset. The sheet stays open to be filled again. */
  clearSheet(): void {
    if (this.traceqlMode()) this.clearTraceql();
    else this.clearFilters();
  }

  /**
   * What the "Filters · N" button counts: the filter-bar fields that are set, or — in TraceQL
   * mode, where the one box is the whole filter — 1 when it holds a query. The range is not a
   * filter here: it always has a value, and it has its own button in the header.
   */
  activeFilterCount(): number {
    if (this.traceqlMode()) return this.traceqlInput.trim() ? 1 : 0;
    let n = 0;
    if (this.filterName)                 n++;
    if (this.filterService)              n++;
    if (this.filterStatus)               n++;
    if (this.filterMinDurationMs != null) n++;
    if (this.filterMaxDurationMs != null) n++;
    if (this.filterHttpStatus)           n++;
    return n;
  }

  setTraceqlMode(on: boolean) {
    const left = on !== this.traceqlMode();
    this.traceqlMode.set(on);
    this.traceqlError.set('');
    this.syncUrl();
    // The text that stopped a search goes with its field, so the search runs.
    if (left && this.refusal()) { this.blankBounds(); this.loadAll(); }
  }

  toggleHistory(): void {
    this.historyOpen.update(v => !v);
  }

  // ── Live refresh ──────────────────────────────────────────────────────────
  /** The cadence menu's contents — the module list, unfiltered. */
  readonly liveIntervals = LIVE_INTERVALS;

  /** The row-ceiling menu's contents — same relationship to {@link ROW_LIMITS}. */
  readonly rowLimits = ROW_LIMITS;

  /**
   * Change how many rows one stream may deliver, and go get them.
   *
   * <p>It re-runs rather than waiting for the next tick, and it re-runs as 'user'. Both halves
   * are the point: a ceiling that only takes effect on the next poll is a control that appears
   * to do nothing for up to 30 s (and nothing at all when Live is off), and a re-run nobody can
   * see fail is a control that silently keeps the old rows when the new ask breaks. Going
   * through {@link loadTraces} rather than either stream directly is what keeps TraceQL working:
   * it is the one place that knows which of the two queries currently owns the list.</p>
   *
   * <p>Not on the menu is not honoured, for the reason in {@link ROW_LIMITS}. Unchanged is a
   * no-op, so re-picking the current entry does not cancel the stream that is filling the list
   * with it.</p>
   */
  setStreamMax(rows: number): void {
    if (!ROW_LIMITS.some(o => o.rows === rows)) return;
    if (rows === this.streamMax()) return;
    this.streamMax.set(rows);
    try { localStorage.setItem(TracesComponent.RowsKey, String(rows)); }
    catch { /* quota / private mode — the URL still carries it */ }
    this.syncUrl();
    this.loadTraces(this.fromIso(), this.toIso(), 'user');
  }

  /** The Live badge is a switch now: pause the auto-refresh, and resume it at the cadence it
   *  was paused at — never at the default (see {@link lastLiveMs}). */
  toggleLive(): void {
    this.applyLive(this.liveOn() ? 0 : this.lastLiveMs);
  }

  /** The cadence menu, Off entry included: that entry and the switch's off are the same state
   *  by construction, because both are `liveMs === 0`. */
  setLiveMs(ms: number): void {
    this.applyLive(ms);
  }

  /**
   * Everything a cadence change has to do, in one place, so the two controls cannot do it
   * differently.
   *
   * <p>Off clears the background failure counter and its backoff deadline, and that is not
   * housekeeping: both describe a run of UNATTENDED ticks, and there are about to be none. Left
   * standing, the header would go on saying the live refresh is failing over rows the user
   * knowingly froze, and a quarantine set before the pause would still be running down when
   * they resumed — a resume that visibly did nothing for up to two minutes.</p>
   */
  private applyLive(ms: number): void {
    const next = LIVE_INTERVALS.some(o => o.ms === ms) ? ms : TracesComponent.DefaultLiveMs;
    if (next === this.liveMs()) return;
    const resuming = next > 0 && !this.liveOn();
    if (next > 0) this.lastLiveMs = next;
    else { this.bgFailures.set(0); this.nextBgListAt = 0; }
    this.liveMs.set(next);
    this.restartLive();
    this.persistLive(next);
    this.syncUrl();
    // Resuming asks for fresh rows, not for a wait of up to 30 s to find out whether resuming
    // worked. It goes through poll() like every other caller, so the burst floor, the tab guard
    // and the hold all apply — resume is not a privileged refresh, and a paused list that was
    // stopped or failing stays the user's.
    if (resuming) this.poll();
  }

  /** (Re)arms the timer at the cadence in force, and leaves none running when Live is off —
   *  a paused page holds no interval, so it costs nothing while it is paused. */
  private restartLive(): void {
    if (this._poll) { clearInterval(this._poll); this._poll = null; }
    const ms = this.liveMs();
    if (ms > 0) this._poll = setInterval(() => this.poll(), ms);
  }

  private persistLive(ms: number): void {
    try { localStorage.setItem(TracesComponent.LiveKey, String(ms)); }
    catch { /* quota / private mode — the URL still carries it for this page */ }
  }

  /** The current cadence as the menu spells it ('Off' when paused). */
  liveLabel(): string {
    return LIVE_INTERVALS.find(o => o.ms === this.liveMs())?.label ?? 'Off';
  }

  /** What the switch says it will do, rather than what it is — a tooltip that repeats the
   *  label it sits on tells the user nothing they cannot already see. */
  liveTitle(): string {
    return this.liveOn()
      ? `Auto-refreshing every ${this.liveLabel()} — click to pause`
      : 'Auto-refresh is off — click to resume';
  }

  /**
   * A click in the History panel — lands exactly like a hand-typed TraceQL search:
   * switch to TraceQL mode, drop the query in, clear any stale error, then run it
   * through the same user-run path (runTraceQLUser records + syncs the URL). The panel
   * itself stays open, same as the Events Signals panel.
   */
  // applyTraceql already does everything a history apply needs — including landing on the
  // Traces tab so the results render where the user can see them; the attrMenu close it
  // also performs is a harmless no-op from the panel.
  applyHistoryQuery(query: string): void {
    this.applyTraceql(query);
  }

  ngOnDestroy() {
    // Unsubscribed directly rather than through stopStream(): the view is going away, so
    // there is nothing left to flush into it and nothing left to mark for check.
    this.streamSub?.unsubscribe();
    this.streamSub = null;
    this.traceSub?.unsubscribe();
    this.logsSub?.unsubscribe();
    this.flushPending = null;
    this.streamPaints = false;
    if (this._poll) clearInterval(this._poll);
    document.removeEventListener('visibilitychange', this._onVisibility);
  }

  // ── Data loading ──────────────────────────────────────────────────────────
  /**
   * Every caller is a user action — Refresh, Apply, Clear, a range chip, Apply-custom, a seek
   * from the property menu — plus the initial load.
   *
   * <p>It does NOT release the held list here, and that is the fix to a warning that could be
   * retired by a click that replaced nothing. `releaseList()` used to run on this line,
   * unconditionally, ahead of a load that {@link loadTraces} may decline outright: the range
   * chips and the filter bar render ABOVE the tab strip, so they are live while Service Graph
   * is showing, and the list refuses to stream into a panel that is off screen. Measured: a
   * truncation banner up over 300 rows, one click on Service Graph, one click on a range chip
   * — and the banner was gone, the hold was gone, the same 300 truncated rows were still on
   * screen, and the background refresh that ran when the user came back could not raise a
   * banner even when it failed for the very same reason. A warning retired by a click that
   * started no query and changed no row.</p>
   *
   * <p>Releasing is now the job of the stream that makes the marker untrue — {@link startStream}
   * for a search the user ran, the `complete` handler for any stream that replaces the rows —
   * so the banner is REPLACED by the new outcome instead of being cleared in advance of it. The
   * load a hidden list could not run is remembered instead, and {@link setMainTab} runs it as
   * the user's own the moment the list is back on screen: the refresh the old release was there
   * to enable still happens, and it arrives as an answer rather than as an absence.</p>
   */
  loadAll() {
    const from = this.fromIso();
    const to   = this.toIso();
    this.loadStats(from, to);
    // Assignment, not |=: a load that DID run has already cleared the flag through startStream,
    // and a stale pending load must not survive the search that satisfied it.
    this.pendingUserLoad = !this.loadTraces(from, to);
  }

  loadStats(from: string, to?: string) {
    this.statsLoading.set(true);
    this.api.getTraceStats(from, to).subscribe({
      next: s  => { this.stats.set(s); this.statsLoading.set(false); this.cdr.markForCheck(); },
      error: () => { this.statsLoading.set(false); this.cdr.markForCheck(); },
    });
  }

  /**
   * Opens the list's stream — but only while the list is the panel on screen. The range
   * chips, the filter bar and the TraceQL box all render ABOVE the tab strip, so they stay
   * live while Service Graph / Latency / Compare is showing, and without this guard a chip
   * click there (or a deep link like /traces?tab=graph&ql=…) opened a 2000-row EventSource
   * into a hidden panel — the very connection setMainTab cancels on the way out. The stats
   * above the tabs still refresh; only the list waits, and setMainTab loads it on return.
   *
   * @returns whether the load actually ran. Its one caller that cares is {@link loadAll}, which
   *   has a held list's warning to answer for: a load that never ran cannot be what retires it.
   */
  loadTraces(from: string, to?: string, origin: LoadOrigin = 'user'): boolean {
    if (this.activeMainTab !== 'traces') return false;
    if (this.traceqlMode() && this.traceqlInput.trim()) {
      this.runTraceQL(origin);
      return true;
    }
    // Text that is no number is an empty field to the model, and the search ran without the bound.
    // A refresh nobody asked for leaves the rows as they are and says nothing: it may be half typed.
    if (origin === 'user' ? this.refuseBound() : this.unreadBound()) return false;
    this.startStream(this.api.streamTraceList({
      from,
      to,
      service:        this.filterService        || undefined,
      spanName:       this.filterName           || undefined,
      status:         this.filterStatus         || undefined,
      minDurationMs:  this.filterMinDurationMs  ?? undefined,
      maxDurationMs:  this.filterMaxDurationMs  ?? undefined,
      httpStatus:     this.filterHttpStatus     || undefined,
      max:            this.streamMax(),
    }), origin, this.streamMax());
    return true;
  }

  /** Reached two ways: the user pressing Run (through runTraceQLUser) and the 15 s poll,
   *  when a TraceQL query is the thing the list is currently showing — hence `origin`, which
   *  the poll's tick must carry all the way down or its failures become the user's. */
  runTraceQL(origin: LoadOrigin = 'user') {
    const q = this.traceqlInput.trim();
    if (!q) return;
    this.syncUrl();
    // The custom range's END, which this path used to drop on the floor: only `from` was
    // ever sent, so the server fell back to its "to = now" default and a query over, say,
    // last week silently ran to the present. Invisible whenever the end IS now — which is
    // why it survived — and wrong for every other custom window. The filter-bar path has
    // always sent it; TraceQL simply never did.
    this.startStream(this.api.streamTraceQuery({
      query: q, from: this.fromIso(), to: this.toIso(), max: this.streamMax(),
    }), origin, this.streamMax());
  }

  /**
   * The one way a search takes over the list. Cancelling the previous stream FIRST is what
   * makes "one search owns the list" true: the old EventSource is closed before the new one
   * is even asked for, so an abandoned search has no live callback that could interleave its
   * rows with the search that replaced it.
   *
   * Whether the list is emptied here depends on WHO asked, and the two answers are opposite.
   * A background refresh must not empty it: clearing synchronously destroyed the scroll
   * container — spinner in, rows out — so the 15 s poll handed the user a fresh empty element
   * at scrollTop 0 twice a minute, whatever they were reading. A search the USER ran must
   * empty it, for the mirror-image reason: its rows answer a different question, and leaving
   * them up means the header counts and describes the PREVIOUS result while the new one
   * streams — change service=A to service=B, press Apply, and "342 traces" sits over 342 rows
   * of service A until the first B row lands, a window bounded only by the stream deadline.
   *
   * @param origin  Who asked (see {@link LoadOrigin}) — and ONLY who asked. A 'background'
   *   refresh of a list that already has rows buffers them silently and swaps in ONE array
   *   when the stream completes: paint a partial batch and the list shrinks to 1 row before
   *   growing back, and a scroll container whose content collapses is clamped to scrollTop 0
   *   by the browser — the same lost place, reached the other way. Cancelled half way it
   *   publishes NOTHING, because a half-arrived refresh is not a better answer than the
   *   complete list already on screen. A user's own search pays nothing for progressive
   *   paint: they asked for different rows, and the top is where they want to be — so it
   *   keeps flushing per batch, and so does a background refresh that finds the list EMPTY,
   *   where there is no position left to protect. That last case is why `origin` exists as a
   *   parameter rather than being inferred from the row count: an empty list makes a poll
   *   tick paint like a search, and it must still not fail like one.
   * @param askedMax  The row ceiling THIS request carried, so the header names the number that
   *   produced the rows rather than the number the page would ask for next. Passed rather than
   *   read off {@link streamMax} at render time: the two agree today and would silently stop
   *   agreeing the first time a caller asks for anything else.
   */
  private startStream(
    source: Observable<StreamFrame<TraceRowDto>>,
    origin: LoadOrigin = 'user',
    askedMax: number = this.streamMax(),
  ): void {
    // A background refresh NEVER supersedes a live stream. Both of its callers already decline
    // to ask for one while a stream is open — the poll checks `streaming()`, and leaving the
    // list cancels its stream before another tab can return to it — but "no caller currently
    // does this" is not the same guarantee as "this cannot happen", and the difference cost a
    // user their search: re-selecting the active Traces tab reached here with 'background',
    // and the first thing below would have been stopStream() on 437 rows the server was still
    // sending. Nobody asked for the refresh, so it has nothing to offer that is worth ending a
    // search the user is watching arrive; the stream in flight is already the better answer.
    if (origin === 'background' && this.streamSub) return;
    this.stopStream();
    this.loading.set(true);
    this.streaming.set(true);
    /** The refusal this stream makes good: one that comes later is of a search after it. */
    const refusal = this.refusal();

    // Two questions, two answers, and they are allowed to disagree.
    //
    // May I OWN THE FAILURE? — decided by who asked, and by nothing else. The row count is a
    // fact about the screen; it cannot make an unattended tick into a search the user ran.
    const userAsked = origin === 'user';
    // May I PAINT AS I GO? — decided by what is on screen, which is what the row count was
    // always for. Only a refresh that finds rows must hold them back; an empty list has no
    // scroll position to protect and nothing to lose, so the tick fills it as rows arrive.
    const silent = !userAsked && this.traces().length > 0;
    // The list exactly as this stream found it. A background refresh that fails puts it back
    // (see the error branch): for `silent` that is the array it never touched, and for the
    // empty case it is the empty list, so the prefix a dying tick painted is not left behind
    // to read as a finished answer that nothing on screen would call partial.
    const before = this.traces();

    // Stop and the "streaming…" hint are for a search the user is watching arrive. An
    // unattended tick has nothing they need to interrupt, whatever the list looked like when
    // it started.
    this.streamPublishing.set(userAsked);
    this.streamPaints = !silent;
    // Everything below belongs to a stream the USER asked for; a background refresh touches
    // none of it, which is what makes it invisible.
    if (userAsked) {
      // The old answer goes out with the question that produced it (see the doc comment) —
      // and the sentence describing it goes at the same moment, in the same branch. Retiring
      // "stopped early — partial list" and the banner is only honest for a stream that is
      // REPLACING those rows, which is exactly this one and exactly why the two lines are
      // adjacent. This used to run above, unconditionally, for every stream: stopStream()
      // stamps the partial marker on the rows it flushes, so a stream that inherited them
      // rather than producing them could rub the marker out and leave a truncated list
      // reading as a finished answer. A stream may only retire a marker it is about to make
      // untrue — and, the other way round, a stream that HAS made one untrue must retire it,
      // which is the same rule read from the other end and lives in the `complete` handler.
      // Together they are the whole guarantee: a marker stands exactly as long as the rows it
      // describes. Here is where a USER's stream keeps it, because emptying the list is the
      // next line; a background stream reaches its half later, having nothing to empty.
      this.releaseList();
      if (this.traces().length) this.traces.set([]);
      // The one place a user's load is known to have actually STARTED, so the one place a
      // remembered one is known to be satisfied. Whatever a hidden list could not run, this
      // stream is running now.
      this.pendingUserLoad = false;
      // The ending describes the list on screen, so a background refresh leaves it standing
      // until it completes with an answer of its own — otherwise "newest 2000 · narrow the
      // range" blinked out and back twice a minute under a list that never moved. The one
      // background stream that DOES replace the list — the empty-list case — cannot want this
      // either: a capped list is 2000 rows, so it is never the empty one.
      this.listEnding.set(null);
      // The loss leaves with the rows it was about: this line runs beside the one that empties the
      // list, and the next answer says for itself whether the hole is still there. Not the only
      // place a loss is retired — any stream that completes sets the marker from its own answer
      // (see the `complete` handler), so a window that came back, a file the server's background
      // retry has read (#183), loses its banner with the next read, a background tick included.
      this.listLoss.set(null);
      this.refusal.set(null);
      // The user is driving again, so the background refresh starts from a clean slate: its
      // failure count and its backoff both describe a run of unattended ticks, and this is
      // not one. Whatever the poll could not fetch, this query is about to fetch itself.
      this.bgFailures.set(0);
      this.nextBgListAt = 0;
    }

    // Rows land in a plain array and reach the signal in batches. Pushing a new array per
    // frame would re-render the entire list once per row — 2000 renders for one search.
    //
    // `flush` is captured in a local and the frame handler calls THAT, not the field: the
    // accumulator and the publisher that empties it are then one object, paired by closure
    // rather than by the unsubscribe-before-subscribe discipline holding. It holds today; if
    // a future edit ever starts a stream without stopping the previous one, a frame from the
    // old stream reading the field would publish the NEW stream's buffer.
    const acc: TraceRowDto[] = [];
    // The server's terminal frame, held next to the rows it ended and captured in the same
    // closure for the same reason: an ending belongs to exactly one stream, and a field would
    // let a stream read the ending of the one that replaced it.
    let ended: StreamEndDto | null = null;
    const flush = () => {
      this.traces.set([...acc]);
      this.loading.set(false);
    };
    // The field means "what this stream may hand over if it ends right now" — null for a
    // silent refresh, which has nothing worth handing over until it is complete.
    this.flushPending = silent ? null : flush;

    const sub = source.subscribe({
      next: frame => {
        // The terminal frame is not a row: it is the server saying how this stream ended, and
        // it arrives immediately before the completion that consumes it. Held rather than
        // acted on here, because what it means depends on how many rows came with it.
        if (frame.kind === 'end') { ended = frame.end; return; }
        acc.push(frame.row);
        // The FIRST row flushes immediately so the empty-state spinner is replaced the
        // moment there is anything to show; after that, one flush per batch.
        if (!silent && (acc.length === 1 || acc.length % TracesComponent.FlushEvery === 0)) {
          flush();
          this.cdr.markForCheck();
        }
      },
      complete: () => {
        // Complete: a silent refresh now HAS the whole answer, so it hands it over the same
        // way a publishing stream hands over its tail — through endStream, in one array.
        this.flushPending = flush;
        // …which is also the moment this stream owns every row on screen, whoever asked for
        // it — so the markers describing the rows it just replaced go out with them. A user's
        // search retires them up front (see above) because it empties the list up front; a
        // background stream cannot retire anything there, because until it completes it may
        // still die and hand the old rows back, and a stream that may yet restore rows must
        // not rub out their marker. Completing is exactly when that stops being possible.
        //
        // Without this, a background stream that ran to COMPLETE over a stopped list published
        // its own twelve-row answer under a header still reading "stopped early — partial
        // list" — a whole answer labelled a fragment, the mirror of the bug that moved
        // releaseList() up into the userAsked branch. Both halves go together, because both
        // are sentences about rows that are gone: the banner would otherwise explain a failed
        // search over rows that search never produced, and it is half of listHeld, so it would
        // freeze a list that is complete and current with nothing on screen saying why.
        this.releaseList();
        // …and the same moment the ending becomes a fact about the rows now on screen. The
        // server said how this stream ended; what the header may claim is decided from that,
        // not from counting rows (see endingOf).
        this.listEnding.set(this.endingOf(ended, acc.length, askedMax));
        this.listMax.set(askedMax);
        // THE MARKER BELONGS TO THE ROWS IT ARRIVED WITH, so it is set unconditionally — including
        // to null — by whichever stream published what is now on screen.
        //
        // It used to be raise-only, on the reasoning that a background tick must not retire a
        // warning it did not disprove: the server's memory of a vanished segment was a field in a
        // process, so a restart made the next tick report the window as whole while the traces were
        // still missing. That reasoning came with a hold — nothing under the banner could change,
        // so the marker always described what was on screen.
        //
        // The hold is gone, because freezing a live list over a fact about storage was a deadlock
        // with no indicator. Raise-only without it is worse than either: measured, a user search
        // ending in `unreadable-segment` over 300 rows, then one background tick returning twelve
        // fresh rows and `{complete:true, exhausted}`, leaves the page holding the server's
        // positive claim that the window was read out AND a red banner calling those twelve rows
        // partial — describing 300 rows that are no longer there.
        //
        // What replaced the old protection is the server, not the page: a permanent hole is
        // re-reported on every request now that the engine remembers vanished segments, so a real
        // loss comes back with the very next tick. A marker that outlives its rows is a lie on
        // screen immediately; a marker that waits one poll interval for the server to say it again
        // is not.
        this.listLoss.set(this.lossOf(ended));
        if (this.refusal() === refusal) this.refusal.set(null);
        // The list holds a whole answer as of now, and the refresh behind it is working.
        this.listLoadedAt.set(Date.now());
        this.bgFailures.set(0);
        this.nextBgListAt = 0;
        this.endStream();
      },
      error: (err: unknown) => {
        // Two different failures land here: a TraceQL parse error, which arrives before any
        // row (as a query-error FRAME — that is why the server does not answer it with a 400
        // the browser could not read), and a query that dies halfway through on a spent time
        // budget or an unreadable segment.
        if (!userAsked) {
          // A background refresh that fails leaves the visible state EXACTLY as it found it,
          // and that is a promise about BOTH halves of what it could have touched. Its rows
          // are withheld: the buffered ones were never published, and the ones it painted into
          // an empty list go back to `before` — the complete answer on screen, even when that
          // answer was "none", beats the half one this tick managed to fetch. The banner is
          // withheld too: the user never ran this query, the rows under it are not partial,
          // and the banner is half of listHeld, so planting it would also freeze the list with
          // nothing on screen saying so. What they do learn is that the list stopped being
          // live — said in the list header, next to the count, once the failure has repeated
          // (see bgRefreshFailing), and phrased as the age of the rows rather than a claim
          // about them.
          this.flushPending = null;
          this.traces.set(before);
          this.bgFailures.update(n => n + 1);
          this.nextBgListAt = Date.now()
            + this.backoffUnitMs() * Math.min(8, 2 ** (this.bgFailures() - 1));
        } else {
          // A search the user ran keeps whatever arrived and gets the reason beside it — the
          // half-answer plus its explanation, not an empty list and a banner.
          //
          // WHICH OF THE TWO IT IS, decided by the cause the server named rather than by the
          // frame the news came out on. A lost segment can end a stream either way — as this
          // error frame, or as a done frame carrying truncatedBy — and the two used to get
          // different screens: a blocking banner over a frozen list one way, a grey count suffix
          // over a live one the other, chosen by nothing more principled than how many rows
          // happened to fit above the loss.
          //
          // So a named loss is recorded AS A LOSS on this road too, and deliberately does not set
          // traceqlError: the banner is the same sentence either way (LOSS_SENTENCE is the
          // server's own), while traceqlError is what holds the list, and a fact about the
          // storage is not a reason to stop refreshing. Anything the server did NOT attribute —
          // a TraceQL parse error, a spent deadline, a dropped connection — is a failure of the
          // search itself, and that does hold: those rows are the user's half-answer and the
          // poll must not take them away unread.
          const cause = (err as { truncatedBy?: unknown })?.truncatedBy;
          if (cause === 'unread-segment' || cause === 'unreadable-segment') this.listLoss.set(cause);
          else this.traceqlError.set((err as Error)?.message?.trim() || 'Query error');
        }
        this.endStream();
      },
    });
    // Assigned AFTER subscribe returns, and only if the stream is still open. A source that
    // terminates synchronously has already run its complete/error handler — and endStream()
    // with it, which nulls this field — before subscribe() returns, so assigning the result
    // unconditionally would resurrect a finished stream as a permanently non-null `streamSub`.
    // Every "is a stream open?" test reads this field: stopStream() would stamp the list
    // partial over nothing, and the guard at the top of this method would refuse every
    // background refresh for the life of the page. Today's SSE source always goes through an
    // HTTP round trip for its ticket first, so it cannot terminate synchronously — this is the
    // field keeping its meaning rather than a bug being fixed.
    if (!sub.closed) this.streamSub = sub;
  }

  /**
   * Stops the active stream and keeps every row it already delivered. Reached from the
   * header's Stop button, from leaving the Traces tab, and from the start of the next search.
   */
  stopStream(): void {
    // Only a stream that was PAINTING leaves a partial list behind, and only then may the
    // header call it partial: called with nothing open (a second Stop, leaving the tab after
    // the stream finished) or over a silent refresh that never touched the rows, this must
    // not stamp "stopped early" on a list that is complete. `streamPaints`, not
    // `streamPublishing`: a background refresh of an EMPTY list does put rows on screen while
    // offering no Stop, and cancelling it half way still leaves a prefix that has to say so.
    if (this.streamSub && this.streamPaints) this.streamStopped.set(true);
    this.streamSub?.unsubscribe();
    this.endStream();
  }

  /** Settles the list after a stream ends, however it ended: the partial final batch is
   *  flushed here so the last rows are never stranded in the buffer. */
  private endStream(): void {
    this.flushPending?.();
    this.flushPending = null;
    this.streamSub    = null;
    this.streamPaints = false;
    this.streaming.set(false);
    this.streamPublishing.set(false);
    this.loading.set(false);
    this.cdr.markForCheck();
  }

  /** Hands the list back to the poll by dropping the two markers a NEW READ can disprove — a
   *  Stop, and a failed stream's banner. Clearing the banner here is not cosmetic: it IS part of
   *  the hold.
   *
   *  Called at the two moments such a marker stops being true, which are the two moments a
   *  stream takes the described rows away: when a search the USER ran is about to empty the
   *  list, and when any stream COMPLETES and publishes an answer of its own. Never anywhere
   *  else — a marker outlives everything except the rows it is about.
   *
   *  IT DOES NOT TOUCH {@link listLoss}. Both markers here are statements about ONE READ: "the
   *  user stopped this one" and "this one died", each replaced wholesale by the next read's
   *  account of itself. A loss is the storage's, reported by whichever read published the rows on
   *  screen: set where those rows are published (the `complete` handler, right after this call,
   *  from that stream's own answer) and cleared where the user empties the list
   *  ({@link startStream}'s user branch, the TraceQL ✕). */
  private releaseList(): void {
    this.streamStopped.set(false);
    this.traceqlError.set('');
  }

  /**
   * Turns the server's terminal `done` payload into the one thing the header needs from it.
   *
   * <p>Two rules, and the second is the one that matters. FIRST: when the server used a word
   * this client knows, that word decides — `max-rows` is the ceiling (plus whatever
   * `truncatedBy` names), `complete: true` is the whole window read out. SECOND: when it did
   * not, the answer degrades to what this page could always work out for itself — its own row
   * count against the ceiling it asked for — and NEVER to "complete".</p>
   *
   * <p>That second rule is why the row count survives at all. Both log streams still end with a
   * bare <c>data: {}</c>, and a future server may say something new; reading an unrecognised
   * ending as an endorsement would turn every such frame into a silent claim that the list is
   * whole. So an unknown ending can still be capped (the count says so), and an ending that
   * explicitly denies completeness is reported as short even when this client cannot say why —
   * a reason it cannot name is not a reason to repeat the server's denial back as consent.</p>
   *
   * <p>The CEILING AXIS ONLY — whether anything was lost on the way is {@link lossOf}, kept
   * apart for the reason {@link ListEnding} gives.</p>
   */
  private endingOf(end: StreamEndDto | null, rows: number, askedMax: number): ListEnding | null {
    if (end?.reason === 'max-rows') return { kind: 'capped' };
    if (end?.complete === true)     return { kind: 'read-out' };
    if (rows >= askedMax)           return { kind: 'capped' };
    if (end?.complete === false)    return { kind: 'short' };
    // An ending that said nothing this client can use, over a list short of the ceiling. Not
    // `read-out`: that is the SERVER's claim to make, and it did not make it here.
    return null;
  }

  /**
   * The other half of the terminal frame: whether part of the window is missing from the answer.
   *
   * <p>An unrecognised `truncatedBy` reads as no loss, which is the same rule the ending obeys
   * and for the same reason — saying less is available, saying something else is not. It is a
   * genuine under-report and worth naming: a future server that invents a third cause would go
   * unmentioned here until this page learns the word. The alternative is a loud, standing,
   * list-freezing warning whose sentence this page would have to make up, over a fault it cannot
   * describe, and that is the worse of the two.</p>
   */
  private lossOf(end: StreamEndDto | null): SegmentLoss | null {
    const by = end?.truncatedBy;
    return by === 'unread-segment' || by === 'unreadable-segment' ? by : null;
  }

  /** The TraceQL box's ✕: drops the query, the results it produced, and the `?ql=` in the
   *  URL — which the old version left behind, so F5 resurrected the query just cleared. */
  clearTraceql(): void {
    this.traceqlInput = '';
    this.stopStream();
    this.traces.set([]);
    this.listEnding.set(null);
    // The ✕ empties the list, so it is a user action of exactly the kind that may retire a loss
    // — the rows the warning was about are gone in the same step, and the next load (the
    // filter-bar path, with no query) reports the hole again if it is still there.
    this.listLoss.set(null);
    // Nothing on screen for a stale "rows from 14:32" to be about, and the next tick is a
    // fresh start rather than the continuation of a failing run.
    this.listLoadedAt.set(null);
    this.bgFailures.set(0);
    this.nextBgListAt = 0;
    // An emptied list is nobody's to keep: the next tick may refill it (with no query, the
    // filter-bar path), which is what clearing the box asks for. Also drops the banner.
    this.releaseList();
    this.syncUrl();
  }

  /**
   * The only two user-initiated ways to run a TraceQL query (Run button, Enter in the
   * box) — wired here instead of inside runTraceQL() itself, which is ALSO the 15 s
   * live-poll path (loadTraces → runTraceQL when a query is already active) and the
   * ?ql= deep-link auto-run path (restoreFromUrl → openTrace doesn't touch it, but the
   * initial loadAll does). Recording inside runTraceQL() would re-record on every poll
   * tick and every cross-page jump that lands here with ?ql= set.
   */
  runTraceQLUser(): void {
    if (!this.traceqlInput.trim()) return;
    this.history.record(this.traceqlInput);
    // The box renders above the tab strip, so Run can be pressed with Service Graph on
    // screen — and loadTraces refuses to stream into a hidden list, which would make the
    // button look dead. Take the user to the results instead; runTraceQL's own syncUrl()
    // then writes the tab it just landed on.
    this.activeMainTab = 'traces';
    // A search the user asked for outranks whatever was holding the list.
    this.releaseList();
    this.runTraceQL();
    // A search run from the phone sheet is a reason to see the list, so the sheet goes.
    this.filtersOpen.set(false);
  }

  applyFilters() {
    if (this.refuseBound()) return;
    const q = this.synthesizeTraceql();
    if (q) this.history.record(q);
    // Same reason Run switches tabs: the filter bar renders above the tab strip, so Apply is
    // clickable with Service Graph on screen, and loadTraces refuses to stream into a hidden
    // list. A search the user ran has to land where its results are.
    this.activeMainTab = 'traces';
    this.syncUrl();
    this.loadAll();
    this.filtersOpen.set(false);
  }

  /**
   * The bound whose field holds text that is no number ("5e", "250ms"), or null. Only the field
   * knows: a number input hands such text over as '', and the model reads that as no bound.
   */
  private unreadBound(): 'Min ms' | 'Max ms' | null {
    if (this.unread(this.minMs())) return 'Min ms';
    if (this.unread(this.maxMs())) return 'Max ms';
    return null;
  }

  private unread(field: ElementRef<HTMLInputElement> | undefined): boolean {
    return !!field?.nativeElement.validity.badInput;
  }

  /** The bound stopped a search, and its field still holds what is no number. */
  boundBad(bound: 'Min ms' | 'Max ms'): boolean {
    return this.refusal()?.bound === bound && this.unread(bound === 'Min ms' ? this.minMs() : this.maxMs());
  }

  /** Stops a search the user asked for at a bound that is no number, and says so. */
  private refuseBound(): boolean {
    const bound = this.unreadBound();
    this.refusal.set(bound && { bound });
    // On a phone — the one layout with a search row of its own — the fields, and the words under
    // them, are in the sheet, and the search may have been asked for outside it. Told by that row
    // and not by the fields, which stay visible while the sheet is still sliding away.
    if (bound && this.phoneSearch()?.nativeElement.getClientRects().length) this.openFilters();
    return bound !== null;
  }

  /** The filter bar's Clear: blank every field and re-run. Deliberately NOT applyFilters() —
   *  a reset is not a request to see results, so it does not drag the user off the panel they
   *  are on. (Also why it is a method: this was eight assignments in a template expression.) */
  clearFilters() {
    this.filterName          = '';
    this.filterService       = '';
    this.filterStatus        = '';
    this.filterMinDurationMs = null;
    this.filterMaxDurationMs = null;
    this.filterHttpStatus    = '';
    this.blankBounds();
    this.syncUrl();
    this.loadAll();
  }

  /**
   * Takes the text out of the bounds' fields, and the refusal it was the cause of. The model was null
   * already over text that is no number, so it would leave that text standing.
   */
  private blankBounds(): void {
    for (const field of [this.minMs(), this.maxMs()]) if (field) field.nativeElement.value = '';
    this.refusal.set(null);
  }

  /**
   * The TraceQL the populated filter-bar fields mean, so a filter-mode Apply can be recorded in
   * the same TraceQL vocabulary the history panel (and the manual TraceQL box) already speaks —
   * spelled by traceqlFromFilters, as the Alert button spells it. '' comes back when nothing is
   * set — a plain Clear (which blanks every field before calling applyFilters) records nothing.
   */
  private synthesizeTraceql(): string {
    // Two fields are ALL-or-nothing here, as they were before the spelling could write them: a span
    // name, and an HTTP status other than one code — a class ('2xx'/'4xx'/'5xx'). A search touching
    // either is not recorded at all. Dropping just that field from a COMBINED search would record a
    // strictly WIDER query than the one that ran — replayed, it silently returns more than the user
    // saw: no entry beats an entry that lies about what it will find, in either direction.
    if (this.filterName) return '';
    if (this.filterHttpStatus && !/^\d+$/.test(this.filterHttpStatus)) return '';
    // Nor is a search the list refuses (D7): recorded, it would replay as an empty list, not as the
    // refusal. The same check keeps it out of a rule (createAlert).
    const fields = this.filterFields();
    return listRefuses(fields) ? '' : traceqlFromFilters(fields);
  }

  /** The Filter mode's fields. */
  private filterFields(): TraceFilterFields {
    // NaN for text that is no number: a bound the list refuses (listRefuses), in the page's words.
    const ms = (field: ElementRef<HTMLInputElement> | undefined, value: number | null) => this.unread(field) ? NaN : value;
    return {
      service: this.filterService, name: this.filterName, status: this.filterStatus,
      minMs: ms(this.minMs(), this.filterMinDurationMs), maxMs: ms(this.maxMs(), this.filterMaxDurationMs),
      http: this.filterHttpStatus,
    };
  }

  /** A status the list refuses: none of the three it reads (filtersFromParams spells those its way). */
  statusUnknown(): boolean {
    return !!this.filterStatus && !TRACE_STATUSES.includes(this.filterStatus);
  }

  /** An HTTP status the list refuses: neither a class, 1xx to 5xx, nor a code from 100 to 599. */
  httpUnknown(): boolean {
    return !!this.filterHttpStatus && !/^[1-5](xx|\d\d)$/i.test(this.filterHttpStatus);
  }

  /**
   * A rule from the search on screen (design canvas, «Алерты», entry points and Alerts-count-traces):
   * in TraceQL mode the query as typed, which the server's parser reads there as it reads it here; in
   * Filter mode the fields under the names this page's own address has them — the rule counts the
   * traces that the list shows for them.
   *
   * <p>A Filter mode search the list refuses (listRefuses) is no rule — it would count 0 for ever.
   * Alert runs it, as Apply does, and the page says why in its own words.</p>
   */
  createAlert(): void {
    if (this.traceqlMode()) {
      void this.router.navigate(['/signals/rules/new'], { queryParams: { from: 'traces', q: this.traceqlInput.trim() || null } });
      return;
    }
    const fields = this.filterFields();
    if (listRefuses(fields)) { this.applyFilters(); return; }
    void this.router.navigate(['/signals/rules/new'], { queryParams: { from: 'traces', mode: 'filter', ...filtersToParams(fields) } });
  }

  toggleTraceQL() { this.setTraceqlMode(!this.traceqlMode()); }

  jumpToTrace() {
    const id = this.traceIdInput.trim();
    if (!id) return;
    this.openTrace(id);
    // On a phone the jump box is inside the sheet and the trace opens as a layer behind it.
    this.filtersOpen.set(false);
  }

  /** Opens a trace. The one that is open is read again: more of its spans may have come since. */
  openTrace(traceId: string) {
    if (this.selectedTraceId() === traceId) {
      if (!this.traceLoading()) this.readTrace(traceId);
      return;
    }
    this.selectedTraceId.set(traceId);
    this.traceSpans.set([]);
    this.traceGap.set(null);
    this.graphGap.set(null);
    this.selectedSpan.set(null);
    this.resetLogs();
    this.lateRootRead = false;
    this.syncUrl();
    this.readTrace(traceId);
  }

  /**
   * Reads the open trace's spans, in place of any read still on its way: that one may be of the trace
   * open before it, and its answer stood under this one's id. With spans on screen they stay until the
   * new ones come, the selected span among them, and stay for good when none do (spansAfterReading).
   */
  private readTrace(traceId: string): void {
    const before = this.traceSpans(), shown = before.length > 0;
    this.traceSub?.unsubscribe();
    // The words over a trace that was not found stay too: the button that reads again is under them.
    this.traceLoading.set(!shown && !this.traceGap());
    this.traceUnread.set(false);
    this.traceReading.set(true);
    this.traceSub = this.api.getTrace(traceId).subscribe({
      next: ({ spans, gap }) => {
        this.traceLoading.set(false);
        this.traceReading.set(false);
        this.traceAnswers.update(n => n + 1);
        this.traceGap.set(gap);
        const all = spansAfterReading(spans, gap, before);
        if (all === before) {   // nothing new
          this.readGraphAgain();
          if (gap) this.bringLogsUpToDate();   // the trace is there, and its logs may have come
          return;
        }
        this.traceSpans.set(all);
        if (shown) {
          const selected = this.selectedSpan()?.spanId;
          this.selectedSpan.set(all.find(s => s.spanId === selected) ?? null);
          this.traceReads.update(n => n + 1);
        }
        this.bringLogsUpToDate();
      },
      error: () => {
        this.traceLoading.set(false);
        this.traceReading.set(false);
        this.traceAnswers.update(n => n + 1);
        // A trace that was not found for a file that did not open is still that: the words and the button stay.
        this.traceUnread.set(!shown && !this.traceGap());
        this.lateRootRead = false;
        this.readGraphAgain();
      },
    });
  }

  /** The graph is read with new spans. Without any it is read again only where it lacks some itself. */
  private readGraphAgain(): void {
    if (this.graphGap() === 'retry') this.traceReads.update(n => n + 1);
  }

  /** Once for a trace: the list's rows land many times in one load, and each says it has a root. */
  private readLateRoot(traceId: string): void {
    if (this.lateRootRead) return;
    this.lateRootRead = true;
    this.readTrace(traceId);
  }

  /** The button on a trace that lacks spans for now. */
  readTraceAgain(): void {
    const id = this.selectedTraceId();
    if (id && !this.traceReading()) this.readTrace(id);
  }

  closeTrace() {
    this.traceSub?.unsubscribe();
    this.traceLoading.set(false);
    this.traceReading.set(false);
    this.selectedTraceId.set(null);
    this.traceSpans.set([]);
    this.traceGap.set(null);
    this.selectedSpan.set(null);
    this.resetLogs();
    this.syncUrl();
  }

  /** Brief ✓ feedback after the trace id is copied from the detail header. */
  readonly traceIdCopied = signal(false);

  async copyTraceId(): Promise<void> {
    const id = this.selectedTraceId();
    if (!id) return;
    await copyToClipboard(id);
    this.traceIdCopied.set(true);
    setTimeout(() => { this.traceIdCopied.set(false); this.cdr.markForCheck(); }, 1500);
  }


  // ── Span property context menu (Tags table, the left-column fields, the values of its events) ───────

  readonly attrMenu = signal<{
    key: string;
    value: string;
    /** TraceQL left-hand side (e.g. '.env', 'service.name', 'name'); null = copy-only. */
    tqlKey: string | null;
    /** CLEF key for the "Find in logs" cross; null hides the cross item, which only those who may read logs have. */
    logKey: string | null;
    /** Epoch ms when the value is a date/timestamp — enables the Seek section. */
    seekMs: number | null;
    /** What it was asked of on the tab of an exception or of the events. */
    of?: object;
    x: number;
    y: number;
  } | null>(null);

  /** Menu for an arbitrary span attribute (Tags table): searchable + logs cross. */
  openAttrMenu(ev: MouseEvent, key: string, value: unknown): void {
    const s = String(value);
    this.openMenuAt(ev, { key, value: s, tqlKey: `.${key}`, logKey: key, seekMs: parseDateMs(s) });
  }

  /**
   * Menu for a left-column span field. `tqlKey` null = copy-only (e.g. Span ID,
   * Parent, Duration); `logKey` null = no logs cross; `seekMs` set for timestamps.
   */
  openFieldMenu(ev: MouseEvent, key: string, value: unknown, tqlKey: string | null, logKey: string | null, seekMs: number | null = null): void {
    this.openMenuAt(ev, { key, value: String(value), tqlKey, logKey, seekMs });
  }

  /** Menu for a value of one of the span's events: the spans with an event that has it as well. */
  openEventMenu({ ev, key, value, isWhole, of }: EventValueAsked): void {
    const asked = eventAttribute(key);
    // A list and a map come as an empty text, which neither of them is.
    this.openMenuAt(ev, { key: asked ?? key, value, tqlKey: isWhole && value ? asked : null, logKey: null, seekMs: parseDateMs(value), of });
  }

  /** Menu for why a span failed, in the words of its sender; only to copy for one that does not say. */
  openStatusMenu(ev: MouseEvent, span: SpanDto): void {
    const text = this.statusText(span), read = this.wholeSpan.of(span);
    const isBeginning = (read === 'reading' || read === 'unread') && goesOn(text);
    this.openFieldMenu(ev, text ? 'statusMessage' : 'Status', text || span.status, text && !isBeginning ? 'statusMessage' : null, null);
  }

  private openMenuAt(ev: Event, m: { key: string; value: string; tqlKey: string | null; logKey: string | null; seekMs: number | null; of?: object }): void {
    ev.stopPropagation();
    // The click of a keyboard is at no point of the screen: under what has the focus.
    const at = ev instanceof MouseEvent && ev.detail > 0 ? { x: ev.clientX, y: ev.clientY } : under(ev.currentTarget);
    const x = Math.min(at.x, window.innerWidth - 240);
    const y = Math.min(at.y, window.innerHeight - 290);
    const asked = m.tqlKey ? new URLSearchParams({ ql: this.tqlPredicate(m.tqlKey, m.value, true) }).toString().length : 0;
    this.attrMenu.set({ ...m, tqlKey: asked <= LONGEST_ASKED ? m.tqlKey : null, x, y });
  }

  /** Seek the time range to the field's timestamp ± N seconds. */
  attrSeek(seconds: number): void {
    const m = this.attrMenu();
    if (m?.seekMs == null) return;
    this.attrMenu.set(null);
    this.preset = 'custom';
    this.customFrom = msToLocal(m.seekMs - seconds * 1000);
    this.customTo   = msToLocal(m.seekMs + seconds * 1000);
    this.syncUrl();
    this.setWindow();
    this.loadAll();
  }

  @HostListener('document:click')
  closeAttrMenu(): void {
    if (this.attrMenu()) this.attrMenu.set(null);
  }

  async attrCopy(what: 'value' | 'key'): Promise<void> {
    const m = this.attrMenu();
    if (!m) return;
    await copyToClipboard(what === 'value' ? m.value : m.key);
    this.attrMenu.set(null);
  }

  /** Copies the TraceQL condition Search would run (`.key = "value"`), for pasting into a query. */
  async attrCopyCondition(neq: boolean): Promise<void> {
    const m = this.attrMenu();
    if (!m?.tqlKey) return;
    await copyToClipboard(this.tqlPredicate(m.tqlKey, m.value, neq));
    this.attrMenu.set(null);
  }

  /** Replace the query: search traces by this field alone. */
  attrFind(neq: boolean): void {
    const m = this.attrMenu();
    if (!m?.tqlKey) return;
    this.applyTraceql(`{ ${this.tqlPredicate(m.tqlKey, m.value, neq)} }`);
  }

  /** Append to the current query with && / ||. */
  attrExpr(joiner: '&&' | '||', neq: boolean): void {
    const m = this.attrMenu();
    if (!m?.tqlKey) return;
    const pred = this.tqlPredicate(m.tqlKey, m.value, neq);
    let inner = '';
    if (this.traceqlMode()) {
      const q = this.traceqlInput.trim();
      const braced = q.match(/^\{([\s\S]*)\}$/);
      inner = (braced ? braced[1] : q).trim();
    }
    this.applyTraceql(inner ? `{ (${inner}) ${joiner} ${pred} }` : `{ ${pred} }`);
  }

  /** Cross-signal jump: open the Logs page filtered by the same property. */
  attrFindInLogs(): void {
    const m = this.attrMenu();
    if (!m?.logKey) return;
    this.attrMenu.set(null);
    const ident = /^[A-Za-z_][A-Za-z0-9_]*$/.test(m.logKey) ? m.logKey : `['${m.logKey}']`;
    const value = /^-?\d+(\.\d+)?$/.test(m.value) ? m.value : `'${m.value.replaceAll("'", "''")}'`;
    void this.router.navigate(['/events'], { queryParams: { filter: `${ident} = ${value}` } });
  }

  /** A log row on the Logs tab emitted a CLEF filter — open it on the Events page. */
  findInLogs(filter: string): void {
    void this.router.navigate(['/events'], { queryParams: { filter } });
  }

  /**
   * `tqlKey` is the already-formatted TraceQL LHS (intrinsic without a dot, attribute with). An attribute may be a number or a
   * boolean, and looks like one; an intrinsic that is asked here is a text, whatever it looks like.
   */
  private tqlPredicate(tqlKey: string, value: string, neq: boolean): string {
    const op = neq ? '!=' : '=';
    const v  = /^(\.|event\.)/.test(tqlKey) && (isNumberAsWritten(value) || value === 'true' || value === 'false')
      ? value
      : tqlString(value);
    return `${tqlKey} ${op} ${v}`;
  }

  private applyTraceql(query: string): void {
    this.attrMenu.set(null);
    this.traceqlMode.set(true);
    this.traceqlError.set('');
    this.traceqlInput = query;
    this.activeMainTab = 'traces';
    this.runTraceQLUser();
  }

  /** Opens a span, or closes the one that is open. A failed one shows the exception that says why, when there is one. */
  selectSpan(span: SpanDto) {
    const same = this.selectedSpan()?.spanId === span.spanId;
    this.selectedSpan.set(same ? null : span);
    if (same) return;
    this.openFirstSpanTab(span);
    this.wholeSpan.open(span);
  }

  private openFirstSpanTab(span: SpanDto | null): void {
    this.activeSpanTab = span?.status === 'Error' && span.exception ? 'exception' : 'tags';
  }

  /** Why a span failed, in the words of its sender. */
  statusText(span: SpanDto): string {
    const whole = this.wholeSpan.of(span);
    return (whole && typeof whole === 'object' ? whole.statusMessage : null) ?? span.statusMessage ?? '';
  }

  /** The tab that is open, if it is one of {@link SpanMoreComponent}. */
  moreTab(): SpanMoreTab | null {
    return this.activeSpanTab === 'tags' || this.activeSpanTab === 'logs' ? null : this.activeSpanTab;
  }

  /**
   * A link of the open span: opens the trace it leads to, and in the trace that is open already the span. When that one is not
   * among those read, the trace is read again: it may have come since.
   */
  openLink(link: SpanLinkDto): void {
    if (link.traceId !== this.selectedTraceId()?.toLowerCase()) return this.openTrace(link.traceId);
    const span = this.traceSpans().find(s => s.spanId === link.spanId);
    if (!span) this.readTraceAgain();
    else if (span !== this.selectedSpan()) this.selectSpan(span);
  }

  /** Closes the span detail panel. */
  closeSpan(): void {
    this.selectedSpan.set(null);
  }

  /**
   * Drags the span panel's TOP edge to resize it. The panel is anchored to the bottom of the
   * detail column, so that edge is the only one that moves: height = bottomEdge − mouseY.
   *
   * <p>Mirrors the events drawer's resizer, including the two-phase persist — the signal is
   * written on every mousemove (zoneless: the write is what drives the repaint) and
   * localStorage once on release, so a drag is one storage write rather than one per frame.</p>
   *
   * <p>The upper bound is taken against the LIVE viewport rather than the service's constant,
   * because the constant cannot know how tall this window is: on a short screen a 900px panel
   * would push the waterfall it exists to annotate off the top. 160px is what stays visible of
   * it — about two rows and the header, which is the least that still shows the span the panel
   * is describing.</p>
   */
  startSpanResize(e: MouseEvent): void {
    e.preventDefault();
    const panel = (e.currentTarget as HTMLElement).closest('.span-detail');
    if (!panel) return;

    const bottomEdge = panel.getBoundingClientRect().bottom;
    const maxHeight  = Math.max(140, window.innerHeight - 160);

    document.body.style.cursor = 'row-resize';
    document.body.style.userSelect = 'none';

    const onMove = (ev: MouseEvent) =>
      this.prefs.setSpanDetailHeight(Math.min(bottomEdge - ev.clientY, maxHeight), false);

    const onUp = () => {
      document.body.style.cursor = '';
      document.body.style.userSelect = '';
      document.removeEventListener('mousemove', onMove);
      document.removeEventListener('mouseup', onUp);
      this.prefs.setSpanDetailHeight(this.prefs.spanDetailHeight(), true); // commit
    };

    document.addEventListener('mousemove', onMove);
    document.addEventListener('mouseup', onUp);
  }

  /**
   * Escape closes the innermost layer: the log modal (whose own EventDetail owns Escape
   * and emits `closed` — this page listener is registered first, so it defers) → the
   * span detail panel.
   */
  @HostListener('document:keydown.escape')
  onEscape(): void {
    if (this.attrMenu()) { this.attrMenu.set(null); return; }
    if (this.filtersOpen()) { this.filtersOpen.set(false); return; }
    if (this.historyOpen()) { this.historyOpen.set(false); return; }
    if (this.logModalEvent()) return;
    if (this.selectedSpan()) this.selectedSpan.set(null);
  }

  private resetLogs() {
    this.logsSub?.unsubscribe();
    this.logsReading.set(false);
    this.logsOutcome.set(null);
    this.traceLogs.set([]);
    this.traceLogsCut.set(false);
    this.onlyThisSpan.set(false);
  }

  /** The logs go with their tabs, which give way to the first ones. */
  private leaveLogs(): void {
    this.resetLogs();
    this.logModalEvent.set(null);
    if (this.activeTraceTab === 'logs') this.setTraceTab('timeline');
    if (this.activeSpanTab === 'logs') this.openFirstSpanTab(this.selectedSpan());
  }

  /** Opens the span's Logs tab. */
  openSpanLogs() {
    this.activeSpanTab = 'logs';
    this.askLogs();
  }

  /** A Logs tab was opened: the trace's logs are read, unless they have been or are being. */
  private askLogs(): void {
    if (this.logsOutcome() !== 'read') this.readLogsAgain();
  }

  /** The button under the words that there are no logs, or that they could not be read. */
  readLogsAgain(): void {
    if (!this.logsReading()) this.readLogs();
  }

  /**
   * From a log to the span that wrote it: on the timeline, open as by a click on it there, and in sight. The button that led
   * here went with its tab, so the focus is given to the row: the next Tab is then in the details of the span.
   */
  showOnTimeline(span: SpanDto): void {
    this.setTraceTab('timeline');
    if (this.selectedSpan()?.spanId !== span.spanId) this.selectSpan(span);
    afterNextRender(() => {
      const row = this.host.nativeElement.querySelector<HTMLElement>('.wf-row.selected-span');
      if (!row) return;
      row.scrollIntoView?.({ block: 'nearest' });
      row.tabIndex = -1;
      row.focus({ preventScroll: true });
    }, { injector: this.injector });
  }

  /**
   * The time the open trace's logs are looked for in, so that the executor can skip far segments; null while it has no spans.
   *
   * <p>Logs are written by the same processes that own the spans, so their @t falls inside [traceStart, traceEnd] — or,
   * when the clock of one was ahead, where its spans were before the server moved them: it does not move logs.</p>
   */
  private readonly logsWindow = computed<{ from: Date; to: Date } | null>(() => {
    const spans = this.traceSpans();
    if (!spans.length) return null;
    let minNs = spans[0].startTimeUnixNano;
    let maxNs = spans[0].startTimeUnixNano + spans[0].durationNanos;
    for (const s of spans) {
      if (s.startTimeUnixNano < minNs) minNs = s.startTimeUnixNano;
      const end = Math.max(s.startTimeUnixNano, sentStartNano(s)) + s.durationNanos;
      if (end > maxNs) maxNs = end;
    }
    const around = this.rootless() ? LOGS_AROUND_ROOTLESS_MS : LOGS_AROUND_MS;
    return { from: new Date(minNs / 1_000_000 - around), to: new Date(maxNs / 1_000_000 + around) };
  });

  /** The Logs page with the open trace's logs, all of them: its window is of whole minutes, the last one included. */
  readonly logsPage = computed<Params | null>(() => {
    const id = this.selectedTraceId(), window = this.logsWindow();
    return id && window
      ? { filter: `@tr = '${id}'`, preset: 'custom', from: fmtDateInput(window.from), to: fmtDateInput(window.to) }
      : null;
  });

  /** After an answer about the spans, whose time the logs are looked for in: for the tab that waits for them, and again if they have been read. */
  private bringLogsUpToDate(): void {
    if (this.activeTraceTab === 'logs' || this.logsOutcome() || this.logsReading()) this.readLogs();
  }

  /** Reads the open trace's logs. Those on screen stay until the new ones come, as its spans do. */
  private readLogs(): void {
    const traceId = this.selectedTraceId(), window = this.logsWindow();
    if (!traceId || !window || !this.canReadLogs()) return;

    this.logsSub?.unsubscribe();
    this.logsReading.set(true);
    this.logsSub = this.api.getTraceLogs(traceId, window.from.toISOString(), window.to.toISOString(), TRACE_LOGS_SHOWN + 1).subscribe({
      next: logs => {
        this.traceLogs.set(logs.slice(0, TRACE_LOGS_SHOWN));
        this.traceLogsCut.set(logs.length > TRACE_LOGS_SHOWN);
        this.logsOutcome.set('read');
        this.logsReading.set(false);
      },
      // Not read, so a tab of them reads them when it is opened again.
      error: () => { this.logsOutcome.set('failed'); this.logsReading.set(false); },
    });
  }

  private readonly presetHours: Record<string, number> = {
    '15m': 0.25, '30m': 0.5, '1h': 1, '3h': 3, '6h': 6, '12h': 12, '24h': 24,
  };

  /** Query lower bound — custom value, or "now − preset" (fresh each call → live list). */
  private fromIso(): string {
    if (this.preset === 'custom') return localToIso(this.customFrom);
    return formatISO(subHours(new Date(), this.presetHours[this.preset] ?? 1));
  }

  /** Query upper bound — only in custom mode; presets stay open-ended (server "now"). */
  private toIso(): string | undefined {
    return this.preset === 'custom' ? (localToIso(this.customTo) || undefined) : undefined;
  }

  /** Freezes the current window into winFrom/winTo (drives Graph/Latency). User action only. */
  private setWindow(): void {
    this.winFrom.set(this.fromIso());
    this.winTo.set(this.toIso());
  }

  // ── Waterfall helpers ─────────────────────────────────────────────────────
  waterfallLeft(span: SpanDto): number {
    const { minNs, totalNs } = this.traceRange();
    return ((span.startTimeUnixNano - minNs) / totalNs) * 100;
  }

  waterfallWidth(span: SpanDto): number {
    const { totalNs } = this.traceRange();
    return Math.max(0.3, (span.durationNanos / totalNs) * 100);
  }

  spanDepth(span: SpanDto): number {
    return this.spanDepthMap().get(span.spanId) ?? 0;
  }

  wfTimeTicks(): { pct: number; label: string }[] {
    const { totalNs } = this.traceRange();
    return Array.from({ length: 5 }, (_, i) => ({
      pct:   (i / 4) * 100,
      label: this.sinceStart(totalNs * i / 4),
    }));
  }

  /** The open trace came without its root span: what its spans cover is the least it lasted (#210). */
  readonly rootless = computed(() => this.traceSpans().length > 0 && !rootSpanOf(this.traceSpans()));

  /** What the open trace's spans cover, from the first start to the last end. */
  extentLabel(): string {
    return this.sinceStart(this.traceRange().totalNs);
  }

  /** A time from the open trace's start, on its card and on its scale alike. The card says of a trace
   *  without its root that it lasted at least that, so rounded down there: 412.006ms is not at least 412.01ms. */
  private sinceStart(nanos: number): string {
    return fmtMs((this.rootless() ? shownDown(nanos) : nanos) / 1_000_000);
  }

  totalDurLabel(): string {
    if (!this.traceSpans().length) return '—';
    return this.rootless() ? `≥ ${this.extentLabel()}` : this.extentLabel();
  }

  readonly gapNote = gapNote;

  /** What the line over the tabs is about: the spans' gap and, where it is what is shown, that of the graph. The one that reading again may close goes first. */
  shownGap(): TraceGap | null {
    const spans = this.traceGap(), graph = this.activeTraceTab === 'flamegraph' ? this.graphGap() : null;
    return graph === 'retry' ? graph : spans ?? graph;
  }

  /** In place of the open trace when there is no span of it to show. */
  noSpansNote(): string {
    const gap = this.traceGap();
    return gap ? noSpansGapNote(gap) : this.traceUnread() ? 'The trace could not be read' : 'No spans found for this trace';
  }

  /** A row's span count: the least there are, on a row that may lack some. */
  spansLabel(trace: TraceRowDto): string {
    return `${trace.partial ? '≥ ' : ''}${trace.spanCount} spans`;
  }

  /** Over that count, when a storage file is the reason. */
  spansHint(trace: TraceRowDto): string {
    return trace.partial && trace.partial !== 'limit'
      ? 'Some spans of this trace may be missing: a storage file could not be read'
      : '';
  }

  /** On a list row with no root, over its dash and over the words in place of its name. */
  readonly noRootHint = 'The list found no root span of this trace, so its duration is not known';

  traceServicesLabel(trace: TraceRowDto): string[] {
    return trace.services?.length ? trace.services : [trace.serviceName].filter(Boolean);
  }

  /**
   * What a repeatedly failing background refresh is allowed to say. It names the thing that
   * actually broke — the live refresh — and dates the rows; it says nothing about whether the
   * rows are partial, because they are not: they are the last COMPLETE answer, which is
   * exactly why they were kept. The clock is the moment of that answer, so it does not tick.
   */
  bgRefreshHint(): string {
    const ms = this.listLoadedAt();
    return ms == null
      ? '· live refresh failing — this list is not updating'
      : `· live refresh failing — rows as of ${format(new Date(ms), 'HH:mm:ss')}`;
  }

  /** The tooltip behind that hint. It names the cadence actually in force: the string used to
   *  read "the 15-second live refresh", which is a wrong number rather than a stale one the
   *  moment the page can refresh at 1 s. */
  bgRefreshFailingTitle(): string {
    return `The ${this.liveLabel()} live refresh keeps failing. The rows below are the last `
      + 'complete answer; Refresh runs the query again and will show the error if it fails.';
  }

  // ── Formatting ────────────────────────────────────────────────────────────
  fmtTraceTime(nanos: number): string {
    return format(new Date(Math.round(nanos / 1_000_000)), 'dd/MM/yyyy HH:mm:ss.SSS');
  }

  fmtDurNs(nanos: number): string {
    return fmtMs(nanos / 1_000_000);
  }

  statusCls(status: string): string {
    return status === 'Error' ? 'error' : 'ok';
  }

  statusBadgeLabel(code: number | null, status: string): string {
    if (code) return code >= 400 ? `${code} ERROR` : `${code} OK`;
    return status === 'Error' ? 'Error' : status === 'Ok' ? 'OK' : status;
  }

  statusBadgeCls(code: number | null, status: string): string {
    if (status === 'Error' || (code != null && code >= 500)) return 'badge-error';
    if (code != null && code >= 400) return 'badge-warn';
    return 'badge-ok';
  }

  /** Stable per-service colour (shared hash palette — consistent with Logs / Stats). */
  svcColor(name: string): string {
    return chartServiceColor(name);
  }

  sparkline(data: number[]): string {
    if (!data?.length || data.length < 2) return '';
    const max = Math.max(...data, 1);
    const W = 80, H = 28;
    return data.map((v, i) => `${(i / (data.length - 1)) * W},${H - (v / max) * H}`).join(' ');
  }

  fmtStat(v: number, unit: 'count' | 'pct' | 'ms' | 'rps'): string {
    if (unit === 'ms')  return v < 1 ? '<1ms' : v >= 1000 ? `${(v / 1000).toFixed(2)}s` : `${Math.round(v)}ms`;
    if (unit === 'pct') return `${v.toFixed(2)}%`;
    if (unit === 'rps') {
      if (v >= 1)      return `${v.toFixed(1)} rps`;
      const tpm = v * 60;
      if (tpm >= 1)    return `${tpm.toFixed(1)}/min`;
      const tph = v * 3600;
      if (tph >= 1)    return `${Math.round(tph)}/h`;
      return '<1/h';
    }
    if (v >= 1_000_000) return `${(v / 1_000_000).toFixed(1)}M`;
    if (v >= 1_000)     return `${(v / 1_000).toFixed(1)}K`;
    return String(Math.round(v));
  }

  logLevel(log: EventDto): string {
    return log['@l'] ?? 'Information';
  }

  logMessage(log: EventDto): string {
    return log['@mt'] ?? '';
  }

  logTs(log: EventDto): string {
    // `@t` is the ISO string the server sent; the old `typeof` fork existed only because the
    // model claimed it might be a Date.
    const t = log['@t'];
    return t ? t.substring(11, 23) : '';
  }

  logLevelCls(log: EventDto): string {
    const l = this.logLevel(log).toLowerCase();
    if (l === 'error' || l === 'fatal') return 'lvl-error';
    if (l === 'warning' || l === 'warn') return 'lvl-warn';
    if (l === 'debug' || l === 'verbose') return 'lvl-debug';
    return 'lvl-info';
  }
}

/** One event on the bar of its span, or several too near each other to tell apart. */
interface EventMark { left: number; thrown: boolean; title: string; }

function isZeroId(id: string): boolean {
  return !id || /^0+$/.test(id);
}

/** datetime-local ("yyyy-MM-ddTHH:mm") → ISO-8601, or '' when empty/invalid. */
function localToIso(local: string): string {
  if (!local) return '';
  const d = new Date(local);
  return isNaN(d.getTime()) ? '' : d.toISOString();
}

/** A query goes in the address of its request, and no more than 8 KB of one are read: a longer value is only copied. */
const LONGEST_ASKED = 6_000;

/**
 * Not `1.10`, `007` or a whole number too long for the 53 bits a comparison of numbers has: as a number each of them is others too.
 * In quotes it is itself alone, a number being compared with a text by how it is written.
 */
function isNumberAsWritten(value: string): boolean {
  const number = Number(value);
  return /^-?\d+(\.\d+)?$/.test(value) && String(number) === value && Math.abs(number) <= Number.MAX_SAFE_INTEGER;
}

/** The place under an element, for what is opened there. */
function under(target: EventTarget | null): { x: number; y: number } {
  const rect = target instanceof Element ? target.getBoundingClientRect() : null;
  return { x: rect?.left ?? 0, y: rect?.bottom ?? 0 };
}

/** Recognises an ISO-8601-ish date string and returns its epoch ms, else null. */
function parseDateMs(v: string): number | null {
  if (!/^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}/.test(v)) return null;
  const ms = Date.parse(v);
  return isNaN(ms) ? null : ms;
}

function fmtMs(ms: number): string {
  if (ms < 0.001) return `${(ms * 1_000_000).toFixed(0)}ns`;
  if (ms < 1)     return `${(ms * 1_000).toFixed(0)}µs`;
  if (ms < 1_000) return `${ms.toFixed(2)}ms`;
  return `${(ms / 1_000).toFixed(3)}s`;
}

/** Nanoseconds cut down to the last digit {@link fmtMs} shows of them. */
function shownDown(nanos: number): number {
  const step = nanos < 1_000 ? 1 : nanos < 1_000_000 ? 1_000 : nanos < 1_000_000_000 ? 10_000 : 1_000_000;
  return Math.floor(nanos / step) * step;
}
