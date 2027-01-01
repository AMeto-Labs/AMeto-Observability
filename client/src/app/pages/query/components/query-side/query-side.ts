import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { LucideAngularModule } from 'lucide-angular';

import { AiQueryDto, QueryField, SavedQueryDto } from '../../../../core/models/query.model';
import { shareOf } from '../../util/query-suggest';

/** Fields listed at once; the search finds the rest. */
const MAX_LISTED = 150;
/** Of the fields every row has, those that are listed before a search. */
const LISTED = new Set(['@t', '@tr', '@service', '@l', '@name', '@duration', '@status']);

/** Beside the editor: the queries kept, those an AI saved, those run lately, and the fields there are to ask for. */
@Component({
  selector: 'app-query-side',
  imports: [LucideAngularModule],
  templateUrl: './query-side.html',
  styleUrl: './query-side.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QuerySideComponent {
  readonly saved = input.required<readonly SavedQueryDto[]>();
  readonly openId = input<string | null>(null);
  readonly fromAi = input<readonly AiQueryDto[]>([]);
  readonly openAiId = input<string | null>(null);
  /** Whether the user may take a query out of the AI's list, which is everybody's. */
  readonly mayRemove = input(false);
  readonly history = input.required<readonly string[]>();
  readonly fields = input.required<{ readonly own: readonly QueryField[]; readonly logged: readonly QueryField[] }>();
  readonly fieldsState = input.required<'loading' | 'ready' | 'failed'>();
  /** What the fields are of: `events`, `spans`. */
  readonly of = input('events');

  readonly keep = output<void>();
  readonly openSaved = output<SavedQueryDto>();
  readonly openFromAi = output<AiQueryDto>();
  readonly removeFromAi = output<AiQueryDto>();
  readonly openText = output<string>();
  readonly forget = output<string>();
  readonly insert = output<string>();
  readonly reload = output<void>();

  protected readonly wanted = signal('');
  private readonly found = computed(() => {
    const wanted = this.wanted().trim().toLowerCase();
    const { own, logged } = this.fields();
    return wanted
      ? [...own, ...logged].filter(f => f.path.toLowerCase().includes(wanted))
      : [...own.filter(f => LISTED.has(f.path)), ...logged];
  });
  protected readonly listed = computed(() => this.found().slice(0, MAX_LISTED));
  protected readonly hidden = computed(() => this.found().length - this.listed().length);
  protected readonly shareOf = shareOf;

  /** A path in two, so that a narrow list cuts its middle: what tells one field from the next is the end. */
  protected ends(path: string): [string, string] {
    const at = path.lastIndexOf('.');
    return at > 0 && path.length > 22 ? [path.slice(0, at), path.slice(at)] : [path, ''];
  }

  /** A query on one line. */
  protected oneLine(text: string): string { return text.replace(/\s+/g, ' ').trim(); }
}
