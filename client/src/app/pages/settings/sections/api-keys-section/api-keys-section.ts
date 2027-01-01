import {
  ChangeDetectionStrategy,
  Component,
  computed,
  inject,
  signal,
  OnInit,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { DatePipe } from '@angular/common';
import { LucideAngularModule } from 'lucide-angular';
import { SectionComponent, ModalComponent } from '../../../../shared/components/ui';
import { ApiService } from '../../../../core/services/api.service';
import { AuthService } from '../../../../core/services/auth.service';
import { ApiKeyDto, CreatedApiKeyDto, ApiKeyPermission, keyRightsWithin } from '../../../../core/models/auth.model';
import { SettingsDirtyService } from '../../settings-dirty.service';

const INGEST_ALL = ApiKeyPermission.Logs | ApiKeyPermission.Traces | ApiKeyPermission.Metrics;
const READ_ALL   = ApiKeyPermission.ReadLogs | ApiKeyPermission.ReadTraces | ApiKeyPermission.ReadMetrics;

@Component({
  selector: 'app-api-keys-section',
  imports: [LucideAngularModule, FormsModule, DatePipe, SectionComponent, ModalComponent],
  templateUrl: './api-keys-section.html',
  styleUrl: './api-keys-section.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ApiKeysSectionComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly auth = inject(AuthService);
  private readonly dirtyService = inject(SettingsDirtyService);

  /** The rights as the template names them. */
  readonly rights = {
    ingestLogs: ApiKeyPermission.Logs,       readLogs: ApiKeyPermission.ReadLogs,
    ingestTraces: ApiKeyPermission.Traces,   readTraces: ApiKeyPermission.ReadTraces,
    ingestMetrics: ApiKeyPermission.Metrics, readMetrics: ApiKeyPermission.ReadMetrics,
  } as const;

  /** The rights the user may give a key: those of what they may see themselves. All of them for an admin. */
  readonly mayGive = computed(() => keyRightsWithin(this.auth.permissions()));
  readonly mayGiveAll = computed(() => this.mayGive() === (INGEST_ALL | READ_ALL));

  readonly apiKeys = signal<ApiKeyDto[]>([]);
  /** Whether the list has a key that is not the user's to change. */
  readonly anyWider = computed(() => this.apiKeys().some(k => !this.within(k.permissions)));
  readonly loading = signal(false);
  readonly keyError = signal<string | null>(null);
  /** Why a key was not deleted, above the table it is still in. */
  readonly listError = signal<string | null>(null);
  readonly createdKey = signal<CreatedApiKeyDto | null>(null);
  readonly copied = signal(false);

  /** Modal + form state. `editing` holds the key being edited (null = create). */
  readonly modalOpen = signal(false);
  readonly saving = signal(false);
  readonly editing = signal<ApiKeyDto | null>(null);
  readonly newName = signal('');
  readonly newDescription = signal('');
  readonly newKeyManual = signal('');

  /** Per-signal ingest (write) + read scopes. */
  readonly ingestLogs = signal(true);
  readonly ingestTraces = signal(true);
  readonly ingestMetrics = signal(true);
  readonly readLogs = signal(false);
  readonly readTraces = signal(false);
  readonly readMetrics = signal(false);

  /**
   * Combined permission bit-set sent to the server; ≥ 1 scope required. Of what is ticked, only what
   * the user may give: their scopes can be narrowed while the form is open.
   */
  readonly newPermissions = computed(() => this.mayGive() & (
    (this.ingestLogs()    ? ApiKeyPermission.Logs        : 0) |
    (this.ingestTraces()  ? ApiKeyPermission.Traces      : 0) |
    (this.ingestMetrics() ? ApiKeyPermission.Metrics     : 0) |
    (this.readLogs()      ? ApiKeyPermission.ReadLogs    : 0) |
    (this.readTraces()    ? ApiKeyPermission.ReadTraces  : 0) |
    (this.readMetrics()   ? ApiKeyPermission.ReadMetrics : 0)));

  /** Dirty while the create form has input (edit mode is never a persisted-draft dirty). */
  readonly dirty = computed(() => !this.editing() && (
    this.newName().trim().length > 0 || this.newDescription().trim().length > 0 || this.newKeyManual().trim().length > 0));

  constructor() {
    this.dirtyService.track('api-keys', this.dirty);
  }

  ngOnInit(): void {
    this.loadApiKeys();
  }

  private loadApiKeys(): void {
    this.loading.set(true);
    this.api.getApiKeys().subscribe({
      next: k => { this.apiKeys.set(k); this.loading.set(false); },
      error: () => this.loading.set(false),
    });
  }

  /** Whether a key with these rights is the user's to give, to change and to delete. */
  within(permissions: number): boolean {
    return (permissions & ~this.mayGive()) === 0;
  }

  /** Whether the key in the form is given this right: what its box in the grid shows. */
  gives(right: number): boolean {
    return (this.newPermissions() & right) !== 0;
  }

  openCreateModal(): void {
    this.editing.set(null);
    this.resetForm();
    this.createdKey.set(null);
    this.keyError.set(null);
    this.modalOpen.set(true);
  }

  openEditModal(k: ApiKeyDto): void {
    this.editing.set(k);
    this.newName.set(k.name);
    this.newDescription.set(k.description);
    this.newKeyManual.set('');
    this.ingestLogs.set(!!(k.permissions & ApiKeyPermission.Logs));
    this.ingestTraces.set(!!(k.permissions & ApiKeyPermission.Traces));
    this.ingestMetrics.set(!!(k.permissions & ApiKeyPermission.Metrics));
    this.readLogs.set(!!(k.permissions & ApiKeyPermission.ReadLogs));
    this.readTraces.set(!!(k.permissions & ApiKeyPermission.ReadTraces));
    this.readMetrics.set(!!(k.permissions & ApiKeyPermission.ReadMetrics));
    this.createdKey.set(null);
    this.keyError.set(null);
    this.modalOpen.set(true);
  }

  closeCreateModal(): void {
    // Block closing while a key was just created (must be acknowledged).
    if (this.createdKey()) return;
    this.modalOpen.set(false);
    this.editing.set(null);
    this.resetForm();
    this.keyError.set(null);
  }

  save(): void {
    const name = this.newName().trim();
    if (!name) { this.keyError.set('Name is required.'); return; }
    if (this.newPermissions() === 0) { this.keyError.set('Select at least one permission.'); return; }
    this.keyError.set(null);
    this.saving.set(true);

    const edit = this.editing();
    if (edit) {
      this.api.updateApiKey(edit.id, {
        name, description: this.newDescription().trim(), permissions: this.newPermissions(),
      }).subscribe({
        next: () => {
          this.apiKeys.update(arr => arr.map(k => k.id === edit.id
            ? { ...k, name, description: this.newDescription().trim(), permissions: this.newPermissions() } : k));
          this.saving.set(false);
          this.modalOpen.set(false);
          this.editing.set(null);
          this.resetForm();
        },
        error: e => { this.keyError.set(e?.error?.error ?? 'Failed to update API key.'); this.saving.set(false); },
      });
      return;
    }

    this.api.createApiKey(name, this.newDescription().trim(), this.newPermissions(), this.newKeyManual().trim() || undefined)
      .subscribe({
        next: ck => {
          this.createdKey.set(ck);
          this.apiKeys.update(arr => [...arr, {
            id: ck.id, name: ck.name, description: ck.description, permissions: ck.permissions,
            keyPreview: ck.key.slice(0, 12) + '…', createdBy: ck.createdBy, createdAt: ck.createdAt,
          }]);
          this.saving.set(false);
          this.resetForm();
        },
        error: e => { this.keyError.set(e?.error?.error ?? 'Failed to create API key.'); this.saving.set(false); },
      });
  }

  acknowledgeCreatedKey(): void {
    this.createdKey.set(null);
    this.modalOpen.set(false);
  }

  copyCreatedKey(): void {
    const ck = this.createdKey();
    if (!ck) return;
    navigator.clipboard?.writeText(ck.key).then(() => {
      this.copied.set(true);
      setTimeout(() => this.copied.set(false), 1500);
    });
  }

  removeApiKey(id: string): void {
    this.listError.set(null);
    this.api.deleteApiKey(id).subscribe({
      next: () => this.apiKeys.update(arr => arr.filter(k => k.id !== id)),
      error: e => this.listError.set(e?.error?.error ?? 'Failed to delete API key.'),
    });
  }

  /** Human label for a key's permission bit-set (table column). */
  permLabel(perms: number): string {
    const ing: string[] = [];
    if (perms & ApiKeyPermission.Logs)    ing.push('Logs');
    if (perms & ApiKeyPermission.Traces)  ing.push('Traces');
    if (perms & ApiKeyPermission.Metrics) ing.push('Metrics');
    const rd: string[] = [];
    if (perms & ApiKeyPermission.ReadLogs)    rd.push('Logs');
    if (perms & ApiKeyPermission.ReadTraces)  rd.push('Traces');
    if (perms & ApiKeyPermission.ReadMetrics) rd.push('Metrics');

    const parts: string[] = [];
    if (ing.length) parts.push('Ingest ' + ((perms & INGEST_ALL) === INGEST_ALL ? 'all' : ing.join('/')));
    if (rd.length)  parts.push('Read ' + ((perms & READ_ALL) === READ_ALL ? 'all' : rd.join('/')));
    return parts.length ? parts.join(' · ') : 'None';
  }

  private resetForm(): void {
    this.newName.set('');
    this.newDescription.set('');
    this.newKeyManual.set('');
    // A new key writes every signal its maker may give; reading is asked for.
    this.ingestLogs.set(this.within(ApiKeyPermission.Logs));
    this.ingestTraces.set(this.within(ApiKeyPermission.Traces));
    this.ingestMetrics.set(this.within(ApiKeyPermission.Metrics));
    this.readLogs.set(false);
    this.readTraces.set(false);
    this.readMetrics.set(false);
  }
}
