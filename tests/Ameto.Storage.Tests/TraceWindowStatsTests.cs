using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE STATISTICS OF A WINDOW ARE THE WINDOW'S. A span is counted by its own start, both ends of the window
/// included, wherever it is: not flushed yet, in a file that lies in the window, in a page of one the window cuts,
/// or in a page it cuts too. A service is one whatever the case it is spelled in, under the least of the spellings
/// met in the window, and one without a span there is not in the answer.
///
/// <para>Every answer is held against a plain count of the same spans. What random stores and windows can show is in
/// <see cref="SpanReadsTests"/> and <see cref="TraceEngineTests"/>; here are the edges, one by one, what a read of
/// them opens, and what it costs.</para>
/// </summary>
public sealed class TraceWindowStatsTests(ITestOutputHelper log) : IDisposable
{
    private static readonly DateTimeOffset Base = DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms);

    private static readonly string[] Spellings = ["billing", "ledger", "Billing", "gateway", "BILLING"];
    private static readonly long[]   Durations = [1_000, 250_000, 3 * Ms, 47 * Ms, 1_200 * Ms, 60_000 * Ms, 9 * Ms, 600 * Ms, 2 * Ms];

    private readonly TraceReadStore _store = new();

    public void Dispose() => _store.Dispose();

    // ── The spans, and a plain count of them ─────────────────────────────────────

    /// <summary>
    /// A millisecond apart from <paramref name="firstMs"/> on, every third a further 0.4 ms in, so that an edge has
    /// spans on it and just past it; five spellings of three services, every seventh an error, durations over all the
    /// buckets. A trace each, so a page is as many rows as it is meant to have.
    /// </summary>
    private static SpanIngestItem[] Spans(int count, long firstMs = 0, ulong seed = 0, Func<int, string>? service = null, Func<int, long>? duration = null, Func<int, long>? startMs = null) =>
    [.. Enumerable.Range(0, count).Select(i => new SpanIngestItem
    {
        TraceId           = new TraceId(0x5EED + seed, (ulong)i + 1),
        SpanId            = new SpanId((seed << 32) + (ulong)i + 1),
        StartTimeUnixNano = BaseNano + (startMs is null ? (firstMs + i) * Ms + (i % 3 == 2 ? 400_000 : 0) : startMs(i) * Ms),
        DurationNanos     = duration?.Invoke(i) ?? Durations[i % Durations.Length],
        Name              = "GET /orders",
        ServiceName       = service?.Invoke(i) ?? Spellings[i % Spellings.Length],
        Kind              = SpanKind.Server,
        Status            = i % 7 == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok,
    })];

    /// <summary>One line a service: its name, its spans and errors, the shortest and the longest, their sum, and how they lie in the buckets.</summary>
    private static string[] Counted(IEnumerable<SpanIngestItem> spans, long from, long to) =>
        [.. spans.Where(s => s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to).GroupBy(static s => s.ServiceName, StringComparer.OrdinalIgnoreCase).Select(static g =>
        {
            var buckets = new uint[HistogramBuckets.Count];
            foreach (var s in g) buckets[HistogramBuckets.IndexOf(s.DurationNanos)]++;
            Int128 sum = g.Aggregate((Int128)0, static (sum, s) => sum + s.DurationNanos);
            return Line(g.Select(static s => s.ServiceName).Min(StringComparer.Ordinal)!, (uint)g.Count(), (uint)g.Count(static s => s.Status == SpanStatusCode.Error),
                        g.Min(static s => s.DurationNanos), g.Max(static s => s.DurationNanos), sum, buckets);
        }).Order(StringComparer.Ordinal)];

    private static string Line(string name, uint spans, uint errors, long min, long max, Int128? sum, uint[] buckets) =>
        $"{name}: {spans} spans, {errors} errors, {min} to {max}, {sum} in all, {string.Join(' ', buckets)}";

    /// <summary>Reads the window and holds the answer, and what it says of its reach, against a plain count.</summary>
    private static TraceStatsRead AssertCounts(TraceStorageEngine e, IEnumerable<SpanIngestItem> spans, long fromMs, long toMs)
    {
        var read = e.GetWindowStatsAsync(Base.AddMilliseconds(fromMs), Base.AddMilliseconds(toMs)).Result;
        long from = BaseNano + fromMs * Ms, to = BaseNano + toMs * Ms;
        Assert.Equal(Counted(spans, from, to), Lines(read));
        Assert.True(read.Exact);
        Assert.Equal((from, to, 0, false), (read.CoveredFromNano, read.CoveredToNano, read.OutsideAtMost, read.Unreadable));
        Assert.All(read.Services, static s => Assert.Equal(0u, s.OutsideAtMost));
        return read;
    }

    private static string[] Lines(TraceStatsRead read) =>
        [.. read.Services.Select(static s => Line(s.ServiceName, s.SpanCount, s.ErrorCount, s.MinDurationNanos, s.MaxDurationNanos, s.DurationSumNanos, s.Buckets)).Order(StringComparer.Ordinal)];

    private TraceStorageEngine Engine(string name, int page, params SpanIngestItem[][] files)
    {
        var e = _store.Engine(name, page: page);
        foreach (var file in files)
        {
            foreach (var span in file) Assert.True(e.WriteSpan(span));
            Flush(e);
        }
        Assert.Equal(files.Length, Files(e).Length);
        return e;
    }

    // ── The edges ─────────────────────────────────────────────────────────

    /// <summary>
    /// Three pages of four thousand spans, a millisecond a span. A page is opened where an edge lies in it, once if
    /// both do, and the others are counted by the figures the file has of them: a file inside the window by one
    /// table for all of it.
    /// </summary>
    [Theory]
    [InlineData(1_000,  9_000,  2)]     // an edge in the first page, one in the third
    [InlineData(1_000,  2_000,  1)]     // both in the first
    [InlineData(4_000,  7_999,  0)]     // the second page and nothing else
    [InlineData(-5_000, 20_000, 0)]     // the file
    [InlineData(3_999,  4_000,  2)]     // the last span of a page and the first of the next
    [InlineData(11_998, 11_998, 1)]     // a millisecond without a span: the one there starts 0.4 ms into it
    public void An_edge_is_counted_by_the_spans_of_the_page_it_cuts(long fromMs, long toMs, int cut)
    {
        var spans = Spans(12_000);
        var e     = Engine("edges", 4_000, spans);
        var file  = Files(e)[0];
        Assert.Equal([4_000, 4_000, 4_000], file.Pages.Select(static p => p.Rows));

        int  opened  = 0;
        bool figures = false;
        file.ReadingForTest = offset =>
        {
            opened  += file.Pages.Count(p => p.Offset == offset);
            figures |= offset == file.PlaceOf(SegmentPart.Figures).Offset;
        };
        AssertCounts(e, spans, fromMs, toMs);
        Assert.Equal((cut, fromMs < 0), (opened, figures));
    }

    /// <summary>Eight spans start in a millisecond, and the pages part in the middle of one: each side has its own four.</summary>
    [Theory]
    [InlineData(500, 600)]
    [InlineData(0,   500)]
    [InlineData(500, 500)]
    public void Spans_of_one_instant_in_two_pages_are_each_counted_once(long fromMs, long toMs)
    {
        var spans = Spans(8_000, startMs: static i => (i + 4) / 8);
        var e     = Engine("ties", 4_000, spans);
        Assert.Equal(Files(e)[0].Pages[0].Starts.To, Files(e)[0].Pages[1].Starts.From);
        AssertCounts(e, spans, fromMs, toMs);
    }

    /// <summary>The file has the names of all its services: one without a span in the window is not in the answer, and its spelling names no other.</summary>
    [Fact]
    public void A_service_with_no_span_in_the_window_is_not_in_the_answer()
    {
        var spans = Spans(12_000, service: static i => i < 500 ? "early" : i < 1_500 ? "BILLING" : "billing");
        var read  = AssertCounts(Engine("absent", 4_000, spans), spans, 2_000, 9_000);
        Assert.Equal("billing", Assert.Single(read.Services).ServiceName);
    }

    [Theory]
    [InlineData("billing", "Billing")]
    [InlineData("Billing", "billing")]
    public void The_name_is_the_least_spelling_whatever_is_read_first(string earlier, string later)
    {
        var a = Spans(3_000, seed: 1, service: _ => earlier);
        var b = Spans(3_000, firstMs: 10_000, seed: 2, service: _ => later);
        var e = Engine("spelling", 1_000, a, b);
        Assert.Equal("Billing", Assert.Single(AssertCounts(e, a.Concat(b), 1_000, 11_000).Services).ServiceName);

        var unflushed = Spans(1, firstMs: 5_000, seed: 3, service: static _ => "BILLING");
        Assert.True(e.WriteSpan(unflushed[0]));
        Assert.Equal("BILLING", Assert.Single(AssertCounts(e, a.Concat(b).Concat(unflushed), 1_000, 11_000).Services).ServiceName);
    }

    [Fact]
    public void Unflushed_and_flushed_spans_are_counted_together_by_their_starts()
    {
        var flushed   = Spans(9_000);
        var unflushed = Spans(4_000, firstMs: 8_000, seed: 3);
        var e         = Engine("hot", 4_000, flushed);
        foreach (var span in unflushed) Assert.True(e.WriteSpan(span));

        AssertCounts(e, flushed.Concat(unflushed), 2_500, 10_500);
        AssertCounts(e, unflushed, 9_500, 11_500);                       // past the file: the unflushed alone
    }

    // ── The ends of what a number holds ─────────────────────────────────────────

    /// <summary>
    /// Four spans of about 2⁶² ns come to more than a <c>long</c> holds. The sum is right of a file inside the window,
    /// of the pages inside, of one an edge cuts and of what is not flushed.
    /// </summary>
    [Fact]
    public void A_sum_of_durations_past_a_long_is_kept()
    {
        const long Huge = long.MaxValue / 2 - 10_000;
        var a = Spans(9_000,                  seed: 1, service: static _ => "batch", duration: static i => Huge - i);
        var b = Spans(1_000, firstMs: 20_000, seed: 2, service: static _ => "batch", duration: static i => Huge - i);
        var c = Spans(3,     firstMs: 25_000, seed: 3, service: static _ => "batch", duration: static _ => Huge);
        var e = Engine("sums", 4_000, a, b);
        foreach (var span in c) Assert.True(e.WriteSpan(span));
        Assert.True(AssertCounts(e, a.Concat(b).Concat(c), 1_000, 30_000).Services[0].DurationSumNanos > long.MaxValue);
    }

    /// <summary>
    /// A span that starts at 0 and ends at the end of time lasts <c>long.MaxValue</c>, and is taken in as it is. Where
    /// all of a service's do, that is its shortest too, and where they do not, it is not.
    /// </summary>
    [Fact]
    public void The_longest_duration_there_is_is_a_duration_like_any_other()
    {
        var longest = Spans(3_000, seed: 1, duration: static i => i % Spellings.Length == 1 ? long.MaxValue : Durations[i % Durations.Length]);
        var others  = Spans(3_000, firstMs: 10_000, seed: 2);
        var e       = Engine("longest", 1_000, longest, others);
        foreach (var (from, to) in new[] { (-1_000L, 4_000L), (500, 2_500), (-1_000, 20_000), (500, 12_000) })
        {
            var ledger = AssertCounts(e, longest.Concat(others), from, to).Services.Single(static s => s.ServiceName == "ledger");
            Assert.Equal(to < 10_000 ? long.MaxValue : 1_000, ledger.MinDurationNanos);
        }
    }

    /// <summary>
    /// An edge in milliseconds is past what a <c>long</c> of nanoseconds holds before 1677 and after 2262: it is held at
    /// the end, where it once came out on the other side of 1970 and the answer was another window's.
    /// </summary>
    [Fact]
    public void A_window_past_the_ends_of_time_is_held_at_them()
    {
        var spans = Spans(3_000);
        var e     = Engine("ends", 1_000, spans);
        DateTimeOffset early = new(1600, 1, 1, 0, 0, 0, TimeSpan.Zero), late = new(2300, 1, 1, 0, 0, 0, TimeSpan.Zero);

        foreach (var (from, nano) in new[] { (Base.AddSeconds(-1), BaseNano - 1_000 * Ms), (early, long.MinValue) })
        {
            var read = e.GetWindowStatsAsync(from, late).Result;
            Assert.Equal(Counted(spans, long.MinValue, long.MaxValue), Lines(read));
            Assert.Equal((true, nano, long.MaxValue), (read.Exact, read.CoveredFromNano, read.CoveredToNano));
        }

        var past = e.GetWindowStatsAsync(late, late.AddYears(1)).Result;
        Assert.Empty(past.Services);
        Assert.Equal((true, long.MaxValue), (past.Exact, past.CoveredFromNano));

        e.Dispose();
        var refused = e.GetWindowStatsAsync(early, late).Result;
        Assert.Equal((true, long.MinValue, long.MaxValue), (refused.Unreadable, refused.CoveredFromNano, refused.CoveredToNano));
    }

    // ── While the files change ────────────────────────────────────────────────

    /// <summary>
    /// A read has the files it began with, to its end: a merge that puts another in their place, and retention that
    /// deletes them all, are nothing to it. It is not begun anew.
    /// </summary>
    [Theory]
    [InlineData(-1_000, 11_000)]
    [InlineData(2_500,  7_500)]
    public void A_read_has_the_files_it_began_with(long fromMs, long toMs)
    {
        var a = Spans(5_000, seed: 1);
        var b = Spans(5_000, firstMs: 5_000, seed: 2);
        var e = Engine("handover", 1_000, a, b);
        int reads = 0;
        e._aggregatePassForTest = name =>
        {
            Assert.Equal((nameof(TraceStorageEngine.GetWindowStatsAsync), 1), (name, ++reads));
            Assert.Equal(1, e.CompactSmallSegments());
            Assert.Equal(1, e.PruneAsync(TimeSpan.FromMilliseconds(1)).Result);
            Assert.Empty(Files(e));
        };
        AssertCounts(e, a.Concat(b), fromMs, toMs);

        e._aggregatePassForTest = null;
        AssertCounts(e, [], fromMs, toMs);
    }

    // ── What it costs ─────────────────────────────────────────────────────────

    /// <summary>Both edges in a page: two pages are read, into buffers that are used again, and no span is made of them.</summary>
    [Fact]
    public void A_window_cut_twice_allocates_by_the_service_and_not_by_the_span()
    {
        const long Bound = 16 * 1024;
        var spans = Spans(12_000);
        var e     = Engine("cost", 4_000, spans);
        AssertCounts(e, spans, 1_000, 9_000);

        TraceStatsRead? read = null;
        long allocated = AllocationWindows.Measure(below: Bound, _ => read = e.GetWindowStatsAsync(Base.AddMilliseconds(1_000), Base.AddMilliseconds(9_000)).GetAwaiter().GetResult()).Fewest;
        log.WriteLine($"{read!.Services.Count} services of {read.Services.Sum(static s => s.SpanCount)} spans: {allocated:N0} B");
        Assert.True(allocated < Bound, $"the read allocated {allocated:N0} B");
    }

    // ── Others that answer, and the wire ──────────────────────────────────────────

    private sealed class WholeSegmentsOnly(IReadOnlyList<ServiceSegmentStats> whole) : ITraceStatsProvider
    {
        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult(whole);
    }

    /// <summary>
    /// A provider that has totals and no word on where they come from: every span counted may lie outside, the window
    /// covered has no end, and there are no sums.
    /// </summary>
    [Fact]
    public void A_provider_with_only_totals_says_so()
    {
        ITraceStatsProvider provider = new WholeSegmentsOnly(
        [
            new ServiceSegmentStats { ServiceName = "billing", SpanCount = 7, ErrorCount = 1, Buckets = new uint[HistogramBuckets.Count] },
            new ServiceSegmentStats { ServiceName = "ledger",  SpanCount = 5, Buckets = new uint[HistogramBuckets.Count] },
        ]);

        var read = provider.GetWindowStatsAsync(Base, Base.AddMinutes(5)).Result;
        Assert.Equal((false, false, 12L), (read.Exact, read.Unreadable, read.OutsideAtMost));
        Assert.Equal([7u, 5u], read.Services.Select(static s => s.OutsideAtMost));
        Assert.All(read.Services, static s => Assert.Null(s.DurationSumNanos));
        Assert.Equal((long.MinValue, long.MaxValue), (read.CoveredFromNano, read.CoveredToNano));

        var wire = SpanReadDto.From(read);
        Assert.Equal((false, 12L, null, null), (wire.Exact, wire.OutsideAtMost, wire.CoveredFromMs, wire.CoveredToMs));
    }

    /// <summary>The older way to ask is the same answer without what it says of its reach.</summary>
    [Fact]
    public void The_older_way_to_ask_has_the_same_services()
    {
        var spans = Spans(3_000);
        var e     = Engine("older", 1_000, spans);
        var older = e.GetAggregateStatsAsync(Base.AddMilliseconds(500), Base.AddMilliseconds(2_500)).Result;
        Assert.Equal(Lines(AssertCounts(e, spans, 500, 2_500)), Lines(new TraceStatsRead(older, 0, 0, 0, false)));
    }

    /// <summary>Nanoseconds to milliseconds, the start down and the end up: a client is never told less than was counted.</summary>
    [Theory]
    [InlineData(0L,          2_000_000L,  0L,  2L)]
    [InlineData(1_500_000L,  1_000_001L,  1L,  2L)]
    [InlineData(-1_500_000L, -1_000_000L, -2L, -1L)]
    [InlineData(-1L,         -1L,         -1L, 0L)]
    public void The_window_said_on_the_wire_never_shrinks(long fromNano, long toNano, long fromMs, long toMs)
    {
        var wire = SpanReadDto.From(new TraceStatsRead([], fromNano, toNano, OutsideAtMost: 0, Unreadable: false));
        Assert.Equal((true, fromMs, toMs), (wire.Exact, wire.CoveredFromMs, wire.CoveredToMs));
    }
}
