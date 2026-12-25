import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

import { QueryTableDto } from '../../../../core/models/query.model';
import { chartOf } from '../../util/query-cells';

/** The answer as bars: its first text column names them, its first number is their length. */
@Component({
  selector: 'app-query-chart',
  template: `
    @let chart = data();
    @if (chart.kind === 'bars') {
      <p class="qc-title">{{ chart.value }} by {{ chart.label }}</p>
      <div class="qc-bars" role="list">
        @for (bar of chart.bars; track $index) {
          <div class="qc-bar" role="listitem">
            <span class="qc-label" [title]="bar.label">{{ bar.label }}</span>
            <span class="qc-track" aria-hidden="true"><span class="qc-fill" [style.width.%]="bar.part * 100"></span></span>
            <span class="qc-value">{{ bar.shown }}</span>
          </div>
        }
      </div>
      @if (chart.left > 0) { <p class="qc-note">{{ chart.left.toLocaleString() }} more rows are in the table.</p> }
    } @else {
      <p class="qc-note">{{ chart.why }}</p>
    }
  `,
  styles: `
    :host { display: block; overflow: auto; padding: 14px 16px; }
    .qc-title { margin: 0 0 14px; color: var(--text-muted); font-size: var(--fs-xs); }
    .qc-bars  { display: grid; grid-template-columns: fit-content(32%) minmax(80px, 1fr) max-content; gap: 14px 14px; max-width: 900px; }
    .qc-bar   { display: contents; }
    .qc-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: var(--fs-sm); line-height: 16px; }
    .qc-track { align-self: center; }
    .qc-fill  { display: block; height: 14px; min-width: 2px; border-radius: 0 3px 3px 0; background: var(--accent); }
    .qc-value { font-size: var(--fs-sm); font-weight: var(--fw-semibold); font-variant-numeric: tabular-nums; line-height: 16px; text-align: right; }
    .qc-note  { margin: 16px 0 0; color: var(--text-muted); font-size: var(--fs-xs); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QueryChartComponent {
  readonly table = input.required<QueryTableDto>();
  protected readonly data = computed(() => chartOf(this.table()));
}
