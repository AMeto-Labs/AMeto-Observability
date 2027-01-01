import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { Params, RouterLink } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { EventDto } from '../../../core/models/event.model';
import { SpanDto } from '../../../core/models/span.model';
import { ViewportService } from '../../../core/services/viewport.service';
import { ReadAgainComponent } from '../../../shared/components/read-again/read-again';
import { chartServiceColor } from '../../../shared/utils/service-color';
import { EventListRowComponent } from '../../events/components/event-list-row/event-list-row';

/** The most logs of a trace that are shown, the earliest first. One more is asked for, to know whether there are others. */
export const TRACE_LOGS_SHOWN = 2000;

/** How the last read of a trace's logs ended; null while none has. */
export type TraceLogsOutcome = 'read' | 'failed' | null;

interface LogRow {
  log: EventDto;
  /** The span that wrote it, when it is among those of the trace. */
  span: SpanDto | null;
  /** In place of the span's name: of a span that was not received, and of a log that names none. */
  noSpan: string;
  /** Of another span than the log before it. On a phone the span's name is over the first of them. */
  isFirst: boolean;
}

/**
 * THE LOGS OF A TRACE, for its Logs tab and for that of a span: the rows of the Logs page, and the words in their place
 * while they are read, when there are none and when the read failed.
 *
 * <p>Given the trace's spans, each log says which of them wrote it, and that is the way to the span.</p>
 */
@Component({
  selector: 'app-trace-logs',
  imports: [RouterLink, LucideAngularModule, ReadAgainComponent, EventListRowComponent],
  templateUrl: './trace-logs.html',
  styleUrl: './trace-logs.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { 'data-read-again-home': '', tabindex: '-1' },   // the button's focus stays in the tab when it goes
})
export class TraceLogsComponent {
  readonly logs    = input.required<readonly EventDto[]>();
  readonly outcome = input.required<TraceLogsOutcome>();
  readonly reading = input(false);
  /** There are more than are shown. */
  readonly cut     = input(false);
  /** The same logs on the Logs page, as the parameters of its address. */
  readonly page    = input.required<Params | null>();
  /** What is said when there are none. */
  readonly none    = input.required<string>();
  /** The trace's spans; null where whose logs they are is known already. */
  readonly spans   = input<readonly SpanDto[] | null>(null);
  /** The id of the span that is open: its logs are marked. */
  readonly openSpan = input<string | null>(null);

  readonly logAsked     = output<EventDto>();
  readonly filterPicked = output<string>();
  readonly spanAsked    = output<SpanDto>();
  readonly again        = output<void>();

  readonly phone = inject(ViewportService).phone;
  readonly shown = TRACE_LOGS_SHOWN;
  readonly color = chartServiceColor;

  readonly rows = computed<LogRow[]>(() => {
    const byId = new Map(this.spans()?.map(s => [s.spanId, s]));
    let before: unknown;
    return this.logs().map(log => {
      const id = log['@sp'];
      const span = (id && byId.get(id)) || null;
      const noSpan = span ? '' : id ? 'not received' : '—';
      const owner = span ?? noSpan, isFirst = owner !== before;
      before = owner;
      return { log, span, noSpan, isFirst };
    });
  });

  noSpanHint(row: LogRow): string {
    return row.log['@sp'] ? 'The span of this log was not received' : 'This log names no span';
  }
}
