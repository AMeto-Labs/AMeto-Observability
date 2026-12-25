import {
  ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, signal, untracked, viewChild,
} from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

import { ViewportService } from '../../../../core/services/viewport.service';
import { fmtPoint, fmtSpan } from '../../../../shared/utils/time-range';
import { EventsStore } from '../../store/events.store';
import {
  VolumeChart, volumeChart, volumeAxis, phoneMerge, axisPct,
  fmtBar, fmtBarSpan, fmtFull, fmtSelection, fmtShort,
  LEVEL_KEY_SHORT, VOLUME_LIVE_WINDOW_MS,
} from '../../store/events-volume.util';

/** What the strip draws where the bars go. */
type StripView = 'bars' | 'waiting' | 'empty' | 'failed';

const events = (n: number) => `${fmtFull(n)} ${n === 1 ? 'event' : 'events'}`;
const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

/**
 * The count of what the query matches, over time, above the log list (design canvas, page
 * `logs-next`: boards "LogsNext-chart", "LogsNext-chart-states" and "LogsNext-chart-phone").
 *
 * Collapsed to one line until asked for; open, a 76 px strip: a caption, the bars stacked by
 * level, an axis. A click on a bar moves the LIST there and changes nothing else; a drag
 * selects bars, and "Zoom in" makes the selection the range. On a phone it is a 44 px row of
 * bars under the level chips, and a tap moves the list.
 *
 * The store owns the count ({@link EventsStore.volume}); this component only draws it and turns
 * gestures into the store's `jumpTo`, `zoomTo`, `resetZoom`, `toggleChart` and `retryVolume`.
 */
@Component({
  selector: 'app-events-volume-strip',
  imports: [LucideAngularModule],
  templateUrl: './events-volume-strip.html',
  styleUrl: './events-volume-strip.scss',
  host: {
    style: 'display: contents',
    '(document:pointerdown)': 'onDocumentDown($event)',
  },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsVolumeStripComponent {
  readonly store = inject(EventsStore);
  private readonly viewport = inject(ViewportService);
  private readonly host: ElementRef<HTMLElement> = inject(ElementRef);

  private readonly barsEl = viewChild<ElementRef<HTMLElement>>('bars');

  readonly phone = this.viewport.phone;
  readonly fmtShort = fmtShort;

  /** The frame as bars — the applied filter's levels; on a phone, joined to about 48. */
  readonly chart = computed<VolumeChart | null>(() => {
    const frame = this.store.volume();
    if (!frame || frame.buckets.length === 0) return null;
    const merge = this.phone() ? phoneMerge(frame.buckets.length) : 1;
    return volumeChart(frame, this.store.volumeLevels(), merge);
  });

  readonly view = computed<StripView>(() => {
    const state = this.store.volumeState();
    if (state === 'failed') return 'failed';
    const chart = this.chart();
    if (!chart) return state === 'done' ? 'empty' : 'waiting';
    return state === 'done' && chart.total === 0 ? 'empty' : 'bars';
  });

  /** The line over the bars. */
  readonly caption = computed(() => {
    const state = this.store.volumeState();
    const chart = this.chart();
    if (state === 'failed') return '';
    if (this.store.volumeLive()) {
      const window = `Live · last ${fmtBar(VOLUME_LIVE_WINDOW_MS / 1000)}`;
      return chart ? `${window} · ${fmtBar(chart.bucketSeconds)} per bar` : window;
    }
    if (!chart) return state === 'counting' ? 'Counting…' : state === 'done' ? events(0) : '';
    if (state === 'counting') return `Counting… ${fmtFull(chart.total)} so far`;
    if (state === 'partial') {
      const reached = fmtPoint(new Date(this.store.volume()!.countedFrom), new Date());
      return `≥ ${events(chart.total)} · counted back to ${reached} · narrow the range to see the rest`;
    }
    return `${events(chart.total)}${this.ofScope()} · ${fmtBar(chart.bucketSeconds)} per bar`;
  });

  /** A look-around counts its event's service, or every service: `1 286 events of payments-api`. */
  private readonly ofScope = computed(() =>
    this.store.around() ? ` of ${this.store.aroundService() ?? 'all services'}` : '');

  /** In a look-around the chart shows where the event sits, and is not a way to move: no click, no zoom. */
  readonly inert = computed(() => this.store.around() !== null);

  /** The look-around's event on the axis: the middle of its bar. */
  readonly mark = computed<number | null>(() => {
    const around = this.store.around();
    const chart = this.chart();
    if (!around || !chart) return null;
    const at = Date.parse(around.anchor['@t']);
    const i = chart.bars.findIndex(bar => at >= bar.startMs && at < bar.endMs);
    return i < 0 ? null : ((i + 0.5) / chart.bars.length) * 100;
  });

  /** The collapsed form's one line. */
  readonly line = computed(() => {
    const state = this.store.volumeState();
    const chart = this.chart();
    if (this.store.live()) return 'Live tail';
    if (state === 'failed') return 'Could not count the events';
    if (!chart) return state === 'counting' ? 'Counting…' : state === 'done' ? events(0) : '';
    if (state === 'counting') return `Counting… ${fmtFull(chart.total)} so far`;
    return state === 'partial' ? `≥ ${events(chart.total)}` : events(chart.total) + this.ofScope();
  });

  /** The phone's caption over its bars: `12.4K · 1 d`. */
  readonly phoneCaption = computed(() => {
    const chart = this.chart();
    if (!chart) return '';
    const floor = this.store.volumeState() !== 'done' ? '≥ ' : '';
    return `${floor}${fmtShort(chart.total)} · ${fmtSpan(chart.toMs - chart.fromMs)}`;
  });

  readonly zoomed = computed(() => this.store.zoomReturn() !== null && !this.inert());
  readonly axis = computed(() => {
    const chart = this.chart();
    return chart ? volumeAxis(chart.fromMs, chart.toMs) : null;
  });

  /** The stretch of the axis the rows on the page cover: a 2 px line under the bars. */
  readonly loaded = computed(() => {
    const chart = this.chart();
    const rows = this.store.events();
    if (!chart || rows.length === 0 || this.store.volumeLive()) return null;
    const a = Date.parse(rows[0]['@t']);
    const b = Date.parse(rows[rows.length - 1]['@t']);
    if (!Number.isFinite(a) || !Number.isFinite(b)) return null;
    const lo = Math.min(a, b), hi = Math.max(a, b);
    if (hi < chart.fromMs || lo > chart.toMs) return null;
    const left = axisPct(lo, chart.fromMs, chart.toMs);
    const width = Math.max(axisPct(hi, chart.fromMs, chart.toMs) - left, 0.35);
    return { left: Math.min(left, 100 - width), width };
  });

  /** The uncounted bars of a count that stopped: hatched, with a label where one fits. */
  readonly hatch = computed(() => {
    const chart = this.chart();
    if (!chart || this.store.volumeState() !== 'partial' || chart.uncounted === 0) return null;
    return { share: chart.uncounted / chart.bars.length, label: chart.uncounted / chart.bars.length >= 0.1 };
  });

  // ── Pointing at bars ─────────────────────────────────────────────────────
  /** The bar under the pointer, or the one the arrow keys are on. */
  readonly hover = signal<number | null>(null);
  /** A selection in bars, from where the drag began to where it is. */
  private readonly pick = signal<{ a: number; b: number } | null>(null);

  readonly selection = computed(() => {
    const chart = this.chart();
    const pick = this.pick();
    if (!chart || !pick) return null;
    const n = chart.bars.length;
    const lo = clamp(Math.min(pick.a, pick.b), 0, n - 1);
    const hi = clamp(Math.max(pick.a, pick.b), 0, n - 1);
    let total = 0, floor = false;
    for (let i = lo; i <= hi; i++) { total += chart.bars[i].total; floor ||= !chart.bars[i].counted; }
    const startMs = chart.bars[lo].startMs, endMs = chart.bars[hi].endMs;
    return {
      startMs, endMs,
      left: (lo / n) * 100,
      width: ((hi - lo + 1) / n) * 100,
      centre: ((lo + hi + 1) / 2 / n) * 100,
      label: `${fmtSelection(startMs, endMs)} · ${floor ? '≥ ' : ''}${events(total)}`,
    };
  });

  /** What the hovered bar says; nothing while a selection is up — its pill speaks then. */
  readonly tip = computed(() => {
    const chart = this.chart();
    const i = this.hover();
    if (!chart || i === null || i >= chart.bars.length || this.pick() !== null) return null;
    const bar = chart.bars[i];
    const n = chart.bars.length;
    return {
      span: fmtBarSpan(bar.startMs, bar.endMs),
      count: bar.counted ? events(bar.total)
        : this.store.volumeState() === 'counting' ? 'Not counted yet' : 'Not counted',
      levels: [...bar.segments].reverse().map(s => ({
        key: s.key, short: LEVEL_KEY_SHORT[s.key] ?? s.level, count: fmtFull(s.count),
      })),
      left: (i / n) * 100,
      width: 100 / n,
      centre: ((i + 0.5) / n) * 100,
    };
  });

  /** The same, for a screen reader following the arrow keys. */
  readonly spoken = computed(() => {
    const selection = this.selection();
    if (selection) return `Selected ${selection.label}. Enter zooms in.`;
    const tip = this.tip();
    return tip ? `${tip.span}, ${tip.count}` : '';
  });

  private down: number | null = null;
  private moved = false;
  /** The press that began put a selection away: its release is not also a jump. */
  private dismissed = false;

  constructor() {
    // Bars of another window are other bars: an index into the old ones points at nothing.
    // Unless the window is the same one moved on by a few bars — a tail's every ten seconds, a
    // range asked again later: then what is selected, or being dragged, moves with its bars.
    const axisKey = computed(() => {
      const chart = this.chart();
      return chart ? `${chart.fromMs}|${chart.toMs}|${chart.bars.length}` : '';
    });
    let was: { fromMs: number; stepMs: number; bars: number } | null = null;
    effect(() => {
      axisKey();
      untracked(() => {
        const chart = this.chart();
        const now = chart && chart.bars.length > 0
          ? { fromMs: chart.fromMs, stepMs: chart.bars[0].endMs - chart.bars[0].startMs, bars: chart.bars.length }
          : null;
        const by = was && now && now.bars === was.bars && now.stepMs === was.stepMs
          ? (now.fromMs - was.fromMs) / now.stepMs : NaN;
        was = now;
        this.hover.set(null);
        if (!now || !Number.isInteger(by) || by <= 0 || by >= now.bars) {
          this.pick.set(null);
          this.down = null;
          return;
        }
        // What has scrolled off the left edge is not selected any more; the rest still is.
        const pick = this.pick();
        if (pick) this.pick.set(Math.max(pick.a, pick.b) < by ? null : { a: Math.max(0, pick.a - by), b: Math.max(0, pick.b - by) });
        if (this.down !== null) this.down = Math.max(0, this.down - by);
      });
    });
  }

  /** A skeleton bar's height while the count has not reached it: uneven, and the same each time. */
  skeleton(i: number): number {
    return 22 + ((i * 37) % 46);
  }

  private barAt(clientX: number): number | null {
    const chart = this.chart();
    const el = this.barsEl()?.nativeElement;
    if (!chart || !el || chart.bars.length === 0) return null;
    const rect = el.getBoundingClientRect();
    if (rect.width <= 0) return null;
    return clamp(Math.floor(((clientX - rect.left) / rect.width) * chart.bars.length), 0, chart.bars.length - 1);
  }

  onDown(ev: PointerEvent): void {
    if (ev.button !== 0 || this.view() !== 'bars' || this.inert()) return;
    const i = this.barAt(ev.clientX);
    if (i === null) return;
    this.dismissed = this.pick() !== null;
    this.pick.set(null);
    this.down = i;
    this.moved = false;
    // Captured, so a drag that leaves the strip still ends here. jsdom has no capture.
    (ev.currentTarget as HTMLElement).setPointerCapture?.(ev.pointerId);
  }

  onMove(ev: PointerEvent): void {
    const i = this.barAt(ev.clientX);
    if (i === null) return;
    if (this.down === null) {
      if (ev.pointerType !== 'touch') this.hover.set(i);
      return;
    }
    if (i !== this.down) this.moved = true;
    if (this.moved) {
      this.pick.set({ a: this.down, b: i });
      this.hover.set(null);
    }
  }

  onUp(ev: PointerEvent): void {
    if (this.down === null) return;
    const i = this.down;
    this.down = null;
    (ev.currentTarget as HTMLElement).releasePointerCapture?.(ev.pointerId);
    if (this.moved || this.dismissed) return;   // a drag leaves its selection; a dismissal is only that
    this.jump(i);
  }

  onLeave(): void {
    if (this.down === null) this.hover.set(null);
  }

  onCancel(): void {
    this.down = null;
    this.pick.set(null);
  }

  /** The phone: a tap on a bar moves the list there. */
  onTap(ev: MouseEvent): void {
    if (this.inert()) return;
    const i = this.barAt(ev.clientX);
    if (i !== null) this.jump(i);
  }

  /**
   * The keyboard's way through the bars: ← → (Home, End) move, with Shift they select; Enter
   * goes to the bar, or zooms into the selection; Escape puts the selection, then the pointer,
   * away — and only then is the page's.
   */
  onKey(ev: KeyboardEvent): void {
    const chart = this.chart();
    if (!chart || this.view() !== 'bars') return;
    const n = chart.bars.length;
    const at = this.hover();
    const move = (to: number) => {
      const next = clamp(to, 0, n - 1);
      if (ev.shiftKey && !this.inert()) this.pick.update(p => ({ a: p ? p.a : clamp(at ?? next, 0, n - 1), b: next }));
      else this.pick.set(null);
      this.hover.set(next);
      ev.preventDefault();
    };
    switch (ev.key) {
      // From nowhere, the first step lands on the newest bar: that is where the list is.
      case 'ArrowLeft':  move(at === null ? n - 1 : at - 1); break;
      case 'ArrowRight': move(at === null ? n - 1 : at + 1); break;
      case 'Home':       move(0); break;
      case 'End':        move(n - 1); break;
      case 'Enter':
      case ' ':
        if (this.inert()) return;
        if (this.selection()) this.zoom();
        else if (at !== null) this.jump(at);
        else return;
        ev.preventDefault();
        break;
      case 'Escape':
        if (this.pick() === null && at === null) return;
        if (this.pick() !== null) this.pick.set(null); else this.hover.set(null);
        ev.preventDefault();
        ev.stopPropagation();
        break;
    }
  }

  onBlur(): void {
    if (this.down === null) this.hover.set(null);
  }

  /** A press anywhere else puts the selection away. */
  onDocumentDown(ev: Event): void {
    if (this.pick() === null || this.down !== null) return;
    if (!this.host.nativeElement.contains(ev.target as Node)) this.pick.set(null);
  }

  zoom(): void {
    const selection = this.selection();
    if (!selection) return;
    this.pick.set(null);
    this.store.zoomTo(selection.startMs, selection.endMs);
  }

  private jump(i: number): void {
    const bar = this.chart()?.bars[i];
    if (bar) this.store.jumpTo(bar.endMs);
  }
}
