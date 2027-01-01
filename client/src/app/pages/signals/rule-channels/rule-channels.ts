import { ChangeDetectionStrategy, Component, model } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { LucideAngularModule } from 'lucide-angular';

import { ChannelDraft, ChannelType, HeaderKV, SECRET_MASK, SecretKV, StepDraft, newChannel, unreadableIn } from '../rule-draft';

/**
 * A rule's notification channels: one card per channel, the fields its type needs, the routing
 * (minimum severity, escalation only) and the HTTP-flow builder. The fields are edited in place;
 * adding or removing a channel hands the host a new list.
 */
@Component({
  selector: 'app-rule-channels',
  imports: [FormsModule, LucideAngularModule],
  templateUrl: './rule-channels.html',
  styleUrl: './rule-channels.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RuleChannelsComponent {
  readonly channels = model<ChannelDraft[]>([]);

  // Documented literally (interpolation emits the {{…}} as text) — not evaluated as template expressions.
  readonly hfVarsHint = 'Substitute anywhere with {{var}}. Built-in: {{alert.name}} {{alert.value}} {{alert.severity}} {{alert.state}} {{alert.threshold}} {{alert.message}} {{alert.at}} {{alert.groups}} {{alert.group}} {{alert.count}} — escaped for where they go (URL, header, JSON, XML, form). Secret vars: {{secret.NAME}}, and captured ones, as written.';

  readonly types: { type: ChannelType; label: string }[] = [
    { type: 'telegram', label: 'Telegram' }, { type: 'slack', label: 'Slack' }, { type: 'discord', label: 'Discord' },
    { type: 'teams', label: 'Teams' }, { type: 'pagerduty', label: 'PagerDuty' }, { type: 'httpflow', label: 'HTTP flow' },
    { type: 'webhook', label: 'Webhook' }, { type: 'smtp', label: 'Email' },
  ];

  add(type: ChannelType): void { this.channels.update(list => [...list, newChannel(type)]); }
  remove(i: number): void { this.channels.update(list => list.filter((_, idx) => idx !== i)); }

  /** The fields below are edited in place; a list of their own goes back to the host so it sees the change. */
  private bump(): void { this.channels.update(list => [...list]); }

  /**
   * A stored header comes back with its value hidden, and the server keeps a hidden value by the
   * header's NAME: renamed, the hidden value has nothing to be kept from and would be sent as the
   * mask itself. So renaming one clears its value, to be typed again — the same for a secret.
   */
  renameHeader(h: HeaderKV, key: string): void {
    if (key !== h.key && h.value === SECRET_MASK) h.value = '';
    h.key = key;
    this.bump();
  }

  renameSecret(s: SecretKV, name: string): void {
    if (name !== s.name && s.value === SECRET_MASK) s.value = '';
    s.name = name;
    this.bump();
  }

  addHeader(c: ChannelDraft)                       { c.headers = [...c.headers, { key: '', value: '' }]; this.bump(); }
  removeHeader(c: ChannelDraft, i: number)         { c.headers = c.headers.filter((_, idx) => idx !== i); this.bump(); }
  addStep(c: ChannelDraft)                         { c.steps = [...c.steps, { name: '', method: 'POST', url: '', headers: [], bodyType: 'none', body: '', extracts: [] }]; this.bump(); }
  removeStep(c: ChannelDraft, i: number)           { c.steps = c.steps.filter((_, idx) => idx !== i); this.bump(); }
  addStepHeader(s: StepDraft)                      { s.headers = [...s.headers, { key: '', value: '' }]; this.bump(); }
  removeStepHeader(s: StepDraft, i: number)        { s.headers = s.headers.filter((_, idx) => idx !== i); this.bump(); }
  addExtract(s: StepDraft)                         { s.extracts = [...s.extracts, { var: '', source: 'json', expr: '' }]; this.bump(); }
  removeExtract(s: StepDraft, i: number)           { s.extracts = s.extracts.filter((_, idx) => idx !== i); this.bump(); }
  addSecret(c: ChannelDraft)                       { c.secrets = [...c.secrets, { name: '', value: '' }]; this.bump(); }
  removeSecret(c: ChannelDraft, i: number)         { c.secrets = c.secrets.filter((_, idx) => idx !== i); this.bump(); }

  /** Why the channel gets nothing, and what helps; null when it can be sent to, as the card stands now. */
  unreadable(c: ChannelDraft): string | null {
    const secrets = unreadableIn(c);
    if (!secrets.length) return null;
    const one = secrets.length === 1;
    return `Nothing is sent to this channel: ${secrets.join(' and ')} cannot be read. `
      + `${one ? 'It was' : 'They were'} encrypted with another master key, or ${one ? 'is' : 'are'} damaged. `
      + `Start the server with the old key, or type ${one ? 'it' : 'them'} again here.`;
  }

  labelOf(type: ChannelType): string { return this.types.find(t => t.type === type)?.label ?? type; }
}
