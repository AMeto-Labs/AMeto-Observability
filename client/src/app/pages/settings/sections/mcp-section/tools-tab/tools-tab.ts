import { ChangeDetectionStrategy, Component, computed, inject, output, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';
import { catchError, map, of, switchMap } from 'rxjs';

import { ModalComponent, SectionComponent } from '../../../../../shared/components/ui';
import { McpApiService, mcpError } from '../../../../../core/services/mcp-api.service';
import { McpOfferedTool, McpPublishedTool } from '../../../../../core/models/mcp.model';
import { McpSectionStore } from '../mcp.store';
import { LATER_NOTE, TOOL_GROUPS, WRITES_NOTE, fmtCount, isNotKept, signatureOf, toolEntries } from '../mcp-format';

/** "Payments team", "Payments team and Incident bot", "A, B and C". */
function namesOf(names: readonly string[]): string {
  return names.length > 1 ? `${names.slice(0, -1).join(', ')} and ${names.at(-1)}` : names[0] ?? '';
}

/**
 * Tools: the built-in ones by group, with a switch each for the whole server — those of a later
 * update drawn in their places, greyed; the published ones, which are saved queries an assistant
 * calls by name; and, on the right, the list one profile's key is actually offered — asked of
 * the server, not worked out here.
 */
@Component({
  selector: 'app-mcp-tools-tab',
  imports: [FormsModule, LucideAngularModule, SectionComponent, ModalComponent],
  templateUrl: './tools-tab.html',
  styleUrl: './tools-tab.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ToolsTabComponent {
  readonly store = inject(McpSectionStore);
  private readonly api = inject(McpApiService);

  /** Open the editor: a tool's id, or `new`. */
  readonly edit = output<string>();

  // ── Built-in ────────────────────────────────────────────────────────────────

  readonly laterNote = LATER_NOTE;
  /** What the mark of a tool that writes means; empty while no tool of the server's does. */
  readonly writesNote = computed(() => this.store.overview()?.tools.some(t => t.writes) ? ` ${WRITES_NOTE}` : '');

  /**
   * The built-in tools by group. A tool of a signal the server keeps nothing of — traces while
   * tracing is switched off — is greyed out: offered to no profile, whatever its switch says.
   * Calls are a dash until the count of them has been read: not yet known is no zero.
   */
  readonly builtInGroups = computed(() => {
    const calls = this.store.builtInCalls();
    const kept = this.store.overview()?.signals;
    const entries = toolEntries(this.store.overview()?.tools ?? []);
    return TOOL_GROUPS.map(s => {
      const own = entries.filter(e => e.group === s.id);
      const count = `${own.length} ${own.length === 1 ? 'tool' : 'tools'}`;
      return {
        id: s.id,
        label: s.label,
        hint: s.id === 'traces' ? `${count} · greyed out while tracing is switched off on this server`
          : s.id === 'queries' ? `${count} · ${s.hint}`
          : s.id === 'alerts' ? `${count} · of the signals a profile reads` : count,
        rows: own.map(e => ({
          entry: e,
          tool: e.tool,
          notKept: !!e.tool && isNotKept(e.tool, kept),
          calls: !e.tool ? 'later' : calls ? fmtCount(calls[e.name] ?? 0) : '—',
        })),
      };
    }).filter(g => g.rows.length > 0);
  });

  /** The tool whose switch is on its way to the server; every switch of the table waits for it. */
  readonly switching = signal<string | null>(null);
  readonly switchError = signal<string | null>(null);

  async toggleBuiltIn(name: string, enabled: boolean): Promise<void> {
    if (this.switching() !== null) return;
    this.switching.set(name);
    this.switchError.set(null);
    try {
      await this.store.setBuiltInTool(name, enabled);
    } catch (e) {
      this.switchError.set(mcpError(e, 'The tool could not be switched.').error);
    } finally {
      this.switching.set(null);
    }
  }

  // ── Published ───────────────────────────────────────────────────────────────

  /**
   * The published tools. Calls are counted by the tool, not by its name: one saved under a name
   * a built-in tool took later is counted apart from the built-in one. A dash until read.
   */
  readonly published = computed(() => {
    const calls = this.store.publishedCalls();
    const profiles = this.store.profiles();
    return this.store.tools().map(t => {
      const names = t.profiles.map(id => profiles.find(p => p.id === id)?.name).filter((n): n is string => !!n);
      return {
        tool: t,
        signature: signatureOf(t.inputSchema, true, ' · ') || '—',
        profiles: names.length === 0 ? '—' : names.length === 1 ? names[0] : `${names[0]} +${names.length - 1}`,
        profilesTitle: names.join(', ') || null,
        calls: t.published && calls ? fmtCount(calls[t.id] ?? 0) : '—',
      };
    });
  });

  /**
   * What becomes of each published tool saved under a name a built-in tool took later: the
   * profiles it is granted to are offered it in the built-in one's place. Any other profile — and
   * every one while it is a draft — is offered the built-in tool only where that is switched on:
   * not to a profile of published tools only, not with free-form filters off for a tool that
   * takes them, not while it is switched off for the server.
   */
  readonly sharedNotes = computed(() => {
    const profiles = this.store.profiles();
    return this.store.tools().filter(t => t.sharesBuiltInName).map(t => {
      const names = t.published
        ? t.profiles.map(id => profiles.find(p => p.id === id)?.name).filter((n): n is string => !!n)
        : [];
      const builtIn = `the built-in ${t.name} where it has that switched on`;
      const offered = names.length
        ? `${namesOf(names)}, granted it, ${names.length === 1 ? 'is' : 'are'} offered this log query under that name and not the built-in ${t.name}; any other profile is offered the built-in one where it has that switched on.`
        : t.published
          ? `No profile is granted it: a profile is offered ${builtIn}.`
          : `As a draft it is offered to no profile: a profile is offered ${builtIn}.`;
      return {
        id: t.id,
        text: `This ${t.name} was saved before the built-in tool took the name. ${offered} Its calls are counted apart. It is saved again under its name; no tool takes a built-in name anew.`,
      };
    });
  });

  readonly deleting = signal<McpPublishedTool | null>(null);
  readonly working = signal(false);
  readonly deleteError = signal<string | null>(null);

  askDelete(tool: McpPublishedTool): void {
    this.deleteError.set(null);
    this.deleting.set(tool);
  }

  async remove(): Promise<void> {
    const tool = this.deleting();
    if (!tool) return;
    this.working.set(true);
    try {
      await this.store.deleteTool(tool.id);
      this.deleting.set(null);
    } catch (e) {
      this.deleteError.set(mcpError(e, 'The tool could not be deleted.').error);
    } finally {
      this.working.set(false);
    }
  }

  // ── The list one profile gets ───────────────────────────────────────────────

  /** The profile picked in the panel; the first one until another is picked. */
  private readonly picked = signal<string | null>(null);
  readonly listProfile = computed(() => {
    const profiles = this.store.profiles();
    return profiles.find(p => p.id === this.picked()) ?? profiles[0] ?? null;
  });

  /** Asked again whenever the profile, the tools or the server's switches change. Null: the list could not be read. */
  readonly offered = toSignal(
    toObservable(computed(() => ({
      id: this.listProfile()?.id ?? null, profiles: this.store.profiles(), tools: this.store.tools(), overview: this.store.overview(),
    }))).pipe(
      switchMap(({ id }) => (id
        ? this.api.getOfferedTools(id).pipe(map(r => r.tools as McpOfferedTool[] | null), catchError(() => of(null)))
        : of([] as McpOfferedTool[]))),
    ),
    { initialValue: [] as McpOfferedTool[] | null },
  );

  /**
   * The list by signal, then the published tools. A built-in tool is called by its title; a
   * published one by its description, and marked where it holds a built-in tool's name.
   */
  readonly offeredGroups = computed(() => {
    const builtIn = this.store.overview()?.tools ?? [];
    const rows = (this.offered() ?? []).map(t => {
      const def = builtIn.find(b => b.name === t.name);
      return {
        tool: t,
        group: t.builtIn ? def?.group ?? def?.signal ?? 'logs' : 'published',
        title: t.builtIn ? def?.title ?? t.description : t.description,
        inPlace: !t.builtIn && !!def,
        signature: signatureOf(t.inputSchema, !t.builtIn) || 'no arguments',
      };
    });
    return [...TOOL_GROUPS, { id: 'published', label: 'Published' }]
      .map(g => ({ id: g.id, label: g.label, rows: rows.filter(r => r.group === g.id) }))
      .filter(g => g.rows.length > 0);
  });

  readonly offeredNote = computed(() => {
    const p = this.listProfile();
    if (!p) return '';
    if (p.toolsMode === 'publishedOnly') return 'Built-in tools are not offered to this profile.';
    const builtIn = this.store.overview()?.tools ?? [];
    return this.offeredGroups().flatMap(g => g.rows).filter(r => r.inPlace).map(r => {
      const own = builtIn.find(b => b.name === r.tool.name);
      const group = TOOL_GROUPS.find(g => g.id === (own?.group ?? own?.signal))?.label ?? 'its group';
      return `${p.name} is granted the published ${r.tool.name}, so that is the ${r.tool.name} its list holds; the built-in one is left out of ${group}. A profile not granted it is offered the built-in one where it has that switched on.`;
    }).join(' ');
  });

  pickProfile(id: string): void {
    this.picked.set(id);
  }
}
