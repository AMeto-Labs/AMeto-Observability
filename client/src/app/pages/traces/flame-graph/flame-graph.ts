import {
  Component, input, output, signal, computed, inject, OnChanges, OnDestroy, SimpleChanges,
  ChangeDetectionStrategy, ChangeDetectorRef,
} from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';
import { Subscription } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { TRACE_GAP_HEADER, TraceGap, traceGapOf } from '../../../core/models/span.model';
import { chartServiceColor } from '../../../shared/utils/service-color';

export interface FlamegraphNode {
  spanId:    string;
  name:      string;
  service:   string;
  kind:      string;
  status:    string;
  totalMs:   number;
  selfMs:    number;
  children:  FlamegraphNode[];
  /**
   * The server stopped writing this node's subtree (#99): it sits on the deepest level sent
   * (4 096) or the node budget ran out. `children` holds what was written — often nothing — while
   * `totalMs` / `selfMs` still count every descendant. Absent on every other node.
   */
  truncated?: boolean;
  /**
   * The top of a trace whose root span was not received: no span at all, its name and service empty,
   * over the spans whose parents are missing. Its `totalMs` is what the spans cover.
   */
  noRoot?: boolean;
  /** A span whose parent was not received. It stands under the top, which did not call it. */
  orphan?: boolean;
  // layout (computed)
  _x?:      number; // 0–1 fraction
  _w?:      number; // width fraction
  _depth?:  number;
}

/**
 * What the widths under `n` are fractions of: its own time. The empty top's is cut down to the
 * microsecond, where a span's is rounded, so one that covers the whole trace can be longer than it: its
 * longest child is the measure then. And so it is under any node that lasted 0 — a span that took less
 * than the server writes, with a child that outlived it or a span whose parent was not received.
 */
export function wholeMs(n: FlamegraphNode): number {
  let whole = n.totalMs;
  if (n.noRoot || !whole) for (const c of n.children) whole = Math.max(whole, c.totalMs);
  return whole;
}

/**
 * Lays the tree out left to right — every node's `_depth`, and `_x` / `_w` as fractions of the
 * root's width — and returns the nodes in pre-order (a node, then each child's subtree in order),
 * the order the bars are drawn in.
 *
 * ITERATIVE, over an explicit stack: the server sends up to 4 096 levels (#99), and the recursive
 * walk this replaces spent one engine stack frame per level — V8 holds that many, other engines
 * were never checked. A node's children are placed when the node is taken off the stack, with the
 * recursive walk's arithmetic in its order (`cw = w * (child / parent)`, `cx += cw`), and pushed
 * last-first so the first child comes off next: the layout is the recursive one to the bit, which
 * `flame-graph.spec.ts` checks against a copy of it.
 */
export function layoutFlamegraph(root: FlamegraphNode): FlamegraphNode[] {
  const out: FlamegraphNode[] = [];
  root._depth = 0;
  root._x = 0;
  root._w = 1;
  const stack: FlamegraphNode[] = [root];
  while (stack.length) {
    const n = stack.pop()!;
    out.push(n);
    const kids = n.children;
    const whole = wholeMs(n);
    let cx = n._x!;
    for (const c of kids) {
      // Under a node that lasted nothing, spans that lasted nothing share the width.
      const cw = n._w! * (whole ? c.totalMs / whole : 1 / kids.length);
      c._depth = n._depth! + 1;
      c._x = cx;
      c._w = cw;
      cx += cw;
    }
    for (let i = kids.length - 1; i >= 0; i--) stack.push(kids[i]);
  }
  return out;
}

/**
 * `node` and every node below it — the tree's own objects, walked iteratively, for the reason
 * above. Not their span ids: an id is not a node's identity here. The empty id repeats (the
 * server dedupes only non-empty ids), so a subtree gathered by id also took in every id-less span
 * elsewhere in the trace (#118 ultrareview).
 */
export function subtreeNodes(node: FlamegraphNode): Set<FlamegraphNode> {
  const nodes = new Set<FlamegraphNode>();
  const stack: FlamegraphNode[] = [node];
  while (stack.length) {
    const n = stack.pop()!;
    nodes.add(n);
    for (const c of n.children) stack.push(c);
  }
  return nodes;
}

/** What a cut node's title and tooltip say. */
export const CUT_NOTE = 'cut here — its deeper spans are not drawn';

@Component({
  selector:        'app-flame-graph',
  standalone:      true,
  imports:         [LucideAngularModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="fg-root">
      @if (loading()) {
        <div class="fg-empty">
          <svg class="fg-spin" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
            <path d="M12 2v4M12 18v4M4.93 4.93l2.83 2.83M16.24 16.24l2.83 2.83M2 12h4M18 12h4M4.93 19.07l2.83-2.83M16.24 7.76l2.83-2.83"/>
          </svg>
          Loading flamegraph…
        </div>
      } @else if (error()) {
        <div class="fg-empty fg-err">{{ error() }}</div>
      } @else if (!flatNodes().length) {
        <div class="fg-empty">No data</div>
      } @else {

        <div class="fg-toolbar">
          <span class="fg-stat">{{ spanCount() }} spans · {{ rootLabel() }}</span>
          @if (cutCount()) {
            <!-- A cut subtree still counts in its node's width, so the picture LOOKS whole: the
                 note is what says spans are missing (the partial-result convention). -->
            <span class="fg-cut-note" title="The trace is deeper than the flame graph is sent; the marked bars' subtrees are not drawn">
              <lucide-icon name="triangle-alert" [size]="12" />
              {{ cutCount() }} {{ cutCount() === 1 ? 'branch' : 'branches' }} cut — deeper spans not drawn
            </span>
          }
          @if (focused()) {
            <button class="fg-btn" (click)="resetFocus()">
              ↩ Reset zoom
            </button>
          }
          <!-- The zoom as buttons, for a screen with no hover and no wheel: + zooms into the
               pressed bar, − steps back out one level. Shown on phones and on coarse pointers
               (the stylesheet decides); a mouse zooms by clicking the bar, as it always did. -->
          <span class="fg-zoom">
            <button class="fg-zoom-btn" (click)="zoomOut()" [disabled]="!focused()" title="Zoom out one level">−</button>
            <button class="fg-zoom-btn" (click)="zoomIn()" [disabled]="!canZoomIn()" title="Zoom into the selected bar">+</button>
          </span>
          @if (shown(); as node) {
            <!-- On a desktop the hovered bar's row, on a touch screen the pressed bar's: the
                 same strip either way. -->
            <div class="fg-tooltip">
              <strong>{{ nameOf(node) }}</strong>
              @if (node.noRoot) {
                <span class="fg-tt-dur">{{ rootLabel() }}</span>
              } @else {
                <span class="fg-tt-svc">{{ node.service }}</span>
                <span class="fg-tt-dur">{{ fmtMs(node.totalMs) }} total · {{ fmtMs(node.selfMs) }} self</span>
                @if (rootMs() > 0) { <span class="fg-tt-pct">{{ pct(node.totalMs) }}%</span> }
              }
              @if (node.truncated) {
                <span class="fg-tt-cut">{{ CUT_NOTE }}</span>
              }
            </div>
          }
        </div>

        <!-- The plane is what the bars are positioned in. It is as tall as the rows in view and,
             on a phone, wider than the screen (min-width in the stylesheet), so the canvas
             scrolls sideways across a wide trace instead of squeezing every bar to a sliver. -->
        <div class="fg-canvas" #canvas>
          <div class="fg-plane" [style.height.px]="planeHeight()">
            @for (node of visibleNodes(); track node) {
              <div class="fg-bar"
                   [title]="barTitle(node)"
                   [style.left.%]="barLeft(node)"
                   [style.width.%]="barWidth(node)"
                   [style.top.px]="barTop(node)"
                   [style.height.px]="ROW_H - 2"
                   [style.background]="barColor(node)"
                   [class.fg-bar--error]="node.status === 'Error'"
                   [class.fg-bar--cut]="node.truncated"
                   [class.fg-bar--none]="node.noRoot"
                   [class.fg-bar--orphan]="node.orphan"
                   [class.fg-bar--focused]="focused() === node"
                   [class.fg-bar--pressed]="pressed() === node"
                   (mouseenter)="hovered.set(node)"
                   (mouseleave)="hovered.set(null)"
                   (click)="onBarClick(node)">
                @if (barWidth(node) > 4) {
                  <span class="fg-label">{{ nameOf(node) }}</span>
                }
              </div>
            }
          </div>
        </div>

        <div class="fg-legend">
          <span class="fg-legend-item">
            <span class="fg-legend-dot" style="background:var(--info)"></span> Normal
          </span>
          <span class="fg-legend-item">
            <span class="fg-legend-dot" style="background:var(--error)"></span> Error
          </span>
          @if (orphansShown()) {
            <span class="fg-legend-item">
              <span class="fg-legend-dot fg-legend-orphan" style="background:var(--info)"></span> Parent not received
            </span>
          }
          @if (cutCount()) {
            <span class="fg-legend-item">
              <span class="fg-legend-dot fg-legend-cut" style="background:var(--info)"></span> Cut — deeper spans not drawn
            </span>
          }
          <span class="fg-legend-item fg-legend-hint">{{ hint }}</span>
        </div>

      }
    </div>
  `,
  // Inline styles cannot @use the shared breakpoints partial, so the phone and touch queries
  // below spell out the same values: 639px is bp.$bp-sm − 1, (pointer: coarse) is bp.coarse-pointer.
  styles: [`
    :host { display: flex; flex-direction: column; flex: 1; min-height: 0; }

    .fg-root {
      display: flex;
      flex-direction: column;
      flex: 1;
      min-height: 0;
      overflow: hidden;
    }

    .fg-empty {
      flex: 1;
      display: flex;
      align-items: center;
      justify-content: center;
      gap: 8px;
      color: var(--text-muted);
      font-size: var(--fs-sm);
    }
    .fg-err  { color: var(--error); }
    .fg-spin { width: 18px; height: 18px; animation: fgspin 1s linear infinite; }
    @keyframes fgspin { to { transform: rotate(360deg); } }

    .fg-toolbar {
      display: flex;
      align-items: center;
      gap: 10px;
      padding: 4px 10px;
      border-bottom: 1px solid var(--border);
      flex-shrink: 0;
      min-height: 32px;
    }

    .fg-stat { font-size: var(--fs-sm); color: var(--text-muted); white-space: nowrap; }

    .fg-btn {
      height: var(--ctl-h-sm);
      background: none;
      border: 1px solid var(--border);
      border-radius: 5px;
      color: var(--text-secondary);
      font-size: var(--fs-sm);
      padding: 0 8px;
      cursor: pointer;
      white-space: nowrap;
      transition: border-color .15s, color .15s;
      &:hover { border-color: var(--accent); color: var(--accent); }
    }

    .fg-zoom { display: none; gap: 4px; }
    .fg-zoom-btn {
      width: 32px;
      height: 32px;
      background: var(--bg-elevated);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      color: var(--text-primary);
      font-size: var(--fs-lg);
      line-height: 1;
      cursor: pointer;
      &:disabled { opacity: .4; cursor: default; }
    }

    .fg-tooltip {
      margin-left: auto;
      display: flex;
      align-items: center;
      gap: 8px;
      min-width: 0;
      font-size: var(--fs-sm);
      strong { color: var(--text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    }
    .fg-tt-svc  { color: var(--text-muted); }
    .fg-tt-dur  { color: var(--info); font-family: var(--font-ui); white-space: nowrap; }
    .fg-tt-pct  { color: var(--accent); font-weight: var(--fw-semibold); }
    .fg-tt-cut  { color: var(--warning); }

    .fg-cut-note {
      display: flex;
      align-items: center;
      gap: 5px;
      font-size: var(--fs-sm);
      color: var(--warning);
      background: var(--warning-soft);
      border-radius: 5px;
      padding: 2px 8px;
    }

    .fg-canvas {
      flex: 1;
      position: relative;
      overflow: auto;
      padding-bottom: 8px;
    }

    .fg-plane {
      position: relative;
      width: 100%;
    }

    .fg-bar {
      position: absolute;
      border-radius: 2px;
      cursor: pointer;
      overflow: hidden;
      transition: filter .1s, outline .1s;
      box-sizing: border-box;

      &:hover { filter: brightness(1.25); outline: 1px solid #fff4; }
    }
    .fg-bar.fg-bar--error   { outline: 1px solid var(--error); }
    .fg-bar.fg-bar--focused { outline: 2px solid var(--accent); filter: brightness(1.2); }
    .fg-bar.fg-bar--pressed { outline: 2px solid var(--text-primary); }
    /* A cut subtree: the bar keeps its width (the server's totalMs counts what was not sent) and
       its right edge says "continues, not drawn" — a box-shadow, so it survives the inline
       background and composes with the error and focus outlines. */
    .fg-bar.fg-bar--cut     { box-shadow: inset -4px 0 0 var(--warning); }
    /* Dashed: what was not received. The top in place of the root, and a span with its parent missing. */
    .fg-bar.fg-bar--none    { border: 1px dashed var(--text-muted); }
    .fg-bar.fg-bar--orphan  { border: 1px dashed var(--text-primary); }

    .fg-label {
      display: block;
      font-size: var(--fs-2xs);
      color: var(--text-on-accent);
      padding: 0 4px;
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
      line-height: 1;
      margin-top: 4px;
      pointer-events: none;
      font-weight: var(--fw-semibold);
    }
    .fg-bar--none .fg-label, .fg-bar--orphan .fg-label { margin-top: 3px; }   /* inside the border */
    .fg-bar--none .fg-label { color: var(--text-secondary); }

    .fg-legend {
      display: flex;
      align-items: center;
      gap: 12px;
      padding: 4px 10px;
      border-top: 1px solid var(--border);
      flex-shrink: 0;
      flex-wrap: wrap;
    }
    .fg-legend-item   { display: flex; align-items: center; gap: 5px; font-size: var(--fs-xs); color: var(--text-muted); }
    .fg-legend-dot    { width: 10px; height: 10px; border-radius: 2px; flex-shrink: 0; }
    .fg-legend-hint   { margin-left: auto; font-style: italic; }
    .fg-legend-cut    { box-shadow: inset -3px 0 0 var(--warning); }
    .fg-legend-orphan { box-sizing: border-box; border: 1px dashed var(--text-primary); }

    /* Touch: the zoom needs buttons, since a tap selects. */
    @media (pointer: coarse) {
      .fg-zoom { display: flex; }
    }

    /* Phone: the plane is wider than the screen and scrolls sideways; the pressed bar's row
       wraps under the toolbar instead of competing with it for one line. */
    @media (max-width: 639px) {
      .fg-toolbar { flex-wrap: wrap; row-gap: 4px; padding: 6px 8px; }
      .fg-zoom { display: flex; margin-left: auto; }
      .fg-tooltip { flex-basis: 100%; margin-left: 0; order: 10; flex-wrap: wrap; row-gap: 2px; }
      .fg-plane { min-width: 720px; }
      .fg-legend-hint { margin-left: 0; flex-basis: 100%; }
    }
  `],
})
export class FlamegraphComponent implements OnChanges, OnDestroy {
  readonly traceId = input<string | null>(null);
  /** Counts the reads of the trace's spans after the first: one more, and the graph is read again. */
  readonly reads = input(0);
  /** What the trace's spans cover, as its card says it: one figure, read and cut down in one place. */
  readonly extent = input('');

  private api = inject(ApiService);
  /** Why the graph may lack spans; null — it was read whole. It is read apart from the card's spans, and may lack what they do not. */
  readonly gap = output<TraceGap | null>();

  private cdr = inject(ChangeDetectorRef);
  private sub: Subscription | null = null;

  /** One row of bars, in px. The bar itself is ROW_H − 2 (the template), leaving the seam. */
  readonly ROW_H = 20;

  /**
   * A touch screen: a tap on a bar SELECTS it (shows its row, arms the + button) instead of
   * zooming, because a tap is also the only way to read a bar and zooming on every read is
   * unusable. Decided once, at construction — a pointer does not change kind mid-session, and
   * jsdom (no matchMedia) counts as a mouse.
   */
  private readonly coarse =
    typeof window !== 'undefined' && typeof window.matchMedia === 'function'
    && window.matchMedia('(pointer: coarse)').matches;

  readonly hint = this.coarse
    ? 'Tap a bar for details · zoom with + / −'
    : 'Click to zoom · Click again to reset';

  loading = signal(false);
  error   = signal('');
  root    = signal<FlamegraphNode | null>(null);
  focused = signal<FlamegraphNode | null>(null);
  hovered = signal<FlamegraphNode | null>(null);
  /** The bar last tapped on a touch screen — what the row describes and what + zooms into. */
  pressed = signal<FlamegraphNode | null>(null);

  /** The bar the toolbar row describes: the pressed one when there is one, else the hovered. */
  shown = computed(() => this.pressed() ?? this.hovered());

  rootMs = computed(() => { const r = this.root(); return r ? wholeMs(r) : 1; });

  /** How long the trace lasted: its root's time, or without one the least it can have been. */
  rootLabel = computed(() => {
    const r = this.root();
    if (!r?.noRoot) return this.fmtMs(r?.totalMs ?? 1);
    return '≥ ' + (this.extent() || this.fmtMs(r.totalMs));
  });

  /** The spans drawn. The empty top is none. */
  spanCount = computed(() => this.flatNodes().length - (this.root()?.noRoot ? 1 : 0));

  readonly CUT_NOTE = CUT_NOTE;

  flatNodes = computed(() => {
    const r = this.root();
    return r ? layoutFlamegraph(r) : [];
  });

  /** Each node's parent, for stepping the zoom back out one level. */
  private readonly parentOf = computed(() => {
    const map = new Map<FlamegraphNode, FlamegraphNode>();
    for (const n of this.flatNodes()) for (const c of n.children) map.set(c, n);
    return map;
  });

  /**
   * Cut nodes in VIEW (see {@link FlamegraphNode.truncated}) — over the bars drawn, not the whole
   * tree, so a zoom into a subtree with no cut node says nothing is missing from it (#106 review).
   */
  cutCount = computed(() => {
    let n = 0;
    for (const node of this.visibleNodes()) if (node.truncated) n++;
    return n;
  });

  /**
   * The bars to draw: every node, or with one focused, its subtree — the tree's OWN nodes either
   * way, placed in the zoom by {@link barLeft}, {@link barWidth} and {@link barTop}. It used to
   * return re-scaled copies, and a bar clicked inside a zoomed view handed {@link focusNode} its
   * copy, whose `_x` / `_w` / `_depth` were already relative to that zoom: applied to the full
   * layout, they put the next zoom's bars at the wrong offset or off the canvas (#94). A bar now
   * IS its node, so a click can only focus a node of the tree — and the node, not its span id, is
   * what the focus, the subtree, the focused bar's class and the `@for` track all go by.
   */
  visibleNodes = computed(() => {
    const all = this.flatNodes();
    const f   = this.focused();
    if (!f) return all;
    const inside = subtreeNodes(f);
    return all.filter(n => inside.has(n));
  });

  /** In view, like {@link cutCount}: the legend names the mark where one is to be seen. */
  orphansShown = computed(() => this.visibleNodes().some(n => n.orphan));

  /**
   * The stretch of the full layout the canvas shows: the focused node's — so it fills the width
   * and sits on the top row — or, unzoomed, all of it.
   */
  private readonly zoom = computed(() => {
    const f = this.focused();
    return { x: f?._x ?? 0, w: f?._w ?? 1, depth: f?._depth ?? 0 };
  });

  /**
   * The plane's height: one row per level in view. Explicit, because the bars are absolutely
   * positioned and would otherwise give the plane no height of its own — the canvas used to get
   * its scroll extent from the bars' overflow, which a plane with a min-width cannot rely on.
   */
  planeHeight = computed(() => {
    let maxDepth = 0;
    for (const n of this.visibleNodes()) if ((n._depth ?? 0) > maxDepth) maxDepth = n._depth!;
    return (maxDepth - this.zoom().depth + 1) * this.ROW_H;
  });

  ngOnChanges(ch: SimpleChanges) {
    if (ch['traceId'] || ch['reads']) {
      this.sub?.unsubscribe();   // of the trace before, it may be: its graph would stand under this one
      this.loading.set(false);
      this.root.set(null);
      this.focused.set(null);
      this.hovered.set(null);
      this.pressed.set(null);
      const id = this.traceId();
      if (id) this.load(id);
    }
  }

  ngOnDestroy(): void { this.sub?.unsubscribe(); }

  private load(traceId: string) {
    this.loading.set(true);
    this.error.set('');
    this.sub = this.api.getFlamegraph(traceId).subscribe({
      next: ({ root, gap }) => {
        this.root.set(root);
        this.gap.emit(gap);
        this.loading.set(false);
        this.cdr.markForCheck();
      },
      error: err => {
        this.error.set(err?.error?.message ?? 'Failed to load flamegraph');
        this.gap.emit(traceGapOf(err?.headers?.get(TRACE_GAP_HEADER)));
        this.loading.set(false);
        this.cdr.markForCheck();
      },
    });
  }

  /** A mouse click zooms; a tap selects (see {@link coarse}). */
  onBarClick(node: FlamegraphNode) {
    if (this.coarse) this.pressed.set(this.pressed() === node ? null : node);
    else this.focusNode(node);
  }

  /**
   * Zooms into `node`, or back out when it is the focused one. A node of no width — a span the
   * server rounded to 0 ms, drawn as the minimum sliver — cannot be stretched to the canvas: it
   * divided the zoom by zero, and every bar in view got a NaN place, which the browser ignores, so
   * the bars kept their pre-zoom places on the shifted rows (#118 review N1). Such a click leaves
   * the view as it is.
   */
  focusNode(node: FlamegraphNode) {
    if (this.focused() === node) {
      this.focused.set(null);
    } else if (node._w! > 0) {
      this.focused.set(node);
    }
  }

  resetFocus() { this.focused.set(null); }

  /** The + button has something to do: a pressed bar that is not already the zoom. */
  canZoomIn(): boolean {
    const p = this.pressed();
    return !!p && p !== this.focused() && p._w! > 0;
  }

  /** + : zoom into the pressed bar. */
  zoomIn() {
    const p = this.pressed();
    if (p && this.canZoomIn()) this.focused.set(p);
  }

  /** − : one level back out — the focused node's parent, or the whole tree from a top-level zoom. */
  zoomOut() {
    const f = this.focused();
    if (!f) return;
    this.focused.set(this.parentOf().get(f) ?? null);
  }

  // ── Bar geometry: a node's place in the full layout, seen through the zoom ──

  barLeft(n: FlamegraphNode): number {
    const z = this.zoom();
    return ((n._x ?? 0) - z.x) / z.w * 100;
  }

  barWidth(n: FlamegraphNode): number {
    return Math.max(0.05, (n._w ?? 0) / this.zoom().w * 100);
  }

  barTop(n: FlamegraphNode): number {
    return ((n._depth ?? 0) - this.zoom().depth) * this.ROW_H;
  }

  nameOf(n: FlamegraphNode): string {
    return n.noRoot ? 'No root span' : n.name;
  }

  barTitle(n: FlamegraphNode): string {
    const t = this.nameOf(n) + ' · ' + (n.noRoot ? this.rootLabel() : this.fmtMs(n.totalMs));
    return n.truncated ? t + ' · ' + CUT_NOTE : t;
  }

  // ── Colors ────────────────────────────────────────────────────────────────

  barColor(n: FlamegraphNode): string {
    if (n.noRoot) return 'var(--bg-elevated)';
    if (n.status === 'Error') return 'var(--error)';
    return chartServiceColor(n.service);
  }

  // ── Helpers ───────────────────────────────────────────────────────────────

  pct(ms: number): string {
    return ((ms / this.rootMs()) * 100).toFixed(1);
  }

  fmtMs(ms: number): string {
    if (ms < 0.001) return `${(ms * 1_000_000).toFixed(0)}ns`;
    if (ms < 1)     return `${(ms * 1_000).toFixed(0)}µs`;
    if (ms < 1_000) return `${ms.toFixed(2)}ms`;
    return `${(ms / 1_000).toFixed(3)}s`;
  }
}
