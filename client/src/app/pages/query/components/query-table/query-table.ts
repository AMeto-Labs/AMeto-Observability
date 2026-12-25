import { CdkFixedSizeVirtualScroll, CdkVirtualForOf, CdkVirtualScrollViewport } from '@angular/cdk/scrolling';
import { ChangeDetectionStrategy, Component, computed, effect, input, output, signal, untracked, viewChild } from '@angular/core';

import { QueryTableDto } from '../../../../core/models/query.model';
import { cellOf, layoutOf } from '../../util/query-cells';
import { PickedCell } from '../../store/query.store';

export const ROW_HEIGHT = 24;

/**
 * The rows of an answer. There may be ten thousand of them, so only those on the screen are drawn;
 * the columns are laid out from the answer, and one grid is said for the head and for every row.
 * A cell is chosen with a click or with the arrows, and shows its value whole beside the table.
 */
@Component({
  selector: 'app-query-table',
  imports: [CdkVirtualScrollViewport, CdkFixedSizeVirtualScroll, CdkVirtualForOf],
  templateUrl: './query-table.html',
  styleUrl: './query-table.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QueryTableComponent {
  readonly table = input.required<QueryTableDto>();
  readonly picked = input<PickedCell | null>(null);
  readonly pick = output<PickedCell | null>();

  protected readonly rowHeight = ROW_HEIGHT;
  private readonly viewport = viewChild(CdkVirtualScrollViewport);

  protected readonly columns = computed(() => layoutOf(this.table()));
  protected readonly grid = computed(() => `${NUMBERS_WIDTH}px ${this.columns().map(c => c.grows ? `minmax(${c.width}px, 1fr)` : `${c.width}px`).join(' ')}`);
  /** A row says its width itself: made as wide as its content, every row would have columns of its own. */
  protected readonly width = computed(() => this.columns().reduce((sum, c) => sum + c.width, NUMBERS_WIDTH));
  protected readonly rows = computed(() => this.table().rows.map((_, i) => i));

  /** The drawn cells of a row, made when it comes on the screen and kept while the answer is here. */
  private readonly drawn = computed(() => { this.table(); return new Map<number, ReturnType<typeof cellOf>[]>(); });
  protected readonly left = signal(0);

  constructor() {
    effect(() => {
      this.table();
      untracked(() => this.viewport()?.scrollToIndex(0));
    });
  }

  protected cells(row: number) {
    const drawn = this.drawn();
    let cells = drawn.get(row);
    if (!cells) drawn.set(row, cells = this.table().columns.map((_, c) => cellOf(this.table().rows[row][c])));
    return cells;
  }

  protected scrolled(e: Event): void { this.left.set((e.target as HTMLElement).scrollLeft); }

  protected choose(row: number, column: number): void {
    const now = this.picked();
    this.pick.emit(now?.row === row && now.column === column ? null : { row, column });
  }

  protected keydown(e: KeyboardEvent): void {
    const now = this.picked();
    const step = { ArrowDown: [1, 0], ArrowUp: [-1, 0], ArrowRight: [0, 1], ArrowLeft: [0, -1] }[e.key];
    if (!step) return;
    e.preventDefault();
    const row    = now ? clamp(now.row + step[0], this.table().rows.length) : 0;
    const column = now ? clamp(now.column + step[1], this.table().columns.length) : 0;
    this.pick.emit({ row, column });
    this.reveal(row);
  }

  private reveal(row: number): void {
    const view = this.viewport();
    if (!view) return;
    const top    = view.measureScrollOffset('top');
    const height = view.getViewportSize();
    if (row * ROW_HEIGHT < top) view.scrollToOffset(row * ROW_HEIGHT);
    else if ((row + 1) * ROW_HEIGHT > top + height) view.scrollToOffset((row + 1) * ROW_HEIGHT - height);
  }
}

const NUMBERS_WIDTH = 44;

const clamp = (i: number, count: number) => Math.min(Math.max(i, 0), Math.max(count - 1, 0));
