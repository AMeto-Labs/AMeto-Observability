import {
  Component, signal, computed, inject, OnInit, OnDestroy,
  ChangeDetectionStrategy,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { format } from 'date-fns';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import {
  AlertRule, AlertStateSnapshot, AlertHistoryEntry, AlertSilence, AlertSource, AlertSeverity, AlertComparator,
  AlertPreviewResult, MaintenanceWindow, AlertGroupState,
} from '../../core/models/alert.model';
import { measureText, ruleToRequest } from './rule-draft';

/**
 * The preview's verdict. A `null` value means the window holds no finite value (every point NaN or
 * infinite, #92): the server evaluates nothing and leaves the rule's state alone, so the preview
 * claims no verdict either — "ok" there read as "this rule would resolve".
 */
export function previewVerdict(p: AlertPreviewResult): string {
  return p.value == null ? 'no data' : p.wouldFire ? 'WOULD FIRE' : 'ok';
}

interface MaintDraft { name: string; days: boolean[]; startTime: string; durationMinutes: number; maxSeverity: string; }

type Tab = 'rules' | 'history' | 'silences';

/**
 * Alerts: the rules with their live state — a rule split by groups shows its groups, each with its
 * own acknowledgement and silence — the history of firings and resolves, and the silences and
 * maintenance windows. A rule is edited on a page of its own (see RuleEditorComponent).
 */
@Component({
  selector: 'app-signals-page',
  imports: [FormsModule, LucideAngularModule],
  templateUrl: './signals.html',
  styleUrl: './signals.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SignalsPageComponent implements OnInit, OnDestroy {
  private api = inject(ApiService);
  private router = inject(Router);
  private auth = inject(AuthService);

  /** Rules are an admin's to write; silences and acknowledgements a manager's. */
  readonly canWrite = this.auth.isAdmin;
  readonly canOperate = this.auth.isManager;

  tab      = signal<Tab>('rules');
  loading  = signal(false);
  rules    = signal<AlertRule[]>([]);
  states   = signal<Record<string, AlertStateSnapshot>>({});
  history  = signal<AlertHistoryEntry[]>([]);
  silences = signal<AlertSilence[]>([]);
  maintenance = signal<MaintenanceWindow[]>([]);
  maintDraft: MaintDraft = this.blankMaint();
  readonly dayLabels = ['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'];

  /** Rules whose groups the user folded or unfolded; the rest follow their state (see groupsOpen). */
  private readonly toggled = signal<ReadonlySet<string>>(new Set());

  private readonly comparators: { v: AlertComparator; label: string }[] = [
    { v: 'GreaterThan', label: '>' }, { v: 'GreaterOrEqual', label: '≥' },
    { v: 'LessThan', label: '<' }, { v: 'LessOrEqual', label: '≤' },
  ];

  firingCount = computed(() =>
    Object.values(this.states()).filter(s => s.state === 'Firing').length);

  private _poll: ReturnType<typeof setInterval> | null = null;

  ngOnInit() {
    this.reload();
    this._poll = setInterval(() => this.refreshState(), 15_000);
  }
  ngOnDestroy() { if (this._poll) clearInterval(this._poll); }

  setTab(t: Tab) {
    this.tab.set(t);
    if (t === 'history') this.loadHistory();
    if (t === 'silences') { this.loadSilences(); this.loadMaintenance(); }
  }

  reload() {
    this.loading.set(true);
    this.api.getAlerts().subscribe({
      next: r => { this.rules.set(r); this.loading.set(false); this.refreshState(); },
      error: () => this.loading.set(false),
    });
  }
  private refreshState() {
    this.api.getAlertState().subscribe(s => {
      const map: Record<string, AlertStateSnapshot> = {};
      for (const x of s) map[x.ruleId] = x;
      this.states.set(map);
    });
  }
  loadHistory() { this.api.getAlertHistory(200).subscribe(h => this.history.set(h)); }
  loadSilences() { this.api.getAlertSilences().subscribe(s => this.silences.set(s)); }
  loadMaintenance() { this.api.getMaintenance().subscribe(m => this.maintenance.set(m)); }

  // ── Editing — on the rule's own page ────────────────────────────────────────
  newRule() { void this.router.navigate(['/signals/rules/new']); }
  edit(r: AlertRule) { void this.router.navigate(['/signals/rules', r.id]); }

  /** The rule sent back whole, one field changed — nothing the list does not show is lost. */
  toggleEnabled(r: AlertRule) {
    this.api.updateAlert(r.id, { ...ruleToRequest(r), enabled: !r.enabled }).subscribe(() => this.reload());
  }
  remove(r: AlertRule) {
    if (!confirm(`Delete rule "${r.name}"?`)) return;
    this.api.deleteAlert(r.id).subscribe(() => this.reload());
  }

  // ── Maintenance windows ─────────────────────────────────────────────────────
  private blankMaint(): MaintDraft {
    return { name: '', days: [true, true, true, true, true, true, true], startTime: '02:00', durationMinutes: 60, maxSeverity: '' };
  }
  toggleMaintDay(i: number) { this.maintDraft.days[i] = !this.maintDraft.days[i]; }
  addMaintenance() {
    const d = this.maintDraft;
    if (!d.name.trim()) return;
    const [h, m] = d.startTime.split(':').map(Number);
    const w: MaintenanceWindow = {
      id: '', name: d.name.trim(), enabled: true,
      daysOfWeek: d.days.reduce((mask, on, i) => on ? mask | (1 << i) : mask, 0) || 127,
      startMinuteUtc: (h || 0) * 60 + (m || 0),
      durationMinutes: +d.durationMinutes || 60,
      maxSeverity: d.maxSeverity ? (d.maxSeverity as AlertSeverity) : null,
    };
    this.api.createMaintenance(w).subscribe(() => { this.maintDraft = this.blankMaint(); this.loadMaintenance(); });
  }
  removeMaintenance(id: string) { this.api.deleteMaintenance(id).subscribe(() => this.loadMaintenance()); }

  maintSchedule(w: MaintenanceWindow): string {
    const days = this.maintDaysLabel(w.daysOfWeek);
    const end = (w.startMinuteUtc + w.durationMinutes) % 1440;
    return `${days} · ${this.fmtMin(w.startMinuteUtc)}–${this.fmtMin(end)} UTC`;
  }
  private maintDaysLabel(mask: number): string {
    if (mask === 127) return 'Every day';
    if (mask === 0b0111110) return 'Weekdays';
    if (mask === 0b1000001) return 'Weekends';
    return this.dayLabels.filter((_, i) => mask & (1 << i)).join(' ');
  }
  private fmtMin(m: number): string {
    return `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
  }
  maintActive(w: MaintenanceWindow): boolean {
    if (!w.enabled) return false;
    const now = new Date();
    const nowMin = now.getUTCHours() * 60 + now.getUTCMinutes();
    const nowDow = now.getUTCDay();
    for (let off = 0; off <= 1; off++) {
      const startDow = (nowDow - off + 7) % 7;
      if (!(w.daysOfWeek & (1 << startDow))) continue;
      const elapsed = nowMin + off * 1440 - w.startMinuteUtc;
      if (elapsed >= 0 && elapsed < w.durationMinutes) return true;
    }
    return false;
  }
  maintSevLabel(w: MaintenanceWindow): string { return w.maxSeverity ? `≤ ${w.maxSeverity}` : 'all'; }

  // ── Rule rows ───────────────────────────────────────────────────────────────
  stateOf(id: string): AlertStateSnapshot | undefined { return this.states()[id]; }
  stateLabel(id: string): string {
    const s = this.stateOf(id);
    return s?.error ? 'filter error' : s?.state ?? 'Ok';
  }
  isFiring(id: string): boolean { return this.stateOf(id)?.state === 'Firing'; }
  isAcked(id: string): boolean { return !!this.stateOf(id)?.ackedAt; }
  ackedBy(id: string): string { return this.stateOf(id)?.ackedBy ?? ''; }

  ack(id: string, e: Event, group?: string) {
    e.stopPropagation();
    this.api.ackAlert(id, group).subscribe(() => this.refreshState());
  }
  unack(id: string, e: Event, group?: string) {
    e.stopPropagation();
    this.api.unackAlert(id, group).subscribe(() => this.refreshState());
  }
  silence(r: AlertRule, group?: AlertGroupState) {
    const what = group ? `"${r.name}" · ${group.label}` : `"${r.name}"`;
    const mins = Number(prompt(`Silence ${what} for how many minutes?`, '60'));
    if (!mins || mins <= 0) return;
    this.api.createAlertSilence(r.id, mins, undefined, group?.id)
      .subscribe(() => { if (this.tab() === 'silences') this.loadSilences(); });
  }
  removeSilence(s: AlertSilence) {
    this.api.deleteAlertSilence(s.id).subscribe(() => this.loadSilences());
  }
  ruleName(id: string): string { return this.rules().find(r => r.id === id)?.name ?? id; }

  stateCls(id: string): string {
    const s = this.stateOf(id);
    if (s?.error) return 'st-error';
    return this.stateClass(s?.state ?? 'Ok');
  }
  stateClass(state: string): string {
    return state === 'Firing' ? 'st-firing' : state === 'Pending' ? 'st-pending' : state === 'NoData' ? 'st-nodata' : 'st-ok';
  }
  /** When the rule was last checked — '—' for never (the server's DateTimeOffset.MinValue). */
  evaluatedAgo(id: string): string {
    const at = this.stateOf(id)?.evaluatedAt;
    return !at || at.startsWith('0001') ? '—' : this.fmtAgo(at);
  }
  lastValue(id: string): string {
    const s = this.stateOf(id);
    if (s?.error) return '—';
    return this.fmtNum(s?.lastValue);
  }

  /** A rule split by groups — its state carries them, or at least their counts. */
  isSplit(r: AlertRule): boolean { return !!r.perGroup && (r.groupBy?.length ?? 0) > 0 && r.source === 'Log'; }

  /** "2 of 6 firing" — what every reader may see, the group names or not. */
  groupsSummary(id: string): string {
    const s = this.stateOf(id);
    if (!s || !s.groupsTotal) return '';
    const parts = [`${s.groupsFiring ?? 0} of ${s.groupsTotal} firing`];
    if (s.groupsPending) parts.push(`${s.groupsPending} pending`);
    return parts.join(' · ');
  }

  /** Groups are shown open while some of them fire or wait, folded otherwise — until the user says. */
  groupsOpen(id: string): boolean {
    const s = this.stateOf(id);
    const busy = !!(s?.groupsFiring || s?.groupsPending);
    return this.toggled().has(id) ? !busy : busy;
  }
  toggleGroups(id: string) {
    this.toggled.update(set => {
      const next = new Set(set);
      if (next.has(id)) next.delete(id); else next.add(id);
      return next;
    });
  }

  /** How long ago — "firing since 14:02 · 4 min" — for a group's row. */
  groupSince(g: AlertGroupState): string {
    if (g.state === 'Firing' && g.firingSince) return `firing since ${format(new Date(g.firingSince), 'HH:mm')} · ${this.fmtAgo(g.firingSince, false)}`;
    if (g.state === 'Pending' && g.pendingSince) return `past the threshold for ${this.fmtAgo(g.pendingSince, false)}`;
    if (g.value === null) return g.lastSeen ? `no data since ${format(new Date(g.lastSeen), 'HH:mm')}` : 'no data';
    return '';
  }

  /** The rule's condition in the language of its source: `avg(Elapsed) where … by @service ≥ 50`. */
  condition(r: AlertRule): { what: string; where: string | null; by: string | null } {
    if (r.source === 'Log') {
      const m = measureText(r.measure?.kind, r.measure?.property);
      // Keys split a log rule only with a measure or a split — a rule saved before either existed counts as a whole.
      const by = r.groupBy?.length && (r.measure || r.perGroup) ? r.groupBy.join(', ') : null;
      if (r.noData) return { what: 'count', where: r.filter || null, by };
      return { what: m, where: r.filter || null, by };
    }
    if (r.source === 'Metric') return { what: `${r.aggregation}(${r.metric})`, where: null, by: r.groupBy?.length ? r.groupBy.join(', ') : null };
    return { what: `${r.service || '*'} · ${r.traceMetric}`, where: null, by: null };
  }
  condOp(r: AlertRule): string {
    if (r.source === 'Log' && r.noData) return '< 1';
    return `${this.comparators.find(x => x.v === r.comparator)?.label ?? r.comparator} ${this.fmtNum(r.threshold)}`;
  }

  sevCls(s: AlertSeverity): string { return 'sev-' + s.toLowerCase(); }
  secsOf(ts: string | undefined): number {
    if (!ts) return 0;
    const m = ts.match(/(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})/);
    return m ? +(m[1] ?? 0) * 86400 + +m[2] * 3600 + +m[3] * 60 + +m[4] : 0;
  }

  // ── Formatting ──────────────────────────────────────────────────────────────
  fmtSecs(s: number): string {
    if (s % 3600 === 0 && s >= 3600) return s / 3600 + 'h';
    if (s % 60 === 0 && s >= 60) return s / 60 + 'm';
    return s + 's';
  }
  fmtNum(v: number | null | undefined): string { return v == null ? '—' : (v === Math.floor(v) ? String(v) : v.toFixed(2)); }
  fmtTime(iso: string): string { return iso ? format(new Date(iso), 'dd/MM HH:mm:ss') : '—'; }
  fmtAgo(iso?: string | null, suffix = true): string {
    if (!iso) return '—';
    const d = Date.now() - new Date(iso).getTime();
    const text = d < 60_000 ? Math.round(d / 1000) + 's'
      : d < 3_600_000 ? Math.round(d / 60_000) + ' min'
      : d < 86_400_000 ? Math.round(d / 3_600_000) + 'h'
      : Math.round(d / 86_400_000) + 'd';
    return suffix ? text + ' ago' : text;
  }
  sourceIcon(s: AlertSource): string { return s === 'Metric' ? 'chart-line' : s === 'Trace' ? 'git-branch' : 'scroll-text'; }
}
