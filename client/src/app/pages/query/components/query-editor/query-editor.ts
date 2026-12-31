import {
  ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, signal, untracked, viewChild,
} from '@angular/core';

import { Token, TokenKind, tokenize } from '../../util/query-text';
import { KnownFields, Suggestions, suggest } from '../../util/query-suggest';

function highlightKind(token: Token): TokenKind | 'clause' | 'literal' {
  if (token.kind !== 'keyword') return token.kind;
  if (/^(select|from|where|group|order|by|limit)$/i.test(token.text)) return 'clause';
  if (/^(true|false|null)$/i.test(token.text)) return 'literal';
  return 'keyword';
}

interface Piece {
  readonly at: number;
  readonly text: string;
  readonly kind: string;
  readonly wrong: boolean;
}

/**
 * The query's text: coloured, numbered by line, with the place of a mistake underlined and what may
 * stand at the caret suggested. A plain `<textarea>` takes the typing, and the coloured text lies
 * under it, letter over letter: the caret, selection, undo and a phone's keyboard are the browser's.
 */
@Component({
  selector: 'app-query-editor',
  templateUrl: './query-editor.html',
  styleUrl: './query-editor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QueryEditorComponent {
  readonly text = input.required<string>();
  readonly fields = input<KnownFields>({ events: [], spans: [] });
  readonly mistake = input<{ start: number; end: number } | null>(null);
  readonly textChange = output<string>();
  readonly run = output<void>();

  private readonly area = viewChild.required<ElementRef<HTMLTextAreaElement>>('area');
  private readonly list = viewChild<ElementRef<HTMLElement>>('list');
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  protected readonly lines = computed(() => this.text().split('\n').map((_, i) => i + 1));

  protected readonly pieces = computed<Piece[]>(() => {
    const wrong = this.mistake();
    return tokenize(this.text()).map(t => ({
      at: t.at, text: t.text, kind: highlightKind(t),
      wrong: !!wrong && t.kind !== 'space' && t.at >= wrong.start && t.at < wrong.end,
    }));
  });

  protected readonly offered = signal<Suggestions | null>(null);
  /** The row of the list a pick takes; -1 while what is typed may stand as it is. */
  protected readonly chosen  = signal(0);

  protected readonly scrolled = signal({ top: 0, left: 0 });

  /** Under the word being completed, in the editor's own letters and lines; over the answer, for the editor is as low as its text. */
  protected readonly place = computed(() => {
    const offered = this.offered();
    if (!offered) return null;
    const before = this.text().slice(0, offered.start);
    const line   = before.split('\n').length;
    return { line, column: before.length - (before.lastIndexOf('\n') + 1) };
  });

  constructor() {
    // The textarea keeps its own text; it is written only when the text came from elsewhere, for a
    // write moves the caret to the end and empties the browser's undo.
    effect(() => {
      const text = this.text();
      const area = this.area().nativeElement;
      if (area.value !== text) area.value = text;
    });
    effect(() => {
      this.chosen();
      const row = this.list()?.nativeElement.querySelector('[aria-selected="true"]');
      untracked(() => row?.scrollIntoView?.({ block: 'nearest' }));
    });
  }

  focus(): void { this.area().nativeElement.focus(); }

  /** Puts a text where the caret is, or in place of what is selected. */
  insert(text: string): void {
    const area = this.area().nativeElement;
    this.replace(area.selectionStart, area.selectionEnd, text);
  }

  protected typed(e: Event): void {
    const area = this.area().nativeElement;
    this.textChange.emit(area.value);
    // Offered while a name is typed, and gone with it; a deleted letter does not bring the list up.
    const kind = (e as InputEvent).inputType ?? '';
    if (kind.startsWith('insertText') || this.offered()) this.offer(area, false);
  }

  protected keydown(e: KeyboardEvent): void {
    const area = this.area().nativeElement;
    if (e.ctrlKey && e.code === 'Space') {
      e.preventDefault();
      this.offer(area, true);
      return;
    }
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
      e.preventDefault();
      this.close();
      this.run.emit();
      return;
    }
    const offered = this.offered();
    if (offered) {
      const last = offered.items.length - 1;
      switch (e.key) {
        case 'ArrowDown': e.preventDefault(); this.chosen.update(i => i >= last ? 0 : i + 1); return;
        case 'ArrowUp':   e.preventDefault(); this.chosen.update(i => i <= 0 ? last : i - 1); return;
        // With nothing chosen the word stays as it was typed, and Enter is the line break it is anywhere else.
        case 'Enter':     if (this.chosen() < 0) { this.close(); break; }
                          e.preventDefault(); this.accept(this.chosen()); return;
        case 'Tab':       e.preventDefault(); this.accept(Math.max(this.chosen(), 0)); return;
        // The list alone: the page would stop the query that is running.
        case 'Escape':    e.preventDefault(); e.stopPropagation(); this.close(); return;
        case 'ArrowLeft':
        case 'ArrowRight':
        case 'Home':
        case 'End':       this.close(); return;
      }
    }
    if (e.key === 'Enter' && !e.shiftKey && !e.altKey) {
      // The next line starts where this one does.
      const start  = area.value.lastIndexOf('\n', area.selectionStart - 1) + 1;
      const indent = /^[ \t]*/.exec(area.value.slice(start, area.selectionStart))![0];
      if (!indent) return;
      e.preventDefault();
      this.replace(area.selectionStart, area.selectionEnd, `\n${indent}`);
    }
  }

  protected close(): void { this.offered.set(null); }

  protected accept(i: number): void {
    const offered = this.offered();
    const pick    = offered?.items[i];
    if (!offered || !pick) return;
    this.close();
    this.replace(offered.start, offered.end, pick.text);
  }

  private offer(area: HTMLTextAreaElement, asked: boolean): void {
    const caret  = area.selectionStart;
    const offers = area.selectionEnd === caret ? suggest(area.value, caret, this.fields()) : null;
    // Unasked, only for something typed: a list of everything after each space is in the way.
    const show = offers && (asked || offers.end > offers.start || offers.items[0].text.startsWith("'"));
    this.chosen.set(offers?.done ? -1 : 0);
    this.offered.set(show ? offers : null);
  }

  private replace(start: number, end: number, text: string): void {
    const area = this.area().nativeElement;
    area.focus();
    area.setSelectionRange(start, end);
    // Through the browser, so that Ctrl+Z takes it back; `insertText` has no other API, and where it
    // is refused the text is set by hand.
    if (!(typeof document.execCommand === 'function' && document.execCommand('insertText', false, text))) {
      area.setRangeText(text, start, end, 'end');
    }
    this.textChange.emit(area.value);
    this.close();
  }

  protected blur(e: FocusEvent): void {
    if (!this.host.nativeElement.contains(e.relatedTarget as Node | null)) this.close();
  }
}
