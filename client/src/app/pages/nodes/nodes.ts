import { ChangeDetectionStrategy, Component, computed, inject, OnInit, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { ApiService } from '../../core/services/api.service';
import { NodeDto } from '../../core/models/node.model';
import { EmptyStateComponent, PageHeaderComponent } from '../../shared/components/ui';

@Component({
  selector: 'app-nodes',
  imports: [DatePipe, EmptyStateComponent, PageHeaderComponent],
  templateUrl: './nodes.html',
  styleUrl: './nodes.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class NodesComponent implements OnInit {
  private readonly api = inject(ApiService);

  readonly nodes = signal<NodeDto[]>([]);
  readonly state = signal<'loading' | 'failed' | 'read'>('loading');

  /** No cluster at all: a node of one always lists itself. */
  readonly noCluster = computed(() => this.state() === 'read' && this.nodes().length === 0);

  /** Replication is on, as `config.yml` ships, and no other node has been heard from. */
  readonly alone = computed(() => this.nodes().length > 0 && this.nodes().every(n => n.local));

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.state.set('loading');
    this.api.getNodes().subscribe({
      next: list => {
        this.nodes.set(list);
        this.state.set('read');
      },
      error: () => this.state.set('failed'),
    });
  }
}
