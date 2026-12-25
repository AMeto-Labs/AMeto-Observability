import { ChangeDetectionStrategy, Component, inject } from '@angular/core';

import { EventsStore } from '../../store/events.store';

/**
 * `Events | Groups`: what the list area shows (design canvas, page `logs-next`, boards
 * "LogsNext-groups" and "LogsNext-groups-phone"). At the left end of the filter bar; on a phone a
 * row of its own under the search field, the two halves sharing its width.
 */
@Component({
  selector: 'app-events-view-switch',
  template: `
    <div class="sg" role="group" aria-label="View">
      <button type="button" [class.on]="store.view() === 'events'" [attr.aria-pressed]="store.view() === 'events'"
              (click)="store.setView('events')">Events</button>
      <button type="button" [class.on]="store.view() === 'groups'" [attr.aria-pressed]="store.view() === 'groups'"
              (click)="store.setView('groups')">Groups</button>
    </div>
  `,
  styles: `
    :host { display: inline-flex; flex-shrink: 0; }
    .sg { display: inline-flex; flex: 1; border: 1px solid var(--border); border-radius: 5px; overflow: hidden; }
    button {
      display: inline-flex; align-items: center; justify-content: center;
      height: 22px; padding: 0 10px;
      background: none; border: none; border-right: 1px solid var(--border);
      font-family: var(--font-ui); font-size: var(--fs-xs); color: var(--txt-muted); white-space: nowrap;
    }
    button:last-child { border-right: 0; }
    button.on { background: var(--accent-soft); color: var(--accent); font-weight: var(--fw-medium); }
    @media (hover: hover) { button:not(.on):hover { color: var(--txt); background: var(--surface-hover); } }
    /* The phone's row: the halves share the width, at a finger's height. */
    :host(.wide) { display: flex; }
    :host(.wide) button { flex: 1; height: 32px; font-size: var(--fs-sm); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventsViewSwitchComponent {
  readonly store = inject(EventsStore);
}
