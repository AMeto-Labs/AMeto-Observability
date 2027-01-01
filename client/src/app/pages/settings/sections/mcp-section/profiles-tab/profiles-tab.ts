import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';

import { ModalComponent, SectionComponent } from '../../../../../shared/components/ui';
import { mcpError } from '../../../../../core/services/mcp-api.service';
import { McpBuiltInTool, McpProfile, McpProfileInput, McpPublishedTool } from '../../../../../core/models/mcp.model';
import { McpSectionStore } from '../mcp.store';
import { LATER_NOTE, TOOL_GROUPS, WRITES_NOTE, asCount, dayOf, freeFilterTools, isCount, isNotKept, lastCall, parseWindow, toolEntries } from '../mcp-format';
import { focusRow, rowKeyTarget } from '../pick-rows';
import { ProfileForm, blankForm, changesOf, rebaseForm, sameForm, sameMembers, toForm } from './profile-form';

/** One switch of the card's tool groups. */
interface ToolSwitch {
  key: string;
  name: string;
  /**
   * What the switch is called to a screen reader: the tool's name — and, for a published tool
   * that holds a built-in tool's name, that it is the published one: two switches, not one name twice.
   */
  label: string;
  builtIn: boolean;
  on: boolean;
  /** Why the switch cannot be used as things stand; null when it can. */
  blocked: string | null;
  /** The id of the hidden text that says why it is blocked: a title reaches no screen reader. */
  whyId: string;
  /**
   * True when the group's switch turns this one on: a tool of it that can be used — but not one that
   * writes, nor a draft, nor a published tool that would take a built-in one's place, which are
   * switched on one by one.
   */
  bulk: boolean;
  /** It saves something for people. */
  writes: boolean;
  draft: boolean;
  /** A built-in tool of a later update: drawn in its place, never switched on. */
  later: boolean;
  /** A published tool saved under a name a built-in tool took later, which it is offered in place of. */
  sharesName: boolean;
}

/** One group of the card's switches: the built-in tools of a group, or the published ones. */
interface ToolGroup {
  id: string;
  label: string;
  hint: string;
  /** True when every tool of the group comes with a later update. */
  later: boolean;
  switches: ToolSwitch[];
  /** `4 of 5`: the switches that are on, of all the group's. */
  count: string;
  /** The group's switch: on while any of its switches is. */
  on: boolean;
  /** False when the group's switch has nothing to switch: none of its tools on, none it turns on. */
  usable: boolean;
  /** The published group lays its longer names out in two columns. */
  wide: boolean;
}

/** What the line of the published group says it covers; the built-in ones have their own in {@link TOOL_GROUPS}. */
const PUBLISHED_HINT = 'saved log queries granted to this profile';

/** Why a tool of a signal the server keeps nothing of is not offered. */
const NOT_KEPT: Readonly<Record<string, string>> = {
  traces: 'Not offered: tracing is switched off on this server.',
  metrics: 'Not offered: this server keeps no metrics.',
  logs: 'Not offered: this server keeps no logs.',
  alerts: 'Not offered: the alerts are switched off on this server.',
};

/**
 * The published tool a profile is offered in place of a built-in one: published, granted, and
 * saved under the built-in tool's name before the built-in tool took it.
 */
function replacing(tool: McpBuiltInTool, granted: readonly McpPublishedTool[]): McpPublishedTool | undefined {
  return granted.find(t => t.sharesBuiltInName && t.published && t.name === tool.name);
}

/** True when a profile is offered the built-in tool, as the server decides it (`OffersBuiltIn`). */
function offers(p: Pick<McpProfile, 'toolsMode' | 'tools' | 'freeFilters'>, t: McpBuiltInTool, granted: readonly McpPublishedTool[]): boolean {
  return p.toolsMode !== 'publishedOnly' && t.enabled && t.available !== false && p.tools.includes(t.name)
      && (p.freeFilters || !t.takesFreeFilter) && !replacing(t, granted);
}

const NEW = 'new';

/** The id of a switch's hidden reason: `b:logs_search` → `mcp-tool-why-b-logs_search`. */
const whyIdOf = (key: string): string => 'mcp-tool-why-' + key.replace(':', '-');

/** The id of the card's error line, for the field it is about to point at. */
const ERROR_ID = 'mcp-profile-error';

/** The field of the card that a refusal's `field` names, by the server's name for it. */
const FORM_FIELDS: Readonly<Record<string, keyof ProfileForm>> = {
  name: 'name', description: 'description', toolsMode: 'toolsMode', tools: 'builtIn', publishedTools: 'published',
  services: 'services', maskingMode: 'maskingMode', freeFilters: 'freeFilters', maxEvents: 'maxEvents',
  maxWindowMinutes: 'window', callsPerMinute: 'callsPerMinute',
};

/**
 * Profiles: a key and what that key may do. The list on the left, the card of the picked
 * profile — or of a new one — on the right.
 */
@Component({
  selector: 'app-mcp-profiles-tab',
  imports: [FormsModule, LucideAngularModule, SectionComponent, ModalComponent],
  templateUrl: './profiles-tab.html',
  styleUrl: './profiles-tab.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProfilesTabComponent {
  readonly store = inject(McpSectionStore);

  /** Goes up by one each time another tab asks for a blank profile to be opened here. */
  readonly createRequest = input(0);

  readonly errorId = ERROR_ID;
  readonly asCount = asCount;
  readonly laterNote = LATER_NOTE;

  /** The profile in the card: an id, `new`, or null while there is none to show. */
  readonly selectedId = signal<string | null>(null);
  readonly isNew = computed(() => this.selectedId() === NEW);
  readonly selected = computed<McpProfile | null>(() =>
    this.store.profiles().find(p => p.id === this.selectedId()) ?? null);

  readonly form = signal<ProfileForm>(this.blank());
  /** The profile as the card was filled with it or last saved it: what "unsaved" is measured against. */
  private readonly baseline = signal<ProfileForm>(this.form());
  readonly dirty = computed(() => this.selectedId() !== null && !sameForm(this.form(), this.baseline()));

  readonly saving = signal(false);
  readonly error = signal<string | null>(null);
  readonly errorField = signal<string | null>(null);
  readonly serviceDraft = signal('');

  /**
   * Goes up each time the card is filled anew: another profile, a blank one, the same one
   * again. An answer to a change touches the card only while it is the card the change was
   * sent from — a new profile's card left and opened again is another card.
   */
  private card = 0;

  readonly confirming = signal<'delete' | 'rotate' | null>(null);
  readonly working = signal(false);

  readonly windowMinutes = computed(() => parseWindow(this.form().window));

  /** The fields that cannot be saved as they stand, or that the last refusal was about. */
  readonly invalid = computed(() => {
    const f = this.form();
    const named = this.errorField();
    return {
      name: named === 'name',
      maxEvents: !isCount(f.maxEvents) || named === 'maxEvents',
      window: this.windowMinutes() === null || named === 'maxWindowMinutes',
      callsPerMinute: !isCount(f.callsPerMinute) || named === 'callsPerMinute',
    };
  });

  // ── The list ────────────────────────────────────────────────────────────────

  /**
   * The list. A profile's tools are what its key is offered: the built-in ones by group — those
   * switched off for the server, withdrawn with free-form filters, or given up to a published
   * tool of the same name not counted —, and the published ones granted to it.
   */
  readonly rows = computed(() => {
    const builtIn = this.store.overview()?.tools ?? [];
    const published = this.store.publishedTools();
    return this.store.profiles().map(p => {
      const granted = published.filter(t => t.profiles.includes(p.id));
      const byGroup = TOOL_GROUPS
        .map(g => ({ label: g.label, n: builtIn.filter(t => (t.group ?? t.signal) === g.id && offers(p, t, granted)).length }))
        .filter(g => g.n > 0);
      const publishedOnly = p.toolsMode === 'publishedOnly';
      return {
        profile: p,
        note: [p.description, p.services.length ? p.services.join(', ') : 'all services'].filter(Boolean).join(' · '),
        tools: publishedOnly ? 'Published only'
          : byGroup.length ? byGroup.map(g => `${g.label} ${g.n}`).join(' · ') : 'No built-in tools',
        published: publishedOnly || granted.length ? `${granted.length} published` : '',
        masking: p.maskingMode === 'strict' ? 'Strict' : 'Standard',
        last: lastCall(p.lastCallAt),
      };
    });
  });

  /**
   * Published tools saved under a name a built-in tool took later: the list says what becomes of
   * each. Only a published one stands in for the built-in tool; a draft is offered to nobody.
   */
  readonly sharedNames = computed(() => this.store.tools().filter(t => t.sharesBuiltInName)
    .map(t => ({ id: t.id, name: t.name, published: t.published })));

  /** The row the Tab key stops at: the picked one — or the first, while a new profile is in the card. */
  readonly tabStop = computed(() => this.selected()?.id ?? this.store.profiles()[0]?.id ?? null);

  // ── The card ────────────────────────────────────────────────────────────────

  readonly created = computed(() => {
    const p = this.selected();
    return p ? `created by ${p.createdBy || 'unknown'} · ${dayOf(p.createdAt)}` : '';
  });

  /**
   * The card's switches in groups: the built-in tools by signal — those of a later update in
   * their places, greyed — then the published tools. A switch shows on only where the tool would
   * be offered; one that cannot be used says why.
   */
  readonly toolGroups = computed<ToolGroup[]>(() => {
    const f = this.form();
    const publishedOnly = f.toolsMode === 'publishedOnly';
    const kept = this.store.overview()?.signals;
    const grantedNow = this.store.tools().filter(t => f.published.includes(t.id));
    const blockedFor = (t: McpBuiltInTool): string | null =>
      publishedOnly ? 'Not offered: the profile takes published tools only.'
      : isNotKept(t, kept) ? NOT_KEPT[t.signal] ?? 'Not offered on this server.'
      : !t.enabled ? 'Switched off for the whole server on the Tools tab.'
      : replacing(t, grantedNow) ? `Not offered: the published ${t.name} granted to this profile takes its place.`
      : t.takesFreeFilter && !f.freeFilters ? 'Withdrawn: free-form filters are off for this profile.'
      : null;

    const entries = toolEntries(this.store.overview()?.tools ?? []);
    const builtInNames = new Set(entries.map(e => e.name));
    const groups: ToolGroup[] = TOOL_GROUPS.map(g => {
      const own = entries.filter(e => e.group === g.id);
      return this.group(g.id, g.label, g.hint, own.map(e => {
        const key = 'b:' + e.name;
        const blocked = e.tool ? blockedFor(e.tool) : LATER_NOTE;
        return {
          key, name: e.name, label: e.name, builtIn: true, on: !blocked && f.builtIn.includes(e.name), blocked,
          whyId: whyIdOf(key), bulk: !blocked && !e.writes, writes: e.writes, draft: false, later: e.tool === null, sharesName: false,
        };
      }), own.length > 0 && own.every(e => e.tool === null));
    }).filter(g => g.switches.length > 0);

    const saved = this.store.tools().map<ToolSwitch>(t => ({
      key: 'p:' + t.id, name: t.name, label: builtInNames.has(t.name) ? `${t.name}, published` : t.name,
      builtIn: false, on: f.published.includes(t.id), blocked: null, whyId: whyIdOf('p:' + t.id),
      bulk: t.published && !t.sharesBuiltInName, writes: false, draft: !t.published, later: false, sharesName: !!t.sharesBuiltInName,
    }));
    if (saved.length) groups.push(this.group('published', 'Published', PUBLISHED_HINT, saved, false));
    return groups;
  });

  private group(id: string, label: string, hint: string, switches: ToolSwitch[], later: boolean): ToolGroup {
    const on = switches.filter(s => s.on).length;
    return {
      id, label, hint, later, switches,
      count: `${on} of ${switches.length}`,
      on: on > 0,
      usable: on > 0 || switches.some(s => s.bulk),
      wide: id === 'published',
    };
  }

  /** What the `writes` beside a switch means; empty while no tool of the server's writes. */
  readonly writesNote = computed(() => this.toolGroups().some(g => g.switches.some(s => s.writes))
    ? `${WRITES_NOTE} Off in every profile until switched on here, one by one. At most 50 queries and 20 waiting drafts per profile.` : '');

  /** The tools a profile's Free-form filters switch withdraws, named in its hint. */
  readonly freeFilterNote = computed(() => {
    const names = freeFilterTools(this.store.overview()?.tools ?? []);
    return `Off withdraws the tools that take a question the AI writes${names.length ? ': ' + names.join(', ') : ''}.`;
  });

  /** Services that can still be added: known ones the profile does not list yet. */
  readonly serviceOptions = computed(() => this.store.services().filter(s => !this.form().services.includes(s)));

  constructor() {
    // The card follows the store: this tab stays mounted while another is shown, and a tool's
    // editor over there grants and withdraws the very tools this card has switches for.
    effect(() => {
      const profiles = this.store.profiles();
      const tools = this.store.tools();
      untracked(() => this.follow(profiles, tools));
    });
    effect(() => {
      if (this.createRequest() > 0) untracked(() => this.startNew());
    });
    effect(() => this.store.setDirty('profile', this.dirty()));
  }

  /** A blank card: the tools a new profile is given — the log tools; trace tools are switched on in it. */
  private blank(): ProfileForm {
    return blankForm((this.store.overview()?.tools ?? []).filter(t => t.defaultOn).map(t => t.name));
  }

  /** A form without the grants of tools that are gone: the server refuses an id that is no tool's. */
  private known(form: ProfileForm, tools: readonly McpPublishedTool[] = this.store.tools()): ProfileForm {
    const published = form.published.filter(id => tools.some(t => t.id === id));
    return published.length === form.published.length ? form : { ...form, published };
  }

  /**
   * Brings the card up to date with the store: starts on the first profile once the list is
   * there, moves off a profile that is gone, and otherwise lays what the user has changed over
   * the profile as it is now — with nothing unsaved that is the profile itself.
   */
  private follow(profiles: readonly McpProfile[], tools: readonly McpPublishedTool[]): void {
    const id = this.selectedId();
    const profile = id === null || id === NEW ? null : profiles.find(p => p.id === id) ?? null;
    if (id !== NEW && !profile) {
      this.open(profiles[0]?.id ?? null);
      return;
    }
    const base = this.baseline();
    // A new profile has nothing in the store to follow; only a tool deleted meanwhile leaves it.
    const saved = this.known(profile ? toForm(profile) : base, tools);
    const form = this.known(rebaseForm(this.form(), base, saved), tools);
    if (!sameForm(saved, base)) this.baseline.set(saved);
    if (!sameForm(form, this.form())) this.form.set(form);
  }

  /** Puts a profile (or a blank one) into the card, with nothing unsaved. */
  private open(id: string | null): void {
    const profile = id === null || id === NEW ? null : this.store.profiles().find(p => p.id === id) ?? null;
    const form = this.known(profile ? toForm(profile) : this.blank());
    this.card++;
    this.selectedId.set(id);
    this.form.set(form);
    this.baseline.set(form);
    this.error.set(null);
    this.errorField.set(null);
    this.serviceDraft.set('');
  }

  private mayDiscard(): boolean {
    return !this.dirty() || confirm('This profile has unsaved changes. Discard them?');
  }

  /** Puts a profile into the card; false when the card keeps what it has (unsaved input, and the answer was no). */
  pick(id: string): boolean {
    if (id === this.selectedId()) return true;
    if (!this.mayDiscard()) return false;
    this.open(id);
    return true;
  }

  onRowKey(event: KeyboardEvent, index: number): void {
    const rows = this.rows();
    const target = rowKeyTarget(event, index, rows.length);
    if (target === null) return;
    event.preventDefault();
    if (this.pick(rows[target].profile.id)) focusRow(event, target - index);
  }

  startNew(): void {
    if (this.isNew() || !this.mayDiscard()) return;
    this.open(NEW);
  }

  cancel(): void {
    if (this.isNew()) this.open(this.store.profiles()[0]?.id ?? null);
    else this.open(this.selectedId());
  }

  /**
   * Changes fields of the card. A refusal is about the value it refused: once the field it
   * names holds another, the refusal — its sentence and its mark — is about nothing on screen,
   * and goes. Whether the new value will do is asked again on save.
   */
  patch(change: Partial<ProfileForm>): void {
    this.form.update(f => ({ ...f, ...change }));
    const about = this.errorField();
    const field = about === null ? undefined : FORM_FIELDS[about];
    if (field !== undefined && field in change) this.fail(null, null);
  }

  /** `aria-describedby` of a field: the error line while it is about that field, else nothing. */
  describes(field: string): string | null {
    return this.error() !== null && this.errorField() === field ? ERROR_ID : null;
  }

  toggleTool(t: ToolSwitch): void {
    if (t.blocked) return;
    const id = t.key.slice(2);
    const flip = (list: string[]) => (list.includes(id) ? list.filter(x => x !== id) : [...list, id]);
    const f = this.form();
    this.patch(t.builtIn ? { builtIn: flip(f.builtIn) } : { published: flip(f.published) });
  }

  /**
   * A group's switch: off while any of its tools is on switches them all off; otherwise it
   * switches on every tool of the group that can be — of the published ones, those that are
   * published and take no built-in tool's place: a draft, or a log query under a built-in name
   * that would stand in for the built-in tool, is switched on by itself, and so is a tool that
   * writes. A tool that cannot be used is left as it is.
   */
  toggleGroup(g: ToolGroup): void {
    const ids = g.switches.filter(s => (g.on ? s.on : s.bulk)).map(s => s.key.slice(2));
    if (!ids.length) return;
    const set = (list: string[]) => (g.on ? list.filter(x => !ids.includes(x)) : [...list, ...ids.filter(x => !list.includes(x))]);
    const f = this.form();
    this.patch(g.id === 'published' ? { published: set(f.published) } : { builtIn: set(f.builtIn) });
  }

  addService(): void {
    const name = this.serviceDraft().trim();
    if (name && !this.form().services.some(s => s.toLowerCase() === name.toLowerCase())) {
      this.patch({ services: [...this.form().services, name] });
    }
    this.serviceDraft.set('');
  }

  removeService(name: string): void {
    this.patch({ services: this.form().services.filter(s => s !== name) });
  }

  async save(): Promise<void> {
    const f = this.form();
    const window = this.windowMinutes();
    if (!f.name.trim()) return this.fail('Name is required.', 'name');
    if (!isCount(f.maxEvents)) return this.fail('Rows per call is a whole number above zero.', 'maxEvents');
    if (window === null) return this.fail('Write the time window with a unit: 30m, 24h, 7d.', 'maxWindowMinutes');
    if (!isCount(f.callsPerMinute)) return this.fail('Calls per minute is a whole number above zero.', 'callsPerMinute');

    const id = this.selectedId()!;
    const card = this.card;
    const name = f.name.trim();
    // What a refusal calls the profile when the card has moved on: the name it is listed under.
    const listed = this.selected()?.name ?? name;
    this.fail(null, null);
    this.saving.set(true);
    try {
      if (id === NEW) {
        const input: McpProfileInput = {
          name, description: f.description.trim(), toolsMode: f.toolsMode, tools: f.builtIn,
          services: f.services, maskingMode: f.maskingMode, freeFilters: f.freeFilters,
          maxEvents: f.maxEvents, maxWindowMinutes: window, callsPerMinute: f.callsPerMinute,
        };
        if (!sameMembers(f.published, this.baseline().published)) input.publishedTools = f.published;
        // The key is the store's to show, whatever the card — or the tab — holds by the time it
        // arrives; this answer is the only place it exists.
        this.settle(card, await this.store.createProfile(input), f);
      } else {
        // What was changed here and nothing else: the server keeps every field the body leaves
        // out, so a save that is about the name cannot undo what somebody else did meanwhile —
        // a tool's editor that withdrew a grant, another administrator who narrowed the services.
        this.settle(card, await this.store.updateProfile(id, changesOf(f, this.baseline(), window)), f);
      }
    } catch (e) {
      const problem = mcpError(e, 'The profile could not be saved.');
      this.refused(card, listed, problem.error, problem.field ?? null);
    } finally {
      this.saving.set(false);
    }
  }

  /**
   * The card after a save sent from `card` was answered with `saved` — when it is still that
   * card. Filled anew meanwhile, after the question — another profile, or another new one —
   * it is not touched. Otherwise it becomes the profile as the server kept it, with whatever
   * was typed while the save was on its way kept on top, unsaved.
   */
  private settle(card: number, saved: McpProfile, sent: ProfileForm): void {
    if (this.card !== card) return;
    const fresh = this.known(toForm(saved));
    this.selectedId.set(saved.id);
    this.baseline.set(fresh);
    this.form.set(this.known(rebaseForm(this.form(), sent, fresh)));
  }

  /**
   * A change sent from `card` that the server refused: said on that card — or, when the card
   * has been filled anew meanwhile, said there with the profile's name and pointing at no
   * field of what the card holds now.
   */
  private refused(card: number, name: string, message: string, field: string | null): void {
    if (this.card === card) this.fail(message, field);
    else this.fail(`“${name}”: ${message}`, null);
  }

  private fail(message: string | null, field: string | null): void {
    this.error.set(message);
    this.errorField.set(field);
  }

  // ── The key, and deleting ───────────────────────────────────────────────────

  async rotate(): Promise<void> {
    const profile = this.selected();
    if (!profile) return;
    const card = this.card;
    this.working.set(true);
    try {
      // The new key is the store's to show, as the key of a new profile is.
      await this.store.rotateKey(profile.id);
      this.confirming.set(null);
    } catch (e) {
      this.refused(card, profile.name, mcpError(e, 'The key could not be rotated.').error, null);
      this.confirming.set(null);
    } finally {
      this.working.set(false);
    }
  }

  async remove(): Promise<void> {
    const profile = this.selected();
    if (!profile) return;
    const card = this.card;
    this.working.set(true);
    try {
      // Once the profile is gone from the store the card moves to the first one left, whatever
      // it held. Until then — and when the server refuses — what was typed stays unsaved input.
      await this.store.deleteProfile(profile.id);
      this.confirming.set(null);
    } catch (e) {
      this.refused(card, profile.name, mcpError(e, 'The profile could not be deleted.').error, null);
      this.confirming.set(null);
    } finally {
      this.working.set(false);
    }
  }
}
