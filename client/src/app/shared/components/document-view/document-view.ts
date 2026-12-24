import { ChangeDetectionStrategy, Component, Injectable, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

import { copyToClipboard } from '../../utils/clipboard';
import { DocNode, PropDocument, TextDocument, readDocument } from '../../utils/document-tree';
import { JsonViewerActions } from '../json-viewer/json-viewer.actions';

/** Lines a document opens with: its first levels, as far as they fit; the rest stays folded. */
const OPENING_LINES = 40;
/** Children of one node drawn at a time, so that a list of thousands does not stop the page. */
const CHILDREN_AT_ONCE = 200;

type Mode = 'tree' | 'text';

/**
 * How the documents were left, by property: a reader who folds `Headers`, or reads `Body` as text,
 * wants it so in the next event too. For as long as the page is open.
 */
@Injectable({ providedIn: 'root' })
export class DocumentViewState {
  private readonly folded = signal<ReadonlyMap<string, boolean>>(new Map());
  private readonly modes  = signal<ReadonlyMap<string, Mode>>(new Map());

  isOpen(path: string, byDefault: boolean): boolean { return this.folded().get(path) ?? byDefault; }
  setOpen(path: string, open: boolean): void { this.folded.update(m => new Map(m).set(path, open)); }
  mode(path: string): Mode { return this.modes().get(path) ?? 'tree'; }
  setMode(path: string, mode: Mode): void { this.modes.update(m => new Map(m).set(path, mode)); }
}

type Line =
  | { readonly kind: 'node'; readonly key: string; readonly depth: number; readonly node: DocNode; readonly inner: boolean; readonly open: boolean }
  | { readonly kind: 'more'; readonly key: string; readonly depth: number; readonly node: DocNode; readonly left: number };

/**
 * A JSON or XML document a text property holds (canvas, «JSON и XML в событии — сразу деревом»):
 * one line when folded, and a tree or the text itself when open. Every node has the menu of a
 * property, through the same {@link JsonViewerActions} channel as a node of the JSON viewer.
 */
@Component({
  selector: 'app-document-view',
  imports: [LucideAngularModule],
  templateUrl: './document-view.html',
  styleUrl: './document-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DocumentViewComponent {
  /** The property's text, as it was logged. */
  readonly text = input.required<string>();
  /** The property's path in the filter language. */
  readonly path = input.required<string>();
  readonly doc = input.required<PropDocument>();
  /** Open until the reader folds it. */
  readonly opened = input<boolean>(false);
  /** Off where the host has the badge, the Tree / Text switch and the copy button in a head of its own. */
  readonly head = input<boolean>(true);
  /** The icon of the node menus — the one the host's own rows have. */
  readonly menuIcon = input<string>('list-filter');

  protected readonly actions = inject(JsonViewerActions, { optional: true });
  private readonly state = inject(DocumentViewState);

  protected readonly badge = computed(() => this.doc().format.toUpperCase());
  protected readonly open  = computed(() => !this.head() || this.state.isOpen(this.path(), this.opened()));
  protected readonly mode  = computed(() => this.state.mode(this.path()));
  protected readonly preview = computed(() => this.text().slice(0, 300).replace(/\s+/g, ' ').trim());
  protected readonly size = computed(() => {
    const kb = this.text().length / 1024;
    return kb >= 1024 ? `${(kb / 1024).toFixed(1)} MB` : `${Math.round(kb)} KB`;
  });

  /** The document read; null while a large one has not been asked for. */
  protected readonly document = linkedSignal<PropDocument, TextDocument | null>({
    source: this.doc,
    computation: doc => doc.state === 'whole' ? doc.document : null,
  });
  /** A large text was asked for and is no whole document after all. */
  protected readonly unreadable = linkedSignal<string, boolean>({ source: this.text, computation: () => false });
  protected readonly copied = signal(false);

  /** The nodes unfolded: the first levels of a new document, then as the reader leaves them. */
  private readonly unfolded = linkedSignal<TextDocument | null, ReadonlySet<string>>({
    source: this.document,
    computation: document => document ? opening(document.roots) : new Set(),
  });
  /** How many children a long node shows. */
  private readonly shown = linkedSignal<TextDocument | null, ReadonlyMap<string, number>>({
    source: this.document,
    computation: () => new Map(),
  });

  protected readonly lines = computed<readonly Line[]>(() => {
    const lines: Line[] = [];
    const unfolded = this.unfolded();
    const add = (nodes: readonly DocNode[], depth: number): void => {
      for (const node of nodes) {
        const inner = node.value === null;
        const open  = inner && unfolded.has(node.id);
        lines.push({ kind: 'node', key: node.id, depth, node, inner, open });
        if (!open) continue;
        const children = node.children();
        const limit    = this.shown().get(node.id) ?? CHILDREN_AT_ONCE;
        add(children.slice(0, limit), depth + 1);
        if (children.length > limit) {
          lines.push({ kind: 'more', key: `${node.id} …`, depth: depth + 1, node, left: children.length - limit });
        }
      }
    };
    add(this.document()?.roots ?? [], 0);
    return lines;
  });

  protected toggle(e: Event): void {
    e.stopPropagation();
    this.state.setOpen(this.path(), !this.open());
  }

  protected setMode(e: Event, mode: Mode): void {
    e.stopPropagation();
    this.state.setMode(this.path(), mode);
  }

  protected toggleNode(e: Event, node: DocNode): void {
    e.stopPropagation();
    this.unfolded.update(set => {
      const next = new Set(set);
      if (!next.delete(node.id)) next.add(node.id);
      return next;
    });
  }

  protected showMore(e: Event, node: DocNode): void {
    e.stopPropagation();
    this.shown.update(m => new Map(m).set(node.id, (m.get(node.id) ?? CHILDREN_AT_ONCE) + CHILDREN_AT_ONCE));
  }

  protected readLarge(e: Event): void {
    e.stopPropagation();
    const document = readDocument(this.text(), this.path());
    this.document.set(document);
    this.unreadable.set(!document);
  }

  protected async copy(e: Event): Promise<void> {
    e.stopPropagation();
    await copyToClipboard(this.text());
    this.copied.set(true);
    setTimeout(() => this.copied.set(false), 1200);
  }

  protected full(e: Event): void {
    e.stopPropagation();
    this.actions?.showFull(this.path(), this.document()?.pretty() ?? this.text());
  }

  protected openMenu(e: MouseEvent, node: DocNode): void {
    e.stopPropagation();
    e.preventDefault();
    this.actions?.open({
      path: node.target?.expr ?? node.name,
      rawValue: node.source(),
      isContainer: node.value === null,
      x: e.clientX, y: e.clientY,
      origin: e.currentTarget as Element,
      doc: { target: node.target },
    });
  }
}

/** The nodes to open a document with: level by level, while all it shows fits in {@link OPENING_LINES}. */
function opening(roots: readonly DocNode[]): Set<string> {
  const open = new Set<string>();
  let lines  = roots.length;
  let level  = roots;
  while (level.length > 0) {
    const next: DocNode[] = [];
    for (const node of level) {
      if (node.value !== null) continue;
      const children = node.children();
      // The only root opens whatever it holds: a tree of one folded line says nothing.
      if (lines + children.length > OPENING_LINES && !(level === roots && roots.length === 1)) continue;
      open.add(node.id);
      lines += children.length;
      next.push(...children);
    }
    level = next;
  }
  return open;
}
