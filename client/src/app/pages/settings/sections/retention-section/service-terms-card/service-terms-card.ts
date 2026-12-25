import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';
import { format } from 'date-fns';
import { SectionComponent } from '../../../../../shared/components/ui';
import { ApiService } from '../../../../../core/services/api.service';
import { AuthService } from '../../../../../core/services/auth.service';
import { RetentionDto } from '../../../../../core/models/retention.model';
import { ServiceTermsRow, ServiceTermsStatus } from '../../../../../core/models/service-terms.model';
import { fmtNum } from '../../../../../shared/utils/format';

/** `RetentionMath.MaxDays` on the server: 100 years, how "keep forever" is spelled. */
const MAX_DAYS = 36_500;

/** The service the server writes its record of AI calls under (`ReservedServices.AiAudit`). */
const AI_AUDIT_SERVICE = 'ameto-mcp';

type DaysKey = Exclude<keyof ServiceTermsRow, 'service'>;

interface Level {
  key: DaysKey;
  name: string;
  short: string;
  dot: string;
}

const LEVELS: readonly Level[] = [
  { key: 'verboseDays',     name: 'Verbose',     short: 'VRB', dot: 'dot-v' },
  { key: 'debugDays',       name: 'Debug',       short: 'DBG', dot: 'dot-d' },
  { key: 'informationDays', name: 'Information', short: 'INF', dot: 'dot-i' },
  { key: 'warningDays',     name: 'Warning',     short: 'WRN', dot: 'dot-w' },
  { key: 'errorDays',       name: 'Error',       short: 'ERR', dot: 'dot-e' },
  { key: 'fatalDays',       name: 'Fatal',       short: 'FTL', dot: 'dot-f' },
];

/** A row as the form holds it: each cell is the text typed there, empty for "the level's term". */
interface FormRow {
  service: string;
  cells: readonly string[];
  /** What the service has stored; nothing to say for a row that is not saved yet. */
  stored: string;
  oldest: string;
}

/** The days a cell's text means: a whole number of 1…36 500, `null` when empty, `undefined` when neither. */
export function daysOf(text: string): number | null | undefined {
  const t = text.trim();
  if (t === '') return null;
  if (!/^\d{1,5}$/.test(t)) return undefined;
  const days = Number(t);
  return days >= 1 && days <= MAX_DAYS ? days : undefined;
}

/**
 * Settings → Retention, the card "Terms by service": the services that keep their log events for
 * their own number of days, level by level. An empty cell uses the retention policy's term, shown
 * there as the placeholder. Its unsaved edits are read by the section it sits in (`dirty`).
 */
@Component({
  selector: 'app-service-terms-card',
  imports: [LucideAngularModule, SectionComponent],
  templateUrl: './service-terms-card.html',
  styleUrl: './service-terms-card.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ServiceTermsCardComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly auth = inject(AuthService);

  /** The retention policy as the card above shows it: what an empty cell uses. */
  readonly policy = input<RetentionDto | null>(null);

  /** Only an administrator may change the table: the server refuses anybody else. */
  readonly canEdit = this.auth.isAdmin;

  readonly levels = LEVELS;
  readonly auditService = AI_AUDIT_SERVICE;

  readonly loaded = signal(false);
  readonly loadFailed = signal(false);
  /** The saved table could not be read by the server: nothing is removed for a term until it is saved again. */
  readonly unreadable = signal(false);
  readonly saving = signal(false);
  /** Why the last save, or the last service to add, was refused. */
  readonly error = signal<string | null>(null);
  /** The cell the refusal names: `row` in the table's order, `level` in the levels'. */
  readonly invalid = signal<{ row: number; level: number } | null>(null);

  readonly rows = signal<readonly FormRow[]>([]);
  readonly newService = signal('');
  /** Services seen lately, for the name field to offer. */
  private readonly known = signal<readonly string[]>([]);

  /** The table as last loaded or saved. */
  private readonly saved = signal<string | null>(null);

  readonly dirty = computed(() => {
    const s = this.saved();
    return s !== null && s !== snapshot(this.rows());
  });

  /** What an empty cell shows: the level's days in the policy. */
  readonly inherited = computed(() => {
    const p = this.policy();
    return LEVELS.map(l => (p ? String(p[l.key]) : ''));
  });

  /** The known services that are not in the table yet. */
  readonly suggestions = computed(() => {
    const listed = new Set(this.rows().map(r => r.service));
    return this.known().filter(s => !listed.has(s));
  });

  ngOnInit(): void {
    this.api.getServiceTerms().subscribe({
      next: s => this.take(s),
      error: () => this.loadFailed.set(true),
    });
    // The field takes any name; the list only saves typing one.
    this.api.getServiceNames().subscribe({
      next: names => this.known.set(names),
      error: () => { /* no list to offer */ },
    });
  }

  setCell(row: number, level: number, text: string): void {
    this.rows.update(rows => rows.map((r, i) =>
      i === row ? { ...r, cells: r.cells.map((c, l) => (l === level ? text : c)) } : r));
    const bad = this.invalid();
    if (bad && bad.row === row && bad.level === level) this.invalid.set(null);
  }

  add(): void {
    const name = this.newService().trim();
    if (!name) return;
    if (this.rows().some(r => r.service === name)) {
      this.error.set(`${name} is already in the table.`);
      return;
    }
    this.rows.update(rows => [...rows, { service: name, cells: LEVELS.map(() => ''), stored: '—', oldest: '—' }]);
    this.newService.set('');
    this.error.set(null);
  }

  remove(row: number): void {
    this.rows.update(rows => rows.filter((_, i) => i !== row));
    this.invalid.set(null);
    this.error.set(null);
  }

  save(): void {
    const rows = this.rows();
    const table: ServiceTermsRow[] = [];
    // Said here by the cell's own name; the server refuses the same, by its index.
    for (const [i, r] of rows.entries()) {
      const days = r.cells.map(daysOf);
      const bad = days.indexOf(undefined);
      if (bad >= 0) {
        this.invalid.set({ row: i, level: bad });
        this.error.set(`${r.service}: ${LEVELS[bad].name} takes 1–36 500 days, or nothing to use the term above.`);
        return;
      }
      const row: ServiceTermsRow = {
        service: r.service, verboseDays: null, debugDays: null, informationDays: null,
        warningDays: null, errorDays: null, fatalDays: null,
      };
      LEVELS.forEach((l, k) => (row[l.key] = days[k] ?? null));
      table.push(row);
    }

    this.saving.set(true);
    this.error.set(null);
    this.invalid.set(null);
    this.api.putServiceTerms(table).subscribe({
      next: saved => { this.take(saved); this.saving.set(false); },
      error: e => {
        this.error.set(e?.error?.error ?? 'Failed to save the terms by service.');
        this.invalid.set(cellOf(e?.error?.field));
        this.saving.set(false);
      },
    });
  }

  private take(s: ServiceTermsStatus): void {
    const rows = s.services.map<FormRow>(r => ({
      service: r.service,
      cells: LEVELS.map(l => (r[l.key] === null || r[l.key] === undefined ? '' : String(r[l.key]))),
      stored: fmtNum(r.storedEvents),
      oldest: r.oldestEvent ? format(new Date(r.oldestEvent), 'd MMM yyyy') : '—',
    }));
    this.rows.set(rows);
    this.saved.set(snapshot(rows));
    this.unreadable.set(s.unreadable);
    this.loaded.set(true);
  }
}

/** What of the form is the table: the services in their order, each cell as the days it means. */
function snapshot(rows: readonly FormRow[]): string {
  return JSON.stringify(rows.map(r => [r.service, ...r.cells.map(c => c.trim())]));
}

/** `services[2].warningDays`, as the server names a refused cell, in the form's own terms. */
function cellOf(field: unknown): { row: number; level: number } | null {
  const m = typeof field === 'string' ? /^services\[(\d+)\]\.(\w+)$/.exec(field) : null;
  if (!m) return null;
  const level = LEVELS.findIndex(l => l.key === m[2]);
  return level < 0 ? null : { row: Number(m[1]), level };
}
