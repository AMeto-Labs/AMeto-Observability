import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';
import { SpanDto, SpanLinkDto } from '../../../core/models/span.model';
import { ReadAgainComponent } from '../../../shared/components/read-again/read-again';
import { copyToClipboard } from '../../../shared/utils/clipboard';
import { WholeSpan, goesOn } from './whole-span';

/** What of a span has a tab of its own beside its tags and its logs. */
export type SpanMoreTab = 'exception' | 'events' | 'links';

/** An exception that a span recorded is an event of this name, and what it says is in attributes whose names are as fixed. */
const EXCEPTION = 'exception';
const TYPE = 'exception.type', MESSAGE = 'exception.message', STACK = 'exception.stacktrace';

export function isException(event: { name: string }): boolean {
  return event.name === EXCEPTION;
}

/** A time from the start of the span: `+291.30 ms`. With a minus when it is before that, and a dash when an event came with none. */
export function offsetLabel(nanos: number | null): string {
  if (nanos === null) return '—';
  const n = Math.abs(nanos);
  // The bounds are where the digits shown would round up to the next unit.
  const text = n < 1_000       ? `${n} ns`
             : n < 999_500     ? `${(n / 1_000).toFixed(0)} µs`
             : n < 999_995_000 ? `${(n / 1_000_000).toFixed(2)} ms`
             :                   `${(n / 1_000_000_000).toFixed(3)} s`;
  return (nanos < 0 ? '−' : '+') + text;
}

interface Thrown { type: string; message: string; stack: string; at: number | null; }

interface Pair { key: string; value: string; }

/** A value of an event whose menu is asked for, to find the spans that have it as well. */
export interface EventValueAsked {
  ev: Event;
  key: string;
  value: string;
  /** Not when this is the beginning of a text whose rest is not here: no span has such a value. */
  isWhole: boolean;
  /** What was clicked. Given back in `asking`, it is drawn with its menu open. */
  of: object;
}

/**
 * WHAT A SPAN SAYS BESIDES ITS ATTRIBUTES, a tab at a time: the exceptions it recorded, all its events, the spans of other
 * traces it is linked with. The brief its trace brought is shown until the whole is read, and stays when that fails.
 */
@Component({
  selector: 'app-span-more',
  imports: [NgTemplateOutlet, LucideAngularModule, ReadAgainComponent],
  templateUrl: './span-more.html',
  styleUrl: './span-more.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { 'data-read-again-home': '', tabindex: '-1' },   // the button's focus stays in the tab when it goes
})
export class SpanMoreComponent {
  readonly span  = input.required<SpanDto>();
  readonly whole = input.required<WholeSpan>();
  readonly tab   = input.required<SpanMoreTab>();
  readonly asking = input<object | null>(null);

  /** The row of an exception was clicked: its stack is on the other tab. */
  readonly exceptionAsked = output<void>();
  readonly linkAsked      = output<SpanLinkDto>();
  readonly valueAsked     = output<EventValueAsked>();
  readonly readAgain      = output<void>();

  private readonly read = computed(() => {
    const whole = this.whole();
    return whole && typeof whole === 'object' ? whole : null;
  });

  // ── Exceptions ────────────────────────────────────────────────────────────

  readonly exceptions = computed<Thrown[]>(() => {
    const read = this.read(), { exception, events } = this.span();
    if (read) return read.events.filter(isException).map(e => ({
      type: e.attributes[TYPE] ?? '', message: e.attributes[MESSAGE] ?? '', stack: e.attributes[STACK] ?? '', at: e.at,
    }));
    return exception ? [{ ...exception, stack: '', at: events?.find(isException)?.at ?? null }] : [];
  });

  /** The one that has just been copied. */
  readonly copied = signal<Thrown | null>(null);
  private copiedTimer?: ReturnType<typeof setTimeout>;

  async copy(thrown: Thrown): Promise<void> {
    await copyToClipboard([headOf(thrown), thrown.stack].filter(text => text).join('\n'));
    this.copied.set(thrown);
    clearTimeout(this.copiedTimer);
    this.copiedTimer = setTimeout(() => this.copied.set(null), 1500);
  }

  // ── Events and links ──────────────────────────────────────────────────────

  readonly events = computed(() => {
    const read = this.read(), { exception, events = [] } = this.span();
    if (read) return read.events.map(e => {
      const thrown = isException(e);
      return {
        name: e.name, at: offsetLabel(e.at), thrown,
        text:  thrown ? headOf({ type: e.attributes[TYPE] ?? '', message: e.attributes[MESSAGE] ?? '' }) : '',
        pairs: pairsOf(e.attributes, thrown ? [TYPE, MESSAGE, STACK] : []),
      };
    });
    const first = events.find(isException);
    return events.map(e => ({
      name: e.name, at: offsetLabel(e.at), thrown: isException(e), text: e === first && exception ? headOf(exception) : '', pairs: [],
    }));
  });

  readonly links = computed(() => (this.read()?.links ?? []).map(link => ({
    link, trace: `${link.traceId.slice(0, 12)}…${link.traceId.slice(-4)}`, pairs: pairsOf(link.attributes),
  })));

  /** Under the table, what there was besides: first what its sender did not send, then what the server did not take. */
  readonly leftOut = computed(() => {
    const read = this.read(), tab = this.tab();
    if (!read || tab === 'exception') return [];
    const [what, listed, dropped, left] = tab === 'events'
      ? ['event', read.events.length, read.droppedEvents, read.leftOutEvents] as const
      : ['link',  read.links.length,  read.droppedLinks,  read.leftOutLinks]  as const;
    return [leftOutNote(dropped, what, listed, ' by the sender'), leftOutNote(left, what, listed)].filter(note => note);
  });

  protected readonly offsetLabel = offsetLabel;

  // ── From a value to the spans that have it ────────────────────────────────

  /** The type of an exception, or its words where it has none. */
  askThrown(ev: Event, thrown: Thrown): void {
    this.ask(ev, thrown, thrown.type ? { key: TYPE, value: thrown.type } : { key: MESSAGE, value: thrown.message });
  }

  askPair(ev: Event, pair: Pair): void {
    if (ev.type === 'click' && getSelection()?.isCollapsed === false) return;   // its text was being selected
    ev.preventDefault();                                                       // the space bar would scroll the tab
    this.ask(ev, pair, pair);
  }

  private ask(ev: Event, of: object, { key, value }: Pair): void {
    this.valueAsked.emit({ ev, of, key, value, isWhole: !!this.read() || !goesOn(value) });
  }
}

/** `System.TimeoutException: The bank did not answer`, or the one of the two there is. */
function headOf({ type, message }: { type: string; message: string }): string {
  return [type, message].filter(text => text).join(': ');
}

function pairsOf(attributes: Record<string, string>, except: string[] = []): Pair[] {
  return Object.entries(attributes).filter(([key]) => !except.includes(key)).map(([key, value]) => ({ key, value }));
}

/** `12 more events were left out`; without the "more" where none is listed. */
function leftOutNote(n: number, what: string, listed: number, by = ''): string {
  return n > 0 ? `${n} ${listed ? 'more ' : ''}${what}${n === 1 ? ' was' : 's were'} left out${by}` : '';
}
