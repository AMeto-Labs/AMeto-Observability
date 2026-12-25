import { EventGroupDto, EventGroupsDto, levelShort } from '../../../core/models/event.model';
import { fmtFull } from './events-volume.util';

/** The width of a row's share bar (design canvas, "LogsNext-groups"). */
export const SHARE_BAR_PX = 48;
/** The height of a row's trend (the same board). */
export const TREND_PX = 16;

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const two = (n: number) => String(n).padStart(2, '0');

/** A moment as the Groups table writes it: `13 Dec` and `11:14`, with the year when it is not this one. */
export function fmtSeen(ms: number, now = new Date()): { date: string; time: string } {
  const d = new Date(ms);
  const year = d.getFullYear() === now.getFullYear() ? '' : ` ${d.getFullYear()}`;
  return { date: `${d.getDate()} ${MONTHS[d.getMonth()]}${year}`, time: `${two(d.getHours())}:${two(d.getMinutes())}` };
}

/** A day as the "tracked since" line writes it: `2 Dec 2026`. */
export function fmtDay(ms: number): string {
  const d = new Date(ms);
  return `${d.getDate()} ${MONTHS[d.getMonth()]} ${d.getFullYear()}`;
}

/**
 * A group's part of the events, to a tenth of a percent: `31.4 %`. One that rounds to none is
 * `< 0.1 %`, and one that rounds to all of them while others have a part is `> 99.9 %`: `100.0 %`
 * is said only of a group that is all there is.
 */
export function sharePct(count: number, total: number): string {
  if (total <= 0) return '0.0 %';
  const v = Math.round((count / total) * 1000) / 10;
  if (count > 0 && v === 0) return '< 0.1 %';
  if (count < total && v === 100) return '> 99.9 %';
  return `${v.toFixed(1)} %`;
}

/** The share bar's width: its part of {@link SHARE_BAR_PX}, and never less than a pixel. */
export function shareWidth(count: number, total: number): number {
  if (total <= 0) return 1;
  return Math.min(SHARE_BAR_PX, Math.max(1, Math.round((count / total) * SHARE_BAR_PX * 10) / 10));
}

/** A trend as bar heights: the tallest bar is the full height, a bar with events is never flat. */
export function trendHeights(trend: readonly number[], px = TREND_PX): number[] {
  const top = Math.max(0, ...trend);
  return trend.map(v => (v > 0 && top > 0 ? Math.max(1, Math.round((v / top) * px)) : 0));
}

/** One row of the Groups table, as it is drawn. */
export interface GroupRow {
  group: EventGroupDto;
  count: string;
  share: string;
  shareWidth: number;
  /** The level's name lower-cased — the row's colour — and its three letters. */
  level: string;
  levelShort: string;
  /** The service with most events, and `+2` for the others. */
  service: string;
  moreServices: string;
  /** Every service, for the cell's tooltip. */
  serviceList: string;
  first: { date: string; time: string };
  last: { date: string; time: string };
  bars: number[];
}

/** The rows of an answer, as the table draws them. */
export function groupRows(dto: EventGroupsDto, now = new Date()): GroupRow[] {
  return dto.rows.map(group => {
    const others = group.services.length - 1;
    return {
      group,
      count: fmtFull(group.count),
      share: sharePct(group.count, dto.total),
      shareWidth: shareWidth(group.count, dto.total),
      level: group.level.toLowerCase(),
      levelShort: levelShort(group.level),
      service: group.services[0] ?? '',
      // "+7+" when the server stopped naming them: there are at least that many more.
      moreServices: others > 0 ? `+${others}${group.moreServices ? '+' : ''}` : '',
      serviceList: group.services.join(', ') + (group.moreServices ? ', …' : ''),
      first: fmtSeen(group.firstSeen, now),
      last: fmtSeen(group.lastSeen, now),
      bars: trendHeights(group.trend),
    };
  });
}

const plural = (n: number, one: string, many: string) => `${fmtFull(n)} ${n === 1 ? one : many}`;

/** The row under the last one: `25 more groups · 318 events`; nothing when every group is listed. */
export function moreLine(dto: EventGroupsDto): string {
  return dto.moreGroups > 0
    ? `${plural(dto.moreGroups, 'more group', 'more groups')} · ${plural(dto.moreEvents, 'event', 'events')}`
    : '';
}

/**
 * The footer: `38 groups · 12 431 events · sorted by count`, or under "New only"
 * `3 of 38 groups · 720 events · sorted by count` — the new groups and their own events.
 */
export function groupsFooter(dto: EventGroupsDto, newOnly: boolean): string {
  if (!newOnly) return `${plural(dto.groups, 'group', 'groups')} · ${plural(dto.total, 'event', 'events')} · sorted by count`;
  const events = dto.rows.reduce((sum, row) => sum + row.count, 0) + dto.moreEvents;
  return `${fmtFull(dto.groups)} of ${plural(dto.allGroups, 'group', 'groups')} · ${plural(events, 'event', 'events')} · sorted by count`;
}

/** The line under the header while "New only" is on. */
export function newOnlyLine(dto: EventGroupsDto): string {
  return `New = first seen inside the selected range, checked against everything stored (templates are tracked since ${fmtDay(dto.trackedSince)})`;
}
