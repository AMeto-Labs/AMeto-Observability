import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, computed, effect, inject, signal, untracked,
} from '@angular/core';
import { Location } from '@angular/common';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, NavigationStart, ParamMap, Router } from '@angular/router';
import { LucideAngularModule } from 'lucide-angular';

import { ModalComponent } from '../../../../shared/components/ui';
import { copyToClipboard } from '../../../../shared/utils/clipboard';
import { SettingsDirtyService } from '../../settings-dirty.service';
import { MCP_TABS, McpSectionStore, McpTabId, RevealedKey } from './mcp.store';
import { ConnectionTabComponent } from './connection-tab/connection-tab';
import { ProfilesTabComponent } from './profiles-tab/profiles-tab';
import { MaskingTabComponent } from './masking-tab/masking-tab';
import { ToolsTabComponent } from './tools-tab/tools-tab';
import { ToolEditorComponent } from './tool-editor/tool-editor';
import { ActivityTabComponent } from './activity-tab/activity-tab';

const isTab = (value: string | null): value is McpTabId => MCP_TABS.some(t => t.id === value);

/** A place in the section: a tab, and on the Tools tab the tool in the editor — its id, `new`, or null for the list. */
interface Place {
  tab: McpTabId;
  tool: string | null;
}

const placeOf = (params: ParamMap): Place => {
  const requested = params.get('mcp');
  const tab = isTab(requested) ? requested : 'connection';
  return { tab, tool: tab === 'tools' ? params.get('tool') || null : null };
};

const samePlace = (a: Place, b: Place): boolean => a.tab === b.tab && a.tool === b.tool;

/**
 * How long Done takes nothing down after it has taken a key down. The next key comes up in the
 * same dialog, its Done in the same place and still focused: without the pause, the second click
 * of a double click or a repeated Enter would take a key down that was never seen.
 */
export const DONE_PAUSE_MS = 700;

/**
 * How long after a key has come up a click the browser counts as the second or a later one of a
 * run is taken for the rest of a double click, and dropped. A system can be set to count clicks
 * 900 ms apart as one run, which is longer than the pause. Past this a click is somebody
 * clicking, however the browser counts it: every click made inside the system's interval
 * lengthens the run, and a rule with no end to it would drop them all, without a word.
 *
 * The page behind the last key's dialog is shielded for as long, from the click that took the
 * key down (`pageShielded`): there is no Done left to count the click.
 */
export const DOUBLE_CLICK_MS = 1000;

/**
 * Where the browser's current history entry stands among the others, where the browser says:
 * the Navigation API's index. Null without that API.
 */
const historyIndex = (): number | null =>
  (globalThis as { navigation?: { currentEntry?: { index: number } | null } }).navigation?.currentEntry?.index ?? null;

/**
 * Settings → AI / MCP: the Model Context Protocol endpoint for AI assistants — where it is and
 * how a client connects, the profiles and their keys, what is hidden from an answer, the tools
 * an assistant is offered, and the record of its calls (docs/MCP.md).
 *
 * The tab and the tool being edited live in the URL (`?mcp=tools&tool=<id>`), next to the
 * settings page's own `?tab=`: a refresh, a shared link and the back button all land where the
 * reader was.
 */
@Component({
  selector: 'app-mcp-section',
  imports: [
    LucideAngularModule, ModalComponent,
    ConnectionTabComponent, ProfilesTabComponent, MaskingTabComponent,
    ToolsTabComponent, ToolEditorComponent, ActivityTabComponent,
  ],
  providers: [McpSectionStore],
  templateUrl: './mcp-section.html',
  styleUrl: './mcp-section.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class McpSectionComponent {
  readonly store = inject(McpSectionStore);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly location = inject(Location);
  private readonly dirtyService = inject(SettingsDirtyService);
  private readonly host: ElementRef<HTMLElement> = inject(ElementRef);

  readonly tabs = MCP_TABS;

  private readonly params = toSignal(this.route.queryParamMap, { initialValue: this.route.snapshot.queryParamMap });

  /** Where the URL points. */
  private readonly requested = computed(() => placeOf(this.params()), { equal: samePlace });

  /**
   * Where the section is. It goes where the URL points — with one exception: out of an editor
   * that holds unsaved input it goes only after the question. The editor is drawn from this,
   * not from the URL, because the URL has already changed by the time anyone can be asked: the
   * browser's Back and Forward do not wait for an answer.
   */
  private readonly place = signal<Place>(placeOf(this.route.snapshot.queryParamMap));

  /** The history entry of the place, by its index (see historyIndex); null where that is not known. */
  private placeEntry = historyIndex();

  /** True while the Router follows the browser's Back or Forward rather than a move of the page's own. */
  private traversing = false;

  readonly activeTab = computed<McpTabId>(() => this.place().tab);

  /** The tool open in the editor: its id, `new`, or null while the list is shown. */
  readonly editing = computed<string | null>(() => this.place().tool);

  /** The tabs opened so far; each is created on its first visit. */
  readonly visited = signal<ReadonlySet<McpTabId>>(new Set<McpTabId>());

  /** Counts "Create a profile key" clicks on the Connection tab; the Profiles tab opens a blank profile on each. */
  readonly createRequest = signal(0);

  /**
   * The key on screen: the first of those that arrived and have not been taken down. Shown
   * here, not on the Profiles tab that asked for it: by the time a key arrives that tab may be
   * hidden behind another, and a dialog inside a hidden tab is not seen at all.
   */
  readonly revealed = computed<RevealedKey | null>(() => this.store.keys()[0] ?? null);
  /** Named as the list names the profile now; a profile gone from the list, as it was named when its key arrived. */
  readonly keyTitle = computed(() => {
    const r = this.revealed();
    if (!r) return '';
    return `Key of “${this.store.profiles().find(p => p.id === r.profileId)?.name ?? r.profile}”`;
  });
  /** Said under the key while others wait behind it: each is shown once, and none should come as a surprise. */
  readonly keysBehind = computed(() => {
    const behind = this.store.keys().length - 1;
    if (behind < 1) return '';
    return behind === 1
      ? 'Another key is waiting: it is shown after this one.'
      : `${behind} more keys are waiting: they are shown one at a time after this one.`;
  });
  /** The key whose Copy button says it was copied, for a moment; a key shown after it was not. */
  readonly copied = signal<string | null>(null);
  /** True for a moment after Done took a key down (see DONE_PAUSE_MS): the key shown meanwhile cannot be taken down yet. */
  readonly doneHeld = signal(false);
  private donePause: ReturnType<typeof setTimeout> | undefined;
  /**
   * True for a moment after the last key was taken down: for as long as a click may still be the
   * rest of a double click on its Done (DOUBLE_CLICK_MS), which is longer than Done is held. A
   * system set to a slow double click sends the second click after that pause, and it fell on the
   * page — on a profile's row, on the navigation.
   */
  private readonly lastTakenDown = signal(false);
  private shieldPause: ReturnType<typeof setTimeout> | undefined;
  /**
   * True for that moment, while the page behind the last key's dialog takes neither a click nor a
   * press of Enter or Space; a key that comes up meanwhile ends it, and has its own dialog over
   * the page. The shield in the template is drawn by this and shieldKey reads it: one word for
   * both, so that the page is never shielded longer from the pointer than from the keys.
   */
  readonly pageShielded = computed(() => this.lastTakenDown() && this.revealed() === null);
  /** When the key on screen came up (see DOUBLE_CLICK_MS). */
  private shownAt = 0;
  /** True from a press of Enter or Space that is not the page's (see shieldKey) until a press that is. */
  private pressSpent = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      clearTimeout(this.donePause);
      clearTimeout(this.shieldPause);
    });
    // At the window and on the way down: before anything in the page hears the key.
    const shieldKey = (key: KeyboardEvent): void => this.shieldKey(key);
    window.addEventListener('keydown', shieldKey, true);
    inject(DestroyRef).onDestroy(() => window.removeEventListener('keydown', shieldKey, true));
    effect(() => {
      if (this.revealed()) this.shownAt = Date.now();
    });
    // A key comes up read from its top: the dialog is the one the key before it stood in, and
    // where its title or its middle was scrolled to — in a window too low for all of it — is
    // where the next key's would begin, its name from the third line.
    afterRenderEffect(() => {
      if (!this.revealed()) return;
      for (const scrolled of this.host.nativeElement.querySelectorAll('.m-key-dialog .modal__title, .m-key-scroll')) {
        scrolled.scrollTop = 0;
      }
    });
    this.router.events.pipe(takeUntilDestroyed()).subscribe(e => {
      if (e instanceof NavigationStart) this.traversing = e.navigationTrigger === 'popstate';
    });
    effect(() => this.dirtyService.mark('ai-mcp', this.store.anyDirty()));
    effect(() => {
      const requested = this.requested();
      untracked(() => this.follow(requested));
    });
    effect(() => {
      const tab = this.activeTab();
      untracked(() => this.visited.update(seen => (seen.has(tab) ? seen : new Set(seen).add(tab))));
    });
    void this.store.load();
  }

  select(tab: McpTabId): void {
    if (tab === this.activeTab() && this.editing() === null) return;
    if (!this.mayLeaveEditor()) return;
    this.go({ mcp: tab, tool: null });
  }

  /** Opens the editor on a tool (`new` for a blank one). `afterSave` skips the question: there is nothing left to lose. */
  openTool(id: string, afterSave = false): void {
    if (!afterSave && !this.mayLeaveEditor()) return;
    this.go({ mcp: 'tools', tool: id });
  }

  closeEditor(): void {
    this.go({ mcp: 'tools', tool: null });
  }

  newProfile(): void {
    this.createRequest.update(n => n + 1);
    this.go({ mcp: 'profiles', tool: null });
  }

  /** Copy: the key this button was drawn beside, as Done takes down the one it was drawn for. */
  async copyKey(shown: RevealedKey): Promise<void> {
    const { key } = shown;
    await copyToClipboard(key);
    this.copied.set(key);
    setTimeout(() => this.copied.update(k => (k === key ? null : k)), 1500);
  }

  /**
   * Done: takes down `key`, the key this Done was drawn for — not whatever is first by the time
   * the click is handled. Then Done takes nothing down for a moment, whether the next key comes
   * up in its place at once or arrives just after the dialog closed; a key shown with nothing
   * taken down just before it is not held up.
   *
   * A click that is the second or a later one of a run — the rest of a double click — takes
   * nothing down either while the key has only just come up (DOUBLE_CLICK_MS): the pause is
   * 700 ms, and the slowest double click a system's settings offer is 900. That covers a key
   * that comes up under a double click begun elsewhere as well. A system set past a second by
   * other means is not covered; a rule with no end to it was, and dropped every click of
   * somebody clicking on. The pause stays for whatever does not count its clicks.
   */
  done(key: RevealedKey, click?: Event): void {
    if (click instanceof MouseEvent && click.detail > 1 && Date.now() - this.shownAt < DOUBLE_CLICK_MS) return;
    if (this.doneHeld() || this.revealed() !== key) return;
    this.store.acknowledgeKey(key);
    this.doneHeld.set(true);
    clearTimeout(this.donePause);
    this.donePause = setTimeout(() => this.doneHeld.set(false), DONE_PAUSE_MS);
    if (this.revealed() !== null) return;
    // That was the last key: its dialog goes, and the page behind it is shielded (pageShielded).
    // The press that took it down has done its work: what it repeats is not the page's.
    this.pressSpent = true;
    this.lastTakenDown.set(true);
    clearTimeout(this.shieldPause);
    this.shieldPause = setTimeout(() => this.lastTakenDown.set(false), DOUBLE_CLICK_MS);
  }

  /**
   * Enter held down on Done repeats, and each repeat is a click: past the pause the next key
   * would be taken down unseen. A repeat is not a press; it activates nothing.
   */
  holdRepeat(key: KeyboardEvent): void {
    if (key.repeat && (key.key === 'Enter' || key.key === ' ')) key.preventDefault();
  }

  /**
   * What the shield is to a click (mcp-section.html), for Enter and Space. When the last key's
   * dialog closes, the focus goes back to what had it before the dialog came up — the button
   * that asked for the rotation, a switch that saves on a press — and the second of two quick
   * presses of Enter on Done would be that control's. For as long as the page is shielded
   * (pageShielded) the key reaches nothing in it. A key held down is one press however long it
   * is held: its repeats reach nothing either, past that moment as well.
   */
  private shieldKey(key: KeyboardEvent): void {
    if (key.key !== 'Enter' && key.key !== ' ') return;
    if (this.pageShielded()) this.pressSpent = true;
    else if (!key.repeat) this.pressSpent = false;
    if (!this.pressSpent) return;
    key.preventDefault();
    key.stopPropagation();
  }

  /** Leaving the editor drops what it holds; ask once when that is something. */
  private mayLeaveEditor(): boolean {
    if (this.editing() === null || !this.store.dirty().tool) return true;
    if (!confirm('This tool has unsaved changes. Discard them?')) return false;
    this.store.setDirty('tool', false);
    return true;
  }

  /**
   * Goes where the URL now points. A move made inside the section has asked its question
   * before it touched the URL, and cleared the flag; what arrives here with the flag still up
   * is Back, Forward or an address typed by hand — out of an editor with unsaved input. "No"
   * keeps the editor, and its address with it (see `stay`).
   */
  private follow(requested: Place): void {
    const here = this.place();
    if (samePlace(requested, here)) return;
    if (here.tool !== null && this.store.dirty().tool) {
      if (!confirm('This tool has unsaved changes. Discard them?')) {
        this.stay(here);
        return;
      }
      this.store.setDirty('tool', false);
    }
    this.place.set(requested);
    this.placeEntry = historyIndex();
  }

  /**
   * "No" to leaving the editor: the address goes back to the editor's. After Back or Forward
   * that is a step back through the history to the editor's own entry, so the entry Back went
   * to is still there for the next Back. Where the browser does not say where its entries
   * stand, the editor's address takes the place of the one just entered instead — that entry
   * is lost, but the address is right.
   */
  private stay(here: Place): void {
    const now = historyIndex();
    if (this.traversing && this.placeEntry !== null && now !== null && now !== this.placeEntry) {
      this.location.historyGo(this.placeEntry - now);
      return;
    }
    this.go({ mcp: here.tab, tool: here.tool }, true);
  }

  private go(queryParams: Record<string, string | null>, replaceUrl = false): void {
    void this.router.navigate([], { relativeTo: this.route, queryParams, queryParamsHandling: 'merge', replaceUrl });
  }
}
