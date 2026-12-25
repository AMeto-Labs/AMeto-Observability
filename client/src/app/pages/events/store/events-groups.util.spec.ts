import { describe, it, expect } from 'vitest';

import { EventGroupDto, EventGroupsDto } from '../../../core/models/event.model';
import {
  SHARE_BAR_PX, fmtDay, fmtSeen, groupRows, groupsFooter, moreLine, newOnlyLine,
  sharePct, shareWidth, trendHeights,
} from './events-groups.util';

/** What the Groups table writes from an answer (design canvas, page `logs-next`, "LogsNext-groups"). */

const NOW = new Date(2026, 11, 13, 14, 30);
const at = (day: number, h: number, m: number, year = 2026, month = 11) => new Date(year, month, day, h, m).getTime();

const group = (over: Partial<EventGroupDto> = {}): EventGroupDto => ({
  template: 'Payment {PaymentId} captured', count: 100, level: 'Information', services: ['payments-api'],
  firstSeen: at(2, 9, 41), lastSeen: at(13, 14, 29), trend: Array.from({ length: 24 }, () => 1), ...over,
});

const answer = (over: Partial<EventGroupsDto> = {}): EventGroupsDto => ({
  from: new Date(at(12, 14, 30)).toISOString(), to: NOW.toISOString(),
  total: 12431, groups: 38, allGroups: 38, rows: [], moreGroups: 0, moreEvents: 0,
  trackedSince: at(2, 9, 40), countedFrom: at(12, 14, 30), ...over,
});

describe('Groups — the numbers of a row', () => {
  it('writes a share to a tenth of a percent, and says when one rounds to none', () => {
    expect(sharePct(3902, 12431)).toBe('31.4 %');
    expect(sharePct(4, 12431)).toBe('< 0.1 %');
    expect(sharePct(12431, 12431)).toBe('100.0 %');
    expect(sharePct(12492, 12497)).toBe('> 99.9 %');   // 99.96 %: five events are another group's
    expect(sharePct(12496, 12497)).toBe('> 99.9 %');
    expect(sharePct(19990, 20000)).toBe('> 99.9 %');   // 99.95 % rounds to all of them
    expect(sharePct(19989, 20000)).toBe('99.9 %');     // 99.945 % does not
    expect(sharePct(6, 12431)).toBe('< 0.1 %');   // 0.048 %
    expect(sharePct(7, 12431)).toBe('0.1 %');     // 0.056 %
    expect(sharePct(0, 12431)).toBe('0.0 %');
    expect(sharePct(0, 0)).toBe('0.0 %');
    expect(sharePct(5, 0)).toBe('0.0 %');
  });

  it('draws the share on 48 pixels, a pixel at the least and the whole bar at the most', () => {
    expect(SHARE_BAR_PX).toBe(48);
    expect(shareWidth(3902, 12431)).toBe(15.1);
    expect(shareWidth(4, 12431)).toBe(1);
    expect(shareWidth(12431, 12431)).toBe(48);
    expect(shareWidth(20000, 12431)).toBe(48);
    expect(shareWidth(0, 0)).toBe(1);
  });

  it('scales a trend to its tallest bar, and keeps a bar with events from going flat', () => {
    expect(trendHeights([0, 61, 146, 7])).toEqual([0, 7, 16, 1]);
    expect(trendHeights([0, 0, 0])).toEqual([0, 0, 0]);
    expect(trendHeights([5])).toEqual([16]);
    expect(trendHeights([1, 1000])).toEqual([1, 16]);     // 0.016 px is still a bar
    expect(trendHeights([4, 8], 18)).toEqual([9, 18]);
    expect(trendHeights([])).toEqual([]);
  });

  it('writes a moment as a day and a time, with the year when it is not this one', () => {
    expect(fmtSeen(at(13, 11, 14), NOW)).toEqual({ date: '13 Dec', time: '11:14' });
    expect(fmtSeen(at(2, 9, 5), NOW)).toEqual({ date: '2 Dec', time: '09:05' });
    expect(fmtSeen(at(30, 0, 0, 2025, 0), NOW)).toEqual({ date: '30 Jan 2025', time: '00:00' });
    expect(fmtDay(at(2, 9, 40))).toBe('2 Dec 2026');
  });
});

describe('Groups — the rows of an answer', () => {
  it('writes each group as the table draws it', () => {
    const [row] = groupRows(answer({
      rows: [group({ count: 3902, level: 'Warning', services: ['gateway', 'auth', 'orders'], trend: [0, 2, 4] })],
    }), NOW);

    expect(row).toMatchObject({
      count: '3\u202F902', share: '31.4 %', shareWidth: 15.1,
      level: 'warning', levelShort: 'WRN',
      service: 'gateway', moreServices: '+2', serviceList: 'gateway, auth, orders',
      first: { date: '2 Dec', time: '09:41' }, last: { date: '13 Dec', time: '14:29' },
      bars: [0, 8, 16],
    });
  });

  it('names one service plainly, none as nothing, and more than the server named with a plus', () => {
    const rows = groupRows(answer({
      rows: [
        group({ services: ['payments-api'] }),
        group({ services: [] }),
        group({ services: ['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h'], moreServices: true }),
      ],
    }), NOW);

    expect(rows.map(r => [r.service, r.moreServices])).toEqual([['payments-api', ''], ['', ''], ['a', '+7+']]);
    expect(rows[1].serviceList).toBe('');
    expect(rows[2].serviceList).toBe('a, b, c, d, e, f, g, h, …');
  });

  it('keeps the rows in the server\u2019s order', () => {
    const rows = groupRows(answer({ rows: [group({ template: 'b', count: 9 }), group({ template: 'a', count: 9 })] }), NOW);
    expect(rows.map(r => r.group.template)).toEqual(['b', 'a']);
  });
});

describe('Groups — the lines around the table', () => {
  it('sums the groups past the last row, and says nothing when every group is listed', () => {
    expect(moreLine(answer({ moreGroups: 25, moreEvents: 318 }))).toBe('25 more groups · 318 events');
    expect(moreLine(answer({ moreGroups: 1, moreEvents: 1 }))).toBe('1 more group · 1 event');
    expect(moreLine(answer({ moreGroups: 1200, moreEvents: 45678 }))).toBe('1\u202F200 more groups · 45\u202F678 events');
    expect(moreLine(answer())).toBe('');
  });

  it('counts the groups and the events in the footer', () => {
    expect(groupsFooter(answer(), false)).toBe('38 groups · 12\u202F431 events · sorted by count');
    expect(groupsFooter(answer({ groups: 1, allGroups: 1, total: 1 }), false)).toBe('1 group · 1 event · sorted by count');
    expect(groupsFooter(answer({ groups: 0, allGroups: 0, total: 0 }), false)).toBe('0 groups · 0 events · sorted by count');
  });

  it('under "New only" counts the new groups of all of them, and their own events', () => {
    const fresh = answer({
      groups: 3, allGroups: 38,
      rows: [group({ count: 502, isNew: true }), group({ count: 214, isNew: true }), group({ count: 4, isNew: true })],
    });
    expect(groupsFooter(fresh, true)).toBe('3 of 38 groups · 720 events · sorted by count');

    // The rows past the limit are new groups too.
    expect(groupsFooter({ ...fresh, groups: 5, moreGroups: 2, moreEvents: 30 }, true)).toBe('5 of 38 groups · 750 events · sorted by count');
    expect(groupsFooter(answer({ groups: 0, allGroups: 1, rows: [] }), true)).toBe('0 of 1 group · 0 events · sorted by count');
  });

  it('says what "new" means and since when the server can tell', () => {
    expect(newOnlyLine(answer())).toBe(
      'New = first seen inside the selected range, checked against everything stored (templates are tracked since 2 Dec 2026)');
  });
});
