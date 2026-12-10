import { HttpErrorResponse } from '@angular/common/http';
import { AlertChannel } from '../../core/models/alert.model';
import { serverSentence } from '../../shared/utils/unavailable';

/** A channel's kind as the editor names it. */
const CHANNEL_LABELS: Readonly<Record<string, string>> = {
  telegram: 'Telegram', slack: 'Slack', discord: 'Discord', teams: 'Teams', pagerduty: 'PagerDuty',
  httpflow: 'HTTP flow', webhook: 'Webhook', smtp: 'Email',
};

/**
 * Where a forgotten group's resolve goes besides the history, as the confirm says it:
 * "the rule's channels, Telegram and PagerDuty" — each kind once, in the rule's order — or null
 * when the rule has none.
 */
export function channelsPhrase(channels: readonly AlertChannel[] | null | undefined): string | null {
  const kinds = [...new Set((channels ?? []).map(c => CHANNEL_LABELS[c.type] ?? c.type))];
  if (!kinds.length) return null;
  const listed = kinds.length === 1 ? kinds[0] : `${kinds.slice(0, -1).join(', ')} and ${kinds[kinds.length - 1]}`;
  return `the rule's ${(channels ?? []).length === 1 ? 'channel' : 'channels'}, ${listed}`;
}

/** Whether a PagerDuty channel is among the rule's: its incident for the group is closed by the resolve. */
export function hasPagerDuty(channels: readonly AlertChannel[] | null | undefined): boolean {
  return (channels ?? []).some(c => c.type === 'pagerduty');
}

/**
 * The note the server writes for a forgotten group's resolve — "group forgotten by aigerim" — with
 * the signed-in login; an ellipsis in its place when the page cannot read it from the token.
 */
export function forgetNote(login: string | null | undefined): string {
  return `group forgotten by ${login || '…'}`;
}

/**
 * Why a forget was refused, for the list's error line: a 404 is a group the rule no longer tracks —
 * forgotten already, or gone on its own — and any other refusal says the server's own sentence.
 */
export function forgetRefusal(e: unknown): string {
  if (e instanceof HttpErrorResponse && e.status === 404) return 'that group is not tracked any more';
  return serverSentence(e) ?? 'the server did not answer';
}
