import { ChangeDetectionStrategy, Component, ElementRef, computed, contentChild, effect, input, viewChild } from '@angular/core';
import { NgModel } from '@angular/forms';
import { Dialect, expressionParts } from '../utils/filter-highlight';

/** Plain text in previews, or a scroll-synchronised colour layer over a projected input. */
@Component({
  selector: 'app-expression',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.editing]': '!!field()' },
  template: `
    <ng-content />
    <span #paint class="expression-paint" [attr.aria-hidden]="field() ? true : null">
      @for (part of parts(); track $index) {
        <span [attr.data-kind]="part.kind" [class.fh-kw]="part.kind === 'keyword'" [class.fh-str]="part.kind === 'string'">{{ part.text }}</span>
      }
    </span>
  `,
})
export class ExpressionComponent {
  readonly text = input.required<string>();
  readonly dialect = input.required<Dialect>();
  protected readonly parts = computed(() => expressionParts(this.text(), this.dialect()));
  protected readonly field = contentChild(NgModel, { read: ElementRef<HTMLInputElement> });
  private readonly paint = viewChild.required<ElementRef<HTMLElement>>('paint');

  constructor() {
    effect(onCleanup => {
      const field = this.field()?.nativeElement;
      if (!field) return;
      const sync = () => this.paint().nativeElement.scrollLeft = field.scrollLeft;
      field.addEventListener('scroll', sync);
      onCleanup(() => field.removeEventListener('scroll', sync));
    });
  }
}
