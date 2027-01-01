using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>What is said of the traces that go on when something of the files is not handed over.</summary>
public sealed partial class SpanSegmentJoinTests
{
    // Traces that are known each in another way. Whatever the join asks for on its way are some of them, so that the first it asks for is not the first of these.
    private static readonly TraceId Counted = new(21, 1), Rows = new(21, 2), More = new(21, 3), MoreToo = new(21, 4), Few = new(21, 5), Many = new(21, 6), Blind = new(21, 7), Linked = new(21, 8), Led = new(21, 9);
    private static readonly TraceId[] Known = [Counted, Rows, More, MoreToo, Few, Many, Blind, Linked, Led];

    /// <summary>
    /// The files of a store, a span or more that go on with each of those traces, and how many spans the files have of it.
    ///
    /// <para>COUNTED has an outline that counts a span which has gone with its term. ROWS has rows and no outline: a flush could not look. MORE and MORE TOO have an outline and, forty hours
    /// after that, a span on one page that who made it did not find. FEW and MANY have an outline and rows that came later, when nobody could look: many times as many as the outline counts, and
    /// hardly any. BLIND has an outline that is not gone by. LINKED and LED have two spans that are more than a day apart, and only an outline says that they are of one part: of the one it is
    /// not found at first, and that of the other is not gone by.</para>
    /// </summary>
    private (Life Life, SpanRecord[] Next, long[] All) KnownInManyWays()
    {
        var life = new Life();
        var ids  = new Dictionary<TraceId, ulong>();
        Came(-4, One(Counted, -5));
        Came(1, [One(Counted, 0), One(Rows, 0), One(More, 0), One(MoreToo, 0), One(Few, 0), One(Blind, 0), One(Linked, 0), One(Led, 0), .. Some(Many, 0, 20)]);
        Came(21, One(Linked, 20), One(Led, 20));
        Came(41, One(Linked, 40));
        Flush(life, [One(Led, 40)], written: Noon + 42 * Hour, isAway: true);
        Came(50, One(More, 50), One(MoreToo, 50));
        CameBlind(63, One(Linked, 62));
        Came(100, One(new TraceId(22, 1), 100));
        Came(101, [One(Counted, 10), One(More, 10), One(MoreToo, 10), One(Few, 10), .. Some(Many, 10, 14)]);
        CameBlind(102, [One(Rows, 9), One(Many, 11), .. Some(Few, 11, 10), .. Some(Blind, 11, 40)]);
        life.Files.RemoveAt(2);
        life.Files.RemoveAt(0);
        return (life, [One(Counted, 5), One(Rows, 8), One(More, 30), One(MoreToo, 30), One(Few, 12), One(Many, 12), One(Blind, 12), One(Linked, 84), One(Led, 60)], [3, 2, 3, 3, 12, 35, 41, 3, 2]);

        void Came(int hour, params SpanRecord[] spans) => Flush(life, spans, written: Noon + hour * Hour);
        void CameBlind(int hour, params SpanRecord[] spans) => Flush(life, spans, written: Noon + hour * Hour, fault: static () => new IOException("not now"));

        SpanRecord One(TraceId trace, int hour) => Some(trace, hour, 1)[0];
        SpanRecord[] Some(TraceId trace, int hour, int count) =>
            [.. Enumerable.Range(0, count).Select(i => Span(trace, ids[trace] = ids.GetValueOrDefault(trace) + 1, 99, "worker", Noon + hour * Hour + i * Second))];
    }

    /// <summary>How many rows a page has of each of those traces; null when no page of the file is at that place.</summary>
    private static int[]? RowsAt(SpanSegment file, long place)
    {
        int number = Array.FindIndex(file.Pages, page => page.Offset == place);
        if (number < 0) return null;
        var read = SpanReadSession.Rent();
        try
        {
            var page = file.OpenPage(number, read);
            return Array.ConvertAll(Known, trace => page.FindTrace(trace) is >= 0 and var at ? page.FirstRows[at + 1] - page.FirstRows[at] : 0);
        }
        finally { SpanReadSession.Return(read); }
    }

    /// <summary>
    /// Every read of the join fails in turn. Of a trace that is not said to lack something all is known that is known when nothing fails; and none is said to that the place has nothing of,
    /// or whose outline says all there is. What an outline counts is not given up for fewer rows, and is for more. What is damaged is lacked by nobody: it will not come.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_is_not_handed_over_is_lacked_by_the_traces_it_is_of(bool forCalls)
    {
        var (life, next, all) = KnownInManyWays();
        var (byOutlines, _)   = Joined(-1, null, reads: false);
        var (whole, places)   = Joined(-1, null);
        Assert.Equal(all, Counts(whole));
        Assert.Empty(whole.Lacking);
        Assert.Equal([3, 0, 2, 2, 2, 34, 0, 0, 0], Counts(byOutlines));

        int pages = 0;
        for (int k = 0; k < places.Count; k++)
        {
            var (file, place) = places[k];
            string what  = $"read {k} of {places.Count}, at {place} of file {file}";
            int[]? rows  = RowsAt(life.Files[file], place);
            var (join, _) = Joined(k, static () => new IOException("not now"));
            long[] counts = Counts(join);
            for (int t = 0; t < Known.Length; t++)
            {
                if (!join.Lacking.Contains(t)) Assert.True(counts[t] == all[t], $"{what}: trace {t} has {counts[t]} of {all[t]} and lacks nothing");
                else if (rows is null) Assert.True(counts[t] <= all[t], what);
                else
                {
                    Assert.True(t != 0 && rows[t] > 0, $"{what}: trace {t} lacks nothing of that");
                    if (Known[t].Equals(Linked) || Known[t].Equals(Led)) continue;          // where the rest of it is may be said by what is there
                    Assert.True(counts[t] == all[t] || counts[t] == Math.Max(Counts(byOutlines)[t], all[t] - rows[t]), $"{what}: trace {t} has {counts[t]}, and {rows[t]} of its {all[t]} are there");
                }
            }
            pages += rows is null ? 0 : 1;
            Assert.Empty(Joined(k, static () => new InvalidDataException("damaged")).Join.Lacking);
        }
        Assert.InRange(pages, 10, places.Count - 10);

        static long[] Counts(TraceJoin join) => [.. Known.Select((_, t) => join.Older.TryGetValue(t, out var its) ? its.SpanCount : 0)];

        // The files are opened anew each time: they remember what was wrong with them.
        (TraceJoin Join, List<(int File, long Place)> Places) Joined(int failing, Func<Exception>? fault, bool reads = true)
        {
            var asked = new List<(int, long)>();
            var files = life.Files.ConvertAll(file => SpanSegment.Open(file.FilePath));
            var read  = SpanReadSession.Rent();
            int told  = 0;
            try
            {
                for (int f = 0; f < files.Count; f++)
                {
                    int file = f;
                    files[f].ReadingForTest = place =>
                    {
                        asked.Add((file, place));
                        if (asked.Count - 1 == failing) throw fault!();
                    };
                }
                var join = new TraceJoin(Known, [.. next.Select(static s => new TimeRange { From = s.StartTimeUnixNano, To = s.StartTimeUnixNano })], Listed(files), life.Older.Returned, read, null, (_, _) => told++);
                join.Look(forCalls);
                if (reads) join.Read(forCalls ? new CutCalls() : null);
                Assert.Equal(failing < 0 ? 0 : 1, told);
                return (join, asked);
            }
            finally
            {
                SpanReadSession.Return(read);
                foreach (var file in files) file.LetGo();
            }
        }
    }

    /// <summary>A page is not handed over to a flush, however often it asks. The outlines of the traces that have spans on it say that they may lack some, and those of the others in that flush do not.</summary>
    [Fact]
    public void What_a_flush_goes_without_is_said_of_the_traces_it_is_of()
    {
        var (life, next, _) = KnownInManyWays();
        int beside = 0;
        for (int f = 0; f < life.Files.Count; f++)
            foreach (long place in Array.ConvertAll(life.Files[f].Pages, static page => page.Offset))
            {
                int[] rows  = RowsAt(life.Files[f], place)!;
                var   files = life.Files.ConvertAll(file => SpanSegment.Open(file.FilePath));
                files[f].ReadingForTest = at => { if (at == place) throw new IOException("not now"); };
                var outlines = OutlinesOf(Held(SpanFlush.Write(NewPath(), next.InMemory(), Listed(files), pools: null, zstdQuality: 1, unread: static (_, _) => { }, pageSize: Small, returned: life.Older.Returned)));
                foreach (var file in files) file.LetGo();
                foreach (var outline in outlines)
                    Assert.True(outline.Lacks == OutlineLacks.Nothing || rows[Array.IndexOf(Known, outline.Id)] > 0, $"trace {outline.Id.Low} lacks nothing of the page at {place} of file {f}");
                if (outlines.Exists(static outline => outline.Lacks == OutlineLacks.WhatWasAway) && outlines.Exists(static outline => outline.Lacks == OutlineLacks.Nothing)) beside++;
            }
        Assert.InRange(beside, 5, int.MaxValue);
    }

    /// <summary>
    /// What a read finds of the traces that go on is remembered beside a fault too, for all but those the fault was of. They are looked for again, and once more nobody is asked. What is damaged,
    /// or is not handed over whenever it is asked for, is remembered as it was found and said to be missing. So for traces that nobody has looked for, and for some that go on after the time
    /// that is known of them.
    /// </summary>
    [Theory]
    [InlineData("once", false)]
    [InlineData("once", true)]
    [InlineData("damaged", false)]
    [InlineData("damaged", true)]
    [InlineData("always", false)]
    [InlineData("always", true)]
    public void What_was_found_beside_a_fault_is_remembered_but_of_the_traces_it_was_of(string fault, bool goesOn)
    {
        var (life, _, all) = KnownInManyWays();
        // When the spans started that no file has, in hours, by the place of their trace. No file has anything of the last one.
        int[][] first = [[5], [8], [5], [5], [5], [5], [12], [62], [60], [3]];
        int[][] next  = goesOn ? [[5, 20], [8, 20], [5, 30], [5, 30], [5, 20], [5, 20], [12, 30], [62, 84], [60, 90], [3, 40]] : [[5], [8], [5, 30], [30], [12], [12], [12], [84], [60], [3]];
        TraceId[] traces = [.. Known, new(23, 1)];
        int[] everyone   = [.. Enumerable.Range(0, traces.Length)];
        all = [.. all, 0];

        List<SpanSegment> files = [];
        var older = new OlderParts();
        var asked = new List<(int File, long Place)>();
        Func<int, (int File, long Place), Exception?> meets = static (_, _) => null;
        var read = SpanReadSession.Rent();
        try
        {
            Begin();
            AssertFinds(all, false, "nothing fails");
            var places = asked.ToArray();
            AssertFinds(all, false, "nothing fails, and it is asked again");
            Assert.Empty(asked);
            if (goesOn)
            {
                // What is new of a trace is asked for in the directories alone, when there is nothing.
                Begin();
                Ask([0], next);
                Assert.NotEmpty(asked);
                Assert.All(asked, one => Assert.True(RowsAt(files[one.File], one.Place) is null && !files[one.File].Outlines.Any(block => block.Offset == one.Place)));

                // And not at all, when it is of the time of what was found. That was not all of two traces, whose last span is far from the first.
                Begin();
                Assert.Equal([3, 2, 2, 2, 12, 35, 41, 3, 2, 0], Ask(everyone, [[1, 9], [1, 8], [1, 9], [1, 9], [1, 11], [1, 11], [1, 11], [1, 61], [1, 59], [3]]).Counts);
                Assert.Empty(asked);
            }

            for (int k = 0; k < places.Length; k++)
            {
                var (file, place) = places[k];
                string what = $"read {k} of {places.Length}, at {place} of file {file}";
                if (fault == "always")
                {
                    // It is asked for a few times more, in vain.
                    Begin();
                    meets = (_, one) => one == places[k] ? new IOException("not now") : null;
                    for (int time = 0; time < 4; time++)
                    {
                        asked.Clear();
                        Assert.True(Ask(everyone, next).Lacks, what);
                        Assert.True(asked.Contains(places[k]), what);
                    }
                }
                else
                {
                    Begin();
                    meets = (n, _) => n != k ? null : fault == "once" ? new IOException("not now") : new InvalidDataException("damaged");
                }
                var (counts, lacks) = Ask(everyone, next);
                Assert.True(lacks, what);
                if (fault != "once")
                {
                    AssertFinds(counts, true, what);
                    Assert.True(asked.Count == 0, what);
                    continue;
                }

                meets = static (_, _) => null;
                if (RowsAt(files[file], place) is { } rows)
                    foreach (int t in everyone)
                    {
                        if (t < rows.Length && rows[t] > 0) continue;
                        Assert.True(Ask([t], next).Counts[0] == all[t] && asked.Count == 0, $"{what}: trace {t}");
                    }
                AssertFinds(all, false, what);
                AssertFinds(all, false, what);
                Assert.True(asked.Count == 0, what);
            }
        }
        finally
        {
            SpanReadSession.Return(read);
            foreach (var file in files) file.LetGo();
        }

        // The files are opened anew, and nothing is remembered but what was found of the first spans, when the traces go on.
        void Begin()
        {
            foreach (var file in files) file.LetGo();
            files = life.Files.ConvertAll(file => SpanSegment.Open(file.FilePath));
            for (int f = 0; f < files.Count; f++)
            {
                int file = f;
                files[f].ReadingForTest = place =>
                {
                    asked.Add((file, place));
                    if (meets(asked.Count - 1, (file, place)) is { } fault) throw fault;
                };
            }
            meets = static (_, _) => null;
            older = new OlderParts(life.Older.Returned);
            if (goesOn) Ask(everyone, first);
        }

        void AssertFinds(long[] counts, bool lacks, string what)
        {
            var found = Ask(everyone, next);
            Assert.True(counts.SequenceEqual(found.Counts) && lacks == found.Lacks, $"{what}: {string.Join(' ', found.Counts)}, {found.Lacks}");
        }

        // How many spans the files have of some of the traces, and whether it is said that they may have more.
        (long[] Counts, bool Lacks) Ask(int[] some, int[][] hours)
        {
            asked.Clear();
            var unflushed = new UnflushedSpans();
            ulong id = 1_000;
            foreach (int t in some) unflushed.Add(hours[t].Select(hour => Span(traces[t], ++id, 99, "worker", Noon + hour * Hour)).InMemory());
            unflushed.Join(older, Listed(files), read, null, static (_, _) => { });
            return ([.. some.Select(t => unflushed.Traces[traces[t]].SpanCount - hours[t].Length)], unflushed.LacksSome);
        }
    }
}
