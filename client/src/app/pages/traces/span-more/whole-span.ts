import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { SpanDto, SpanMoreDto } from '../../../core/models/span.model';

/** What is known of a span beyond the brief its trace brought: all of it, or how far the reading is. Null: there is nothing to read. */
export type WholeSpan = SpanMoreDto | 'reading' | 'unread' | null;

/**
 * THE OPEN SPAN, WHOLE. Its trace brings a brief of what it says besides its attributes: the events by name and time, the
 * first exception without its stack, the beginning of a long status text. The rest is read when the span is opened, for a trace may
 * have thousands of them. One answer is kept, that of the span opened last.
 */
@Injectable()
export class WholeSpanStore {
  private readonly api  = inject(ApiService);
  private readonly kept = signal<{ traceId: string; spanId: string; whole: WholeSpan } | null>(null);
  private sub: Subscription | null = null;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.sub?.unsubscribe());
  }

  of(span: SpanDto): WholeSpan {
    const kept = this.kept();
    return kept && kept.spanId === span.spanId && kept.traceId === span.traceId ? kept.whole : null;
  }

  /** Reads a span that says more than its brief does, unless that has been done. */
  open(span: SpanDto): void {
    const whole = this.of(span);
    if (saysMore(span) && (whole === null || whole === 'unread')) this.read(span);
  }

  /** In place of a read still on its way: that one is of the span opened before. */
  read({ traceId, spanId }: SpanDto): void {
    const keep = (whole: WholeSpan) => this.kept.set({ traceId, spanId, whole });
    this.sub?.unsubscribe();
    keep('reading');
    this.sub = this.api.getSpanMore(traceId, spanId).subscribe({ next: keep, error: () => keep('unread') });
  }
}

/** Whether a text of the brief goes on in the whole: the server ends one it has cut short with this. */
export function goesOn(text: string): boolean {
  return text.endsWith('…');
}

function saysMore(span: SpanDto): boolean {
  // A count of 0 says something too: how many of them were left out, and by whom.
  return span.eventCount !== undefined || span.linkCount !== undefined || goesOn(span.statusMessage ?? '');
}
