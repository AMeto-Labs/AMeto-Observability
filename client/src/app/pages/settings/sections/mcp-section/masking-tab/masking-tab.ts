import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, WritableSignal, computed, effect, inject, signal, untracked, viewChild,
} from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import { Observable, Subscription } from 'rxjs';

import { ModalComponent, SectionComponent } from '../../../../../shared/components/ui';
import { McpApiService, mcpError } from '../../../../../core/services/mcp-api.service';
import {
  McpFieldError, McpMaskAction, McpMaskingMode, McpPreview, McpRule, McpSignal, McpSpanPreview, McpSpanValue,
} from '../../../../../core/models/mcp.model';
import { McpSectionStore } from '../mcp.store';
import {
  LATER_NOTE, SIGNALS, Segment, cellText, dayOf, durationOfSpan, fmtCount, hiddenByText, hiddenSpan, maskedSentence,
  spanMaskedSentence, startOfSpan, sumOf, valueRuns,
} from '../mcp-format';

interface RuleDraft {
  id: string | null;
  field: string;
  services: string[];
  action: McpMaskAction;
  signals: McpSignal[];
  /**
   * True once the signals have been set by hand. Until then they are what the server gives a
   * rule saved without them ({@link signalsOf}): of the saved rule, its field and its action.
   */
  signalsSet: boolean;
}

/** The field that is a span's name in traces, and the property of that name in logs. */
const SPAN_NAME = '@name';

/** True for @name, whatever its case and the spaces around it — as the server reads it. */
export function isSpanName(field: string): boolean {
  return field.trim().toLowerCase() === SPAN_NAME;
}

/** The signals a new rule gets when none are given: those the server would give it. */
export function defaultSignals(field: string, action: McpMaskAction): McpSignal[] {
  if (action !== 'keep') return SIGNALS.map(s => s.id);
  return isSpanName(field) ? ['traces'] : ['logs'];
}

/**
 * The signals the server saves a rule with when the request names none (`McpStore.SignalsOf`):
 * a saved rule that keeps its action — and a keep, its side of @name — keeps its own; any
 * other rule gets those of a new one of its action and field. A keep for traces and metrics
 * turned into a hash and back is that keep again, not a keep for logs.
 */
export function signalsOf(
  saved: Pick<McpRule, 'field' | 'action' | 'signals'> | null | undefined, field: string, action: McpMaskAction,
): McpSignal[] {
  if (saved && saved.action === action && (action !== 'keep' || isSpanName(saved.field) === isSpanName(field))) {
    return [...(saved.signals ?? defaultSignals(saved.field, saved.action))];
  }
  return defaultSignals(field, action);
}

/** The signal the preview shows. Metrics come with a later update. */
type PreviewSignal = 'logs' | 'traces';

/** One preview of a signal: its answer, or why there is none, and whether one is on its way. */
interface Taken<T> {
  answer: T | null;
  error: McpFieldError | null;
  loading: boolean;
  /**
   * The profile the answer was taken as — its id, and its name when it was asked for —; null for
   * a mode alone. Kept with the answer: "Preview as" may be on another choice by now, with the
   * next answer on its way, or back on the mode a deleted profile had.
   */
  as: { id: string; name: string } | null;
}

/** One row of the span table: an attribute — or the name — as stored, as sent, and what hid it. */
interface SpanRow {
  /** What the row is told apart by: the name's row is no attribute's, not even one called `name`. */
  id: string;
  /** The first cell: `@name` for the span's name, as a rule names it; an attribute's key. */
  key: string;
  /** The name an answer carries for an attribute whose key itself held a value: its token. */
  renamedTo: string | null;
  stored: Segment[];
  sent: Segment[];
  removed: boolean;
  by: string;
}

const NOT_TAKEN: Taken<never> = { answer: null, error: null, loading: false, as: null };

/** What the server answers for a span preview when tracing is switched off. */
const TRACING_OFF = 'Tracing is switched off on this server, so there are no spans to preview.';

/** The parts of a span and a series that are no field a rule names, and what becomes of each. */
const BUILT_IN_PARTS: readonly { part: string; fate: string }[] = [
  { part: 'Span name', fate: 'Detectors, in both modes. A rule on @name for traces hides it' },
  { part: 'Service, kind, status, duration, trace and span ids', fate: 'Never hidden' },
  { part: 'HTTP status in a filter', fate: 'Judged as http.response.status_code and http.status_code' },
  { part: 'Status text, events, links', fate: 'Not stored by AMeto' },
  { part: 'Metric name, unit, service.name', fate: 'Never hidden' },
  { part: 'Metric values', fate: 'Measurements: never hidden' },
  { part: 'Attribute and label names', fate: 'Detectors, when a name could hold a value' },
];

/** One line of an event in the preview: a name, and its value in runs of plain and hidden text. */
interface PreviewLine {
  /** The name as stored — `@mt`, or a property's: the same on both sides, so lines are told apart by it. */
  key: string;
  /** The name as the side shows it, in runs: on the sent side, the name an answer carries. */
  name: Segment[];
  parts: Segment[];
  /** True for a property whose name itself held a value, and leaves as its token. */
  renamed?: boolean;
  /** True for a property an answer leaves out altogether. */
  removed?: boolean;
}

/** What a hidden name's mark says, on either side. */
const RENAMED = 'The name itself holds a value: the AI gets its token in place of it.';

/**
 * What a preview as a profile says when the server finds no such profile. That is the one
 * thing it is not found for: the profile, deleted somewhere else after this page read the list.
 */
const goneProfile = (name: string | undefined): string =>
  `${name ? `The profile “${name}”` : 'The profile'} is gone: it was deleted after this page read the list.`;

const ACTIONS: readonly { id: McpMaskAction; label: string; tone: string; does: string }[] = [
  { id: 'hash',      label: 'Hash',        tone: 'acc', does: 'Replace the value with its token. The AI can still match and search by it.' },
  { id: 'keepLast4', label: 'Keep last 4', tone: '',    does: 'Show the last four characters and hide the rest. A value shorter than eight characters is hidden whole; of a list, each element is cut.' },
  { id: 'remove',    label: 'Remove',      tone: 'err', does: 'Leave the property out of the answer.' },
  // A keep vouches for the value at its own path only (docs/MCP.md, Field rules): what is under
  // that path is let through Strict mode, and the detectors go on looking through it.
  { id: 'keep',      label: 'Keep',        tone: 'ok',  does: 'Send the value as stored; in Strict mode this is the allow-list. Properties under it are let through as well, and the detectors still check them.' },
];

/** What a detector checks beyond the shape of the text, where it checks anything. */
const DETECTOR_CHECKS: Readonly<Record<string, string>> = {
  cardNumber: 'Luhn check',
  iin: '12 digits with a check digit',
  iban: 'mod 97 check',
};

/**
 * Masking: which fields never leave as stored, which values are caught wherever they turn up,
 * and — on the right — one real event next to what an answer would carry of it.
 */
@Component({
  selector: 'app-mcp-masking-tab',
  imports: [FormsModule, LucideAngularModule, SectionComponent, ModalComponent],
  templateUrl: './masking-tab.html',
  styleUrl: './masking-tab.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MaskingTabComponent {
  readonly store = inject(McpSectionStore);
  private readonly api = inject(McpApiService);

  readonly actions = ACTIONS;
  readonly renamedNote = RENAMED;
  readonly signals = SIGNALS;
  readonly builtInParts = BUILT_IN_PARTS;
  readonly laterNote = LATER_NOTE;

  /** The mode the tab explains and the preview is taken under. */
  readonly mode = signal<McpMaskingMode>('standard');
  /** The profile the preview is taken as; empty for "no profile, just the mode". */
  readonly previewProfile = signal('');

  readonly modeNote = computed(() => this.mode() === 'strict'
    ? 'Hash every field except those a rule keeps; the other rules below still apply.'
    : 'Hash the fields below and anything a detector finds.');

  // ── Field rules ─────────────────────────────────────────────────────────────

  /**
   * The rules. A rule's count is of the answers of the last 24 hours: of logs and traces, which
   * the tools read. One that applies to metrics alone has hidden nothing yet: no tool reads them.
   */
  readonly rows = computed(() => {
    const seen = this.store.summary()?.rules ?? {};
    return this.store.rules().map(rule => {
      const action = ACTIONS.find(a => a.id === rule.action) ?? ACTIONS[0];
      const signals = rule.signals ?? defaultSignals(rule.field, rule.action);
      const metricsOnly = signals.length > 0 && signals.every(s => s === 'metrics');
      return {
        rule,
        services: rule.services.length ? rule.services.join(', ') : 'All services',
        signals: SIGNALS.map(s => ({ id: s.id, on: signals.includes(s.id) })),
        signalsLabel: SIGNALS.filter(s => signals.includes(s.id)).map(s => s.id).join(', '),
        action: action.label,
        tone: action.tone,
        seen: this.store.summary() && !metricsOnly ? fmtCount(seen[rule.id] ?? 0) : '—',
      };
    });
  });

  // ── Rule packs ──────────────────────────────────────────────────────────────

  /** True while the packs are shown: opened by "Add rule pack". */
  readonly packsOpen = signal(false);
  readonly packsError = signal<string | null>(null);
  /** The pack whose rules are on their way to the server; every pack's button waits for it. */
  readonly addingPack = signal<string | null>(null);

  readonly packCards = computed(() => (this.store.packs() ?? []).map(p => {
    const here = p.fields.length - p.missing.length;
    const action = ACTIONS.find(a => a.id === p.action)?.label ?? p.action;
    return {
      pack: p,
      meta: [action, `${p.fields.length} ${p.fields.length === 1 ? 'rule' : 'rules'}`, p.signals.join(', '), here ? `${here} already here` : '']
        .filter(Boolean).join(' · '),
      button: p.missing.length ? `Add ${p.missing.length} ${p.missing.length === 1 ? 'rule' : 'rules'}` : 'All added',
      chips: p.fields.slice(0, 8),
      more: p.fields.length > 8 ? `+${p.fields.length - 8} more` : null,
    };
  }));

  /** Shows the packs, read afresh, or hides them. */
  async togglePacks(): Promise<void> {
    const open = !this.packsOpen();
    this.packsOpen.set(open);
    this.packsError.set(null);
    if (!open) return;
    try {
      await this.store.loadPacks();
    } catch (e) {
      this.packsError.set(mcpError(e, 'The rule packs could not be read.').error);
    }
  }

  /** Adds a pack's missing rules: ordinary rules from then on. */
  async addPack(id: string): Promise<void> {
    if (this.addingPack() !== null) return;
    this.addingPack.set(id);
    this.packsError.set(null);
    try {
      await this.store.addPack(id);
      this.retakePreview();
    } catch (e) {
      this.packsError.set(mcpError(e, 'The rules could not be added.').error);
    } finally {
      this.addingPack.set(null);
    }
  }

  readonly draft = signal<RuleDraft | null>(null);
  readonly draftService = signal('');
  readonly draftError = signal<string | null>(null);
  /** The field of the dialog the error is about, where it is about one. */
  readonly draftErrorField = signal<string | null>(null);
  readonly savingRule = signal(false);
  readonly draftAction = computed(() => ACTIONS.find(a => a.id === this.draft()?.action) ?? ACTIONS[0]);
  /** True while the dialog's field is @name: the span's name in traces, a property in logs. */
  readonly draftOnName = computed(() => isSpanName(this.draft()?.field ?? ''));
  /** What the dialog's action does — on @name, to the span's name and to the property alike. */
  readonly draftActionNote = computed(() => this.draftOnName() && this.draftAction().id === 'hash'
    ? 'The name becomes its token — in traces the span name, in logs the property. A filter name = \'h:…\' finds the spans it stands for.'
    : `${this.draftAction().does} Where two rules match one field, the more protective wins.`);
  readonly serviceOptions = computed(() => this.store.services().filter(s => !(this.draft()?.services ?? []).includes(s)));

  /** True between "Delete rule" and the answer to "really?": the dialog's second step. */
  readonly confirmingDelete = signal(false);
  private readonly keepRule = viewChild<ElementRef<HTMLButtonElement>>('keepRule');
  private readonly askDelete = viewChild<ElementRef<HTMLButtonElement>>('askDelete');
  private backToAskDelete = false;

  /**
   * What deleting the rule in the dialog does to an answer, said of the rule as it is saved —
   * not of what the dialog has been edited to. Taking a rule away is the one click here that
   * can put a hidden value into the next answer, so it is spelled out before it happens.
   */
  readonly deleteNote = computed(() => {
    const rule = this.store.rules().find(r => r.id === this.draft()?.id);
    if (!rule) return '';
    return rule.action === 'keep'
      ? `Without it “${rule.field}” is off the allow-list: Strict mode hides it.`
      : `Without it Standard mode sends “${rule.field}” as it is stored, unless another rule or a detector hides it.`;
  });

  addRule(): void {
    this.openDraft({ id: null, field: '', services: [], action: 'hash', signals: defaultSignals('', 'hash'), signalsSet: false });
  }

  editRule(rule: McpRule): void {
    this.openDraft({
      id: rule.id, field: rule.field, services: [...rule.services], action: rule.action,
      signals: signalsOf(rule, rule.field, rule.action), signalsSet: false,
    });
  }

  private openDraft(draft: RuleDraft): void {
    this.draft.set(draft);
    this.draftService.set('');
    this.draftError.set(null);
    this.draftErrorField.set(null);
    this.confirmingDelete.set(false);
  }

  closeDraft(): void {
    if (!this.savingRule()) this.draft.set(null);
  }

  /**
   * Changes the dialog's rule; a refusal about a field that now holds another value goes with it.
   * Signals not set by hand are worked out anew from the rule as it is saved, the field and the
   * action ({@link signalsOf}) — never from what the dialog held a moment ago: an action changed
   * and changed back gives the saved rule its own signals again.
   */
  patchDraft(change: Partial<RuleDraft>): void {
    this.draft.update(d => {
      if (!d) return d;
      const next = { ...d, ...change };
      if (!next.signalsSet && !('signals' in change)) {
        const saved = next.id === null ? null : this.store.rules().find(r => r.id === next.id);
        next.signals = signalsOf(saved, next.field, next.action);
      }
      return next;
    });
    const about = this.draftErrorField();
    if (about !== null && about in change) {
      this.draftError.set(null);
      this.draftErrorField.set(null);
    }
  }

  addDraftService(): void {
    const d = this.draft();
    const name = this.draftService().trim();
    if (d && name && !d.services.some(s => s.toLowerCase() === name.toLowerCase())) {
      this.patchDraft({ services: [...d.services, name] });
    }
    this.draftService.set('');
  }

  removeDraftService(name: string): void {
    const d = this.draft();
    if (d) this.patchDraft({ services: d.services.filter(s => s !== name) });
  }

  toggleDraftSignal(signal: McpSignal): void {
    const d = this.draft();
    if (!d) return;
    const on = d.signals.includes(signal) ? d.signals.filter(s => s !== signal) : [...d.signals, signal];
    this.patchDraft({ signals: SIGNALS.map(s => s.id).filter(s => on.includes(s)), signalsSet: true });
  }

  /** Saves the dialog's rule. Its signals are always sent: the server takes them as given. */
  async saveRule(): Promise<void> {
    const d = this.draft();
    if (!d) return;
    if (!d.field.trim()) {
      this.draftError.set('Field is required.');
      this.draftErrorField.set('field');
      return;
    }
    if (!d.signals.length) {
      this.draftError.set('A rule applies to at least one of logs, traces and metrics.');
      this.draftErrorField.set('signals');
      return;
    }
    await this.changeRules(
      () => this.store.saveRule(d.id, { field: d.field.trim(), services: d.services, action: d.action, signals: d.signals }),
      'The rule could not be saved.');
  }

  /** Back from the question to the dialog as it was. */
  keepRuleAfterAll(): void {
    this.backToAskDelete = true;
    this.confirmingDelete.set(false);
  }

  /** The second step of "Delete rule": the first one only asks. */
  async deleteRule(): Promise<void> {
    const id = this.draft()?.id;
    if (!id) return;
    await this.changeRules(() => this.store.deleteRule(id), 'The rule could not be deleted.');
    // Refused: the dialog is still open, with the reason in it.
    if (this.draft()) this.keepRuleAfterAll();
    else this.confirmingDelete.set(false);
  }

  /** A change to the rules, after which the preview on the right is no longer what an answer would be. */
  private async changeRules(change: () => Promise<void>, fallback: string): Promise<void> {
    this.draftError.set(null);
    this.draftErrorField.set(null);
    this.savingRule.set(true);
    try {
      await change();
      this.draft.set(null);
      this.retakePreview();
    } catch (e) {
      const problem = mcpError(e, fallback);
      this.draftError.set(problem.error);
      this.draftErrorField.set(problem.field ?? null);
    } finally {
      this.savingRule.set(false);
    }
  }

  // ── Detectors ───────────────────────────────────────────────────────────────

  readonly detectors = computed(() => {
    const summary = this.store.summary();
    return (this.store.overview()?.detectors ?? []).map(d => ({
      ...d,
      note: [
        DETECTOR_CHECKS[d.id],
        !d.on ? 'off' : summary ? `${fmtCount(summary.detectors[d.id] ?? 0)} in 24 h` : null,
      ].filter(Boolean).join(' · '),
    }));
  });

  /** The detector whose switch is on its way to the server; every detector's switch waits for it. */
  readonly switchingDetector = signal<string | null>(null);
  readonly detectorError = signal<string | null>(null);

  async toggleDetector(id: string, on: boolean): Promise<void> {
    if (this.switchingDetector() !== null) return;
    this.switchingDetector.set(id);
    this.detectorError.set(null);
    try {
      await this.store.setDetector(id, on);
      this.retakePreview();
    } catch (e) {
      this.detectorError.set(mcpError(e, 'The detector could not be switched.').error);
    } finally {
      this.switchingDetector.set(null);
    }
  }

  // ── The token ───────────────────────────────────────────────────────────────

  readonly secretSince = computed(() => dayOf(this.store.overview()?.secretCreatedAt ?? ''));
  readonly confirmingRotate = signal(false);
  readonly rotating = signal(false);
  readonly rotateError = signal<string | null>(null);

  async rotateSecret(): Promise<void> {
    this.rotating.set(true);
    this.rotateError.set(null);
    // With no secret to make tokens with, the preview was refused, and there is none to take again.
    const wasRefused = this.store.secretUnreadable();
    try {
      await this.store.rotateSecret();
      this.confirmingRotate.set(false);
      this.retakePreview();
      if (wasRefused && !this.previewing()) this.runPreview();
    } catch (e) {
      this.rotateError.set(mcpError(e, 'The secret could not be rotated.').error);
    } finally {
      this.rotating.set(false);
    }
  }

  // ── What the AI sees ────────────────────────────────────────────────────────

  /** The signal shown: an event of the logs, or a span. */
  readonly previewSignal = signal<PreviewSignal>('logs');
  /** The filter that picks the event, and the query that picks the span, each kept as typed. */
  readonly probe = signal('');
  readonly traceProbe = signal('');
  /** The latest preview of each signal, apart: switching between them keeps each one's. */
  readonly logs = signal<Taken<McpPreview>>(NOT_TAKEN);
  readonly spans = signal<Taken<McpSpanPreview>>(NOT_TAKEN);
  private readonly requests: Record<PreviewSignal, Subscription | null> = { logs: null, traces: null };
  /** True after Traces was asked for on a server that keeps no spans: said in place of a preview. */
  readonly tracingNote = signal(false);

  /** True when the server keeps no spans: tracing is switched off, so Traces is not offered. */
  readonly tracingOff = computed(() => !(this.store.overview()?.signals ?? []).includes('traces'));

  /** The shown signal's preview. */
  readonly shown = computed<Taken<McpPreview | McpSpanPreview>>(() => (this.previewSignal() === 'logs' ? this.logs() : this.spans()));
  readonly previewing = computed(() => this.shown().loading);
  readonly previewError = computed(() => this.shown().error?.error ?? null);
  /** The field a refusal is about: `filter` for the logs, `query` for the spans; `signal` when tracing is off. */
  readonly previewErrorField = computed(() => this.shown().error?.field ?? null);
  /** The field the input is, by the name a refusal gives it. */
  readonly probeField = computed(() => (this.previewSignal() === 'logs' ? 'filter' : 'query'));
  readonly probeInvalid = computed(() => this.previewErrorField() === this.probeField());

  /** The logs preview's answer, as the event panels read it. */
  readonly preview = computed(() => this.logs().answer);

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.requests.logs?.unsubscribe();
      this.requests.traces?.unsubscribe();
    });
    // The question about deleting a rule stands where the button that asked it stood, so the
    // focus would fall out of the dialog: it goes to the answer that changes nothing, and back
    // to the button once that answer is given.
    effect(() => this.keepRule()?.nativeElement.focus());
    effect(() => {
      const button = this.askDelete()?.nativeElement;
      if (!button || !this.backToAskDelete) return;
      this.backToAskDelete = false;
      button.focus();
    });
    // A preview taken as a profile is of the profile as it is: its masking can be changed and
    // saved on the Profiles tab while this one stays mounted. The mode follows it, and the
    // preview is taken again; a profile that is gone leaves the preview to the mode it had.
    effect(() => {
      const id = this.previewProfile();
      const profile = id ? this.store.profiles().find(p => p.id === id) ?? null : null;
      untracked(() => {
        if (!id) return;
        if (!profile) {
          this.previewProfile.set('');
        } else if (profile.maskingMode !== this.mode()) {
          this.mode.set(profile.maskingMode);
          this.retakePreview();
        }
      });
    });
    // The panel opens on the most recent event rather than on nothing.
    this.runPreview();
  }

  /** The preview's "as" control: a mode, or a profile (whose mode it then is). */
  readonly previewAs = computed(() => this.previewProfile() || 'mode:' + this.mode());

  /** What the input holds: the filter, or the query, of the signal shown. */
  readonly probeText = computed(() => (this.previewSignal() === 'logs' ? this.probe() : this.traceProbe()));

  /**
   * The filter that picks the event — or the query that picks the span —, as typed. A refusal
   * of it stays said in the panel until the next preview, but no longer marks a field that holds
   * another one by now.
   */
  setProbe(text: string): void {
    const which = this.previewSignal();
    (which === 'logs' ? this.probe : this.traceProbe).set(text);
    const state = this.stateOf(which);
    const error = state().error;
    if (error?.field === this.probeField()) state.update(s => ({ ...s, error: { error: error.error } }));
  }

  /**
   * Shows the preview of a signal: the one taken last, or a new one when there is none. Traces
   * on a server that keeps no spans are not offered: asked for, the panel says why.
   */
  setSignal(which: PreviewSignal): void {
    if (which === 'traces' && this.tracingOff()) {
      this.tracingNote.set(true);
      return;
    }
    this.tracingNote.set(false);
    this.previewSignal.set(which);
    const s = this.stateOf(which)();
    if (!s.answer && !s.loading && !s.error) this.take(which);
  }

  setMode(mode: McpMaskingMode): void {
    this.mode.set(mode);
    this.previewProfile.set('');
    this.retakePreview();
  }

  setPreviewAs(value: string): void {
    if (value.startsWith('mode:')) {
      this.mode.set(value === 'mode:strict' ? 'strict' : 'standard');
      this.previewProfile.set('');
    } else {
      const profile = this.store.profiles().find(p => p.id === value);
      if (!profile) return;
      this.previewProfile.set(profile.id);
      this.mode.set(profile.maskingMode);
    }
    this.retakePreview();
  }

  private stateOf(which: PreviewSignal): WritableSignal<Taken<McpPreview | McpSpanPreview>> {
    return (which === 'logs' ? this.logs : this.spans) as WritableSignal<Taken<McpPreview | McpSpanPreview>>;
  }

  /**
   * The preview again, after something it depends on changed — where there is one to take
   * again: one shown, or one on its way (whose answer would be of how things were). The other
   * signal's is dropped, to be taken anew when it is shown.
   */
  private retakePreview(): void {
    for (const which of ['logs', 'traces'] as const) {
      if (which === this.previewSignal()) {
        const s = this.stateOf(which)();
        if (s.answer || s.loading) this.take(which);
      } else {
        this.requests[which]?.unsubscribe();
        this.requests[which] = null;
        this.stateOf(which).set(NOT_TAKEN);
      }
    }
  }

  /** Takes the preview of the signal shown. */
  runPreview(): void {
    this.tracingNote.set(false);
    this.take(this.previewSignal());
  }

  /**
   * Takes a signal's preview. A request still on its way is abandoned first: it was asked under
   * a mode, a profile or a filter that may no longer be the one chosen, and answers do not come
   * back in the order they were asked for — a slow one must not land on top of this one's.
   */
  private take(which: PreviewSignal): void {
    const profileId = this.previewProfile();
    const as = profileId ? { profileId } : { mode: this.mode() };
    if (which === 'logs') {
      this.request(which, this.logs, this.api.preview({ filter: this.probe().trim() || undefined, ...as }), profileId);
    } else {
      this.request(which, this.spans, this.api.preview({ signal: 'traces', query: this.traceProbe().trim() || undefined, ...as }), profileId);
    }
  }

  private request<T>(which: PreviewSignal, state: WritableSignal<Taken<T>>, answer: Observable<T>, profileId: string): void {
    this.requests[which]?.unsubscribe();
    state.update(s => ({ ...s, error: null, loading: true }));
    // Named as it is asked for: by the time the server says there is no such profile, it may
    // have left the list here as well.
    const profileName = this.store.profiles().find(p => p.id === profileId)?.name;
    const as = profileId ? { id: profileId, name: profileName ?? 'the profile' } : null;
    this.requests[which] = answer.subscribe({
      next: value => state.set({ answer: value, error: null, loading: false, as }),
      error: e => {
        const gone = !!profileId && e instanceof HttpErrorResponse && e.status === 404;
        const problem: McpFieldError = gone ? { error: goneProfile(profileName) } : mcpError(e, 'The preview could not be taken.');
        state.update(s => ({ ...s, error: problem, loading: false }));
        // Out of the lists at once, so "Preview as" no longer offers it: the select falls back
        // to the mode the profile had (see the effect in the constructor), and the sentence
        // above still says what became of it.
        if (gone) this.store.profileGone(profileId);
      },
    });
  }

  /** True when what the preview could not show is a state of the server, not a fault: tracing switched off. */
  readonly previewNotice = computed(() => this.tracingNote() || this.previewErrorField() === 'signal');
  readonly tracingOffNote = TRACING_OFF;

  // ── One span ────────────────────────────────────────────────────────────────

  /** The span's answer, when one was found. */
  readonly span = computed(() => {
    const answer = this.spans().answer;
    return answer?.found ? answer : null;
  });

  /** The line over the table: what tells the span apart while its name is hidden. */
  readonly spanFacts = computed(() => {
    const p = this.span();
    if (!p) return [];
    return [
      { k: 'trace', v: p.traceId ?? '—' },
      { k: 'span', v: p.spanId ?? '—' },
      { k: 'service', v: p.service ?? '—' },
      { k: 'kind', v: p.kind ?? '—' },
      { k: 'status', v: p.status ?? '—' },
      { k: 'start', v: startOfSpan(p.startTimeUnixNano) },
      { k: 'duration', v: durationOfSpan(p.durationNanos) },
    ];
  });

  /** The name, then each attribute: as stored, as sent, and what hid what was sent. */
  readonly spanRows = computed<SpanRow[]>(() => {
    const p = this.span();
    if (!p?.name) return [];
    const rules = this.store.rules();
    const detectors = this.store.overview()?.detectors ?? [];
    const row = (id: string, key: string, value: McpSpanValue, renamedTo: string | null): SpanRow => {
      const by = hiddenByText(value.by, rules, detectors);
      if (value.sent === null) {
        return { id, key, renamedTo, stored: [{ text: value.stored, kind: 'raw' }], sent: [{ text: '(removed)', kind: '' }], removed: true, by };
      }
      const runs = valueRuns(value.stored, value.sent);
      return { id, key, renamedTo, stored: runs.stored, sent: runs.sent, removed: false, by };
    };
    return [
      row('name', SPAN_NAME, p.name, null),
      ...(p.attributes ?? []).map(a => row('attribute:' + a.key, a.key, a, a.name !== null && a.name !== a.key ? a.name : null)),
    ];
  });

  /**
   * Which span this is, and what the answer hid of it. The services are those of the profile the
   * answer was taken as — by the name the list gives it now, or the one it had when asked.
   */
  readonly spanSentence = computed(() => {
    const p = this.span();
    if (!p) return '';
    const as = this.spans().as;
    const profile = as ? this.store.profiles().find(x => x.id === as.id)?.name ?? as.name : null;
    const removed = (p.attributes ?? []).filter(a => a.sent === null).length;
    return 'The span the query matched in the newest trace of the last 24 hours it finds — the trace\'s root if the root matched, '
      + `else its earliest span that did — ${profile ? `among the services ${profile} sees` : 'among all services'}, read page by page. `
      + spanMaskedSentence(p.masked, removed, p.name?.by);
  });

  /** The "as" control's words for a profile: its name and its mode. */
  asProfile(p: { name: string; maskingMode: McpMaskingMode }): string {
    return `${p.name} · ${p.maskingMode === 'strict' ? 'Strict' : 'Standard'}`;
  }

  /** The stored event, line by line, with what an answer hides of it marked. */
  readonly storedLines = computed<PreviewLine[]>(() => this.lines('stored'));
  /** The same event as an answer carries it. */
  readonly sentLines = computed<PreviewLine[]>(() => this.lines('sent'));

  readonly previewSentence = computed(() => {
    const masked = this.preview()?.masked;
    return masked
      ? maskedSentence(masked.total, { rules: sumOf(masked.rules), strict: sumOf(masked.strict), detectors: sumOf(masked.detectors) })
      : '';
  });

  private lines(side: 'stored' | 'sent'): PreviewLine[] {
    const p = this.preview();
    if (!p?.found || !p.stored || !p.sent) return [];
    const stored = p.stored;
    const sent = p.sent;
    const out: PreviewLine[] = [];
    const named = (key: string): Segment[] => [{ text: key, kind: '' }];
    // A text on both sides: the part that differs is the raw text here and its token there.
    const runs = (was: string, now: string): Segment[] => {
      const span = hiddenSpan(was, now);
      if (!span) return [{ text: was, kind: '' }];
      const middle: Segment = side === 'stored' ? { text: span.stored, kind: 'raw' } : { text: span.sent, kind: 'token' };
      const parts: Segment[] = [{ text: span.head, kind: '' }, middle, { text: span.tail, kind: '' }];
      return parts.filter(part => part.text.length > 0);
    };
    const plain = (key: string, text: string | undefined) => {
      if (text) out.push({ key, name: named(key), parts: [{ text, kind: '' }] });
    };

    plain('@t', stored['@t']);
    plain('@l', stored['@l'] ?? 'Information');
    plain('@service', stored['@service']);
    out.push({ key: '@mt', name: named('@mt'), parts: runs(stored['@mt'] ?? '', sent.template) });

    // A value an answer may leave out altogether: marked on the stored side, named as gone on the other.
    const held = (line: Omit<PreviewLine, 'parts'>, was: string, now: string | undefined) => {
      if (now !== undefined) out.push({ ...line, parts: runs(was, now) });
      else if (side === 'stored') out.push({ ...line, parts: [{ text: was, kind: 'raw' }] });
      else out.push({ ...line, parts: [{ text: 'removed', kind: '' }], removed: true });
    };

    // Paired by the name a property is stored under. An answer can carry it under another: a
    // name that is itself a value — an email address as a key — leaves as its token, like any
    // value would. A server that does not say (`stored` absent) sends every name as stored.
    const answered = new Map(sent.properties.map(prop => [prop.stored ?? prop.name, prop]));
    for (const [key, value] of Object.entries(stored.props ?? {})) {
      const prop = answered.get(key);
      const renamed = prop !== undefined && prop.name !== key;
      // Spelled the cell's way where the cell is this very value: see cellText.
      held({ key, name: renamed ? runs(key, prop.name) : named(key), renamed }, cellText(value, prop?.value), prop?.value);
    }

    const x = stored['@x'];
    if (x) {
      plain('@x.type', x.type);
      if (x.message !== undefined) held({ key: '@x.message', name: named('@x.message') }, x.message, sent.exception?.message);
      if (x.stack !== undefined) held({ key: '@x.stack', name: named('@x.stack') }, x.stack, sent.exception?.stack);
    }
    return out;
  }
}
