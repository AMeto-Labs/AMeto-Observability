import { NgTemplateOutlet } from '@angular/common';
import { ExpressionComponent } from '../../shared/components/expression';
import {
  Component, signal, computed, inject, OnInit, OnDestroy,
  ChangeDetectionStrategy, ElementRef, Injector, afterNextRender, viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';
import { format } from 'date-fns';
import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/services/auth.service';
import { Observable } from 'rxjs';
import {
  AlertRule, AlertStateSnapshot, AlertHistoryEntry, AlertSilence, AlertSource, AlertSeverity, AlertComparator,
  MaintenanceWindow, AlertGroupState, AlertSkip, ProposedRule,
} from '../../core/models/alert.model';
import { serverSentence } from '../../shared/utils/unavailable';
import { fieldsOfSearch, fmtAgo, fmtThreshold, fmtValue, measureText, ruleToRequest, traceMeasureText, traceMeasureUnit } from './rule-draft';
import { channelsPhrase, forgetNote, forgetRefusal, hasPagerDuty } from './forget-group';
import { metricFiltersText } from '../../shared/utils/metric-filters';
import { searchWords } from '../../shared/utils/traceql';

interface MaintDraft { name: string; days: boolean[]; startTime: string; durationMinutes: number; maxSeverity: string; }

type Tab = 'rules' | 'history' | 'silences';

/** How many drafts stand above the rules until the rest are asked for. */
const DRAFTS_SHOWN = 3;

/** "What could not be done: why." — one period at the end, whether or not the reason brought its own. */
function refusalLine(what: string, why: string): string {
  return `${what}: ${why.trim().replace(/\.+$/, '')}.`;
}

/**
 * Alerts: the rules with their live state — a rule split by groups shows its groups, each with its
 * own acknowledgement and silence — the history of firings and resolves, and the silences and
 * maintenance windows. A rule is edited on a page of its own (see RuleEditorComponent).
 */
@Component({
  selector: 'app-signals-page',
  imports: [ExpressionComponent, FormsModule, LucideAngularModule, NgTemplateOutlet],
  templateUrl: './signals.html',
  styleUrl: './signals.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SignalsPageComponent implements OnInit, OnDestroy {
  private api = inject(ApiService);
  private router = inject(Router);
  private auth = inject(AuthService);
  private injector = inject(Injector);

  /** Rules are an admin's to write; silences and acknowledgements a manager's. */
  readonly canWrite = this.auth.isAdmin;
  readonly canOperate = this.auth.isManager;

  tab      = signal<Tab>('rules');
  loading  = signal(false);
  rules    = signal<AlertRule[]>([]);
  /** What AI assistants propose, the newest first; an admin's to see and to decide. */
  readonly drafts    = signal<ProposedRule[]>([]);
  readonly allDrafts = signal(false);
  readonly draftsShown = computed(() => this.allDrafts() ? this.drafts() : this.drafts().slice(0, DRAFTS_SHOWN));
  states   = signal<Record<string, AlertStateSnapshot>>({});
  history  = signal<AlertHistoryEntry[]>([]);
  silences = signal<AlertSilence[]>([]);
  maintenance = signal<MaintenanceWindow[]>([]);
  maintDraft: MaintDraft = this.blankMaint();
  readonly dayLabels = ['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'];

  /** Open or folded, as the user chose it, by rule; a rule not in it follows its state (see groupsOpen). */
  private readonly folds = signal<ReadonlyMap<string, boolean>>(new Map());

  /** What the last ack, silence, toggle or delete could not do — said, not swallowed. */
  readonly actionError = signal<string | null>(null);

  /** The group whose "Forget" confirm is open under its row, by rule and group id; null when none is. */
  readonly forgetting = signal<{ rule: string; group: string } | null>(null);
  /** The "Forget" button that opened the confirm: focus goes back to it when the confirm closes unanswered. */
  private forgetOpener: HTMLElement | null = null;
  private readonly forgetCancel = viewChild<ElementRef<HTMLButtonElement>>('forgetCancel');
  readonly channelsPhrase = channelsPhrase;
  readonly hasPagerDuty = hasPagerDuty;
  /** The note a forgotten group's resolve carries, with the signed-in login. */
  readonly forgetNote = computed(() => forgetNote(this.auth.userName()));

  private readonly comparators: { v: AlertComparator; label: string }[] = [
    { v: 'GreaterThan', label: '>' }, { v: 'GreaterOrEqual', label: '≥' },
    { v: 'LessThan', label: '<' }, { v: 'LessOrEqual', label: '≤' },
  ];

  firingCount = computed(() =>
    Object.values(this.states()).filter(s => s.state === 'Firing').length);

  private _poll: ReturnType<typeof setInterval> | null = null;

  ngOnInit() {
    this.reload();
    this.loadDrafts();
    this._poll = setInterval(() => { this.refreshState(); this.loadDrafts(); }, 15_000);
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
  /** Reads the rules' state again; `then` runs once it is in. */
  private refreshState(then?: () => void) {
    this.api.getAlertState().subscribe(s => {
      const map: Record<string, AlertStateSnapshot> = {};
      for (const x of s) map[x.ruleId] = x;
      const open = this.forgetting();
      const focusInConfirm = !!document.activeElement?.closest('.forget-confirm');
      this.states.set(map);
      // A "Forget" confirm open under a group the rule no longer shows — forgotten elsewhere, or gone on
      // its own — goes with its row, and focus that was in it lands where a forget would put it.
      if (open && !map[open.rule]?.groups?.some(g => g.id === open.group)) {
        this.forgetting.set(null);
        this.forgetOpener = null;
        if (focusInConfirm) afterNextRender(() => this.focusAfterForget(open.rule), { injector: this.injector });
      }
      then?.();
    });
  }
  private loadDrafts() {
    if (this.canWrite()) this.api.getProposedRules().subscribe({ next: d => this.drafts.set(d), error: () => {} });
  }
  loadHistory() { this.api.getAlertHistory(200).subscribe(h => this.history.set(h)); }
  loadSilences() { this.api.getAlertSilences().subscribe(s => this.silences.set(s)); }
  loadMaintenance() { this.api.getMaintenance().subscribe(m => this.maintenance.set(m)); }

  // ── Editing — on the rule's own page ────────────────────────────────────────
  newRule() { void this.router.navigate(['/signals/rules/new']); }
  edit(r: AlertRule) { void this.router.navigate(['/signals/rules', r.id]); }

  /** The rule sent back whole, one field changed — nothing the list does not show is lost. */
  toggleEnabled(r: AlertRule) {
    this.act(this.api.updateAlert(r.id, { ...ruleToRequest(r), enabled: !r.enabled }), () => this.reload(),
      `"${r.name}" could not be ${r.enabled ? 'disabled' : 'enabled'}`);
  }
  remove(r: AlertRule) {
    if (!confirm(`Delete rule "${r.name}"?`)) return;
    this.act(this.api.deleteAlert(r.id), () => this.reload(), `"${r.name}" could not be deleted`);
  }

  review(d: ProposedRule) { void this.router.navigate(['/signals/drafts', d.id]); }
  reject(d: ProposedRule) {
    if (!confirm(`Reject the draft "${d.rule.name}"? It will be deleted.`)) return;
    this.act(this.api.rejectProposedRule(d.id), () => this.loadDrafts(), `The draft "${d.rule.name}" could not be rejected`, () => this.loadDrafts());
  }

  /** An action of the list: done, it refreshes what it changed; refused, it says so — "ack failed: …" — rather than nothing. */
  private act<T>(op: Observable<T>, done: () => void, failed: string, refused?: () => void): void {
    this.actionError.set(null);
    op.subscribe({
      next: () => done(),
      error: (e: unknown) => {
        this.actionError.set(refusalLine(failed, serverSentence(e) ?? 'the server did not answer'));
        refused?.();
      },
    });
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
    this.act(this.api.ackAlert(id, group), () => this.refreshState(), 'The acknowledgement was refused');
  }
  unack(id: string, e: Event, group?: string) {
    e.stopPropagation();
    this.act(this.api.unackAlert(id, group), () => this.refreshState(), 'The acknowledgement could not be cleared');
  }
  silence(r: AlertRule, group?: AlertGroupState) {
    const what = group ? `"${r.name}" · ${group.label}` : `"${r.name}"`;
    const mins = Number(prompt(`Silence ${what} for how many minutes?`, '60'));
    if (!mins || mins <= 0) return;
    this.act(this.api.createAlertSilence(r.id, mins, undefined, group?.id),
      () => { if (this.tab() === 'silences') this.loadSilences(); }, `${what} could not be silenced`);
  }
  // ── Forget one group (#202) ─────────────────────────────────────────────────
  /** Whether the confirm open is this group's. */
  isForgetting(r: AlertRule, g: AlertGroupState): boolean {
    const f = this.forgetting();
    return f?.rule === r.id && f.group === g.id;
  }
  /**
   * Opens the confirm under the group's row, focus on Cancel: the safe answer is the one under the
   * keyboard. The list stays open from now on, as if the user had opened it: a read that finds
   * nothing firing or waiting any more folds it neither under the confirm nor after it, from under
   * the focus — on the "x" again, or on the rule's count of groups after a forget.
   */
  askForget(r: AlertRule, g: AlertGroupState, e: Event) {
    this.forgetOpener = e.currentTarget instanceof HTMLElement ? e.currentTarget : null;
    this.keepGroupsOpen(r.id);
    this.forgetting.set({ rule: r.id, group: g.id });
    afterNextRender(() => this.forgetCancel()?.nativeElement.focus(), { injector: this.injector });
  }
  /** Cancel, or Esc: the confirm closes and focus goes back to the button that opened it. */
  cancelForget() {
    this.forgetting.set(null);
    this.forgetOpener?.focus();
    this.forgetOpener = null;
  }
  /**
   * The group is forgotten: the list is refreshed — open, though nothing in it may fire or wait any
   * more (askForget) — and focus goes to the rule's count of groups, the row it was on gone; or, the
   * rule's last group forgotten and the count gone with it, to the rule's card. A refusal is said in
   * the list's error line.
   */
  forget(r: AlertRule, g: AlertGroupState) {
    this.forgetting.set(null);
    this.forgetOpener = null;
    this.actionError.set(null);
    document.getElementById(this.groupsNoteId(r.id))?.focus();
    this.api.forgetAlertGroup(r.id, g.id).subscribe({
      next: () => this.refreshState(() => afterNextRender(() => this.focusAfterForget(r.id), { injector: this.injector })),
      error: (e: unknown) => {
        this.actionError.set(refusalLine(`"${g.label}" could not be forgotten`, forgetRefusal(e)));
        this.refreshState();
      },
    });
  }
  /** Where focus lost with a forgotten group's rows lands: the rule's count of groups, or its card. Focus moved on is left. */
  private focusAfterForget(ruleId: string) {
    if (document.activeElement && document.activeElement !== document.body) return;
    (document.getElementById(this.groupsNoteId(ruleId)) ?? document.getElementById(this.ruleCardId(ruleId)))?.focus();
  }
  /** The id of a rule's count of groups, which focus goes to after a forget. */
  groupsNoteId(ruleId: string): string { return `groups-note-${ruleId}`; }
  /** The id of a rule's card, which focus goes to when a forget took the rule's last group. */
  ruleCardId(ruleId: string): string { return `rule-card-${ruleId}`; }
  /** "4 groups tracked of 20" — the rule's count once the group is forgotten. */
  trackedAfterForget(r: AlertRule, st: AlertStateSnapshot): string {
    const left = Math.max(0, (st.groupsTotal ?? 0) - 1);
    return `${left} ${left === 1 ? 'group' : 'groups'} tracked of ${r.maxGroups ?? 20}`;
  }

  removeSilence(s: AlertSilence) {
    this.act(this.api.deleteAlertSilence(s.id), () => this.loadSilences(), 'The silence could not be removed');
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

  /** Which of the rule's channels get nothing, as a secret of theirs cannot be read, and what helps; null when none. */
  muteChannels(r: AlertRule): string | null {
    const mute = r.channels.filter(c => c.unreadableSecrets?.length);
    if (!mute.length) return null;
    return `Nothing is sent to ${channelsPhrase(mute)}: `
      + (mute.length === 1 ? 'its secret cannot be read. It was encrypted with another master key, or is damaged. Start the server with the old key, or enter it again.'
                           : 'their secrets cannot be read. They were encrypted with another master key, or are damaged. Start the server with the old key, or enter them again.');
  }

  /**
   * Why the checks pass a rule by, and for how long — "every search slot is busy", "the Logs store
   * is loading", "reading its spans took too long" — or read it and decide nothing: a part of the
   * window that cannot decide the rule, such as a count's floor below a "more than" threshold. Of
   * a filter that stopped the check with words of its own (`s.error`) it says only that: the line
   * shows the words after it, then {@link skipKeeps}.
   */
  skippedText(r: AlertRule, s: AlertSkip): string {
    if (s.reason === 'partial') {
      // A count of traces reads the whole list of its window, whatever is asked of it.
      const fewer = r.traceSearch ? ' A shorter window reads fewer traces.'
                  : r.source === 'Trace' ? ' A narrower filter or a shorter window reads fewer spans.'
                  : '';
      if (s.groups) {
        // Some groups decided, some not: how many the last check left, of the groups the rule tracks.
        const total = this.stateOf(r.id)?.groupsTotal;
        const one = s.groups === 1;
        return `No verdict on ${s.groups}${total ? ` of ${total}` : ''} ${one && !total ? 'group' : 'groups'}: for ${this.fmtAgo(s.since, false)} each `
          + `check has read only part of the window, and that part cannot decide ${one ? 'it' : 'them'}. `
          + `${one ? 'It keeps its' : 'They keep their'} state until a check reads the window whole.${fewer}`;
      }
      return `No verdict for ${this.fmtAgo(s.since, false)}: each check read only part of the window, and that part cannot decide `
        + `this rule. It keeps its state until a check reads the window whole.${fewer}`;
    }
    const notChecked = `Not checked for ${this.fmtAgo(s.since, false)}`;
    if (s.error) return `${notChecked}: its filter stops the check each time.`;
    const store = r.source === 'Metric' ? 'Metrics' : r.source === 'Trace' ? 'Traces' : 'Logs';
    const why = s.reason === 'busy'     ? 'every search slot of the server is busy'
              : s.reason === 'failed'   ? 'its check fails each time — the server\'s log says why'
              : s.reason === 'budget'   ? 'reading its spans takes longer than a check may spend on one rule — a narrower filter or a shorter window reads fewer'
              : s.reason === 'loading'  ? `the ${store} store is still loading`
              : s.reason === 'degraded' ? `the ${store} store could not load everything at startup`
              :                           `the ${store} store is closed`;
    return `${notChecked}: ${why}. ${this.skipKeeps}`;
  }
  /** What being passed by means for the rule: the end of the line, whatever the reason. */
  readonly skipKeeps = 'The rule keeps its state and cannot fire until it is checked again.';

  /**
   * A rule split by groups — its state carries them, or at least their counts: a log rule, a TraceQL
   * rule (a trace rule with a measure) or a metric rule, with keys and one alert per group.
   */
  isSplit(r: AlertRule): boolean {
    return !!r.perGroup && (r.groupBy?.length ?? 0) > 0 && (r.source !== 'Trace' || !!r.measure);
  }

  /** "2 of 6 firing" — what every reader may see, the group names or not. */
  groupsSummary(id: string): string {
    const s = this.stateOf(id);
    if (!s || !s.groupsTotal) return '';
    const parts = [`${s.groupsFiring ?? 0} of ${s.groupsTotal} firing`];
    if (s.groupsPending) parts.push(`${s.groupsPending} pending`);
    return parts.join(' · ');
  }

  /**
   * Groups the last check saw, quiet, that the rule does not track: it had no room for them. Under
   * "count < N" these are the ones whose silence it would not notice — said, so that the limit is
   * raised rather than trusted. The ones past the threshold are said on their own (groupsOverLimit).
   */
  quietNotTracked(s: AlertStateSnapshot): number {
    return Math.max(0, (s.groupsNotTracked ?? 0) - (s.groupsOverLimit ?? 0));
  }

  /**
   * Groups are shown open while some of them fire or wait, folded otherwise — until the user says.
   * What the user said is kept as said, open or folded: a group that starts to fire does not fold
   * a list the user opened. A list a "Forget" confirm was opened in stays open as the user's (askForget).
   */
  groupsOpen(id: string): boolean {
    const chosen = this.folds().get(id);
    if (chosen !== undefined) return chosen;
    const s = this.stateOf(id);
    return !!(s?.groupsFiring || s?.groupsPending);
  }
  /** The user opens or folds the list; folding it closes a "Forget" confirm open in it, focus staying on the button. */
  toggleGroups(id: string) {
    const open = !this.groupsOpen(id);
    if (!open && this.forgetting()?.rule === id) {
      this.forgetting.set(null);
      this.forgetOpener = null;
    }
    this.folds.update(m => new Map(m).set(id, open));
  }
  /** The list stays open, as if the user had opened it. */
  private keepGroupsOpen(id: string) {
    if (this.folds().get(id) !== true) this.folds.update(m => new Map(m).set(id, true));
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
    // The traces the Traces page lists for the rule's search, in the words its name has them:
    // `traces “pay” · checkout · Error · ≥ 200 ms`.
    if (r.traceSearch) return { what: `traces ${searchWords(fieldsOfSearch(r.traceSearch)).join(' · ')}`.trim(), where: null, by: null };
    if (r.source === 'Log') {
      const m = measureText(r.measure?.kind, r.measure?.property);
      // Keys split a log rule only with a measure or a split — a rule saved before either existed counts as a whole.
      const by = r.groupBy?.length && (r.measure || r.perGroup) ? r.groupBy.join(', ') : null;
      if (r.noData) return { what: 'count', where: r.filter || null, by };
      return { what: m, where: r.filter || null, by };
    }
    if (r.source === 'Metric')
      return { what: `${r.aggregation}(${r.metric})`, where: metricFiltersText(r.labels) || null, by: r.groupBy?.length ? r.groupBy.join(', ') : null };
    // A TraceQL rule: its measure over the spans its filter selects; a rule saved before them, its service and statistic.
    if (r.measure) return { what: traceMeasureText(r.measure.kind), where: r.filter?.trim() || null, by: r.groupBy?.length ? r.groupBy.join(', ') : null };
    return { what: `${r.service || '*'} · ${r.traceMetric}`, where: null, by: null };
  }
  condOp(r: AlertRule): string {
    if (r.source === 'Log' && r.noData) return '< 1';
    const unit = r.source === 'Trace' && r.measure ? traceMeasureUnit(r.measure.kind) : '';
    return `${this.comparators.find(x => x.v === r.comparator)?.label ?? r.comparator} ${fmtThreshold(r.threshold)}${unit ? ' ' + unit : ''}`;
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
  fmtNum(v: number | null | undefined): string { return fmtValue(v); }
  fmtTime(iso: string): string { return iso ? format(new Date(iso), 'dd/MM HH:mm:ss') : '—'; }
  readonly fmtAgo = fmtAgo;
  sourceIcon(s: AlertSource): string { return s === 'Metric' ? 'chart-line' : s === 'Trace' ? 'git-branch' : 'scroll-text'; }
}
