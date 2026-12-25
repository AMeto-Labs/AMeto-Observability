import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

/** The button on a trace that lacks spans for now: beside the words that say so, or under them. */
@Component({
  selector: 'app-read-again',
  imports: [LucideAngularModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <button type="button" class="read-again" [attr.aria-busy]="busy() || null" (click)="again.emit()">
      <lucide-icon name="refresh-cw" [size]="11" [class.spin]="busy()" />
      Read again
    </button>
  `,
  styles: `
    :host { display: inline-flex; flex-shrink: 0; }

    .read-again {
      display: inline-flex;
      align-items: center;
      gap: 5px;
      height: 20px;
      padding: 0 8px;
      border: 1px solid var(--border);
      border-radius: 4px;
      background: transparent;
      color: var(--text-secondary);
      font-size: var(--fs-xs);
      white-space: nowrap;
      cursor: pointer;

      &:hover { background: var(--bg-elevated); color: var(--text-primary); }
    }

    .spin { animation: read-again-spin 1s linear infinite; }
    @keyframes read-again-spin { to { transform: rotate(360deg); } }

    @media (max-width: 639px), (pointer: coarse) {
      .read-again { height: 32px; }
    }
  `,
})
export class ReadAgainComponent {
  /** The trace is being read. */
  readonly busy  = input(false);
  readonly again = output<void>();
}
