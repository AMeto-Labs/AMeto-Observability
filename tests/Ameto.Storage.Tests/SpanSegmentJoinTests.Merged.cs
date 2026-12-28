using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>What a merged file says of the traces that are cut.</summary>
public sealed partial class SpanSegmentJoinTests
{
    /// <summary>
    /// Of each part of a trace the outline that was made last stays, for as long as the new file has not all of them on one page, nor more of that time than it says. It says what it may lack
    /// as it did, or that some came later when something the files had of the trace did so than the last of those that stay. Held against what the files said before: traces of days
    /// that rest for days, flushes that could read nothing or lacked a file, files that go with their term, and any files merged with any others. And at each step the list has what the files say.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Of_each_part_of_a_trace_the_outline_that_was_made_last_stays(int first)
    {
        for (int seed = first * 1000; seed < first * 1000 + 30; seed++) LiveAndMerge(seed);
    }

    internal void LiveAndMerge(int seed)
    {
        var  rng    = new Random(seed);
        var  size   = new PageSize(rng.Next(1, 6), 100_000);
        var  life   = new Life();
        var  others = new RandomSpans(seed);
        bool goes   = seed % 2 == 0;
        ulong id    = 0;
        long now    = Noon;
        TraceId[] traces = [new(999, 1), new(999, 2)];
        for (int step = rng.Next(4, 12); step > 0; step--)
        {
            now += rng.Next(3) switch { 0 => rng.NextInt64(Hour), 1 => rng.NextInt64(20 * Hour), _ => 25 * Hour + rng.NextInt64(30 * Hour) };
            var spans = new List<SpanRecord>();
            foreach (var trace in traces)
                if (rng.Next(3) > 0)
                    for (int i = rng.Next(1, 5); i > 0; i--)
                    {
                        long start = now - rng.NextInt64(rng.Next(6) == 0 ? 100 * Hour : Hour);
                        spans.Add(Span(trace, ++id, 99, "worker", start, rng.Next(8) == 0 ? now - start : Second));
                    }
            if (spans.Count == 0 || rng.Next(3) == 0) spans.AddRange(others.Next(1, now - Minute, 20));
            bool isBlind = rng.Next(5) == 0;
            if (isBlind) foreach (var file in life.Files) file.ReadingForTest = static _ => throw new IOException("not now");
            bool isAway = rng.Next(5) == 0;
            var made = Held(SpanFlush.Write(NewPath(), spans.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, written: now, unread: static (_, _) => { }, pageSize: size,
                                            returned: life.Older.Returned, away: isAway ? 0 : null));
            foreach (var file in life.Files) file.ReadingForTest = null;
            life.Files.Add(made);
            if ((isBlind || isAway) && rng.Next(3) > 0) life.HasReturned();
            foreach (var trace in traces) AssertIsListed(life.Files, trace, rng, $"seed {seed}, {step} to go");
            for (int merges = rng.Next(3); merges > 0 && life.Files.Count > 1; merges--)
            {
                SpanSegment[] some = [.. life.Files.OrderBy(_ => rng.Next()).Take(rng.Next(2, life.Files.Count + 1))];
                var one = Merge(life, rng.Next(3) == 0 ? new PageSize(rng.Next(8, 60), 100_000) : size, some);       // so that small pages are put together
                foreach (var trace in traces)
                {
                    AssertHasOutlinesOf(some, one, trace, $"seed {seed}, {step} to go");
                    AssertIsListed(life.Files, trace, rng, $"seed {seed}, {step} to go, merged");
                }
            }
            if (goes && life.Files.Count > 2 && rng.Next(3) == 0)
            {
                life.Files.RemoveAt(rng.Next(life.Files.Count - 1));
                if (rng.Next(3) == 0) life.HasReturned();
            }
        }
    }

    /// <summary>
    /// The list has a row of each outline that no newer one meets, and one of what a page has of the trace beside those. Asked for all at once these are one, which counts each span
    /// once; and page by page each has its own, down from any time, when no page has some of its spans in such a row and some in none.
    /// </summary>
    private static void AssertIsListed(List<SpanSegment> files, TraceId trace, Random rng, string what, Dictionary<TraceId, TraceOutline>? unflushed = null)
    {
        unflushed ??= [];
        var  said  = Shown(files.SelectMany(OutlinesOf).Where(outline => outline.Id.Equals(trace)).ToList(), unflushed.GetValueOrDefault(trace));
        var  rows  = said.ConvertAll(static outline => (outline.SpanCount, At: outline.RowStart));
        bool isCut = false;
        foreach (long[] page in files.SelectMany(file => StartsOf(file, trace)))
        {
            long[] rest = [.. page.Where(at => !said.Exists(outline => at >= outline.FirstStart && at <= outline.LastStart))];
            if (rest.Length > 0) rows.Add((rest.Length, rest[0]));
            isCut |= rest.Length > 0 && rest.Length < page.Length;
        }
        using (var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100_000), Listed(files), Copied(unflushed), null, static (_, ex) => throw ex))
            Assert.True(rows.Sum(static row => row.SpanCount) == list.Read(default, default).Rows.Where(row => row.TraceId.Equals(trace)).Sum(static row => row.SpanCount), $"{what}: not {rows.Count} rows of {rows.Sum(static row => row.SpanCount)} spans");
        if (isCut) return;
        long[] starts = [.. files.SelectMany(file => StartsOf(file, trace)).SelectMany(static page => page).DefaultIfEmpty(Noon)];
        long   to     = rng.Next(3) == 0 ? long.MaxValue : starts[rng.Next(starts.Length)] + rng.Next(2);
        Assert.True(rows.Where(row => row.At <= to).OrderByDescending(static row => row.At).SequenceEqual(RowsOf(files, trace, long.MinValue, to, unflushed)), $"{what}: other rows down from {to}");
    }

    private static void AssertHasOutlinesOf(SpanSegment[] sources, SpanSegment one, TraceId trace, string what)
    {
        var  stay = new List<TraceOutline>();
        long came = 0;
        foreach (var source in sources)
        {
            var its = OutlinesOf(source).FindAll(outline => outline.Id.Equals(trace));
            stay.AddRange(its);
            long said = LastSaid(its);
            came = Math.Max(came, said > 0 || StartsOf(source, trace).Count == 0 ? said : source.Facts.Generation);
        }
        stay = Shown(stay, whole: null);
        var pages = StartsOf(one, trace);
        stay.RemoveAll(outline =>
        {
            int[] rows = [.. pages.Select(starts => starts.Count(at => at >= outline.FirstStart && at <= outline.LastStart)).Where(static count => count > 0)];
            return rows.Sum() > outline.SpanCount || (rows.Sum() == outline.SpanCount && rows.Length == 1);
        });
        bool isLast = LastSaid(stay) >= came;
        Assert.True(stay.Select(outline => (outline.SpanCount, outline.FirstStart, outline.LastStart, outline.Generation, isLast ? outline.Lacks : OutlineLacks.WhatCameLater)).Order().SequenceEqual(
                    OutlinesOf(one).FindAll(outline => outline.Id.Equals(trace)).Select(static outline => (outline.SpanCount, outline.FirstStart, outline.LastStart, outline.Generation, outline.Lacks)).Order()), what);

        static long LastSaid(List<TraceOutline> its) => its.Where(static outline => outline.Lacks != OutlineLacks.WhatCameLater).Select(static outline => outline.Generation).DefaultIfEmpty().Max();
    }

    /// <summary>When the spans started that a file has of a trace, of each of its pages that has any.</summary>
    private static List<long[]> StartsOf(SpanSegment file, TraceId trace)
    {
        var read = SpanReadSession.Rent();
        try
        {
            var starts = new List<long[]>();
            for (int p = 0; p < file.Pages.Length; p++)
            {
                var page = file.OpenPage(p, read);
                if (page.FindTrace(trace) is >= 0 and var at) starts.Add(page.Starts[page.FirstRows[at]..page.FirstRows[at + 1]].ToArray());
            }
            return starts;
        }
        finally { SpanReadSession.Return(read); }
    }

    /// <summary>
    /// A trace rests for more than a day. The outline of its second part goes when the files are merged, for all of that is on one page then. The one of the first part stays, and a span of that came
    /// after it and before the second part, in a flush that could not look for the rest: the outline is not to be gone by, or that span is missing from the row when the trace goes on.
    /// </summary>
    /// <param name="merges">The numbers of the flushes that are merged, in this order. A file made of some of them is named by the first.</param>
    [Theory]
    [InlineData("0 1 2 4 5")]
    [InlineData("5 4 2 1 0")]
    [InlineData("2 4 5, 0 1 2")]         // the span and the second part come in one file, whose outline tells when both came
    [InlineData("2 4 5, 2 1 0")]
    public void An_outline_that_goes_does_not_speak_for_one_that_stays(string merges)
    {
        var life   = new Life();
        var others = new RandomSpans(12);
        foreach (int hour in (int[])[0, 1, 2, 30, 40, 41])
            Flush(life, [.. hour != 30 ? [Span(Job, (ulong)hour + 1, 99, "worker", Noon + hour * Hour)] : Array.Empty<SpanRecord>(), .. hour < 40 ? others.Next(4, Noon + hour * Hour + Minute, 12) : []],
                  fault: hour == 2 ? static () => new IOException("not now") : null, written: Noon + hour * Hour + Second);
        Assert.Equal([(2L, OutlineLacks.Nothing), (2L, OutlineLacks.Nothing)], life.Files.SelectMany(OutlinesOf).Where(static outline => outline.Id.Equals(Job)).Select(static outline => (outline.SpanCount, outline.Lacks)));

        SpanSegment?[] files = [.. life.Files];
        string[] steps = merges.Split(", ");
        for (int step = 0; step < steps.Length; step++)
        {
            int[] some = [.. steps[step].Split(' ').Select(static number => int.Parse(number, System.Globalization.CultureInfo.InvariantCulture))];
            files[some[0]] = Merge(life, step == steps.Length - 1 ? Small : new PageSize(1, 4096), [.. some.Select(f => files[f]!)]);
        }
        var stays = Assert.Single(life.Files.SelectMany(OutlinesOf), static outline => outline.Id.Equals(Job));
        Assert.Equal((2L, Noon, OutlineLacks.WhatCameLater), (stays.SpanCount, stays.FirstStart, stays.Lacks));
        Flush(life, [Span(Job, 100, 99, "worker", Noon + 3 * Hour)], written: Noon + 42 * Hour);
        AssertSays(life, volume: false, calls: false, what: merges);
    }

    /// <summary>
    /// Of three outlines of a trace the last one made is of all the time of the second and of some of the first's. Neither of them stays, in whatever order the files are merged. When it is of nothing
    /// of the first's time, that one does.
    /// </summary>
    [Fact]
    public void An_outline_takes_the_place_of_each_that_it_meets()
    {
        foreach (int[] order in Orders(3))
        {
            Assert.Equal([3L], StayOf(order, from: 5));
            Assert.Equal([1L, 3L], StayOf(order, from: 15));
        }

        long[] StayOf(int[] order, int from)
        {
            TraceOutline[] three = [OutlineOf(Job, 1, 5, Noon, Noon + 10 * Hour), OutlineOf(Job, 2, 5, Noon + 20 * Hour, Noon + 30 * Hour), OutlineOf(Job, 3, 5, Noon + from * Hour, Noon + 35 * Hour)];
            var one = Held(SpanSegmentMerge.Write(NewPath(), [.. order.Select(which => Written(Noon, [three[which]]))], [], pools: null, zstdQuality: 1, Small));
            return [.. OutlinesOf(one).Select(static outline => outline.Generation).Order()];
        }
    }

    /// <summary>
    /// The span that came last is of the second part, and a merge has put it beside the outline of the first. That is not gone by from then on, and says nothing of what else is in the file: when the
    /// first part is on one page and its outline goes, the outline of the second is not gone by either.
    /// </summary>
    [Fact]
    public void An_outline_that_is_not_gone_by_does_not_speak_for_its_file()
    {
        var life = new Life();
        foreach (int hour in (int[])[0, 1, 30, 40, 41, 42])
            Flush(life, [Span(hour == 30 ? new TraceId(8, 8) : Job, (ulong)hour + 1, 99, "worker", Noon + hour * Hour)], fault: hour == 42 ? static () => new IOException("not now") : null);
        SpanSegment[] files = [.. life.Files];

        var one = Merge(life, new PageSize(1, 4096), files[1], files[5]);
        AssertHas((2, Noon, OutlineLacks.WhatCameLater), (2, Noon + 40 * Hour, OutlineLacks.Nothing));
        Merge(life, Small, files[0], files[4], one);
        AssertHas((2, Noon + 40 * Hour, OutlineLacks.WhatCameLater));
        Flush(life, [Span(Job, 100, 99, "worker", Noon + 43 * Hour)]);
        AssertSays(life, volume: false, calls: false);

        void AssertHas(params (uint, long, OutlineLacks)[] outlines) => Assert.Equal(outlines,
            life.Files.SelectMany(OutlinesOf).Where(static outline => outline.Id.Equals(Job)).Select(static outline => ((uint)outline.SpanCount, outline.FirstStart, outline.Lacks)).Order());
    }

    /// <summary>
    /// The second of so many files has an outline of a trace, and the last has more of it and could not look for the rest. However many files are merged,
    /// it is known which of them had an outline and which had not: this one is not gone by any more.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(66)]
    [InlineData(130)]
    public void Of_any_number_of_files_it_is_known_which_had_an_outline(int files)
    {
        var life = new Life();
        for (int f = 0; f < files; f++)
            Flush(life, [Span(f < 2 || f == files - 1 ? Job : new TraceId(8, (ulong)f), (ulong)f + 1, 99, "worker", Noon + f * Minute)], new PageSize(1, 4096),
                  fault: f == files - 1 ? static () => new IOException("not now") : null);
        var second = Assert.Single(life.Files.SelectMany(OutlinesOf));
        Assert.Equal((life.Files[1].Facts.Generation, OutlineLacks.Nothing), (second.Generation, second.Lacks));
        var one = Merge(life, new PageSize(1, 4096));
        Assert.Equal((2u, second.Generation, OutlineLacks.WhatCameLater), (Assert.Single(OutlinesOf(one)).SpanCount, OutlinesOf(one)[0].Generation, OutlinesOf(one)[0].Lacks));
        AssertSays(life, volume: false, calls: false);
    }

    /// <summary>
    /// Two parts of a trace lie in one file, a few hours apart. The later one was made when the files with the earlier one could not be read, and says that it may lack some; the earlier one lacks nothing
    /// that was there when it was made. They are of one part, and neither alone is to be gone by when there is all to be read again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_outline_that_lacks_nothing_does_not_speak_for_one_beside_it_that_may(bool inOneFile)
    {
        var life = new Life();
        Flush(life, [Span(Job, 1, 99, "worker", Noon)]);
        Flush(life, [Span(Job, 2, 99, "worker", Noon + 10 * Hour)]);
        Flush(life, [Span(Job, 3, 99, "worker", Noon + 20 * Hour)], fault: static () => new IOException("not now"));
        foreach (var file in life.Files.Take(2)) file.ReadingForTest = static _ => throw new IOException("not now");
        SpanRecord[] more = [Span(Job, 4, 99, "worker", Noon + 30 * Hour)];
        life.Files.Add(Held(SpanFlush.Write(NewPath(), more.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, written: Noon + 31 * Hour, unread: static (_, _) => { }, pageSize: Small)));
        life.Flushed.AddRange(more);
        foreach (var file in life.Files) file.ReadingForTest = null;
        life.HasReturned();
        if (inOneFile) Merge(life, new PageSize(1, 4096));
        Assert.Equal([(Noon, 2L, OutlineLacks.Nothing), (Noon + 20 * Hour, 2L, OutlineLacks.WhatWasAway)], life.Files.SelectMany(OutlinesOf).Select(static outline => (outline.FirstStart, outline.SpanCount, outline.Lacks)).Order());
        foreach (bool forCalls in new[] { false, true }) AssertFinds(life, [[Span(Job, 9, 99, "worker", Noon + 40 * Hour)]], forCalls, "");
        Flush(life, [Span(Job, 5, 99, "worker", Noon + 40 * Hour)]);
        AssertSays(life, volume: false, calls: false);
    }
}
