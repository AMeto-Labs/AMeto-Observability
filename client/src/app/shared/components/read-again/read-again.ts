import {
  ChangeDetectionStrategy, Component, DOCUMENT, ElementRef, EnvironmentInjector, OnDestroy, afterNextRender, inject, input, output,
} from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

/**
 * The button on a trace that lacks spans for now: beside the words that say so, or under them.
 *
 * It goes away with them, and the focus it had goes to the like button that came in its place or to the
 * nearest `[data-read-again-home]` around it, not to the top of the page.
 */
@Component({
  selector: 'app-read-again',
  imports: [LucideAngularModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <button type="button" class="read-again" [attr.aria-busy]="busy() || null" (click)="press()">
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
export class ReadAgainComponent implements OnDestroy {
  private readonly host     = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(EnvironmentInjector);
  /** Known from the press on: once the button is gone there is nothing around it to look in. */
  private home: HTMLElement | null = null;

  /** The trace is being read. */
  readonly busy  = input(false);
  readonly again = output<void>();

  press(): void {
    this.home = this.host.nativeElement.closest<HTMLElement>('[data-read-again-home]');
    this.again.emit();
  }

  ngOnDestroy(): void {
    const { home, document } = this;
    if (!home) return;
    afterNextRender(() => {
      // Only a focus that was lost is given back: the reader may have gone elsewhere meanwhile.
      if (!home.isConnected || (document.activeElement && document.activeElement !== document.body)) return;
      (home.querySelector<HTMLElement>('.read-again') ?? home).focus({ preventScroll: true });
    }, { injector: this.injector });
  }
}
