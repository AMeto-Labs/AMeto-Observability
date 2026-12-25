import {
  ChangeDetectionStrategy, Component, DestroyRef, TemplateRef, ViewContainerRef, computed, inject, input, output, signal, viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NgTemplateOutlet } from '@angular/common';
import { LucideAngularModule } from 'lucide-angular';

import { ViewportService } from '../../../../core/services/viewport.service';
import { BottomSheetComponent } from '../../../../shared/components/bottom-sheet/bottom-sheet';
import { DocumentViewComponent, DocumentViewState } from '../../../../shared/components/document-view/document-view';
import { JsonViewerActions, JvMenuRequest } from '../../../../shared/components/json-viewer/json-viewer.actions';
import { ContextMenuService, OverlayPanelRef } from '../../../../shared/services/overlay';
import { copyToClipboard } from '../../../../shared/utils/clipboard';
import { PropDocument, documentOf, propDocument } from '../../../../shared/utils/document-tree';
import { writeExactJson } from '../../../../shared/utils/exact-json';
import { cellOf, shortId, textOf } from '../../util/query-cells';

/** A value of the answer and where it came from. */
export interface OpenValue {
  readonly column: string;
  /** From 1, as the table numbers its rows. */
  readonly row: number;
  readonly value: unknown;
  /** The field the value was read from, as the query wrote it; null when the page cannot tell. */
  readonly source: string | null;
  readonly traceId: string | null;
}

/** A node of the open document, asked for as a column or as a condition. */
export interface NodeRequest {
  readonly name: string;
  readonly expr: string;
  readonly condition: string;
}

/**
 * One value of the table, whole: a document as a tree, the nodes of which go back into the query
 * (canvas, «Консоль запросов»). Beside the table on a desktop, over it on a phone.
 */
@Component({
  selector: 'app-query-value',
  imports: [NgTemplateOutlet, LucideAngularModule, DocumentViewComponent, BottomSheetComponent],
  providers: [JsonViewerActions],
  templateUrl: './query-value.html',
  styleUrl: './query-value.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.phone]': 'viewport.phone()', '[class.touch]': 'viewport.coarse()' },
})
export class QueryValueComponent {
  readonly open = input.required<OpenValue>();
  /** Whether the reader may see the logs, and the traces. */
  readonly logs = input<boolean>(true);
  readonly traces = input<boolean>(true);
  /** What a row was read from: an `event`, a `span`. */
  readonly of = input('event');
  /** Whether "only rows with this value" can be written for this query. */
  readonly narrowable = input<boolean>(true);
  readonly closed = output<void>();
  readonly addColumn = output<NodeRequest>();
  readonly onlyRows = output<NodeRequest>();
  readonly showEvents = output<string>();
  readonly showTrace = output<string>();

  protected readonly viewport = inject(ViewportService);
  private readonly views = inject(DocumentViewState);
  private readonly menus = inject(ContextMenuService);
  private readonly container = inject(ViewContainerRef);
  private readonly template = viewChild.required<TemplateRef<unknown>>('menu');

  protected readonly path = computed(() => this.open().source ?? this.open().column);
  /** On a phone the rows are out of sight, and a trace says more than a number. */
  protected readonly under = computed(() => { const { traceId, row } = this.open(); return traceId ? `trace ${shortId(traceId)}` : `row ${row}`; });
  protected readonly text = computed(() => {
    const value = this.open().value;
    return value !== null && typeof value === 'object' ? writeExactJson(value, 2) : textOf(value);
  });
  protected readonly doc = computed<PropDocument | null>(() => {
    const { value } = this.open();
    if (typeof value === 'string') return propDocument(value, this.path());
    const document = documentOf(value, this.path());
    return document && { state: 'whole', format: 'json', document };
  });
  protected readonly badge = computed(() => this.doc()?.format ?? null);
  protected readonly mode  = computed(() => this.views.mode(this.path()));
  /** The same as in the table where the value reads differently there: a time in the reader's zone. */
  protected readonly also = computed(() => {
    const cell = cellOf(this.open().value);
    return !this.doc() && !cell.trace && !cell.absent && cell.text !== this.text() && this.text().length < 40 ? cell.text : null;
  });
  protected readonly copied = signal(false);

  protected readonly node = signal<JvMenuRequest | null>(null);
  private menu: OverlayPanelRef | null = null;

  constructor() {
    const actions = inject(JsonViewerActions);
    actions.menu.pipe(takeUntilDestroyed()).subscribe(request => this.openMenu(request));
    inject(DestroyRef).onDestroy(() => this.menu?.close());
  }

  protected setMode(mode: 'tree' | 'text'): void { this.views.setMode(this.path(), mode); }

  protected async copy(): Promise<void> {
    await copyToClipboard(this.text());
    this.copied.set(true);
    setTimeout(() => this.copied.set(false), 1200);
  }

  /** What the node goes into the query as; null for one the page or the language has no way to. */
  protected readonly target = computed<NodeRequest | null>(() => {
    const node   = this.node();
    const target = node?.doc?.target;
    if (!node || !target || !this.open().source) return null;
    // The last word of the path: `/Reply/Balance/@Currency`, `.order.amount`, `*[local-name()="Code"]`.
    const last = node.path.match(/[A-Za-z_][\w-]*/g)?.at(-1) ?? 'value';
    return { name: last, expr: target.expr, condition: target.condition(false) };
  });

  private openMenu(request: JvMenuRequest): void {
    this.menu?.close();
    this.node.set(request);
    if (this.viewport.phone()) return;   // the sheet in the template shows itself
    const menu = this.menus.open({
      template: this.template(), viewContainerRef: this.container, origin: request.origin, x: request.x, y: request.y,
    });
    this.menu = menu;
    void menu.closed.then(() => { if (this.menu === menu) { this.menu = null; this.node.set(null); } });
  }

  protected act(what: 'column' | 'rows' | 'value' | 'path'): void {
    const node   = this.node();
    const target = this.target();
    this.closeMenu();
    if (!node) return;
    switch (what) {
      case 'column': if (target) this.addColumn.emit(target); break;
      case 'rows':   if (target) this.onlyRows.emit(target); break;
      case 'value':  void copyToClipboard(String(node.rawValue)); break;
      case 'path':   void copyToClipboard(node.path); break;
    }
  }

  protected closeMenu(): void {
    this.menu?.close();
    this.node.set(null);
  }
}
