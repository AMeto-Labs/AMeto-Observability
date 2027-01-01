import {
  ChangeDetectionStrategy, Component, TemplateRef, ViewContainerRef, computed, effect, inject, signal, viewChild,
} from '@angular/core';
import { Router } from '@angular/router';
import { format, isToday, isYesterday } from 'date-fns';
import { LucideAngularModule } from 'lucide-angular';

import { ViewPermission } from '../../core/models/auth.model';
import { AiQueryDto, SavedQueryDto } from '../../core/models/query.model';
import { AuthService } from '../../core/services/auth.service';
import { ViewportService } from '../../core/services/viewport.service';
import { DateDropdownController, DateRangeDropdownComponent } from '../../shared/components/date-range-dropdown/date-range-dropdown';
import { JsonViewerComponent } from '../../shared/components/json-viewer/json-viewer';
import { EmptyStateComponent, ModalComponent } from '../../shared/components/ui';
import { ContextMenuService, DropdownService, OverlayPanelRef } from '../../shared/services/overlay';
import { copyToClipboard } from '../../shared/utils/clipboard';
import { QUICK_RANGES, QUICK_RANGE_LABELS, fmtDateInput, quickRangeStart } from '../../shared/utils/time-range';
import { QueryChartComponent } from './components/query-chart/query-chart';
import { QueryEditorComponent } from './components/query-editor/query-editor';
import { QuerySideComponent } from './components/query-side/query-side';
import { QueryTableComponent } from './components/query-table/query-table';
import { NodeRequest, OpenValue, QueryValueComponent } from './components/query-value/query-value';
import { AnswerTab, QueryStore } from './store/query.store';
import { Cell, cellOf, countOf, csvOf, shortId } from './util/query-cells';
import { columnFor, readableField, sourceOf } from './util/query-source';
import { addColumn, onlyRowsWith, traceFilter } from './util/query-text';

/** Rows drawn as cards on a phone at a time, and objects of the JSON tab. */
const CARDS_AT_ONCE = 50;
const TRACE_ID = /^[0-9a-f]{32}$/;

/**
 * The Query page (design canvas, «Консоль запросов»): a query is written, its answer is a table, a
 * chart or JSON, and what is seen in a value goes back into the query. The queries are the user's
 * own, and beside them are those an AI saved for everybody; one is passed on as a link, for the
 * address holds its text.
 */
@Component({
  selector: 'app-query',
  imports: [
    LucideAngularModule, EmptyStateComponent, ModalComponent, JsonViewerComponent,
    QueryChartComponent, QueryEditorComponent, QuerySideComponent, QueryTableComponent, QueryValueComponent,
  ],
  providers: [QueryStore],
  templateUrl: './query.html',
  styleUrl: './query.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.phone]': 'viewport.phone()', '[class.touch]': 'viewport.coarse()', '(document:keydown)': 'keydown($event)' },
})
export class QueryComponent {
  protected readonly store = inject(QueryStore);
  protected readonly viewport = inject(ViewportService);
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly dropdown = inject(DropdownService);
  private readonly menus = inject(ContextMenuService);
  private readonly container = inject(ViewContainerRef);
  private readonly editor = viewChild.required(QueryEditorComponent);

  protected readonly seesLogs   = computed(() => this.auth.can(ViewPermission.Logs));
  protected readonly seesTraces = computed(() => this.auth.can(ViewPermission.Traces));
  /** The AI's list is everybody's: an admin alone takes a query out of it. */
  protected readonly mayRemove  = this.auth.isAdmin;
  /** Who saved the query of the AI's that is open, and when. */
  protected readonly savedBy = computed(() => {
    const open = this.store.openAi();
    if (!open) return '';
    const at = new Date(open.savedAt);
    return `from ${open.profile} · ${isToday(at) ? `today ${format(at, 'HH:mm')}` : isYesterday(at) ? `yesterday ${format(at, 'HH:mm')}` : format(at, 'd MMM yyyy')}`;
  });
  protected readonly openName = computed(() => (this.store.open() ?? this.store.openAi())?.name ?? 'New query');
  /** What the rows of the answer are: `event`, `span`, `event or span`. */
  protected readonly one  = computed(() => this.store.answered().map(s => s.slice(0, -1)).join(' or '));
  protected readonly many = computed(() => this.store.answered().join(' and '));
  protected readonly count = computed(() => { const a = this.store.answer(); return a ? countOf(a) : ''; });
  protected readonly took  = computed(() => { const ms = this.store.took(); return ms < 1000 ? `${Math.round(ms)} ms` : `${(ms / 1000).toFixed(1)} s`; });
  /** The answer is of another text than the one in the editor. */
  protected readonly stale = computed(() => this.store.running() || !!this.store.error());

  protected readonly lineCount = computed(() => this.store.text().split('\n').length);
  protected readonly footnote = computed(() => {
    const a = this.store.answer();
    if (!a) return '';
    const rows = `${a.rows.length.toLocaleString()} ${a.rows.length === 1 ? 'row' : 'rows'}`;
    return a.more ? `${rows}, and there are more: raise the limit to see them` : rows;
  });

  // ── The clock of a query that is running ────────────────────────────────────
  protected readonly elapsed = signal('0.0');

  // ── The value that is open ──────────────────────────────────────────────────
  private readonly source = computed(() => {
    const [answer, picked] = [this.store.answer(), this.store.picked()];
    return answer && picked ? sourceOf(this.store.answeredText(), answer, picked.column) : null;
  });
  protected readonly value = computed<OpenValue | null>(() => {
    const [answer, picked] = [this.store.answer(), this.store.picked()];
    const row = picked && answer?.rows[picked.row];
    if (!answer || !picked || !row) return null;
    const value = row[picked.column] ?? null;
    return {
      column: answer.columns[picked.column].name, row: picked.row + 1, value,
      source: readableField(this.source(), value), traceId: this.traceOf(row, value),
    };
  });
  protected readonly narrowable = computed(() => {
    const source = this.source();
    return !!source && onlyRowsWith(this.store.text(), 'x', source.call?.where ?? null) !== null;
  });

  // ── JSON and cards ──────────────────────────────────────────────────────────
  protected readonly shownRows = signal(CARDS_AT_ONCE);
  protected readonly objects = computed(() => {
    const answer = this.store.answer();
    return answer?.rows.slice(0, this.shownRows()).map(row => Object.fromEntries(answer.columns.map((c, i) => [c.name, row[i]]))) ?? [];
  });
  protected readonly cards = computed(() => {
    const answer = this.store.answer();
    return answer?.rows.slice(0, this.shownRows()).map(row => answer.columns.map((c, i) => ({ name: c.name, ...cellOf(row[i]) as Cell }))) ?? [];
  });
  protected readonly unshown = computed(() => (this.store.answer()?.rows.length ?? 0) - Math.min(this.shownRows(), this.store.answer()?.rows.length ?? 0));

  constructor() {
    effect(onCleanup => {
      if (!this.store.running()) return;
      const since = this.store.startedAt();
      const tick = () => this.elapsed.set(((performance.now() - since) / 1000).toFixed(1));
      tick();
      const timer = setInterval(tick, 100);
      onCleanup(() => clearInterval(timer));
    });
    effect(() => { this.store.answer(); this.shownRows.set(CARDS_AT_ONCE); });
  }

  protected keydown(e: KeyboardEvent): void {
    if (e.defaultPrevented || this.naming()) return;
    if (e.key === 'F5' && !e.ctrlKey && !e.shiftKey) {
      e.preventDefault();
      this.store.run();
    } else if (e.key === 'Escape') {
      if (this.store.running()) this.store.cancel();
      else if (this.store.picked()) this.store.pick(null);
    }
  }

  protected insert(text: string): void { this.editor().insert(text); }
  protected setTab(tab: AnswerTab): void { this.store.setTab(tab); }
  protected showMoreRows(): void { this.shownRows.update(n => n + CARDS_AT_ONCE); }

  // ── The window ──────────────────────────────────────────────────────────────
  private rangeRef?: OverlayPanelRef<void, DateDropdownController>;

  protected openRange(origin: HTMLElement): void {
    if (this.rangeRef) { this.rangeRef.close(); return; }
    const s = this.store;
    this.rangeRef = this.dropdown.open<DateRangeDropdownComponent, void, DateDropdownController>(DateRangeDropdownComponent, {
      origin,
      data: {
        presets: QUICK_RANGES.map(value => ({ label: QUICK_RANGE_LABELS[value], value })),
        timePreset: s.preset, customFrom: s.customFrom, customTo: s.customTo,
        setPreset: p => s.setPreset(p), applyRange: (from, to) => s.applyRange(from, to),
      },
    });
    void this.rangeRef.closed.then(() => this.rangeRef = undefined);
  }

  // ── The queries kept ────────────────────────────────────────────────────────
  protected readonly naming = signal<{ rename: SavedQueryDto | null; name: string } | null>(null);
  protected readonly refused = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly notice = signal<string | null>(null);
  private noticeTimer?: ReturnType<typeof setTimeout>;
  private menu?: OverlayPanelRef;

  protected openMenu(origin: HTMLElement, template: TemplateRef<unknown>): void {
    this.menu = this.menus.open({ template, viewContainerRef: this.container, origin });
  }
  protected closeMenu(): void { this.menu?.close(); }

  protected openSaved(saved: SavedQueryDto): void {
    this.closeMenu();
    this.store.openText(saved.query, saved.id);
  }

  protected openFromAi(query: AiQueryDto): void {
    this.closeMenu();
    this.store.openFromAi(query);
  }

  protected async removeFromAi(query: AiQueryDto): Promise<void> {
    const open = query.id === this.store.openAiId();
    try {
      await this.store.removeFromAi(query.id);
      this.tell(`Removed “${query.name}” for everybody.${open ? ' Its text is still in the editor.' : ''}`);
    } catch (e) { this.tell((e as Error).message); }
  }

  protected clear(): void {
    this.closeMenu();
    this.store.clear();
    this.editor().focus();
  }

  /** Over the query of the user's that is open, or under a new name: when none is, and when it is the AI's. */
  protected async save(): Promise<void> {
    if (!this.store.text().trim()) return;
    if (!this.store.open()) { this.askName(null); return; }
    try {
      await this.store.save();
      this.tell('Saved');
    } catch (e) { this.tell((e as Error).message); }
  }

  protected askName(rename: SavedQueryDto | null): void {
    this.closeMenu();
    if (!rename && !this.store.text().trim()) return;
    this.refused.set(null);
    this.naming.set({ rename, name: rename?.name ?? this.store.openAi()?.name ?? '' });
  }

  protected rename(name: string): void {
    this.refused.set(null);
    this.naming.update(n => n && { ...n, name });
  }

  protected async keepName(): Promise<void> {
    const naming = this.naming();
    const name   = naming?.name.trim();
    if (!naming || !name || this.saving()) return;
    this.saving.set(true);
    try {
      await (naming.rename ? this.store.rename(naming.rename, name) : this.store.saveAs(name));
      this.naming.set(null);
      this.tell(naming.rename ? 'Renamed' : 'Saved');
    } catch (e) {
      this.refused.set((e as Error).message);
    } finally {
      this.saving.set(false);
    }
  }

  protected async remove(saved: SavedQueryDto): Promise<void> {
    this.closeMenu();
    try {
      await this.store.remove(saved.id);
      this.tell(`Deleted “${saved.name}”. Its text is still in the editor.`);
    } catch (e) { this.tell((e as Error).message); }
  }

  /** The address the page would have after a run: the text and the window. */
  protected async copyLink(): Promise<void> {
    this.closeMenu();
    const tree = this.router.createUrlTree(['/query'], { queryParams: this.store.address() });
    const base = document.querySelector('base')?.href ?? `${location.origin}/`;
    await copyToClipboard(new URL(this.router.serializeUrl(tree).slice(1), base).href);
    this.tell('The link is copied. It holds the text of the query.');
  }

  private tell(text: string): void {
    clearTimeout(this.noticeTimer);
    this.notice.set(text);
    this.noticeTimer = setTimeout(() => this.notice.set(null), 4000);
  }

  // ── The answer ──────────────────────────────────────────────────────────────
  protected download(): void {
    const answer = this.store.answer();
    if (!answer) return;
    const url  = URL.createObjectURL(new Blob([csvOf(answer)], { type: 'text/csv;charset=utf-8' }));
    const link = document.createElement('a');
    link.href     = url;
    link.download = `query-${format(new Date(), 'yyyyMMdd-HHmmss')}.csv`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 0);
  }

  private traceOf(row: readonly unknown[], value: unknown): string | null {
    if (typeof value === 'string' && TRACE_ID.test(value)) return value;
    const answer = this.store.answer()!;
    const at = answer.columns.findIndex((c, i) => (c.name === '@tr' || sourceOf(this.store.answeredText(), answer, i)?.field === '@tr'));
    const id = at < 0 ? null : row[at];
    return typeof id === 'string' && TRACE_ID.test(id) ? id : null;
  }

  /** The card's head: the trace of the row, or its first value. */
  protected headOf(card: readonly (Cell & { name: string })[]): Cell { return card.find(c => c.trace) ?? card[0]; }
  /** What a tap on a card opens: the value under the finger, and past the values the first document. */
  protected openCard(event: Event, row: number, card: readonly Cell[]): void {
    const tapped = (event.target as Element).closest<HTMLElement>('[data-column]')?.dataset['column'];
    const document = card.findIndex(c => c.badge);
    this.store.pick({ row, column: tapped ? Number(tapped) : Math.max(document, 0) });
  }

  protected add(node: NodeRequest): void {
    const source = this.source();
    if (!source) return;
    this.store.setText(addColumn(this.store.text(), columnFor(this.store.text(), source, node.expr), node.name));
    this.store.run();
  }

  protected narrow(node: NodeRequest): void {
    const text = onlyRowsWith(this.store.text(), node.condition, this.source()?.call?.where ?? null);
    if (text === null) return;
    this.store.setText(text);
    this.store.run();
  }

  protected showEvents(traceId: string): void {
    const s = this.store;
    // The Logs page has the first three of the quick ranges; a longer one is given to it as dates.
    const short = s.preset() === '1d' || s.preset() === '3d' || s.preset() === '7d';
    const preset = s.preset();
    const from = preset === 'custom' ? s.customFrom() : fmtDateInput(quickRangeStart(preset));
    void this.router.navigate(['/events'], {
      queryParams: { filter: traceFilter(traceId), ...(short ? { preset } : { preset: 'custom', from, to: preset === 'custom' ? s.customTo() || null : null }) },
    });
  }

  protected showTrace(traceId: string): void {
    void this.router.navigate(['/traces'], { queryParams: { trace: traceId } });
  }

  protected readonly shortId = shortId;
}
