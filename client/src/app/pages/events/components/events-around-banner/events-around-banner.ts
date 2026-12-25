import { ChangeDetectionStrategy, Component, computed, inject, output } from '@angular/core';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { LucideAngularModule } from 'lucide-angular';

import { ViewportService } from '../../../../core/services/viewport.service';
import { EventsStore } from '../../store/events.store';

/**
 * The banner of a look-around (design canvas, "LogsNext-around"; on a phone, the second screen
 * of "LogsNext-chart-phone"): which event the list is the neighbours of, "This service | All
 * services", that the filter is off meanwhile, and the way back.
 *
 * Draws nothing outside a look-around. The way back is the page's ({@link back}): it puts the
 * reader back in the list as well as the list back on the page.
 */
@Component({
  selector: 'app-events-around-banner',
  imports: [LucideAngularModule, DatePipe, NgTemplateOutlet],
  templateUrl: './events-around-banner.html',
  styleUrl: './events-around-banner.scss',
  host: { style: 'display: contents' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsAroundBannerComponent {
  readonly store = inject(EventsStore);
  readonly phone = inject(ViewportService).phone;

  /** "Back to results" — also the page's Escape. */
  readonly back = output<void>();

  /** There is a filter to be off: with none applied the note about it would describe nothing. */
  readonly filtered = computed(() => this.store.filter() !== '');
  /** The dots are on the rows: the legend that explains them is shown with them, not before. */
  readonly marked = computed(() => this.store.around()?.matches != null);
}
