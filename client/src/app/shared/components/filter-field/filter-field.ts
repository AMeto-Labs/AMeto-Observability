import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, model, output, signal, viewChild,
} from '@angular/core';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';

import { highlightFilterExpression } from '../../utils/filter-highlight';
import type { ScopedSearchHistory } from '../../../core/services/search-history.service';
import { currentPrefix } from '../../utils/filter-prefix';

/** The most candidates the popup lists. */
const MAX_SHOWN = 40;

/**
 * The filter field of the Logs page — the syntax-highlighted expression with Ctrl+Space
 * suggestions — as one component, so every place that takes a Logs filter (the Logs page's
 * toolbar, the alert rule editor) takes it in the same field.
 *
 * <p>A transparent textarea over a highlighted mirror of its text: the caret and the selection
 * are the textarea's, the colours the mirror's. On a desktop, Ctrl+Space opens the suggestion
 * popup under the field; ↑/↓ move, Enter/Tab accept, Esc closes, and Enter with nothing to
 * accept submits. On a phone ({@link phone}) there is no popup: the host shows its own strip of
 * {@link matches} while an identifier is being typed, Enter submits and puts the keyboard down.</p>
 */
@Component({
  selector: 'app-filter-field',
  templateUrl: './filter-field.html',
  styleUrl: './filter-field.scss',
  host: { style: 'display: contents' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class FilterFieldComponent {
  private readonly sanitizer = inject(DomSanitizer);
  private readonly injector = inject(Injector);
  private readonly popup = viewChild<ElementRef<HTMLElement>>('popup');
  private readonly area = viewChild.required<ElementRef<HTMLTextAreaElement>>('area');

  /** The expression. */
  readonly value = model<string>('');
  /** Every candidate for the suggestion popup; filtered by the identifier under the caret. */
  readonly suggestions = input<readonly string[]>([]);
  readonly history = input<ScopedSearchHistory>();
  private readonly historyFilter = signal('');
  readonly options = computed(() => {
    const history = this.history();
    const items: { text: string; group: string }[] = [];
    if (history && this.open() && !this.phone()) {
      const filter = this.historyFilter();
      for (const text of history.pinned()) {
        if (text.toLowerCase().includes(filter)) items.push({ text, group: 'Pinned' });
      }
      for (const text of history.recent()) {
        if (text.toLowerCase().includes(filter)) items.push({ text, group: 'Recent' });
      }
    }
    for (const text of this.matches()) items.push({ text, group: 'Suggestions' });
    return items;
  });
  readonly placeholder = input('');
  readonly label = input('Filter expression');
  /** The phone's field: no popup, the host's strip instead; Enter submits and blurs. */
  readonly phone = input(false);
  /** The most rows the field grows to; null for as many as the expression has lines. */
  readonly maxRows = input<number | null>(null);
  /** Marks the field as holding an expression the parser refused. */
  readonly invalid = input(false);
  /**
   * The expression is set aside for now: shown greyed with an `off` badge after it, and not
   * editable — it is what will apply again, not what is being asked.
   */
  readonly off = input(false);

  /** Enter with no suggestion to accept. */
  readonly submitted = output<void>();
  readonly focusChange = output<boolean>();

  /** The popup — or, on a phone, the host's strip — is showing {@link matches}. */
  readonly open = signal(false);
  /** The candidate moved to, by the arrows or the mouse; null until then. */
  private readonly moved = signal<number | null>(null);
  /**
   * The highlighted candidate; -1 for none. A search of the history takes the place of the whole
   * text, so with text in the field one is taken only when it was moved to: Enter and Tab start
   * from the word being typed, or from nothing.
   */
  readonly index = computed(() => {
    const moved = this.moved();
    if (moved !== null) return moved;
    if (!this.history() || this.phone() || !this.value().trim()) return 0;
    return this.prefix() ? this.options().findIndex(o => o.group === 'Suggestions') : -1;
  });
  /** The identifier under the caret: what {@link matches} are filtered by. */
  readonly prefix = signal('');

  /** The candidates for {@link prefix} (case-insensitive substring), while open. */
  readonly matches = computed<string[]>(() => {
    if (!this.open()) return [];
    const q = this.prefix().toLowerCase();
    const all = this.suggestions();
    return (q ? all.filter(s => s.toLowerCase().includes(q)) : [...all]).slice(0, MAX_SHOWN);
  });

  /** Syntax-highlighted HTML mirrored under the textarea. */
  readonly highlight = computed<SafeHtml>(() =>
    this.sanitizer.bypassSecurityTrustHtml(highlightFilterExpression(this.value())));

  /** Grows with the number of lines, to {@link maxRows} at most. */
  readonly rows = computed(() => {
    const lines = Math.max(1, this.value().split('\n').length);
    const max = this.maxRows();
    return max ? Math.min(max, lines) : lines;
  });

  constructor() {
    // One-way sync value → textarea, and only on a real difference: writing the same text back
    // on every keystroke would reset the caret.
    effect(() => {
      const v  = this.value();
      const el = this.area().nativeElement;
      if (el.value !== v) el.value = v;
    });
  }

  onInput(value: string): void {
    if (this.off()) return;
    this.value.set(value);
    const el = this.area().nativeElement;
    const caret = el.selectionStart ?? value.length;
    if (this.phone()) {
      // The strip opens by itself while an identifier is being typed, and goes when it is done.
      const prefix = currentPrefix(value, caret);
      this.prefix.set(prefix);
      this.moveTo(null);
      this.open.set(prefix.length > 0);
      return;
    }
    if (this.open()) {
      this.historyFilter.set(value.trim().toLowerCase());
      this.prefix.set(currentPrefix(value, caret));
      this.restart();
    }
  }

  /** Enter → submit (or accept a suggestion); Ctrl+Space → open the popup; ↑/↓/Tab/Esc → move. */
  onKeydown(e: KeyboardEvent): void {
    // Off, it neither suggests nor submits: Enter would run the very filter that is set aside.
    if (this.off()) { if (e.key === 'Enter') e.preventDefault(); return; }
    if (e.ctrlKey && (e.code === 'Space' || e.key === ' ')) {
      e.preventDefault();
      if (!e.repeat) {
        this.historyFilter.set('');
        this.openAtCaret();
      }
      return;
    }

    // The phone's keyboard has a Search key and no arrows: Enter submits whatever the strip is
    // showing (a chip is a tap away), and Escape puts the keyboard down.
    if (this.phone()) {
      if (e.key === 'Enter' && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey) {
        e.preventDefault();
        this.submitted.emit();
        this.blur();
      } else if (e.key === 'Escape') {
        e.preventDefault();
        this.blur();
      }
      return;
    }

    if (this.open()) {
      const items = this.options();
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        if (items.length) this.moveSelection(1, items.length);
        return;
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault();
        if (items.length) this.moveSelection(-1, items.length);
        return;
      }
      if (e.key === 'Escape') { e.preventDefault(); this.close(); return; }
      if (e.key === 'Enter' || e.key === 'Tab') {
        const pick = items[this.index()];
        if (pick) { e.preventDefault(); this.accept(pick); return; }
      }
    }

    if (e.key === 'Enter' && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey) {
      e.preventDefault();
      this.close();
      this.submitted.emit();
    }
  }

  onFocus(): void { this.focusChange.emit(true); }

  onBlur(): void {
    this.close();
    this.focusChange.emit(false);
  }

  /** Moves to a candidate; null for back to the first. */
  moveTo(index: number | null): void { this.moved.set(index); }

  /** Starts from the first candidate, and shows it: it may stand under a long history. */
  private restart(): void {
    this.moveTo(null);
    afterNextRender(() => this.reveal(), { injector: this.injector });
  }

  private moveSelection(delta: number, count: number): void {
    const i = this.index();
    this.moveTo(i < 0 ? (delta > 0 ? 0 : count - 1) : (i + delta + count) % count);
    this.reveal();
  }

  /** Scrolls the popup to the highlighted candidate. */
  private reveal(): void {
    const popup = this.popup()?.nativeElement;
    if (!popup) return;
    const item = popup.querySelectorAll<HTMLElement>('.suggest-item')[this.index()];
    if (!item) return;
    if (this.index() === 0) popup.scrollTop = 0;
    else if (item.offsetTop < popup.scrollTop) popup.scrollTop = item.offsetTop;
    else if (item.offsetTop + item.offsetHeight > popup.scrollTop + popup.clientHeight) {
      popup.scrollTop = item.offsetTop + item.offsetHeight - popup.clientHeight;
    }
  }

  accept(item: { text: string; group: string }): void {
    if (item.group === 'Suggestions') return this.applySuggestion(item.text);
    const el = this.area().nativeElement;
    el.setSelectionRange(0, el.value.length);
    this.insertText(item.text);
  }

  applySuggestion(item: string): void {
    const el = this.area().nativeElement;
    const caret = el.selectionStart ?? el.value.length;
    const prefix = currentPrefix(el.value, caret);
    const start  = caret - prefix.length;
    const next   = el.value.slice(0, start) + item + el.value.slice(caret);
    el.value = next;
    const newCaret = start + item.length;
    el.setSelectionRange(newCaret, newCaret);
    this.value.set(next);
    this.close();
    el.focus();
  }

  /** Text at the caret — the phone's keyword chips and its ↵ chip — with the field kept in focus. */
  insertText(text: string): void {
    const el = this.area().nativeElement;
    const start = el.selectionStart ?? el.value.length;
    const end = el.selectionEnd ?? start;
    const next = el.value.slice(0, start) + text + el.value.slice(end);
    el.value = next;
    const caret = start + text.length;
    el.setSelectionRange(caret, caret);
    this.value.set(next);
    this.open.set(false);
    el.focus();
  }

  focus(): void { this.area().nativeElement.focus(); }
  blur(): void { this.area().nativeElement.blur(); }

  close(): void {
    if (this.open()) this.open.set(false);
  }

  private openAtCaret(): void {
    const el = this.area().nativeElement;
    const caret = el.selectionStart ?? el.value.length;
    this.prefix.set(currentPrefix(el.value, caret));
    this.open.set(true);
    this.restart();
  }
}
