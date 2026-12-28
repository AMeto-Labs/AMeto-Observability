using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// A TRACE READ WHOLE, OR SAID NOT TO BE (Д5), on the wire: the header of the three answers that are of traces read by
/// id — the detail, the flame graph, the comparison — and the TraceQL list, one row a trace however many pages its
/// spans lie on, with the word on the row that is not of the whole trace.
///
/// <para>Its own host: these flush the tier, hold and damage its files. In the year 2100, so that the retention pass
/// the host starts after a minute deletes none of them.</para>
/// </summary>
public sealed class TraceReadWholeEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private const long Ms     = 1_000_000L;
    private const long Anchor = 4_102_444_800_000_000_000L;
    private const string Header = TraceQueryEndpointMapper.TraceIncompleteHeader;

    private readonly HttpClient         _client;
    private readonly TraceStorageEngine _traces;

    public TraceReadWholeEndpointTests(AmetoWebAppFactory factory)
    {
        _client = factory.CreateClient();
        _traces = factory.Services.GetRequiredService<TraceStorageEngine>();
        // A store still loading says of every trace that it may hold more.
        _traces.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    /// <summary>Windows a day apart, so that no test's spans are in another's — nor in a file merged with another's.</summary>
    private static long BaseOf(int slot) => Anchor + slot * 86_400_000L * Ms;

    private static TraceId Id(int slot, int i) => new(0xD5_0000_0000UL + (ulong)slot * 0x1_0000_0001UL + (ulong)i * 0x9E37_79B9UL, (ulong)i + 1);

    private void Write(TraceId trace, ulong span, long start, string service, ulong parent = 0, bool error = false, string name = "GET /orders") =>
        _traces.WriteSpan(new SpanIngestItem
        {
            TraceId = trace, SpanId = new SpanId(span), ParentSpanId = parent == 0 ? default : new SpanId(parent),
            StartTimeUnixNano = start, DurationNanos = 2 * Ms, Name = name, ServiceName = service,
            Kind = SpanKind.Server, Status = error ? SpanStatusCode.Error : SpanStatusCode.Ok,
        });

    /// <summary>Flushes what was written, and gives the file it went to.</summary>
    private string Flush()
    {
        var before = _traces.ColdSegmentsForTest.Select(s => s.FilePath).ToHashSet();
        _traces.FlushHotTier();
        _traces.WaitForFlushForTest();
        return _traces.ColdSegmentsForTest.Single(s => !before.Contains(s.FilePath)).FilePath;
    }

    private static FileStream Hold(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.None);

    private static string Window(long fromNano, long toNano) =>
        $"from={Uri.EscapeDataString(At(fromNano))}&to={Uri.EscapeDataString(At(toNano))}";

    private static string At(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).ToString("O");

    private static string Ql(string q) => $"ql={Uri.EscapeDataString(q)}";

    private async Task<(HttpStatusCode Status, string? Said, JsonElement Body)> Get(string url)
    {
        using var response = await _client.GetAsync(url);
        string body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode,
                response.Headers.TryGetValues(Header, out var said) ? Assert.Single(said) : null,
                body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body));
    }

    // ── The traces read by id ───────────────────────────────────────────────────

    /// <summary>
    /// Trace A in two files, B in the first alone. The second held, then let go of, then cut in half: the three answers
    /// say it of A, in the header, with the body of what was read; of B none says a word.
    /// </summary>
    [Fact]
    public async Task What_a_trace_lacks_is_in_the_header_of_every_answer_made_of_it()
    {
        long at = BaseOf(1);
        var (a, b, c) = (Id(1, 1), Id(1, 2), Id(1, 3));
        Write(a, 1, at, "whole-id");
        Write(b, 11, at + Ms, "whole-id");
        Flush();
        Write(a, 2, at + 1_000 * Ms, "whole-id", parent: 1);
        Write(c, 21, at + 1_001 * Ms, "whole-id");
        string second = Flush();

        await Says(null, 2);
        using (Hold(second))
        {
            await Says("retry", 1);
            // Of a trace that is all in that file nothing was read: "not found" is not all there is to say.
            var graph = await Get($"/api/traces/{c}/flamegraph");
            Assert.Equal((HttpStatusCode.NotFound, "retry"), (graph.Status, graph.Said));
            var detail = await Get($"/api/traces/{c}");
            Assert.Equal((HttpStatusCode.OK, "retry", 0), (detail.Status, detail.Said, detail.Body.GetArrayLength()));
        }
        await Says(null, 2);
        using (var fs = new FileStream(second, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length / 2);
        await Says("unreadable", 1);

        var gone = await Get($"/api/traces/{Id(1, 99)}/flamegraph");   // of no file: the index clears them all
        Assert.Equal((HttpStatusCode.NotFound, null), (gone.Status, gone.Said));

        async Task Says(string? word, int spans)
        {
            var detail = await Get($"/api/traces/{a}");
            Assert.Equal((HttpStatusCode.OK, word, spans), (detail.Status, detail.Said, detail.Body.GetArrayLength()));
            Assert.Null((await Get($"/api/traces/{b}")).Said);

            var graph = await Get($"/api/traces/{a}/flamegraph");
            Assert.Equal((HttpStatusCode.OK, word), (graph.Status, graph.Said));
            Assert.Null((await Get($"/api/traces/{b}/flamegraph")).Said);

            Assert.Equal(word is null ? null : $"a={word}",            (await Get($"/api/traces/compare?a={a}&b={b}")).Said);
            Assert.Equal(word is null ? null : $"b={word}",            (await Get($"/api/traces/compare?a={b}&b={a}")).Said);
            Assert.Equal(word is null ? null : $"a={word}, b={word}",  (await Get($"/api/traces/compare?a={a}&b={c}")).Said);
        }
    }

    // ── The TraceQL list ────────────────────────────────────────────────────────

    /// <summary>
    /// A trace with a span on each of six pages, its error the oldest: one row, of all six and the error — where each page
    /// used to make a row of what it met, and the client kept the first.
    /// </summary>
    [Fact]
    public async Task The_stream_gives_a_long_trace_one_row_of_all_its_spans()
    {
        const string Service = "whole-long";
        const int    Count   = 3_000;
        long at   = BaseOf(2);
        var  path = Id(2, 0);
        Write(path, 1, at, Service, error: true, name: "job");
        for (int i = 1; i < Count; i++)
        {
            Write(Id(2, i), (ulong)(i + 10), at + i * Ms, Service);
            if (i % 500 == 0) Write(path, (ulong)(i + 100_000), at + i * Ms + 1, Service, parent: 1);
        }

        var got = await TestHelpers.CaptureSseAsync(_client,
            $"/api/traces/query/stream?{Ql($"{{ service = \"{Service}\" }}")}&max=2000000&{Window(at, at + Count * Ms)}");

        Assert.Equal("done", got.Terminal);
        Assert.Equal(Count, got.Rows.Count);
        var row = Assert.Single(got.Rows, r => r.GetProperty("traceId").GetString() == path.ToString());
        Assert.Equal((6, "Error", "job"), (row.GetProperty("spanCount").GetInt32(), row.GetProperty("status").GetString(), row.GetProperty("name").GetString()));
        Assert.Equal(row, got.Rows[^1]);
        Assert.All(got.Rows, r => Assert.False(r.TryGetProperty("partial", out _), "a whole row carries no word"));
        Assert.All(got.Rows, r => Assert.False(r.TryGetProperty("placeNano", out _), "the list's own bookkeeping is on the wire"));
    }

    /// <summary>A row of a trace whose earlier file does not open says so; the stream says what it says of the window.</summary>
    [Fact]
    public async Task A_row_that_is_not_of_the_whole_trace_says_why()
    {
        const string Service = "whole-partial";
        long at   = BaseOf(3);
        var  path = Id(3, 0);
        Write(path, 1, at, Service);
        string first = Flush();
        Write(path, 2, at + 10_000 * Ms, Service, parent: 1);
        Write(Id(3, 1), 3, at + 10_001 * Ms, Service);
        Flush();

        using var held = Hold(first);
        var got = await TestHelpers.CaptureSseAsync(_client,
            $"/api/traces/query/stream?{Ql($"{{ service = \"{Service}\" }}")}&max=100&{Window(at, at + 20_000 * Ms)}");

        Assert.Equal("query-error", got.Terminal);
        Assert.Equal(2, got.Rows.Count);
        Assert.False(got.Rows[0].TryGetProperty("partial", out _));
        Assert.Equal((path.ToString(), "retry"), (got.Rows[1].GetProperty("traceId").GetString(), got.Rows[1].GetProperty("partial").GetString()));
    }

    /// <summary>
    /// More spans in one nanosecond than a scan keeps: the list stops at it and says it is cut. (Two hundred and fifty —
    /// more than a page's traces — are no longer enough: see <c>TraceStreamEndpointTests</c>.)
    /// </summary>
    [Fact]
    public async Task An_instant_of_more_spans_than_a_scan_keeps_ends_the_stream_as_truncated()
    {
        const string Service = "whole-instant";
        const int    Count   = 5_000;
        long at = BaseOf(4);
        for (int i = 0; i < 10; i++)    Write(Id(4, i), (ulong)(i + 1), at + i * Ms, Service);
        for (int i = 10; i < Count; i++) Write(Id(4, i), (ulong)(i + 1), at + 100 * Ms, Service);

        var got = await TestHelpers.CaptureSseAsync(_client,
            $"/api/traces/query/stream?{Ql($"{{ service = \"{Service}\" }}")}&max=2000000&{Window(at, at + 1_000 * Ms)}");

        Assert.Equal("query-error", got.Terminal);
        Assert.Equal(1, got.TerminalCount);
        Assert.Contains("truncated", got.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.InRange(got.Rows.Count, 200, Count - 10);
        Assert.Equal(got.Rows.Count, got.Rows.Select(r => r.GetProperty("traceId").GetString()).Distinct().Count());
        Assert.All(got.Rows, r => Assert.Equal(at + 100 * Ms, r.GetProperty("startTimeUnixNano").GetInt64()));
    }

    /// <summary>
    /// The deadline comes while the second page is read. The first gave no row — each of its traces began below it — and
    /// the two hundred it read whole are on the wire all the same.
    /// </summary>
    [Fact]
    public async Task The_deadline_does_not_throw_away_the_rows_that_waited()
    {
        const string Service = "whole-deadline";
        long at = BaseOf(5);
        WriteThreeByThree(5, at, Service);

        var restore = TraceQueryEndpointMapper.StreamDeadline;
        TraceQueryEndpointMapper.StreamDeadline = TimeSpan.FromSeconds(3);
        int snapshots = 0;   // the first page's scan, its read by id, the second page's scan
        // Until the deadline has cut the reading, not for a time past it: its timer can fire late on a busy runner,
        // and then the second page was read whole and its two hundred rows were on the wire as well.
        _traces._searchSnapshotTakenForTest = ct => { if (Interlocked.Increment(ref snapshots) == 3) ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)); };
        try
        {
            var got = await TestHelpers.CaptureSseAsync(_client,
                $"/api/traces/query/stream?{Ql($"{{ service = \"{Service}\" }}")}&max=2000000&{Window(at, at + 10_000 * Ms)}");

            Assert.Equal("query-error", got.Terminal);
            Assert.Contains("partial", got.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(200, got.Rows.Count);
            Assert.All(got.Rows, r => Assert.Equal(3, r.GetProperty("spanCount").GetInt32()));
        }
        finally
        {
            _traces._searchSnapshotTakenForTest = null;
            TraceQueryEndpointMapper.StreamDeadline = restore;
        }
    }

    // Three thousand traces of three spans, a span every millisecond: each trace runs for six seconds, over many pages.
    private void WriteThreeByThree(int slot, long at, string service)
    {
        for (int i = 0; i < 9_000; i++)
            Write(Id(slot, i % 3_000), (ulong)(i + 1), at + i * Ms, service, parent: i < 3_000 ? 0UL : (ulong)(i % 3_000 + 1));
    }

    /// <summary>The POST gives as many rows as were asked for, each of a whole trace, in the list's order — over traces longer than a page too.</summary>
    [Theory]
    [InlineData(6, 1)]
    [InlineData(7, 50)]
    [InlineData(8, 1_000)]
    public async Task The_post_fills_its_list_with_whole_traces(int slot, int limit)
    {
        string service = $"whole-post-{slot}";
        long at = BaseOf(slot);
        WriteThreeByThree(slot, at, service);

        using var response = await _client.PostAsJsonAsync("/api/traces/query", new
        {
            query = $"{{ service = \"{service}\" }}", from = At(at), to = At(at + 10_000 * Ms), limit,
        });
        response.EnsureSuccessStatusCode();
        var rows = await response.Content.ReadFromJsonAsync<List<JsonElement>>();

        // The newest traces by their first span: the last of the three thousand, one by one down.
        Assert.Equal(Enumerable.Range(0, limit).Select(k => Id(slot, 2_999 - k).ToString()), rows!.Select(r => r.GetProperty("traceId").GetString()));
        Assert.All(rows!, r => Assert.Equal(3, r.GetProperty("spanCount").GetInt32()));
    }
}
