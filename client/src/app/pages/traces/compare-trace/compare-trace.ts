import {
  Component, signal, computed, inject,
  ChangeDetectionStrategy, ChangeDetectorRef,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import { Subscription } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { SpanDto, TraceGap, rootSpanOf } from '../../../core/models/span.model';

/** What the server reads as a trace ID, in either case. */
const TRACE_ID = /^[0-9a-f]{32}$/i;

interface AlignedRow {
  name:     string;
  aSpan:    SpanDto | null;
  bSpan:    SpanDto | null;
  diffMs:   number | null;  // b - a in ms
}

@Component({
  selector:        'app-compare-trace',
  standalone:      true,
  imports:         [FormsModule, LucideAngularModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  // The `data-label`s on the A / B / Δ cells are read by the phone stylesheet, where the table
  // header is gone and each row becomes "operation, then A / B / Δ, then the two bars".
  template: `
    <div class="cmp-root">

      <!-- Inputs -->
      <div class="cmp-inputs">
        <div class="cmp-input-group">
          <label class="cmp-label">Trace A</label>
          <input class="cmp-id-input" [(ngModel)]="traceAInput"
                 [class.bad]="notIds().includes('A')" [attr.aria-invalid]="notIds().includes('A') || null"
                 [attr.aria-describedby]="notIds().includes('A') ? 'cmp-not-id-A' : null"
                 (input)="retyped('A')"
                 placeholder="32-char hex trace ID"
                 spellcheck="false"
                 (keyup.enter)="compare()" />
        </div>
        <span class="cmp-vs">vs</span>
        <div class="cmp-input-group">
          <label class="cmp-label">Trace B</label>
          <input class="cmp-id-input" [(ngModel)]="traceBInput"
                 [class.bad]="notIds().includes('B')" [attr.aria-invalid]="notIds().includes('B') || null"
                 [attr.aria-describedby]="notIds().includes('B') ? 'cmp-not-id-B' : null"
                 (input)="retyped('B')"
                 placeholder="32-char hex trace ID"
                 spellcheck="false"
                 (keyup.enter)="compare()" />
        </div>
        <button class="cmp-btn" [disabled]="!canCompare()" (click)="compare()">
          <lucide-icon name="git-compare" [size]="13" [class.spin]="loading()" />
          Compare
        </button>
      </div>

      @if (error()) {
        <div class="cmp-error" role="alert">
          <lucide-icon name="alert-circle" [size]="12" />
          {{ error() }}
        </div>
      }
      @for (which of notIds(); track which) {
        <div class="cmp-error" role="alert" [id]="'cmp-not-id-' + which">
          <lucide-icon name="alert-circle" [size]="12" />
          <span>Trace {{ which }} is not a trace ID: it takes 32 characters, 0-9 and a-f</span>
        </div>
      }

      @if (loading() && !rows().length) {
        <div class="cmp-empty">
          <lucide-icon name="loader" [size]="18" class="spin" /> Loading…
        </div>
      } @else if (rows().length || gapA() || gapB()) {

        <!-- Summary banner. Of two traces with no span found too, when one may be in a file that was
             not read: it says so of that one, which "No spans found for either trace" does not. -->
        <div class="cmp-summary">
          <div class="cmp-sum-item">
            <span class="cmp-sum-label">Trace A total</span>
            <span class="cmp-sum-val" [class.none]="totalA() === null">{{ totalLabel(totalA()) }}</span>
            @if (gapA()) { <span class="cmp-sum-why gap">{{ whyLess(spansA()) }}</span> }
            @else if (totalA() === null) { <span class="cmp-sum-why">{{ whyNone(spansA()) }}</span> }
          </div>
          <div class="cmp-sum-item">
            <span class="cmp-sum-label">Trace B total</span>
            <span class="cmp-sum-val" [class.none]="totalB() === null">{{ totalLabel(totalB()) }}</span>
            @if (gapB()) { <span class="cmp-sum-why gap">{{ whyLess(spansB()) }}</span> }
            @else if (totalB() === null) { <span class="cmp-sum-why">{{ whyNone(spansB()) }}</span> }
          </div>
          <div class="cmp-sum-item">
            <span class="cmp-sum-label">Δ total</span>
            @let diff = totalDiff();
            <span class="cmp-sum-val" [class.none]="diff === null"
                  [class.faster]="diff !== null && diff < 0"
                  [class.slower]="diff !== null && diff > 0">
              {{ diff === null ? '—' : diffLabel(diff) }}
            </span>
          </div>
          <div class="cmp-sum-item">
            <span class="cmp-sum-label">A spans</span>
            <span class="cmp-sum-val" [class.none]="gapA() && !spansA().length">{{ countLabel(spansA(), gapA()) }}</span>
          </div>
          <div class="cmp-sum-item">
            <span class="cmp-sum-label">B spans</span>
            <span class="cmp-sum-val" [class.none]="gapB() && !spansB().length">{{ countLabel(spansB(), gapB()) }}</span>
          </div>
        </div>

        <!-- Table -->
        @if (rows().length) {
        <div class="cmp-table-wrap">
          <div class="cmp-head">
            <span class="cmp-col-name">Operation</span>
            <span class="cmp-col-a">Trace A</span>
            <span class="cmp-col-b">Trace B</span>
            <span class="cmp-col-diff">Δ (B−A)</span>
            <span class="cmp-col-bar">Visual diff</span>
          </div>
          <div class="cmp-body">
            @for (row of rows(); track row.name) {
              <div class="cmp-row" [class.only-a]="!row.bSpan" [class.only-b]="!row.aSpan">
                <div class="cmp-col-name">
                  <span class="cmp-dot"
                        [style.background]="row.aSpan ? svcColor(row.aSpan.serviceName)
                                           : row.bSpan ? svcColor(row.bSpan.serviceName) : '#94a3b8'"></span>
                  <div class="cmp-names">
                    <span class="cmp-op">{{ row.name }}</span>
                    @if (row.aSpan?.serviceName || row.bSpan?.serviceName) {
                      <span class="cmp-svc">
                        {{ row.aSpan?.serviceName || row.bSpan?.serviceName }}
                      </span>
                    }
                  </div>
                </div>

                <span class="cmp-col-a" data-label="A">
                  {{ row.aSpan ? fmtMs(row.aSpan.durationNanos / 1_000_000) : '—' }}
                  @if (!row.aSpan) { <span class="badge-missing">missing</span> }
                </span>

                <span class="cmp-col-b" data-label="B">
                  {{ row.bSpan ? fmtMs(row.bSpan.durationNanos / 1_000_000) : '—' }}
                  @if (!row.bSpan) { <span class="badge-missing">missing</span> }
                </span>

                <span class="cmp-col-diff" data-label="Δ"
                      [class.faster]="(row.diffMs ?? 0) < 0"
                      [class.slower]="(row.diffMs ?? 0) > 0">
                  {{ row.diffMs !== null ? diffLabel(row.diffMs) : '—' }}
                </span>

                <div class="cmp-col-bar">
                  @if (row.aSpan && row.bSpan) {
                    @let maxDur = Math.max(row.aSpan.durationNanos, row.bSpan.durationNanos, 1);
                    <div class="diff-bars">
                      <div class="diff-bar diff-bar--a"
                           [style.width.%]="(row.aSpan.durationNanos / maxDur) * 100"
                           title="A: {{ fmtMs(row.aSpan.durationNanos / 1_000_000) }}">
                      </div>
                      <div class="diff-bar diff-bar--b"
                           [style.width.%]="(row.bSpan.durationNanos / maxDur) * 100"
                           title="B: {{ fmtMs(row.bSpan.durationNanos / 1_000_000) }}">
                      </div>
                    </div>
                  }
                </div>
              </div>
            }
          </div>
        </div>
        }

      } @else if (!loading()) {
        <div class="cmp-empty">{{ compared() ? 'No spans found for either trace' : 'Enter two trace IDs above and click Compare' }}</div>
      }
    </div>
  `,
  // Inline styles cannot @use the shared breakpoints partial, so the phone query below spells
  // out the same value: 639px is bp.$bp-sm − 1.
  styles: [`
    :host { display: flex; flex-direction: column; flex: 1; min-height: 0; }

    .cmp-root {
      display: flex;
      flex-direction: column;
      flex: 1;
      min-height: 0;
      overflow: hidden;
    }

    .cmp-inputs {
      display: flex;
      align-items: flex-end;
      gap: 10px;
      padding: 8px 12px;
      border-bottom: 1px solid var(--border);
      flex-shrink: 0;
      flex-wrap: wrap;
    }

    .cmp-input-group {
      display: flex;
      flex-direction: column;
      gap: 3px;
      flex: 1;
      min-width: 240px;
      max-width: 420px;
    }

    .cmp-label {
      font-size: var(--fs-2xs);
      font-weight: var(--fw-semibold);
      text-transform: uppercase;
      letter-spacing: var(--ls-caps);
      color: var(--text-muted);
    }

    /* 28px, like the TraceQL box on the page above: a whole id is typed into each. */
    .cmp-id-input {
      height: 28px;
      padding: 0 10px;
      background: var(--bg-elevated);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      color: var(--text-primary);
      font-size: var(--fs-dense);
      font-family: var(--font-code); /* a trace ID */
      outline: none;
      box-sizing: border-box;

      &::placeholder { color: var(--text-muted); }
      &:focus { border-color: var(--info); }
      &.bad   { border-color: var(--error); }
    }

    .cmp-vs {
      font-size: var(--fs-sm);
      font-weight: var(--fw-semibold);
      color: var(--text-muted);
      padding-bottom: 6px;
      flex-shrink: 0;
    }

    .cmp-btn {
      display: flex;
      align-items: center;
      gap: 6px;
      height: 28px;
      padding: 0 14px;
      background: var(--accent);
      border: none;
      border-radius: var(--radius);
      color: #000;
      font-size: var(--fs-sm);
      font-weight: var(--fw-semibold);
      cursor: pointer;
      flex-shrink: 0;
      transition: opacity .15s;

      &:hover:not(:disabled) { opacity: .85; }
      &:disabled { opacity: .4; cursor: default; }
    }

    .cmp-error {
      display: flex;
      align-items: center;
      gap: 6px;
      padding: 6px 12px;
      font-size: var(--fs-sm);
      color: var(--error);
      flex-shrink: 0;

      lucide-icon { flex-shrink: 0; }
    }

    .cmp-summary {
      display: flex;
      gap: 0;
      border-bottom: 1px solid var(--border);
      flex-shrink: 0;
    }

    .cmp-sum-item {
      flex: 1;
      display: flex;
      flex-direction: column;
      gap: 1px;
      padding: 6px 12px;
      border-right: 1px solid var(--border);
      min-width: 0;

      &:last-child { border-right: none; }
    }

    .cmp-sum-label {
      font-size: var(--fs-2xs);
      font-weight: var(--fw-semibold);
      text-transform: uppercase;
      letter-spacing: var(--ls-caps);
      color: var(--text-muted);
      white-space: nowrap;
    }

    /* The summary numbers: --fs-lg (the canvas drew 15px; the scale's step is 14). */
    .cmp-sum-val {
      font-size: var(--fs-lg);
      font-weight: var(--fw-semibold);
      line-height: var(--lh-tight);
      color: var(--text-primary);
      font-family: var(--font-ui);
      white-space: nowrap;

      &.faster { color: var(--success); }
      &.slower { color: var(--error); }
      &.none   { color: var(--text-muted); }
    }

    .cmp-sum-why {
      font-size: var(--fs-2xs);
      color: var(--text-muted);
      white-space: nowrap;

      &.gap { color: var(--accent); }
    }

    .cmp-empty {
      flex: 1;
      display: flex;
      align-items: center;
      justify-content: center;
      gap: 8px;
      color: var(--text-muted);
      font-size: var(--fs-sm);
    }

    .cmp-table-wrap {
      flex: 1;
      display: flex;
      flex-direction: column;
      min-height: 0;
      overflow: hidden;
    }

    .cmp-head {
      display: grid;
      grid-template-columns: minmax(0, 1fr) 80px 80px 90px minmax(0, 1fr);
      gap: 0;
      background: var(--bg-elevated);
      border-bottom: 1px solid var(--border);
      font-size: var(--fs-2xs);
      font-weight: var(--fw-semibold);
      text-transform: uppercase;
      letter-spacing: var(--ls-caps);
      color: var(--text-muted);
      padding: 4px 12px;
      flex-shrink: 0;
    }

    .cmp-body {
      flex: 1;
      overflow-y: auto;
    }

    .cmp-row {
      display: grid;
      grid-template-columns: minmax(0, 1fr) 80px 80px 90px minmax(0, 1fr);
      align-items: center;
      padding: 5px 12px;
      border-bottom: 1px solid var(--border);
      gap: 0;

      &:last-child { border-bottom: none; }
      &:hover { background: var(--bg-elevated); }
      &.only-a { background: color-mix(in srgb, var(--info) 4%, transparent); }
      &.only-b { background: color-mix(in srgb, var(--accent) 4%, transparent); }
    }

    .cmp-col-name {
      display: flex;
      align-items: center;
      gap: 7px;
      overflow: hidden;
      min-width: 0;
    }

    .cmp-dot {
      width: 7px;
      height: 7px;
      border-radius: 50%;
      flex-shrink: 0;
    }

    .cmp-names {
      display: flex;
      flex-direction: column;
      gap: 0;
      overflow: hidden;
      min-width: 0;
    }

    .cmp-op {
      font-size: var(--fs-sm);
      line-height: var(--lh-tight);
      color: var(--text-primary);
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }

    .cmp-svc {
      font-size: var(--fs-2xs);
      line-height: var(--lh-tight);
      color: var(--text-muted);
      white-space: nowrap;
    }

    .cmp-col-a, .cmp-col-b {
      font-size: var(--fs-sm);
      color: var(--text-secondary);
      text-align: right;
      padding-right: 12px;
      white-space: nowrap;
    }

    .cmp-col-diff {
      font-size: var(--fs-sm);
      font-weight: var(--fw-semibold);
      text-align: right;
      padding-right: 12px;
      white-space: nowrap;

      &.faster { color: var(--success); }
      &.slower { color: var(--error); }
    }

    .cmp-col-bar { padding: 0 4px; min-width: 0; }

    .diff-bars {
      display: flex;
      flex-direction: column;
      gap: 3px;
    }

    .diff-bar {
      height: 7px;
      border-radius: 2px;
      min-width: 2px;
      transition: width .2s;
    }
    .diff-bar--a { background: var(--info); opacity: .7; }
    .diff-bar--b { background: var(--accent); opacity: .7; }

    .badge-missing {
      font-size: var(--fs-3xs);
      font-weight: var(--fw-semibold);
      padding: 1px 4px;
      border-radius: 3px;
      background: color-mix(in srgb, var(--text-muted) 15%, transparent);
      color: var(--text-muted);
      margin-left: 4px;
      font-style: normal;
    }


    @keyframes spin { to { transform: rotate(360deg); } }
    .spin { animation: spin 1s linear infinite; }

    /* Phone: the two ids stacked, the summary in two rows, and each table row as a card —
       operation, then A / B / Δ captioned from their data-labels, then the two bars. */
    @media (max-width: 639px) {
      .cmp-inputs { flex-direction: column; align-items: stretch; }
      .cmp-input-group { min-width: 0; max-width: none; }
      .cmp-vs { display: none; }
      .cmp-id-input { height: 36px; }
      .cmp-btn { height: 40px; justify-content: center; }

      .cmp-summary { flex-wrap: wrap; }
      .cmp-sum-item { flex: 1 1 33%; border-bottom: 1px solid var(--border); }
      /* On the narrowest phones the words of two totals would run into one another: they wrap, and may
         use most of the padding on their right first, so that a common phone still has them in one line. */
      .cmp-sum-why { white-space: normal; margin-right: -10px; }

      .cmp-head { display: none; }

      .cmp-row {
        grid-template-columns: repeat(3, minmax(0, 1fr));
        grid-template-areas:
          "name name name"
          "a    b    diff"
          "bar  bar  bar";
        gap: 6px 8px;
        padding: 10px 12px;
      }

      .cmp-col-name { grid-area: name; }
      .cmp-col-a    { grid-area: a; }
      .cmp-col-b    { grid-area: b; }
      .cmp-col-diff { grid-area: diff; }
      .cmp-col-bar  { grid-area: bar; padding: 0; }

      .cmp-col-a, .cmp-col-b, .cmp-col-diff {
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        text-align: left;
        padding: 0;
        font-size: var(--fs-md);

        &::before {
          content: attr(data-label);
          font-size: var(--fs-3xs);
          font-weight: var(--fw-semibold);
          letter-spacing: var(--ls-caps);
          text-transform: uppercase;
          color: var(--text-muted);
        }
      }

      .badge-missing { margin-left: 0; }
    }
  `],
})
export class CompareTraceComponent {
  private api = inject(ApiService);
  private cdr = inject(ChangeDetectorRef);

  protected readonly Math = Math;

  traceAInput = '';
  traceBInput = '';

  loading = signal(false);
  error   = signal('');
  /** The fields whose text is no trace ID. Each is red until it is typed in again. */
  notIds  = signal<('A' | 'B')[]>([]);
  /** The spans are the answer for the two IDs asked about, so none of them is an answer too. */
  compared = signal(false);
  private sub: Subscription | null = null;
  spansA  = signal<SpanDto[]>([]);
  spansB  = signal<SpanDto[]>([]);
  /** Why either trace may have spans that are not here; null — it was read whole. */
  gapA    = signal<TraceGap | null>(null);
  gapB    = signal<TraceGap | null>(null);

  canCompare(): boolean {
    return this.traceAInput.trim().length > 0 && this.traceBInput.trim().length > 0;
  }

  totalA = computed(() => this.rootDurMs(this.spansA()));
  totalB = computed(() => this.rootDurMs(this.spansB()));
  totalDiff = computed(() => {
    const a = this.totalA(), b = this.totalB();
    return a === null || b === null ? null : b - a;
  });

  rows = computed<AlignedRow[]>(() => {
    const a = this.spansA();
    const b = this.spansB();
    if (!a.length && !b.length) return [];

    // Group by operation name within each trace (take first occurrence)
    const aMap = new Map<string, SpanDto>();
    for (const s of a) if (!aMap.has(s.name)) aMap.set(s.name, s);
    const bMap = new Map<string, SpanDto>();
    for (const s of b) if (!bMap.has(s.name)) bMap.set(s.name, s);

    const names = new Set([...aMap.keys(), ...bMap.keys()]);
    const result: AlignedRow[] = [];

    for (const name of names) {
      const aSpan = aMap.get(name) ?? null;
      const bSpan = bMap.get(name) ?? null;
      const diffMs = (aSpan && bSpan)
        ? (bSpan.durationNanos - aSpan.durationNanos) / 1_000_000
        : null;
      result.push({ name, aSpan, bSpan, diffMs });
    }

    // Sort: shared rows first by abs diff desc, then only-in-A, then only-in-B
    return result.sort((x, y) => {
      const xBoth = x.aSpan && x.bSpan ? 1 : 0;
      const yBoth = y.aSpan && y.bSpan ? 1 : 0;
      if (xBoth !== yBoth) return yBoth - xBoth;
      return Math.abs(y.diffMs ?? 0) - Math.abs(x.diffMs ?? 0);
    });
  });

  compare() {
    const a = this.traceAInput.trim();
    const b = this.traceBInput.trim();
    if (!a || !b) return;
    this.sub?.unsubscribe();
    this.loading.set(false);
    this.compared.set(false);
    this.error.set('');
    this.spansA.set([]);
    this.spansB.set([]);
    this.gapA.set(null);
    this.gapB.set(null);
    this.notIds.set((['A', 'B'] as const).filter(which => !TRACE_ID.test(which === 'A' ? a : b)));
    if (this.notIds().length) return;
    this.loading.set(true);
    this.sub = this.api.compareTraces(a, b).subscribe({
      next: result => {
        this.compared.set(true);
        this.spansA.set(result.traceA);
        this.spansB.set(result.traceB);
        this.gapA.set(result.gapA);
        this.gapB.set(result.gapB);
        this.loading.set(false);
        this.cdr.markForCheck();
      },
      error: err => {
        this.error.set(err?.error?.message ?? err?.message ?? 'Compare failed');
        this.loading.set(false);
        this.cdr.markForCheck();
      },
    });
  }

  retyped(which: 'A' | 'B') {
    this.notIds.update(list => list.filter(w => w !== which));
  }

  /** Why a trace has no total: there is nothing of it, or its spans came without the root. */
  whyNone(spans: SpanDto[]): string {
    return spans.length ? 'no root span' : 'no spans found';
  }

  /** What is said of a trace that was not read whole, in place of the reason above: that may be the reason. */
  whyLess(spans: SpanDto[]): string {
    return spans.length ? 'spans may be missing' : 'not found, not all read';
  }

  /** How many spans a trace has: the least, when some may be missing, and no number when none was found then. */
  countLabel(spans: SpanDto[], gap: TraceGap | null): string {
    return !gap ? String(spans.length) : spans.length ? `≥ ${spans.length}` : '—';
  }

  diffLabel(ms: number): string {
    if (Math.abs(ms) < 0.01) return '±0';
    const sign = ms > 0 ? '+' : '−';
    return sign + this.fmtMs(Math.abs(ms));
  }

  fmtMs(ms: number): string {
    if (ms < 0.001) return `${(ms * 1_000_000).toFixed(0)}ns`;
    if (ms < 1)     return `${(ms * 1_000).toFixed(0)}µs`;
    if (ms < 1_000) return `${ms.toFixed(2)}ms`;
    return `${(ms / 1_000).toFixed(3)}s`;
  }

  totalLabel(ms: number | null): string {
    return ms === null ? '—' : this.fmtMs(ms);
  }

  /** A trace's duration is its root span's, and null when its spans came without one or did not come at
   *  all: it was the first span's, whichever that was, or 0, and the Δ was taken from it (#210). */
  private rootDurMs(spans: SpanDto[]): number | null {
    const root = rootSpanOf(spans);
    return root ? root.durationNanos / 1_000_000 : null;
  }

  private readonly PALETTE = [
    '#38bdf8','#f59e0b','#22c55e','#a78bfa',
    '#f97316','#ec4899','#06b6d4','#84cc16',
  ];

  svcColor(name: string): string {
    let h = 0;
    for (const c of name) h = (h * 31 + c.charCodeAt(0)) & 0x7fff_ffff;
    return this.PALETTE[h % this.PALETTE.length];
  }
}
