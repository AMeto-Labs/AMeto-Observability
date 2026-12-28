using System.Globalization;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>What a join finds of a trace, held against the rows of the files: whatever flushes could not read, or did not find open, and whichever files were merged since.</summary>
public sealed partial class SpanSegmentJoinTests
{
    /// <summary>
    /// Traces of many days, whose spans are sent when they end or days after that. Some of the files cannot be read when there is a flush, from the first read on or from a
    /// later one, or are not open and nothing is known of them but their names; and any files are merged with any others. When all of them can be read again and a trace goes on, all its
    /// rows are found that are a day or less from what is new, or from one another. They are counted once each. And what any outline there is of lies in what is found, or a day away from it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Whatever_flushes_could_not_read_all_there_is_of_the_time_of_a_trace_is_found(int first)
    {
        for (int seed = first * 1000; seed < first * 1000 + 40; seed++) LiveAndLook(seed);
    }

    /// <summary>One life: flushes hours apart of some traces, or of one that hardly any flush can look for, or days apart of one.</summary>
    internal void LiveAndLook(int seed)
    {
        var rng    = new Random(seed);
        var life   = new Life();
        var away   = new List<SpanSegment>();
        bool isLong = rng.Next(4) == 0, isBad = !isLong && rng.Next(3) == 0;
        var size   = new PageSize(rng.Next(1, 9), 100_000);
        int fails  = isLong ? rng.Next(3) * rng.Next(1, 4) : isBad ? 7 : rng.Next(7);    // in ten flushes
        ulong ids  = 0;
        long now   = Noon;
        var  told  = new List<string>();
        TraceId[] traces = [.. Enumerable.Range(1, isLong ? rng.Next(1, 4) : 1).Select(static t => new TraceId(999, (ulong)t))];
        for (int step = isLong ? rng.Next(8, 26) : rng.Next(3, 9); step > 0; step--)
        {
            now += Hour * (isLong || isBad ? rng.Next(1, 15) : rng.Next(4) switch { 0 => rng.Next(1, 24), 1 => rng.Next(18, 27), 2 => 24, _ => rng.Next(24, 73) });

            // Some files are not open for a while.
            if (rng.Next(20) < fails && life.Files.Count > 0) Move(life.Files, away, life.Files[rng.Next(life.Files.Count)], "away");
            else if (away.Count > 0 && rng.Next(3) == 0)
            {
                Move(away, life.Files, away[rng.Next(away.Count)], "back");
                life.HasReturned();
            }

            var spans = new List<SpanRecord>();
            foreach (var id in traces)
                if (rng.Next(3) < (isLong ? 1 : 2))
                    for (int i = rng.Next(1, 4); i > 0; i--) spans.Add(One(id));
            for (int i = rng.Next(spans.Count == 0 ? 1 : 0, 3); i > 0; i--) spans.Add(One(new TraceId(5, ++ids)));
            bool isBlind = rng.Next(10) < fails;
            if (isBlind)
                foreach (var file in life.Files)
                {
                    int left = rng.Next(3) switch { 0 => rng.Next(8), 1 => 0, _ => int.MaxValue };       // reads until it fails, and it does from then on
                    file.ReadingForTest = _ => { if (left-- <= 0) throw new IOException("not now"); };
                }
            var made = Held(SpanFlush.Write(NewPath(), spans.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, written: now, unread: static (_, _) => { }, pageSize: size,
                                            returned: life.Older.Returned, away: away.Count == 0 ? null : away.Max(static file => file.Facts.Generation)));
            foreach (var file in life.Files) file.ReadingForTest = null;
            life.Files.Add(made);
            life.Flushed.AddRange(spans);
            if (isBlind) life.HasReturned();
            told.Add($"{(now - Noon) / Hour}:{(isBlind ? " blind" : "")} {string.Join(' ', spans.Where(s => s.TraceId.High == 999).Select(s => $"{(traces.Length > 1 ? s.TraceId.Low + "/" : "")}{HoursOf([s.StartTimeUnixNano])}+{s.DurationNanos / Hour}"))}");

            if (life.Files.Count > 1 && rng.Next(4) == 0)
            {
                SpanSegment[] some = [.. life.Files.OrderBy(_ => rng.Next()).Take(rng.Next(2, life.Files.Count + 1))];
                bool asTheyLie = rng.Next(2) == 0;                                       // its pages, none of which is small then
                told.Add($"merged {string.Join(' ', some.Select(file => life.Files.IndexOf(file)))}{(asTheyLie ? " as they lie" : "")}");
                Merge(life, asTheyLie ? new PageSize(1, 100_000) : size, some);
            }
            if (away.Count > 0) continue;
            for (int looks = 0; looks < 3; looks++)
            {
                SpanRecord[][] next = [.. traces.Where(_ => !isLong || rng.Next(4) > 0).Select(id => Enumerable.Range(0, rng.Next(1, 3)).Select(_ => One(id)).ToArray())];
                string what = $"seed {seed}, pages of {size.Rows}: {string.Join("; ", told)}";
                bool forCalls = rng.Next(2) == 0;
                AssertFinds(life, next, forCalls, what);
                AssertEndsWithItsCaller(life, next, forCalls, goesAt: seed + step + looks, what);
            }
        }

        // A span that ended by now: just so, or it was not sent for hours or for days.
        SpanRecord One(TraceId trace)
        {
            long start = now - Hour * rng.Next(8) switch { < 3 => 0, 3 or 4 => rng.Next(1, 13), 5 => 24, 6 => rng.Next(13, 50), _ => rng.Next(1, 121) };
            long lasts = rng.Next(3) == 0 ? Hour * rng.Next((int)((now - start) / Hour) + 1) : 0;
            return Span(trace, ++ids, 99, "worker-" + ids % 3, start, lasts);
        }

        void Move(List<SpanSegment> from, List<SpanSegment> to, SpanSegment file, string where)
        {
            told.Add($"{(file.Facts.Written - Noon) / Hour} {where}");
            from.Remove(file);
            to.Add(file);
        }
    }

    /// <summary>The same step by step, a span a flush. What is just a day away from what is new, or from what was found, is near.</summary>
    /// <param name="spans">
    /// Of each when it started and ended, and when it was sent, in hours. A flush with an exclamation mark can read nothing of the files before it. When there is one with a
    /// question mark, some file is not open. Other traces are flushed all the time.
    /// </param>
    [Theory]
    [InlineData("0 0 0, 48 48 48, 49 49 49, 24 24 50")]                          // just a day before
    [InlineData("48 48 48, 0 0 96, 1 1 97, 24 24 98")]                           // just a day after
    [InlineData("24 24 24, !48 48 48, !72 72 72, 0 0 121")]                      // one is near of the other, and that of the third
    [InlineData("0 0 0, 1 1 1, ?2 2 2, 3 3 3")]                                  // the last outline is not to be gone by, and the one before it lacks a span
    [InlineData("-2 -2 24, ?40 40 40, 60 60 90")]                                // such an outline is of a time that no span is near of
    [InlineData("-2 -2 24, 40 40 40, !62 62 62, 84 84 120")]                     // and so is one that is found when all rows are read
    [InlineData("100 100 100, 110 110 110, !120 120 120, 0 0 121")]              // what is found is far from what is new, and has something near
    public void What_flushes_could_not_look_for_is_found_wherever_it_is(string spans)
    {
        var   life   = new Life();
        var   others = new RandomSpans(3);
        ulong id     = 0;
        long  now    = Noon;
        foreach (string flush in spans.Split(", "))
        {
            long[] at = [.. flush.TrimStart('!', '?').Split(' ').Select(static hour => Noon + long.Parse(hour, CultureInfo.InvariantCulture) * Hour)];
            for (; now + 6 * Hour < at[2]; now += 6 * Hour) Flush(life, others.Next(1, now + 5 * Hour, 1), written: now + 5 * Hour);
            now = at[2];
            SpanRecord[] its = [Span(Job, ++id, 99, "worker-" + id, at[0], at[1] - at[0])];
            if (flush[0] is not ('!' or '?'))
                foreach (bool forCalls in new[] { false, true }) AssertFinds(life, [its], forCalls, $"{spans}, before {flush}");
            Flush(life, its, fault: flush[0] == '!' ? static () => new IOException("not now") : null, written: now, isAway: flush[0] == '?');
        }
        AssertSays(life, volume: false, calls: false, what: spans);
    }

    /// <summary>When the outline is made anew of all rows, a page that is damaged costs the trace those it has there and no others.</summary>
    [Fact]
    public void A_damaged_page_costs_a_trace_its_own_rows_alone()
    {
        var life = new Life();
        Flush(life, [.. Enumerable.Range(1, 3).Select(static i => Span(Job, (ulong)i, 99, "worker", Noon + i))]);
        Flush(life, [Span(Job, 10, 99, "worker", Noon + Minute)]);
        for (int f = 2; f < 5; f++) Flush(life, [Span(Job, 10 * (ulong)f, 99, "worker", Noon + f * Minute)], fault: static () => new IOException("not now"));
        var damaged = life.Files[3];
        damaged.ReadingForTest = at => { if (at == damaged.Pages[0].Offset) throw new InvalidDataException("damaged"); };
        var unread = new List<SpanSegment>();
        var read   = SpanReadSession.Rent();
        try
        {
            var time = new TimeRange { From = Noon + Hour, To = Noon + Hour };
            var join = new TraceJoin([Job], [time], Listed(life.Files), life.Older.Returned, read, null, (file, _) => unread.Add(file));
            join.Look(forCalls: false);
            join.Read(null);
            Assert.Equal((6u, Noon + 1, Noon + 4 * Minute), (join.Older[0].SpanCount, join.Older[0].FirstStart, join.Older[0].LastStart));
        }
        finally { SpanReadSession.Return(read); }
        Assert.Equal([damaged], unread);
    }

    /// <summary>
    /// What an outline counts may be gone with the term of its file. While the trace goes on the outline does, and counts that still. When it is made anew, for a flush
    /// could not look for the rest, it is made of the rows there are: none of those is missing from it, whatever the outline counted that they do not make up for.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_is_gone_with_its_term_is_in_the_outline_until_that_is_made_anew(bool isBlind)
    {
        var life = new Life();
        Flush(life, [.. Enumerable.Range(1, 20).Select(static i => Span(Job, (ulong)i, i == 1 ? 0UL : 1UL, "worker", Noon + i))]);
        Flush(life, [Span(Job, 30, 1, "worker", Noon + Minute)]);
        life.Files.RemoveAt(0);
        Flush(life, [Span(Job, 40, 1, "worker", Noon + 2 * Minute)], fault: isBlind ? static () => new IOException("not now") : null);
        foreach (int more in new[] { 0, 1 })
        {
            var its = Look(life, [Span(Job, 60, 1, "worker", Noon + 4 * Minute)], forCalls: more == 1, reads: true).Older[0];
            Assert.Equal(isBlind ? (2u + (uint)more, false, Noon + Minute) : (22u + (uint)more, true, Noon + 1), (its.SpanCount, its.Rooted, its.RowStart));
            if (more == 0) Flush(life, [Span(Job, 50, 1, "worker", Noon + 3 * Minute)]);
        }
    }

    /// <summary>
    /// A flush writes while a file is not open. What it says of a trace is all there was, and is gone by for as long as the file is away, though it says that it may lack some. When
    /// the file is there again nobody goes by it: the file is older than what was said without it, and nothing else would tell that it was not looked into.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_was_said_while_a_file_was_away_is_gone_by_until_it_is_there_again(bool forCalls)
    {
        var life = new Life();
        for (int i = 1; i <= 2; i++) Flush(life, [Span(Job, (ulong)i, 0, "worker", Noon + i * Hour)]);
        var away = life.Files[0];
        life.Files.Remove(away);
        Flush(life, [Span(Job, 3, 0, "worker", Noon + 3 * Hour)], isAway: true);
        life.Older = new();                                          // it is away still
        AssertFinds(spans: 3, lacks: OutlineLacks.WhatWasAway, inRows: false);

        // The outline of the second file counted what is away. The new one does, by way of that, and nobody knows.
        Flush(life, [Span(Job, 4, 0, "worker", Noon + 4 * Hour)]);
        AssertFinds(spans: 4, lacks: OutlineLacks.WhatWasAway, inRows: false);
        life.Files.Insert(0, away);
        life.HasReturned();
        AssertFinds(spans: 4, lacks: OutlineLacks.WhatWasAway, inRows: true);
        Flush(life, [Span(Job, 5, 0, "worker", Noon + 5 * Hour)]);
        AssertFinds(spans: 5, lacks: OutlineLacks.Nothing, inRows: false);

        // What the newest file says of the trace, and how many spans of it are found: in the rows of all files, or an outline has them. For calls pages are read anyway.
        void AssertFinds(uint spans, OutlineLacks lacks, bool inRows)
        {
            var outline = Assert.Single(OutlinesOf(life.Files[^1]));
            Assert.Equal((spans, lacks), (outline.SpanCount, outline.Lacks));
            int read = 0;
            foreach (var file in life.Files) file.ReadingForTest = at => read += file.Pages[0].Offset == at ? 1 : 0;
            var its = Look(life, [Span(Job, 9, 0, "worker", Noon + 6 * Hour)], forCalls, reads: true).Older[0];
            foreach (var file in life.Files) file.ReadingForTest = null;
            Assert.Equal(spans, its.SpanCount);
            if (!forCalls) Assert.Equal(inRows ? life.Files.Count : 0, read);
        }
    }

    [Fact]
    public void A_time_is_not_longer_than_itself()
    {
        const long Longest = TraceJoin.WithinNanos;
        Assert.False(new TimeRange { From = 5, To = 5 + Longest }.IsLongerThan(Longest));
        Assert.True(new TimeRange { From = 5, To = 6 + Longest }.IsLongerThan(Longest));
        Assert.True(new TimeRange { From = long.MinValue, To = long.MaxValue }.IsLongerThan(Longest));
        Assert.False(new TimeRange().IsLongerThan(0));
    }

    private static TimeRange[] TimesOf(SpanRecord[][] next) => Array.ConvertAll(next, static spans =>
    {
        var time = new TimeRange();
        foreach (var span in spans) { time.Cover(span.StartTimeUnixNano); time.Cover(span.StartTimeUnixNano + span.DurationNanos); }
        return time;
    });

    private static TraceJoin JoinOf(Life life, SpanRecord[][] next, SpanReadSession read, CancellationToken ct = default) =>
        new(Array.ConvertAll(next, static spans => spans[0].TraceId), TimesOf(next), Listed(life.Files), life.Older.Returned, read, null, static (_, ex) => throw ex, ct);

    /// <summary>Looks for the traces for a caller who goes at one of the reads: what follows is of the same file at most, and no outlines of it.</summary>
    /// <param name="goesAt">Which of the reads it is, counted round and round.</param>
    private static void AssertEndsWithItsCaller(Life life, SpanRecord[][] next, bool forCalls, int goesAt, string what)
    {
        if (next.Length == 0) return;
        int all = Reads(-1).Count;
        if (all == 0) return;
        int last  = goesAt % all;
        var reads = Reads(last);
        Assert.All(reads.Skip(last + 1), read => Assert.True(read.File == reads[last].File && !Array.Exists(read.File.Outlines, block => block.Offset == read.At),
                                                             $"{what}\nhe goes at the {last}. of {all} reads, and {reads.Count} are made"));

        List<(SpanSegment File, long At)> Reads(int last)
        {
            using var gone = new CancellationTokenSource();
            var reads = new List<(SpanSegment, long)>();
            foreach (var file in life.Files) file.ReadingForTest = at =>
            {
                if (reads.Count == last) gone.Cancel();
                reads.Add((file, at));
            };
            var read = SpanReadSession.Rent();
            try
            {
                var join = JoinOf(life, next, read, gone.Token);
                join.Look(forCalls);
                join.Read(forCalls ? new CutCalls() : null);
            }
            catch (OperationCanceledException) when (gone.IsCancellationRequested) { }
            finally
            {
                SpanReadSession.Return(read);
                foreach (var file in life.Files) file.ReadingForTest = null;
            }
            return reads;
        }
    }

    /// <summary>Looks for traces about some new spans of theirs, and holds what is found of each against its rows in the files, and against its outlines there.</summary>
    private static void AssertFinds(Life life, SpanRecord[][] next, bool forCalls, string what)
    {
        if (next.Length == 0) return;
        var times = TimesOf(next);
        var read = SpanReadSession.Rent();
        try
        {
            var join = JoinOf(life, next, read);
            join.Look(forCalls);
            join.Read(forCalls ? new CutCalls() : null);
            for (int i = 0; i < next.Length; i++)
            {
                var    id    = next[i][0].TraceId;
                long[] rows  = [.. life.Flushed.Where(span => span.TraceId.Equals(id)).Select(static span => span.StartTimeUnixNano).Order()];
                var    time  = times[i];
                var    found = join.Older.GetValueOrDefault(i);
                long   count = 0;
                if (found is not null)
                {
                    count = rows.Count(start => start >= found.FirstStart && start <= found.LastStart);
                    time.Cover(found.Starts);
                }
                string said = $"{what}\nof {(next.Length > 1 ? id.Low + ", " : "")}{HoursOf(rows)}, looked for about {HoursOf([times[i].From, times[i].To])}, there is found {(found is null ? "nothing" : $"{found.SpanCount} of {count} from {HoursOf([found.FirstStart, found.LastStart])}")}";
                Assert.True((found?.SpanCount ?? 0) == count, said);
                Assert.True(found is null || (rows.Contains(found.FirstStart) && rows.Contains(found.LastStart)), said);
                var near = time.Around(Day);
                Assert.False(rows.Any(start => start >= near.From && start <= near.To && (found is null || start < found.FirstStart || start > found.LastStart)), said);
                foreach (var outline in life.Files.SelectMany(OutlinesOf).Where(one => one.Id.Equals(id) && one.Starts.Overlaps(near.From, near.To)))
                    Assert.True(found is not null && outline.Starts.IsInside(found.FirstStart, found.LastStart), $"{said}, and an outline is of {HoursOf([outline.FirstStart, outline.LastStart])}, made {outline.Generation}");
            }
        }
        finally { SpanReadSession.Return(read); }
    }

    private static string HoursOf(long[] at) => string.Join(' ', at.Select(static start => ((start - Noon) / (double)Hour).ToString(CultureInfo.InvariantCulture)));
}
