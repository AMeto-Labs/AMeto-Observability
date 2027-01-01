using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>The small tables of a segment file, at the edges a store of random spans does not come to.</summary>
public sealed class SpanTablesTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-span-tables-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private static SpanTable Written(PooledBytes bytes)
    {
        var table = new SpanTable();
        table.Open(bytes.WrittenMemory);
        return table;
    }

    // ── Which pages have a trace ──────────────────────────────────────────

    private static ulong Unmix(ulong y)
    {
        y = (y ^ (y >> 31) ^ (y >> 62)) * Inverse(0x94D049BB133111EBUL);
        y = (y ^ (y >> 27) ^ (y >> 54)) * Inverse(0xBF58476D1CE4E5B9UL);
        return y ^ (y >> 30) ^ (y >> 60);

        static ulong Inverse(ulong odd)
        {
            ulong x = odd;
            for (int i = 0; i < 6; i++) x *= 2 - odd * x;
            return x;
        }
    }

    /// <summary>A trace that is filed under <paramref name="hash"/>, another one for every <paramref name="low"/>.</summary>
    private static TraceId Filed(uint hash, ulong low)
    {
        var id = new TraceId(Unmix((ulong)hash << 32 | low) ^ FilterBits.Mix(low ^ FilterBits.Odd), low);
        Assert.Equal(hash, TraceDirectory.HashOf(id));
        return id;
    }

    [Fact]
    public void Traces_of_one_number_are_all_found_though_their_entries_go_on_over_blocks()
    {
        const int Shared = 3 * TraceDirectory.BlockEntries;
        var traces = new List<TraceId>();
        for (ulong i = 1; i <= 500; i++) traces.Add(Filed(0, i));
        for (ulong i = 1; i <= Shared; i++) traces.Add(Filed(0x8000_0000, i));
        for (ulong i = 1; i <= 700; i++) traces.Add(Filed(0x8000_0001 + (uint)i % 3, 10_000 + i));
        for (ulong i = 1; i <= 500; i++) traces.Add(Filed(uint.MaxValue, i));

        long now   = RandomSpans.Noon;
        var  spans = traces.ConvertAll(id => new SpanRecord { TraceId = id, SpanId = new SpanId(id.Low), StartTimeUnixNano = now++, DurationNanos = 1, Name = "n", ServiceName = "s" });
        string path = Path.Combine(_dir, "1.trc");
        var file    = SpanFlush.Write(path, spans.InMemory(), [], null, zstdQuality: 1, unread: static (_, ex) => throw ex, pageSize: new PageSize(16, 4096));
        var session = SpanReadSession.Rent();
        try
        {
            for (int i = 0; i < traces.Count; i += 41) Assert.Equal(1, Found(traces[i]));
            Assert.Equal((1, 0, 0), (Found(traces[^1]), Found(Filed(0x7FFF_FFFF, 5)), Found(Filed(0x8000_0000, 99_999))));

            // One look for many of them, and each page is named once for each.
            uint[] numbers = [0, 0, 5, 0x8000_0000, 0x8000_0002, uint.MaxValue];
            var pages    = new List<(int Which, int Page)>();
            var expected = new HashSet<(int Which, int Page)>();
            file.FindPages([.. numbers.Select(static (n, i) => (ulong)n << 32 | (uint)i)], session, pages);
            for (int page = 0; page < file.Pages.Length; page++)
                foreach (var id in file.OpenPage(page, session).TraceIds)
                    for (int i = 0; i < numbers.Length; i++) if (numbers[i] == TraceDirectory.HashOf(id)) expected.Add((i, page));
            Assert.Equal(expected.Count, pages.Count);
            Assert.Equal(expected, pages.ToHashSet());
            Assert.True(pages.Count(static p => p.Which == 3) > Shared / 20);

            int Found(TraceId id)
            {
                var found = new EarliestSpans(10);
                TracePages.ReadTrace(id, [file], found, session, null, static (_, ex) => throw ex);
                return found.Take().Length;
            }
        }
        finally
        {
            SpanReadSession.Return(session);
            file.LetGo();
        }
    }

    [Fact]
    public void A_block_out_of_order_or_of_a_page_there_is_not_is_refused()
    {
        using var table = new PageAssembler(1);
        using var bytes = new PooledBytes();
        using var directory = new TraceDirectory();
        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, 0, [5L, 4L], tryDelta: false);
        table.CodeChunk(ChunkKind.TableColumn, 1, [0, 1]);
        table.Finish(1, 0, 0, bytes);
        using (var read = Written(bytes)) Assert.Throws<InvalidDataException>(() => { directory.Read(read, 2, out _); });

        bytes.Clear();
        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, 0, [4L, 5L], tryDelta: false);
        table.CodeChunk(ChunkKind.TableColumn, 1, [0, 2]);
        table.Finish(1, 0, 0, bytes);
        using (var read = Written(bytes)) Assert.Throws<InvalidDataException>(() => { directory.Read(read, 2, out _); });
    }

    // ── Traces by time ───────────────────────────────────────────────────

    [Fact]
    public void A_grid_is_read_as_it_was_written_from_one_end_of_time_to_the_other()
    {
        long[] at = [long.MinValue, long.MinValue + 1, -TraceGrid.CellNanos, -1, 0, TraceGrid.CellNanos - 1, TraceGrid.CellNanos, RandomSpans.Noon, long.MaxValue];
        using TraceGrid grid = new(), read = new();
        foreach (long start in at) grid.Count(start, failed: start % 2 != 0);
        grid.Count(RandomSpans.Noon + 1, failed: true);
        Assert.Equal((2L, 1L), CellAt(grid, 0));
        Assert.Equal((2L, 1L), CellAt(grid, RandomSpans.Noon));
        Assert.NotEqual(TraceGrid.CellOf(-1), TraceGrid.CellOf(0));
        Assert.Equal(TraceGrid.CellOf(-1), TraceGrid.CellOf(-TraceGrid.CellNanos));

        using var table = new PageAssembler(1);
        using var bytes = new PooledBytes();
        var reach = new TimeRange();
        Assert.True(grid.WriteTo(table, bytes, ref reach) > 0);
        Assert.Equal((long.MinValue, long.MaxValue), (reach.From, reach.To));
        using (var stored = Written(bytes)) read.Add(stored);
        Assert.Equal(Cells(grid), Cells(read));

        // Or of its cells those of a window, whether the window ends in one of them, beside one or far from all.
        long[] ends = [long.MinValue, long.MaxValue, .. Cells(grid).Keys.SelectMany(static c => new[] { c - 1, c, c + 1 })];
        foreach (long first in ends)
            foreach (long last in ends)
            {
                using var stored = Written(bytes);
                using var part   = new TraceGrid();
                part.Add(stored, first, last);
                Assert.Equal(Cells(grid).Where(c => c.Key >= first && c.Key <= last), Cells(part));
            }

        // Every instant is in its cell, and the middle a cell is said to be at too.
        foreach (long start in at)
        {
            long cell  = TraceGrid.CellOf(start);
            var  times = TraceGrid.TimesOf(cell);
            Assert.True(times.From <= start && start <= times.To);
            if (cell != TraceGrid.CellOf(long.MaxValue)) Assert.Equal(cell, TraceGrid.CellOf(TraceGrid.MiddleOf(cell)));
        }

        // What is counted and taken back leaves nothing to store, and nothing a window has to look at.
        foreach (long start in at) read.Count(start, failed: start % 2 != 0, sign: -1);
        read.Count(RandomSpans.Noon + 1, failed: true, sign: -1);
        bytes.Clear();
        reach = new TimeRange();
        Assert.Equal((0, true), (read.WriteTo(table, bytes, ref reach), reach.IsEmpty));
    }

    /// <summary>So much about a time as there is time: near one of its ends it goes no further than that.</summary>
    [Fact]
    public void What_is_about_a_time_ends_where_time_does()
    {
        foreach (var (from, to, nanos, first, last) in new[]
        {
            (5L, 9L, 3L, 2L, 12L),
            (long.MinValue + 3, long.MaxValue - 3, 3L, long.MinValue, long.MaxValue),
            (long.MinValue + 3, long.MaxValue - 3, 2L, long.MinValue + 1, long.MaxValue - 1),
            (long.MinValue + 3, long.MaxValue - 3, 4L, long.MinValue, long.MaxValue),
            (long.MinValue, long.MaxValue, 1L, long.MinValue, long.MaxValue),
            (long.MinValue, long.MinValue, long.MaxValue, long.MinValue, -1L),
        })
        {
            var about = new TimeRange { From = from, To = to }.Around(nanos);
            Assert.Equal((first, last), (about.From, about.To));
        }

        // And a span that lasts longer than time does ends where it starts: nothing is known of its end.
        foreach (var (start, duration, end) in new[]
        {
            (5L, 9L, 14L), (5L, 0L, 5L), (5L, -9L, 5L), (long.MaxValue - 9, 9L, long.MaxValue), (long.MaxValue - 9, 10L, long.MaxValue - 9), (1L, long.MaxValue, 1L), (-1L, long.MaxValue, long.MaxValue - 1),
        })
            Assert.Equal(end, TraceStorageEngine.EndOf(start, duration));
    }

    // ── Figures ─────────────────────────────────────────────────────────

    /// <summary>
    /// Durations that are more together than 64 bits hold, and such as a clock makes that was set back: what is stored of some spans and
    /// added to that of others is what the spans are, whichever come first.
    /// </summary>
    [Fact]
    public void Figures_add_up_whatever_the_durations_are()
    {
        long[][] parts = [[long.MaxValue, long.MaxValue, long.MaxValue, 5], [-7, -3], [], [long.MinValue, long.MinValue, long.MinValue], [0, 1_000_000]];
        using var table = new PageAssembler(1);
        for (int first = 0; first < parts.Length; first++)
        {
            using var whole = new SpanFigures();
            var spans = new List<SpanRecord>();
            for (int i = 0; i < parts.Length; i++)
            {
                using var part  = new SpanFigures();
                using var bytes = new PooledBytes();
                int service = part.ServiceOf("orders");
                foreach (long duration in parts[(first + i) % parts.Length])
                {
                    bool failed = duration is 5 or -3;
                    part.Of(service, service).Add(duration, failed);
                    spans.Add(new SpanRecord
                    {
                        TraceId = new TraceId(1, 1), SpanId = new SpanId((ulong)spans.Count + 1), DurationNanos = duration, Name = "n", ServiceName = "orders", Status = failed ? SpanStatusCode.Error : SpanStatusCode.Unset,
                    });
                }
                part.WriteTo(table, bytes);
                using (var stored = Written(bytes)) whole.Add(stored);
                Assert.Equal(new SpanTruth(spans).Figures(), SpanTruth.Said(whole));
            }
        }
    }

    private static (long Traces, long Failed) CellAt(TraceGrid grid, long at) => Cells(grid)[TraceGrid.CellOf(at)];

    private static SortedDictionary<long, (long Traces, long Failed)> Cells(TraceGrid grid)
    {
        var cells = new SortedDictionary<long, (long, long)>();
        foreach (var (cell, counts) in grid) cells.Add(cell, counts);
        return cells;
    }

    // ── Calls between pages ─────────────────────────────────────────────

    [Fact]
    public void A_call_is_taken_off_the_list_as_often_as_a_page_counts_it()
    {
        using LateCalls calls = new(), read = new();
        read.Add(7, 70, 1, failed: true, "mail", "orders");           // the other list has its services in another order
        calls.Add(1, 30, 5, failed: false, "orders", "payments");
        calls.Add(1, 30, 5, failed: false, "orders", "payments");      // sent twice
        calls.Add(2, 10, 6, failed: true, "payments", "mail");
        calls.Add(3, 20, 7, failed: false, "orders", "mail");

        using var table = new PageAssembler(1);
        using var bytes = new PooledBytes();
        var reach = new TimeRange();
        Assert.True(calls.WriteTo(table, bytes, ref reach) > 0);
        Assert.Equal((10L, 30L), (reach.From, reach.To));
        using (var stored = Written(bytes)) read.Add(stored);
        Assert.Equal(["mail>orders 70 1 True 7", "orders>mail 20 7 False 3", "orders>payments 30 5 False 1", "orders>payments 30 5 False 1", "payments>mail 10 6 True 2"], Said(read));

        Assert.False(read.Take(1, 30, 5, failed: false));                // it is not said yet which may be taken
        read.LetTake();
        read.Add(8, 40, 1, failed: false, "mail", "orders");             // put on the list since: whoever put it there does not take it
        Assert.False(read.Take(8, 40, 1, failed: false));
        Assert.True(read.Take(1, 30, 5, failed: false));
        Assert.True(read.Take(3, 20, 7, failed: false));
        Assert.False(read.Take(3, 20, 7, failed: false));                // once
        Assert.False(read.Take(2, 11, 6, failed: true));                 // a span is what it says of itself, not its id alone
        Assert.False(read.Take(2, 10, 5, failed: true));
        Assert.False(read.Take(2, 10, 6, failed: false));
        Assert.False(read.Take(9, 10, 6, failed: true));

        bytes.Clear();
        reach = new TimeRange();
        Assert.True(read.WriteTo(table, bytes, ref reach) > 0);
        Assert.Equal((10L, 70L), (reach.From, reach.To));
        string[] left = ["mail>orders 40 1 False 8", "mail>orders 70 1 True 7", "orders>payments 30 5 False 1", "payments>mail 10 6 True 2"];
        Assert.Equal(left, Said(read));
        using (var stored = Written(bytes))
        {
            using var again = new LateCalls();
            again.Add(stored);
            Assert.Equal(left, Said(again));
        }

        using var figures = new SpanFigures();
        read.CountInto(figures, 10, 39);
        Assert.Equal(["(orders, payments)", "(payments, mail)"], SpanTruth.Said(figures).Keys.Select(static k => k.ToString()).Order());

        bytes.Clear();
        read.Clear();
        Assert.Equal((0, 0), (read.WriteTo(table, bytes, ref reach), read.Count));
    }

    [Fact]
    public void Calls_are_taken_off_a_list_in_whatever_order_they_came()
    {
        var rng = new Random(5);
        for (int round = 0; round < 30; round++)
        {
            using var list = new LateCalls();
            var calls = new List<(ulong Child, long Start, long Duration, bool Failed)>();
            for (int i = rng.Next(60); i > 0; i--) calls.Add(((ulong)rng.Next(12), rng.Next(3), rng.Next(2), rng.Next(2) == 0));
            foreach (var c in calls) list.Add(c.Child, c.Start, c.Duration, c.Failed, "a", "b");
            list.LetTake();
            for (int i = 0; i < 80; i++)
            {
                var c = ((ulong)rng.Next(13), (long)rng.Next(3), (long)rng.Next(2), rng.Next(2) == 0);
                Assert.Equal(calls.Remove(c), list.Take(c.Item1, c.Item2, c.Item3, c.Item4));
            }
            using var table = new PageAssembler(1);
            using var bytes = new PooledBytes();
            var reach = new TimeRange();
            Assert.Equal(calls.Count > 0, list.WriteTo(table, bytes, ref reach) > 0);
            Assert.Equal(calls.Order(), list.Calls.ToArray().Select(static c => (c.Child, c.Start, c.Duration, c.Failed)).Order());
        }
    }

    private static string[] Said(LateCalls calls)
    {
        var said = new List<string>();
        foreach (var call in calls.Calls)
            said.Add($"{System.Text.Encoding.UTF8.GetString(calls.ServiceAt(call.From))}>{System.Text.Encoding.UTF8.GetString(calls.ServiceAt(call.To))} {call.Start} {call.Duration} {call.Failed} {call.Child}");
        return [.. said.Order(StringComparer.Ordinal)];
    }

    /// <summary>A span is known by its id AND its trace's: a sender may number the spans of each trace from one.</summary>
    [Fact]
    public void Spans_of_two_traces_with_one_id_are_two_calls() =>
        Assert.Equal(4, new HashSet<ulong>
        {
            LateCalls.KeyOf(new TraceId(1, 2), 1), LateCalls.KeyOf(new TraceId(1, 3), 1),
            LateCalls.KeyOf(new TraceId(2, 2), 1), LateCalls.KeyOf(new TraceId(1, 2), 2),
        }.Count);

    // ── Traces cut in two ───────────────────────────────────────────────

    [Fact]
    public void The_outline_of_a_cut_trace_is_read_as_it_was_written()
    {
        var spans = new RandomSpans(77).Next(400, RandomSpans.Noon, 300);
        var made  = new List<TraceOutline>();
        foreach (var trace in spans.GroupBy(static s => s.TraceId))
        {
            var outline = new TraceOutline { Generation = 1_800_000_000_000 + made.Count % 5 * 60_000 };
            var rows = trace.InMemory();
            for (int i = 0; i < rows.Count; i++) outline.Add(rows.Rows, i);
            made.Add(outline);
        }

        // What is at the ends of what fits, and what is not there at all.
        made.Add(new() { Id = new(ulong.MaxValue, 0), Generation = long.MaxValue, SpanCount = long.MaxValue, FirstStart = long.MinValue, LastStart = long.MaxValue, FirstService = "", Rooted = true, RootStart = long.MaxValue, RootDuration = long.MaxValue,
                         RootId = new(ulong.MaxValue), RootHttpStatus = short.MinValue, RootStatus = SpanStatusCode.Error, RootName = "", RootService = "", HttpMethod = "", HttpPath = "" });

        using var table = new PageAssembler(1);
        using var bytes = new PooledBytes();
        using var block = new OutlineBlock();
        using var page  = new OutlinePage();
        for (int round = 0; round < 2; round++)                 // a writer and a reader that are used again have nothing left of before
        {
            var some   = round == 0 ? made : made.Slice(3, 40);
            var starts = new TimeRange();
            bytes.Clear();
            Assert.Equal(block.Write(some, table, bytes, ref starts), bytes.Written.Length);
            Assert.Equal((some.Min(static t => t.FirstStart), some.Max(static t => t.LastStart)), (starts.From, starts.To));
            foreach (var pools in new[] { null, new SpanStringPools() })
            {
                page.Open(bytes.WrittenMemory);
                Assert.Equal(some.Select(Line), Enumerable.Range(0, page.RowCount).Select(i => Line(page.Outline(i, pools))));

                // And each column says the same by itself, whichever is asked first.
                page.Open(bytes.WrittenMemory);
                Assert.Equal(some.Select(static t => t.RowStart), page.RowStarts.ToArray());
                page.Open(bytes.WrittenMemory);
                Assert.Equal(some.Select(static t => t.LastStart), page.LastStarts.ToArray());
                Assert.Equal(some.Select(static t => t.Generation), page.Generations.ToArray());
                Assert.True(page.ServiceCount > 0);
                Assert.Equal(some.Select(static t => t.Services.ToArray()), Enumerable.Range(0, page.RowCount).Select(i => Array.ConvertAll(page.ServicesOf(i).ToArray(), s => page.ServiceAt(s, pools))));
                Assert.Equal(some.Select(static t => (t.Id.ToString(), t.SpanCount, t.Failed, t.Rooted, t.FirstStart, t.RootDuration, (int)t.RootStatus, (long)t.RootHttpStatus, t.RootName)),
                             Enumerable.Range(0, page.RowCount).Select(i => (page.TraceIds[i].ToString(), page.SpanCounts[i], page.Failed[i] != 0, page.Rooted[i] != 0, page.FirstStarts[i], page.RootDurations[i], page.RootStatuses[i], page.RootHttpStatuses[i], page.RootName(i, pools))));
            }
        }

        static string Line(TraceOutline t) =>
            $"{SpanTruth.Line(t.ToSummary())} of {t.Generation} from {t.FirstStart} to {t.LastStart} by {t.FirstService} at {t.RowStart} {t.Status} {t.Failed} {t.RootStatus} {t.RootId.RawValue} {string.Join(",", t.Services.ToArray())}";
    }
}
