import { ChangeDetectionStrategy, Component, computed, inject, signal, viewChild, ElementRef, afterRenderEffect } from '@angular/core';
import { CdkConnectedOverlay, CdkOverlayOrigin } from '@angular/cdk/overlay';
import { CdkDrag, CdkDragHandle, CdkDropList, moveItemInArray } from '@angular/cdk/drag-drop';
import { LucideAngularModule } from 'lucide-angular';
import { EventsStore } from '../../store/events.store';
import { DEFAULT_COLUMNS, EVENT_FIELDS, validColumn, columnLabel } from '../../store/event-columns';

@Component({
  selector: 'app-event-columns',
  imports: [CdkDrag, CdkDragHandle, CdkDropList, CdkConnectedOverlay, CdkOverlayOrigin, LucideAngularModule],
  templateUrl: './event-columns.html',
  styleUrl: './event-columns.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EventColumnsComponent {
  readonly store = inject(EventsStore);
  readonly open = signal(false);
  readonly search = signal('');
  readonly defaults = DEFAULT_COLUMNS;
  readonly selected = computed(() => new Set(this.store.columns()));
  private readonly searchBox = viewChild<ElementRef<HTMLInputElement>>('searchBox');
  constructor() {
    afterRenderEffect(() => this.searchBox()?.nativeElement.focus());
  }
  readonly label = columnLabel;
  readonly visibleFields = computed(() => EVENT_FIELDS.filter(field =>
    !this.selected().has(field.id) && field.label.toLowerCase().includes(this.search().trim().toLowerCase())));
  readonly properties = computed(() => {
    const query = this.search().trim().toLowerCase();
    return this.store.knownPropPaths().filter(path =>
      !this.selected().has('prop:' + path) && validColumn('prop:' + path) && path.toLowerCase().includes(query));
  });

  toggle(id: string): void {
    const ids = [...this.store.columns()];
    const index = ids.indexOf(id);
    if (index >= 0) ids.splice(index, 1);
    else if (ids.at(-1) === 'message') ids.splice(-1, 0, id);
    else ids.push(id);
    this.store.setColumns(ids);
  }

  move(from: number, to: number): void {
    const ids = [...this.store.columns()];
    if (from === to || to < 0 || to >= ids.length) return;
    moveItemInArray(ids, from, to);
    this.store.setColumns(ids);
  }

  close(): void {
    this.open.set(false);
    this.search.set('');
  }
}
