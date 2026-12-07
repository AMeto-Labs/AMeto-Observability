using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// traces_search against the engine as it is asked, page by page: the service each page asks it
/// to read — never one the profile does not see — and what the pager makes of the pages the engine
/// cuts short: a page of spans that do not match, an instant holding more spans or more traces than
/// a page — up to the largest page and past it, and the traces under it —, a millisecond above a
/// cursor full of traces already sent, a stored file that holds the floor, a span written between
/// two pages, a trace whose matching spans lie far apart, one whose spans straddle two pages of the
/// call after the one that sent it, one a span written as it is read moves onto the next row's
/// instant, one a span written between two pages of a call moves down, and one its read places
/// above the row sent before it. Each test reads a window of its own, a few minutes from the
/// others. The calls the time budget cuts are <see cref="McpTraceScanBudgetTests"/>'.
/// </summary>
public sealed class McpTraceScanTests(McpTraceScanTests.Host host) : IClassFixture<McpTraceScanTests.Host>
{
    /// <summary>
    /// The server with the engine below, and the time budget a server has by default: the scans
    /// here are read through, however busy the machine, and a call that runs out of time is a
    /// defect. The tests of a call the budget cuts have a host of their own (<see cref="ShortBudgetHost"/>).
    /// </summary>
    public class Host : AmetoWebAppFactory
    {
        public RecordingTraces Engine { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Registered last: the ITraceProvider the trace tools and the preview are given.
            builder.ConfigureTestServices(services =>
                services.AddSingleton<ITraceProvider>(sp => Engine.Over(sp.GetRequiredService<TraceStorageEngine>())));
        }
    }

    /// <summary>A call has 3 s: for the tests of a call the budget cuts (<see cref="McpTraceScanBudgetTests"/>).</summary>
    public sealed class ShortBudgetHost : Host
    {
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3) };
    }

    /// <summary>
    /// The engine, with a record of every search asked of it — the service the engine reads
    /// through its index, as it takes it from the predicate, and the window of the page — and, for
    /// one service, a wait before each page, a span written before one of them, a stored file each
    /// page meets and cannot read, or a part of the store lost; for one trace, a wait in the middle
    /// of reading it whole, a span written as it is read, or a span its read leaves out.
    /// </summary>
    public sealed class RecordingTraces : ITraceProvider
    {
        /// <summary>A page asked of the engine: the service it reads through, its window, and how many spans it may read.</summary>
        public sealed record Asked(string? Service, DateTimeOffset? From, DateTimeOffset? To, int Limit);

        private readonly ConcurrentQueue<Asked> _asked = new();
        private readonly ConcurrentDictionary<string, TimeSpan> _waits = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (int Page, Action<DateTimeOffset> Write)> _before = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (long Nano, bool Permanent)> _faults = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _lost = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<TraceId, TimeSpan> _slowReads = new();
        private readonly ConcurrentDictionary<TraceId, Action> _onRead = new();
        private readonly ConcurrentDictionary<TraceId, long> _leftOut = new();
        private ITraceProvider _inner = null!;
        private int _reads;

        /// <summary>How many reads of a trace by id were asked so far, of every trace.</summary>
        public int Reads => Volatile.Read(ref _reads);

        internal RecordingTraces Over(ITraceProvider inner)
        {
            _inner = inner;
            return this;
        }

        /// <summary>The searches asked through <paramref name="service"/>'s index, in order; case aside, as the engine compares.</summary>
        public IReadOnlyList<Asked> AskedFor(string service) =>
            [.. _asked.Where(a => string.Equals(a.Service, service, StringComparison.OrdinalIgnoreCase))];

        /// <summary>Each page asked through <paramref name="service"/>'s index waits <paramref name="wait"/> first.</summary>
        public void Slow(string service, TimeSpan wait) => _waits[service] = wait;

        /// <summary>
        /// Runs <paramref name="write"/> before page <paramref name="page"/> (from 0) asked through
        /// <paramref name="service"/>'s index, with the top of the window that page is asked for.
        /// </summary>
        public void Before(string service, int page, Action<DateTimeOffset> write) => _before[service] = (page, write);

        /// <summary>
        /// Each read of <paramref name="trace"/> by id waits <paramref name="wait"/> after its first
        /// span, so that a budget can run out with a part of the trace read; zero undoes it.
        /// </summary>
        public void SlowRead(TraceId trace, TimeSpan wait) => _slowReads[trace] = wait;

        /// <summary>Runs <paramref name="write"/> once, as <paramref name="trace"/> is next read by id, before the read.</summary>
        public void OnRead(TraceId trace, Action write) => _onRead[trace] = write;

        /// <summary>
        /// Each read of <paramref name="trace"/> by id leaves out its span that starts at
        /// <paramref name="startNano"/>, as a read leaves out the spans of a stored file it cannot
        /// open; a page's scan still meets it.
        /// </summary>
        public void LeaveOut(TraceId trace, long startNano) => _leftOut[trace] = startNano;

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index meets, at <paramref name="nano"/>,
        /// a stored file it cannot read: a floor at the top of the file — the top of the page, when
        /// the page is asked lower — and, when <paramref name="permanent"/>, the page said to be
        /// unreadable, as the engine reports a corrupt segment it keeps meeting; else the floor alone,
        /// as it reports a file a merge is handing over, or a mount that blinked.
        /// </summary>
        public void Fault(string service, long nano, bool permanent = true) => _faults[service] = (nano, permanent);

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index — or only page <paramref name="page"/>
        /// (from 0) — is said to be unreadable, with no floor of its own, as the engine says of a window
        /// over a stored file it lost, and of every window while a file it could not load at start is
        /// missing: its pages stop where they would.
        /// </summary>
        public void LoseRegion(string service, int page = -1) => _lost[service] = page;

        public QueryAvailability Availability => _inner.Availability;

        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            if (_onRead.TryRemove(traceId, out var write)) write();
            _slowReads.TryGetValue(traceId, out var wait);
            bool leaves = _leftOut.TryGetValue(traceId, out long leftOut);
            bool first = true;
            await foreach (var span in _inner.GetTraceAsync(traceId, ct))
            {
                if (leaves && span.StartTimeUnixNano == leftOut) continue;
                yield return span;
                if (first && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                first = false;
            }
        }

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, SpanScanFloor? scanFloor = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            int page = serviceName is null ? -1 : AskedFor(serviceName).Count;
            if (serviceName is not null && _before.TryGetValue(serviceName, out var before) && before.Page == page && to is { } top)
                before.Write(top);
            _asked.Enqueue(new Asked(serviceName, from, to, limit));
            if (serviceName is not null && _waits.TryGetValue(serviceName, out var wait)) await Task.Delay(wait, ct);

            await foreach (var span in _inner.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, limit, attrHints, scanFloor, ct))
                yield return span;

            if (serviceName is not null && _faults.TryGetValue(serviceName, out var fault) && to is { } ceiling)
            {
                long at = Math.Min(fault.Nano, ceiling.ToUnixTimeMilliseconds() * Ms);
                if (fault.Permanent) scanFloor?.StoppedAboveUnreadable(at);
                else                 scanFloor?.StoppedAbove(at);
            }
            if (serviceName is not null && _lost.TryGetValue(serviceName, out int lost) && (lost < 0 || lost == page))
                scanFloor?.MetUnreadableRegion();
        }
    }

    internal const long Ms = McpTraceTesting.Ms;

    internal static McpTraceTesting.Span One(string service, string name, long start) =>
        new(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, name, start);

    /// <summary><paramref name="count"/> one-span traces that match nothing, <paramref name="step"/> apart from <paramref name="first"/> up.</summary>
    internal static McpTraceTesting.Span[] Noise(string service, long first, int count, long step = Ms) =>
        [.. Enumerable.Range(0, count).Select(i => One(service, "noise", first + i * step))];

    internal static string Iso(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).ToString("O");

    /// <summary>The two minutes around <paramref name="t0"/>, and the arguments given.</summary>
    internal static (string Key, object? Value)[] Around(long t0, params (string Key, object? Value)[] args) =>
        [("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 60_000 * Ms)), .. args];

    internal static List<string> Refs(string answer) =>
        [.. Regex.Matches(answer, "^([0-9a-f]{32}) ", RegexOptions.Multiline).Select(static m => m.Groups[1].Value)];

    /// <summary>The lines of the rows: a ref, then the row's cells.</summary>
    internal static IEnumerable<string> Rows(string answer) =>
        answer.Split('\n').Where(static l => Regex.IsMatch(l, "^[0-9a-f]{32} "));

    /// <summary>
    /// Calls traces_search with <paramref name="args"/> and then with each cursor it hands on,
    /// until an answer has none, at most <paramref name="calls"/> times; every answer is checked
    /// by <paramref name="each"/>. The answers in order.
    /// </summary>
    internal static async Task<List<string>> ReadOutAsync(
        McpClient client, (string Key, object? Value)[] args, Action<string> each, int calls = 6)
    {
        var answers = new List<string>();
        string? cursor = null;
        for (int call = 0; call < calls; call++)
        {
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null ? args : [.. args, ("cursor", cursor)]);
            Assert.False(error, page);
            each(page);
            answers.Add(page);
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (!more.Success) return answers;
            cursor = more.Groups[1].Value;
        }
        Assert.Fail($"still a cursor after {calls} calls");
        return answers;
    }

    // ── The service a page is read through ────────────────────────────────────

    [Fact]
    public async Task AFilterOnAServiceTheProfileDoesNotSee_SelectsNothing_AndTheEngineIsNeverAskedToReadIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string a = McpTesting.NewService(), b = McpTesting.NewService(), c = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(20));
        // A's one trace, under more of B's spans than a page holds: read through B's index, B's
        // spans would fill the page, decide how long the search took, and where its cursor stopped.
        McpTraceTesting.Write(host, One(a, "a-only", t0));
        McpTraceTesting.Write(host, Noise(b, t0 + Ms, 600));

        var (oneId, oneKey) = await McpTraceTesting.ProfileAsync(admin, "one service", [a]);
        var (twoId, twoKey) = await McpTraceTesting.ProfileAsync(admin, "two services", [a, c]);
        foreach (string key in (string[])[oneKey, twoKey])
        {
            await using var client = await McpTesting.ConnectAsync(host, key);
            // The same words as a filter that was read and matched nothing.
            var (none, noneError) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"no-such-span\" }")));
            Assert.False(noneError, none);
            Assert.EndsWith("\nNo traces match in this window.\n", none);

            foreach (string filter in (string[])
                     [
                         $"{{ service = \"{b}\" }}",
                         $"{{ service = \"{b.ToUpperInvariant()}\" }}",
                         $"{{ status = error && service = \"{b}\" }}",
                         "{ service = \"no-such-service\" }",
                     ])
            {
                var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", filter)));
                Assert.False(error, answer);
                Assert.Equal(none, answer);
            }
        }
        Assert.Empty(host.Engine.AskedFor(b));

        // The preview as a profile answers the same way: nothing, and nothing cut short.
        async Task<JsonElement> Preview(object body)
        {
            using var response = await admin.PostAsJsonAsync("/api/mcp/preview", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        foreach (string profile in (string[])[oneId, twoId])
        {
            var preview = await Preview(new { signal = "traces", query = $"service = \"{b}\"", profileId = profile });
            Assert.False(preview.GetProperty("found").GetBoolean(), preview.ToString());
            Assert.False(preview.GetProperty("partial").GetBoolean(), preview.ToString());
        }
        Assert.Empty(host.Engine.AskedFor(b));

        // The record is of the engine as it is asked: the admin's own preview sees every service,
        // and is read through B's index.
        var own = await Preview(new { signal = "traces", query = $"service = \"{b}\"" });
        Assert.True(own.GetProperty("found").GetBoolean(), own.ToString());
        Assert.NotEmpty(host.Engine.AskedFor(b));
    }

    // ── Pages the engine cuts short ───────────────────────────────────────────

    [Fact]
    public async Task MatchesUnderAPageOfOtherSpans_AreFoundByPagingDown_AndAPageWithoutRowsMovesByItsFloor()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(30));
        // Three matches, under 600 spans that do not match: a page of the default limit reads 500
        // spans, so the first holds none of them.
        McpTraceTesting.Span[] needles = [.. Enumerable.Range(0, 3).Select(i => One(service, "needle", t0 + i * Ms))];
        McpTraceTesting.Write(host, needles);
        McpTraceTesting.Write(host, Noise(service, t0 + 10 * Ms, 600));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "paged", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.StartsWith("3 traces · ", answer);
        Assert.Equal(needles.Select(static n => n.Trace.ToString()).Reverse(), Refs(answer));
        Assert.EndsWith("\nend of results\n", answer);
        Assert.DoesNotContain("note:", answer);

        // One call, two pages at least: the second asked from the first one's floor — under the
        // 400 newest of the others, over every match — not from the top again, nor stopped.
        var pages = host.Engine.AskedFor(service);
        Assert.True(pages.Count >= 2, $"{pages.Count} page(s)");
        long secondTo = pages[1].To!.Value.ToUnixTimeMilliseconds() * Ms;
        Assert.InRange(secondTo, t0 + 3 * Ms, t0 + 210 * Ms);
    }

    [Fact]
    public async Task MoreSpansInOneInstantThanAPageReads_AreReadPast_ByThePageAskedAgainLarger()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(40));
        // 600 spans at one instant, and a match 10 ms under it: a page of the default limit reads
        // the 500 newest — all at that instant — and its scan stops there, so the next page, asked
        // from there, would read the same 500. It is asked again four times larger, and reads the
        // instant whole and the match under it.
        var below = One(service, "needle", t0 - 10 * Ms);
        McpTraceTesting.Write(host, below);
        McpTraceTesting.Write(host, Noise(service, t0, 600, step: 0));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.Equal([below.Trace.ToString()], Refs(answer));
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        // The window's top, the instant, and the instant again with a page four times larger.
        Assert.Equal([500, 500, 2_000], host.Engine.AskedFor(service).Select(static a => a.Limit));
    }

    [Fact]
    public async Task ASpanWrittenAboveTheCursorBetweenTwoPages_IsSaidToBePassedOver()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(60));
        // 600 spans half a millisecond past each whole one: the first page stops at a span of
        // them — the 500th newest — and the second page is asked up to the millisecond above it.
        // The band between was the first page's, and is not sent again.
        McpTraceTesting.Write(host, Noise(service, t0 + Ms / 2, 600));
        // A match written in that band between the two pages: the second page reads it where no
        // page sends, and no page of this call will.
        McpTraceTesting.Span? late = null;
        host.Engine.Before(service, page: 1, top =>
        {
            late = One(service, "needle", top.ToUnixTimeMilliseconds() * Ms - Ms / 4);
            McpTraceTesting.Write(host, late);
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "written between pages", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.Equal(2, host.Engine.AskedFor(service).Count);
        Assert.NotNull(late);
        Assert.DoesNotContain(late.Trace.ToString(), answer);
        Assert.Contains("note: a part of the window was passed over by the scan; some traces in it may be missing from these results.", answer);
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);
    }

    [Fact]
    public async Task ACallThatGoesOnFromACursor_ReadsTheRowsTheEarlierOneSent_AndPassesNothingOver()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(80));
        // Six traces, three to a millisecond, none on a whole one: the page that goes on from a
        // cursor is asked up to the millisecond above it, and reads again the rows the earlier
        // call sent there. They were sent; nothing is passed over.
        McpTraceTesting.Span[] spans = [.. ((long[])[1, 2, 3, 5, 6, 7]).Select(q => One(service, "quarter", t0 + q * Ms / 4))];
        McpTraceTesting.Write(host, spans);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "two by two", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var shown = new List<string>();
        string? cursor = null;
        for (int call = 0; call < 5; call++)
        {
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null
                ? Around(t0, ("limit", 2))
                : Around(t0, ("limit", 2), ("cursor", cursor)));
            Assert.False(error, page);
            Assert.DoesNotContain("passed over", page);
            shown.AddRange(Refs(page));
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (!more.Success)
            {
                Assert.EndsWith("\nend of results\n", page);
                break;
            }
            cursor = more.Groups[1].Value;
        }
        Assert.Equal(spans.Select(static s => s.Trace.ToString()).Reverse(), shown);
    }

    // ── One trace, one row ────────────────────────────────────────────────────

    [Fact]
    public async Task ATraceWhoseMatchingSpansLieFarApart_ComesOnce_AsOneRowOfThemAll()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(70));
        // A trace with a matching span at each end of 550 spans that do not match — its root at
        // t0, a failed child 600 ms later — under a one-span match: no page of 500 spans holds both
        // of the trace's, and the first page meets the trace by its child alone. Another one-span
        // match lies between the two, under that first page; and one more matching span of the
        // trace lies outside the window, which is not the search's.
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, root, service, "match", t0) { Duration = 700 * Ms },
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 + 600 * Ms)
            {
                Parent = root, Status = SpanStatusCode.Error,
            },
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 - 90_000 * Ms) { Parent = root });
        var top     = One(service, "match", t0 + 700 * Ms);
        var between = One(service, "match", t0 + 30 * Ms);
        McpTraceTesting.Write(host, top, between);
        McpTraceTesting.Write(host, Noise(service, t0 + 10 * Ms, 550));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "far apart", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var tool = Assert.Single(await client.ListToolsAsync(), static t => t.Name == "traces_search");
        Assert.Contains("Each trace is one row", tool.Description);
        Assert.DoesNotContain("come again", tool.Description);

        // A row a call: the match above, the one between, then the trace — once, and whole: its
        // root's start, name and duration, both its spans in the window, its child's error. It
        // stands at its earliest span in the window, at t0, so it comes after the one between.
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1)), static answer =>
        {
            Assert.DoesNotContain("come again", answer);
            Assert.DoesNotContain("note:", answer);
        });
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal([top.Trace.ToString(), between.Trace.ToString(), trace.ToString()], shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        string row = Assert.Single(Rows(answers[^1]));
        Assert.Matches($@"^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0))}\s+700 ms\s+{service}\s+match\s+ERROR\s+2\s+{service}$", row);
    }

    [Fact]
    public async Task ATraceAnEarlierCallSent_WhoseSpansStraddleTwoPagesOfTheNext_IsNotSentAgain_NorSaidToBePassedOver()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(90));
        // Two milliseconds, each with a one-span match a quarter past it and a span of trace T half
        // past it: T's root in the upper one, over U; T's child in the lower one, over V. 600 spans
        // that do not match lie under them, so every page is cut by the spans it reads.
        var u = One(service, "match", t0 + 10 * Ms + Ms / 4);
        var v = One(service, "match", t0 + 5 * Ms + Ms / 4);
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, u, v,
            new McpTraceTesting.Span(trace, root, service, "match", t0 + 10 * Ms + Ms / 2),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 + 5 * Ms + Ms / 2) { Parent = root });
        McpTraceTesting.Write(host, Noise(service, t0 - 595 * Ms, 600));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "straddling", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // Two rows a call. A page that goes on from a cursor is asked up to the millisecond above
        // it, so the second call reads again a band the first one read, and T's spans lie in two
        // such bands: when a row was the spans a page read, the second call's second page met T by
        // its child alone, below the cursor, and said a trace the first call had sent was passed
        // over. T is placed by its earliest span, and no page of any call places it elsewhere.
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 2)),
            static answer => Assert.DoesNotContain("passed over", answer));
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal([u.Trace.ToString(), trace.ToString(), v.Trace.ToString()], shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        string row = Assert.Single(answers.SelectMany(Rows), l => l.StartsWith(trace.ToString(), StringComparison.Ordinal));
        Assert.Matches($@"^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 10 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", row);
    }

    [Fact]
    public async Task MoreTracesAtOneInstantThanACursorOnceNamed_AreReadThrough_EachOnce()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(110));
        // 45 one-span traces that start at one nanosecond, 20 a call: a cursor that named the
        // traces sent at its instant could name 32, and passed over the rest. One that names the
        // last trace sent there — the traces of an instant go out by id — reads through any number.
        McpTraceTesting.Span[] spans = [.. Enumerable.Range(0, 45).Select(_ => One(service, "instant", t0 + Ms / 2))];
        McpTraceTesting.Write(host, spans);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one instant, many traces", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("limit", 20)), static answer => Assert.DoesNotContain("passed over", answer));
        Assert.Equal(3, answers.Count);
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal(spans.Select(static s => s.Trace.ToString()).OrderDescending(StringComparer.Ordinal), shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }

    [Theory]
    [InlineData(50, 1, 180, 2_000)]
    [InlineData(51, 5, 190, 2_000)]
    [InlineData(60, 5, 130, 2_000)]
    [InlineData(230, 5, 140, 8_000)]
    public async Task MoreTracesAtOneInstantThanAPageKeeps_AreReadThrough_EachOnce_HighestIdFirst_AndSoAreTheTracesUnderThem(
        int count, int under, int minutesAgo, int grownTo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // One-span traces that start at one nanosecond, and under them more, a millisecond apart;
        // 20 a call. The first page of a call keeps 50 traces, the highest first: with 50 at the
        // instant and one older — as with 51 at it — it keeps the instant's 50 and puts its floor
        // on the instant, so that page can send none of them, and the next one, asked from there,
        // would be the same. Asked again four times larger — 200 traces, then 800 — the page holds
        // the instant whole, and the search goes on under it.
        McpTraceTesting.Span[] spans = [.. Enumerable.Range(0, count).Select(_ => One(service, "instant", t0 + Ms / 2))];
        McpTraceTesting.Span[] below = [.. Enumerable.Range(1, under).Select(k => One(service, "instant", t0 - k * Ms))];
        McpTraceTesting.Write(host, [.. spans, .. below]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"{count} traces at one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        int total = count + under;
        var answers = await ReadOutAsync(client, Around(t0, ("limit", 20)), static answer => Assert.DoesNotContain("note:", answer),
                                         calls: (total + 19) / 20 + 1);
        Assert.Equal((total + 19) / 20, answers.Count);
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal(
            [.. spans.Select(static s => s.Trace.ToString()).OrderDescending(StringComparer.Ordinal), .. below.Select(static s => s.Trace.ToString())],
            shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        // The page grew as far as the instant needed, and no further: spans read, ten a trace.
        Assert.Equal(grownTo, host.Engine.AskedFor(service).Max(static a => a.Limit));
    }

    [Fact]
    public async Task MoreTracesSentInTheMillisecondAboveACursorThanAPageKeeps_DoNotStopTheSearch()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(150));
        // 60 one-span traces 10 µs apart inside one millisecond, and 25 under it, a millisecond
        // apart; 20 a call. A page that goes on from a cursor is asked up to the millisecond above
        // it, so it reads again the traces the calls before sent there: once the cursor stands
        // under 50 of them — all a first page keeps — that page's floor stands above the cursor,
        // and it can send nothing. Asked again larger, it reads past them.
        McpTraceTesting.Span[] inside = [.. Enumerable.Range(1, 60).Select(k => One(service, "band", t0 + k * 10_000L))];
        McpTraceTesting.Span[] under  = [.. Enumerable.Range(1, 25).Select(k => One(service, "band", t0 - k * Ms))];
        McpTraceTesting.Write(host, [.. inside, .. under]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a millisecond of sent traces", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("limit", 20)), static answer => Assert.DoesNotContain("note:", answer));
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal([.. inside.Reverse().Concat(under).Select(static s => s.Trace.ToString())], shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        Assert.Contains(host.Engine.AskedFor(service), static a => a.Limit > 500);
    }

    [Fact]
    public async Task MoreTracesAtOneInstantThanTheLargestPageKeeps_StopTheSearchThere_AndTheAnswerSaysWhereAndWhy()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(160));
        // 1 001 matching traces at one instant, and a match 10 ms under them. The page grows to 1 000
        // traces and no further — as many as POST /api/traces/query reads — and the executor still
        // cuts the instant, over every band down to a millisecond. None of them is sent: the page
        // does not say which of the instant it left out. Nothing under them is read.
        McpTraceTesting.Span[] crowd = [.. Enumerable.Range(0, 1_001).Select(_ => One(service, "crowd", t0))];
        var below = One(service, "crowd", t0 - 10 * Ms);
        McpTraceTesting.Write(host, [.. crowd, below]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a crowd at one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"crowd\" }")));
        Assert.False(error, answer);
        Assert.StartsWith("0 traces · ", answer);
        Assert.Contains(
            $"\nnote: the search could not move past {McpTraceTesting.Stamp(t0)} UTC: within a millisecond of that instant lie 1 000 matching traces, " +
            "or 10 000 spans the scan reads, matching or not (of the service the search is narrowed to, else of every service), or more " +
            "— more than a page reads —, or a stored file there could not be read just then. " +
            "Narrow the window to end at least a millisecond before it, or call again.\n",
            answer);
        // Nothing says a file is lost.
        Assert.DoesNotContain("in files that could not be read", answer);
        // Not "none in this window": the window was not read below that instant.
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);
        Assert.DoesNotContain("cursor=", answer);
        Assert.Equal(10_000, host.Engine.AskedFor(service).Max(static a => a.Limit));
    }

    [Fact]
    public async Task AStopAtACrowdedMillisecond_AfterAPageSaidToBeUnreadable_IsSaidOfTheCrowd_AndTheUnreadablePartApart()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(280));
        // 1 001 matching traces at one instant, as above; the call's first page — from the window's
        // top — is said to be unreadable, the pages after it are not. The pages that cannot move
        // past the instant read every stored file they meet: the stop is the crowd's, as the words
        // of a page that is not unreadable say it, and the unreadable part is said apart.
        McpTraceTesting.Span[] crowd = [.. Enumerable.Range(0, 1_001).Select(_ => One(service, "crowd", t0))];
        McpTraceTesting.Write(host, crowd);
        host.Engine.LoseRegion(service, page: 0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "unreadable over a crowd", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"crowd\" }")));
        Assert.False(error, answer);
        Assert.Contains("\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n", answer);
        Assert.Contains(
            $"\nnote: the search could not move past {McpTraceTesting.Stamp(t0)} UTC: within a millisecond of that instant lie 1 000 matching traces, " +
            "or 10 000 spans the scan reads, matching or not (of the service the search is narrowed to, else of every service), or more " +
            "— more than a page reads —, or a stored file there could not be read just then. " +
            "Narrow the window to end at least a millisecond before it, or call again.\n",
            answer);
        Assert.DoesNotContain("a stored file there could not be read, or", answer);
        Assert.True(host.Engine.AskedFor(service).Count > 2);
    }

    [Fact]
    public async Task APageThatCannotMovePastTheCursor_ReadsNoTraceById()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(285)) + Ms / 2;
        // 1 001 one-span matches at t0, half a millisecond past a whole one, and three traces of two
        // matching spans each, a tenth and a fifth of a millisecond above them; three rows a call.
        // The first call sends the three. The next is asked up to the millisecond above its cursor:
        // its first page meets the three again and reads them — of two spans each, nothing on the
        // page says they were sent —, and moves down to the crowd. Every page after it cannot move
        // past the crowd, and is asked again larger, then over a narrower band, until the search
        // stops there; each meets the three, and none of them reads a trace.
        var spans = new List<McpTraceTesting.Span>(Enumerable.Range(0, 1_001).Select(_ => One(service, "crowd", t0)));
        var three = Enumerable.Range(0, 3).Select(static _ => McpTraceTesting.NewTraceId()).ToArray();
        foreach (var trace in three)
        {
            var root = McpTraceTesting.NewSpanId();
            spans.Add(new McpTraceTesting.Span(trace, root, service, "crowd", t0 + Ms / 10));
            spans.Add(new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "crowd", t0 + Ms / 5) { Parent = root });
        }
        McpTraceTesting.Write(host, [.. spans]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "pages that cannot move read nothing", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", 3));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        Assert.Equal(three.Select(static t => t.ToString()).OrderDescending(StringComparer.Ordinal), Refs(first));
        string cursor = Regex.Match(first, @"\nmore: call again with cursor=(\S+)\n").Groups[1].Value;
        Assert.NotEmpty(cursor);

        int reads = host.Engine.Reads, pages = host.Engine.AskedFor(service).Count;
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Empty(Refs(next));
        Assert.Contains($"\nnote: the search could not move past {McpTraceTesting.Stamp(t0)} UTC: ", next);
        Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", next);
        int asked = host.Engine.AskedFor(service).Count - pages;
        Assert.True(asked > 5, $"{asked} pages");
        Assert.Equal(3, host.Engine.Reads - reads);
    }

    /// <summary>
    /// A stored file that every page meets and cannot read, at t0: one the engine takes as lost or
    /// corrupt, which says the page is unreadable; or one it could not read just then — a merge
    /// handing it over, a mount that blinked —, which gives the floor alone, as a crowd does.
    /// </summary>
    [Theory]
    [InlineData(true, 170)]
    [InlineData(false, 250)]
    public async Task AStoredFileThatCannotBeReadHoldingThePagesFloor_StopsTheSearch_AndTheAnswerSaysSo(bool permanent, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // A match above the file and one under it: the engine puts each page's floor on the file's
        // top, and no larger or narrower page moves it.
        var top   = One(service, "match", t0 + 5 * Ms);
        var under = One(service, "match", t0 - 10 * Ms);
        McpTraceTesting.Write(host, top, under);
        host.Engine.Fault(service, t0, permanent);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "an unreadable file", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([top.Trace.ToString()], Refs(answer));
        const string unreadable = "\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n";
        const string reasons =
            "within a millisecond of that instant lie 1 000 matching traces, or 10 000 spans the scan reads, matching or not " +
            "(of the service the search is narrowed to, else of every service), or more";
        string stop = $"\nnote: the search could not move past {McpTraceTesting.Stamp(t0)} UTC: ";
        if (permanent)
        {
            Assert.Contains(unreadable, answer);
            Assert.Contains($"{stop}a stored file there could not be read, or {reasons}.\n", answer);
        }
        else
        {
            // Nothing says the file is lost, and the stop does not say a crowd alone: the file is
            // among its reasons, and a later call, which may read it.
            Assert.DoesNotContain(unreadable, answer);
            Assert.Contains(
                $"{stop}{reasons} — more than a page reads —, or a stored file there could not be read just then. " +
                "Narrow the window to end at least a millisecond before it, or call again.\n",
                answer);
        }
        // Not "end of results", though a row was sent: the window under that instant was not read.
        Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", answer);
        Assert.DoesNotContain("cursor=", answer);
        // Asked larger, up to the largest page, and then narrower, down to the millisecond under t0:
        // whether the file or a crowd held its floor, the page does not say. A dozen pages or so.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal(t0 - Ms, asked[^1].From!.Value.ToUnixTimeMilliseconds() * Ms);
        Assert.Equal(10_000, asked[^1].Limit);
        Assert.True(asked.Count <= 20, $"{asked.Count} pages");
    }

    /// <summary>
    /// Matches over a stored file that every page meets and cannot read, at t0: two, which fill a
    /// first call of two, so that the second sends none and meets the stop; or 25, which a first
    /// call of 30 sends all of before it meets the stop, under the smallest answer budget, which
    /// holds 21 of them — so that the answer that says where the search stopped is cut, and the
    /// next one sends the rest and says it again.
    /// </summary>
    [Theory]
    [InlineData(2, 2, false, 230)]
    [InlineData(25, 30, true, 240)]
    public async Task AStopUnderTheRowsOfACall_IsSaidByTheCallThatMeetsIt_AndTheLastAnswerSaysTheWindowBelowWasNotRead(
        int count, int limit, bool smallestBudget, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        var over = Enumerable.Range(1, count).Select(k => One(service, "match", t0 + k * Ms)).ToArray();
        McpTraceTesting.Write(host, over);
        host.Engine.Fault(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a stop under the rows", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        if (smallestBudget)
            using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
                Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", limit)),
                static answer => Assert.DoesNotContain("passed over", answer));
            Assert.Equal(2, answers.Count);
            Assert.Equal([.. over.Reverse().Select(static s => s.Trace.ToString())], answers.SelectMany(Refs));

            string stop = $"\nnote: the search could not move past {McpTraceTesting.Stamp(t0)} UTC: a stored file there could not be read, ";
            if (smallestBudget)
            {
                // Cut by the size budget after 21 rows, the answer says where the search stopped
                // under the rows it did not send, and hands on a cursor to them.
                Assert.Equal(21, Refs(answers[0]).Count);
                Assert.Contains(stop, answers[0]);
                Assert.Contains("\nmore: the answer reached its size budget. call again with cursor=", answers[0]);
            }
            else
            {
                Assert.DoesNotContain(stop, answers[0]);
                Assert.Matches(@"\nmore: call again with cursor=\S+\n$", answers[0]);
                Assert.Empty(Refs(answers[1]));
            }
            // Not "end of results", and not "no traces match": the window under t0 was not read.
            Assert.Contains(stop, answers[1]);
            Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", answers[1]);
            Assert.DoesNotContain("cursor=", answers[1]);
        }
        finally
        {
            if (smallestBudget)
                using (var back = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 8_000 }))
                    Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }
    }

    [Fact]
    public async Task ATraceASpanWrittenAsItIsReadMovesOntoTheNextRowsInstant_GoesAfterTheHigherIdThere_AndNoTraceIsLost()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(120));
        // C at t0, and A 5 ms above it, of the lower trace id. As the page that meets both reads A
        // whole, a span of A is written at t0: A then stands at C's instant, which the page gives as
        // the next row's start. A row sent as soon as it stood as high as the next row would send A
        // first — and the cursor, at t0 naming A, would take C, of the higher id, as sent: C would
        // be passed over without a word.
        var one = McpTraceTesting.NewTraceId();
        var two = McpTraceTesting.NewTraceId();
        var (a, c) = string.CompareOrdinal(one.ToString(), two.ToString()) < 0 ? (one, two) : (two, one);
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(a, McpTraceTesting.NewSpanId(), service, "match", t0 + 5 * Ms),
            new McpTraceTesting.Span(c, McpTraceTesting.NewSpanId(), service, "match", t0));
        host.Engine.OnRead(a, () => McpTraceTesting.Write(host, new McpTraceTesting.Span(a, McpTraceTesting.NewSpanId(), service, "match", t0)));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "moved as it is read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A row a call: of the one instant, C first, then A. Were the span not seen, A would stand
        // 5 ms higher and come first: the order shows the read met it.
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1)),
            static answer => Assert.DoesNotContain("passed over", answer));
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal([c.ToString(), a.ToString()], shown);
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }

    [Fact]
    public async Task ATraceASpanWrittenBetweenTwoPagesMovesDown_IsReadAgainByTheNextPage_AndNoRowComesTwice()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(200));
        // J's matching spans at 900 ms and 400 ms past t0, children of a root not written yet; H
        // at 350, K at 100; and 500 spans that do not match from 450 to 700, half a millisecond
        // apart. The first page reads 500 spans: it meets J by its span at 900 and stops at 450.5,
        // above J's place at 400, so J waits. Then J's root is written at 300, and the second page
        // meets H, then J by its spans at 400 and 300. Were the first page's read of J kept, J
        // would go out at 400 after H at 350, and the cursor — at J, at 400 — would have the next
        // call send H again.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        var h    = One(service, "match", t0 + 350 * Ms);
        var k    = One(service, "match", t0 + 100 * Ms);
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 900 * Ms) { Parent = root },
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 400 * Ms) { Parent = root },
            h, k);
        McpTraceTesting.Write(host, Noise(service, t0 + 450 * Ms, 500, step: Ms / 2));
        host.Engine.Before(service, page: 1, _ =>
            McpTraceTesting.Write(host, new McpTraceTesting.Span(j, root, service, "match", t0 + 300 * Ms)));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "moved down between pages", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 2)),
            static answer => Assert.DoesNotContain("passed over", answer));
        // H, then J where it stands now; K in the next call, and nothing sent twice.
        Assert.Equal(2, answers.Count);
        Assert.Equal([h.Trace.ToString(), j.ToString()], Refs(answers[0]));
        Assert.Equal([k.Trace.ToString()], Refs(answers[1]));
        Assert.EndsWith("\nend of results\n", answers[^1]);
        Assert.Matches($@"(?m)^{j}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 300 * Ms))}\s", answers[0]);
    }

    /// <summary>
    /// X at 500 ms past <paramref name="t0"/>; Y's root at 400 and its child at 600, a read of Y by
    /// id leaving the root out — as a read leaves out a stored file it cannot open, which a page's
    /// scan still reads —; Z at 100. A page meets Y by its root, under X.
    /// </summary>
    private (McpTraceTesting.Span X, TraceId Y, McpTraceTesting.Span Z) WriteXYZ(string service, long t0)
    {
        var x    = One(service, "match", t0 + 500 * Ms);
        var z    = One(service, "match", t0 + 100 * Ms);
        var y    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x, z,
            new McpTraceTesting.Span(y, root, service, "match", t0 + 400 * Ms),
            new McpTraceTesting.Span(y, McpTraceTesting.NewSpanId(), service, "match", t0 + 600 * Ms) { Parent = root });
        host.Engine.LeaveOut(y, t0 + 400 * Ms);
        return (x, y, z);
    }

    [Theory]
    [InlineData(1, 205)]
    [InlineData(2, 210)]
    public async Task ARowItsReadPlacesAboveWhereItsPageMetIt_GoesWhereThePageMetIt_AndEachRowComesOnce(int limit, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // Y's read places it at 600, above X. A call that sent X and stopped — a row a call —
        // hands on a cursor at X, and a next call that placed Y by its read would take it as sent:
        // Y would never come, and no answer would say so. Y goes where the page met it, at 400:
        // X, Y and Z come once each, and in that order.
        var (x, y, z) = WriteXYZ(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"placed above by its read, {limit} a call", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", limit)),
            static answer => Assert.DoesNotContain("note:", answer));
        Assert.Equal([x.Trace.ToString(), y.ToString(), z.Trace.ToString()], answers.SelectMany(Refs));
        Assert.Equal(limit == 1 ? 3 : 2, answers.Count);
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }

    [Theory]
    [InlineData(20, 215)]
    [InlineData(19, 220)]
    public async Task ARowItsReadPlacesAboveWhereItsPageMetIt_InAnAnswerTheSizeBudgetCuts_ComesOnce(int above, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // As above, with traces over X, and the smallest answer budget, which holds 21 rows of
        // these: the call sends them all, and the answer is cut after X (20 over it) or after Y
        // (19). The cursor is where the boundary stood once the last row shown was sent; Y comes
        // once, from the call that shows it.
        var over = Enumerable.Range(1, above).Select(k => One(service, "match", t0 + (700 + k) * Ms)).ToArray();
        McpTraceTesting.Write(host, over);
        var (x, y, z) = WriteXYZ(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"cut with {above} over a row placed above", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
            Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 30)),
                static answer => Assert.DoesNotContain("note:", answer));
            Assert.Equal(2, answers.Count);
            List<string> first = [.. over.Reverse().Select(static s => s.Trace.ToString()), x.Trace.ToString()];
            List<string> second = [z.Trace.ToString()];
            if (above == 19) first.Add(y.ToString());
            else second.Insert(0, y.ToString());
            Assert.Equal(first, Refs(answers[0]));
            Assert.Contains("\nmore: the answer reached its size budget. call again with cursor=", answers[0]);
            Assert.Equal(second, Refs(answers[1]));
            Assert.EndsWith("\nend of results\n", answers[^1]);
        }
        finally
        {
            using var back = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 8_000 });
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }
    }

    [Theory]
    [InlineData(false, 260)]
    [InlineData(true, 265)]
    public async Task ARowAPageShowsAtItsRootAboveItsEarliestMatch_IsPlacedNoHigherThanThePageMetIt(bool leftOut, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // X at 500 ms past t0, W at 450, Z at 100; S's root at 700 and its child at 300 — a child
        // that starts before its root, as a skewed clock writes it. A page meets S by the child, at
        // 300, under W, and shows S's row at its root's start, 700, above X. When S's read leaves
        // the child out, S stands no higher than the rows the page gave before it — at W's 450,
        // after W, of the higher id —, not at its root, where it would go before W.
        var x = One(service, "match", t0 + 500 * Ms);
        var z = One(service, "match", t0 + 100 * Ms);
        var one = McpTraceTesting.NewTraceId();
        var two = McpTraceTesting.NewTraceId();
        var (w, s) = string.CompareOrdinal(one.ToString(), two.ToString()) > 0 ? (one, two) : (two, one);
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x, z,
            new McpTraceTesting.Span(w, McpTraceTesting.NewSpanId(), service, "match", t0 + 450 * Ms),
            new McpTraceTesting.Span(s, root, service, "match", t0 + 700 * Ms),
            new McpTraceTesting.Span(s, McpTraceTesting.NewSpanId(), service, "match", t0 + 300 * Ms) { Parent = root });
        if (leftOut) host.Engine.LeaveOut(s, t0 + 300 * Ms);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"root above its child, left out: {leftOut}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([x.Trace.ToString(), w.ToString(), s.ToString(), z.Trace.ToString()], Refs(answer));
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        // The row is the root's either way.
        Assert.Matches($@"(?m)^{s}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 700 * Ms))}\s", answer);
    }

    [Fact]
    public async Task ARowItsReadPlacesAboveWhereItsPageMetIt_AtTheCursorACallGoesOnFrom_IsSaidToBeMaybeMissing()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(270));
        // X at 500.2 ms past t0. J's root at 500.5 and its child at 430, a read of J leaving the
        // child out. I's root at 450 and its child at 375.05. 100 spans that do not match at 600 to
        // 699, and 800 from 339.1 to 419, a tenth of a millisecond apart. A row a call.
        //   The first call's page reads 500 spans down to 379.5: it meets I by its root and puts
        // I before J, met by its child at 430; it sends X, and stops there, its cursor at X.
        //   The next call's page, asked up to 501, reads deeper, to 369.6: it meets I by its child
        // and puts I after J — no row before J now starts under the cursor, and J's read places it
        // at 500.5, above where the page met it. Placed no higher than the rows before it, J stands
        // at X's instant with a higher id: at the cursor, as if the call before had sent it. Whether
        // it did, the search cannot tell — the read that would say left a span out —, and the
        // answer says a trace may be missing.
        var x = One(service, "match", t0 + 500 * Ms + Ms / 5);
        TraceId j;
        do j = McpTraceTesting.NewTraceId(); while (string.CompareOrdinal(j.ToString(), x.Trace.ToString()) <= 0);
        var i      = McpTraceTesting.NewTraceId();
        var jRoot  = McpTraceTesting.NewSpanId();
        var iRoot  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x,
            new McpTraceTesting.Span(j, jRoot, service, "match", t0 + 500 * Ms + Ms / 2),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = jRoot },
            new McpTraceTesting.Span(i, iRoot, service, "match", t0 + 450 * Ms),
            new McpTraceTesting.Span(i, McpTraceTesting.NewSpanId(), service, "match", t0 + 375 * Ms + Ms / 20) { Parent = iRoot });
        McpTraceTesting.Write(host, Noise(service, t0 + 600 * Ms, 100));
        McpTraceTesting.Write(host, Noise(service, t0 + 339 * Ms + Ms / 10, 800, step: Ms / 10));
        host.Engine.LeaveOut(j, t0 + 430 * Ms);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "at the cursor by a short read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1)), static _ => { });
        Assert.Equal(3, answers.Count);
        Assert.Equal([x.Trace.ToString()], Refs(answers[0]));
        Assert.DoesNotContain("note:", answers[0]);
        Assert.Equal([i.ToString()], Refs(answers[1]));
        Assert.Empty(Refs(answers[2]));
        Assert.DoesNotContain(j.ToString(), string.Concat(answers));
        const string Said = "note: a part of the window was passed over by the scan; some traces in it may be missing from these results.";
        Assert.Contains(Said, answers[1]);
        Assert.Contains(Said, answers[2]);
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }
}
