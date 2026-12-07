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
/// cuts short: a page of spans that do not match, a call whose time runs out between two pages, an
/// instant holding more spans than a page, a span written between two pages, a trace whose
/// matching spans lie far apart, one whose spans straddle two pages of the call after the one that
/// sent it, one whose read the time budget cuts, and one a span written as it is read moves onto
/// the next row's instant. Each test reads a window of its own, a few minutes from the others.
/// </summary>
public sealed class McpTraceScanTests(McpTraceScanTests.Host host) : IClassFixture<McpTraceScanTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        public RecordingTraces Engine { get; } = new();

        /// <summary>Short, for the test whose pages wait; long enough for every other test's pages.</summary>
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Registered last: the ITraceProvider the trace tools and the preview are given.
            builder.ConfigureTestServices(services =>
                services.AddSingleton<ITraceProvider>(sp => Engine.Over(sp.GetRequiredService<TraceStorageEngine>())));
        }
    }

    /// <summary>
    /// The engine, with a record of every search asked of it — the service the engine reads
    /// through its index, as it takes it from the predicate, and the window of the page — and, for
    /// one service, a wait before each page or a span written before one of them; for one trace, a
    /// wait in the middle of reading it whole, or a span written as it is read.
    /// </summary>
    public sealed class RecordingTraces : ITraceProvider
    {
        public sealed record Asked(string? Service, DateTimeOffset? From, DateTimeOffset? To);

        private readonly ConcurrentQueue<Asked> _asked = new();
        private readonly ConcurrentDictionary<string, TimeSpan> _waits = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (int Page, Action<DateTimeOffset> Write)> _before = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<TraceId, TimeSpan> _slowReads = new();
        private readonly ConcurrentDictionary<TraceId, Action> _onRead = new();
        private ITraceProvider _inner = null!;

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

        public QueryAvailability Availability => _inner.Availability;

        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (_onRead.TryRemove(traceId, out var write)) write();
            _slowReads.TryGetValue(traceId, out var wait);
            bool first = true;
            await foreach (var span in _inner.GetTraceAsync(traceId, ct))
            {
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
            if (serviceName is not null)
            {
                int page = AskedFor(serviceName).Count;
                if (_before.TryGetValue(serviceName, out var before) && before.Page == page && to is { } top) before.Write(top);
            }
            _asked.Enqueue(new Asked(serviceName, from, to));
            if (serviceName is not null && _waits.TryGetValue(serviceName, out var wait)) await Task.Delay(wait, ct);

            await foreach (var span in _inner.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, limit, attrHints, scanFloor, ct))
                yield return span;
        }
    }

    private const long Ms = McpTraceTesting.Ms;

    private static McpTraceTesting.Span One(string service, string name, long start) =>
        new(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, name, start);

    /// <summary><paramref name="count"/> one-span traces that match nothing, <paramref name="step"/> apart from <paramref name="first"/> up.</summary>
    private static McpTraceTesting.Span[] Noise(string service, long first, int count, long step = Ms) =>
        [.. Enumerable.Range(0, count).Select(i => One(service, "noise", first + i * step))];

    private static string Iso(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).ToString("O");

    /// <summary>The two minutes around <paramref name="t0"/>, and the arguments given.</summary>
    private static (string Key, object? Value)[] Around(long t0, params (string Key, object? Value)[] args) =>
        [("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 60_000 * Ms)), .. args];

    private static List<string> Refs(string answer) =>
        [.. Regex.Matches(answer, "^([0-9a-f]{32}) ", RegexOptions.Multiline).Select(static m => m.Groups[1].Value)];

    /// <summary>The lines of the rows: a ref, then the row's cells.</summary>
    private static IEnumerable<string> Rows(string answer) =>
        answer.Split('\n').Where(static l => Regex.IsMatch(l, "^[0-9a-f]{32} "));

    /// <summary>
    /// Calls traces_search with <paramref name="args"/> and then with each cursor it hands on,
    /// until an answer has none, at most <paramref name="calls"/> times; every answer is checked
    /// by <paramref name="each"/>. The answers in order.
    /// </summary>
    private static async Task<List<string>> ReadOutAsync(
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
    public async Task ACallWhoseTimeRunsOutBetweenPages_HandsOnACursor_AndTheNextCallLosesNoRow()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(50));
        // 1 500 spans a millisecond apart; one in a hundred matches. The pages of the default limit
        // read 500 spans each, so the window takes four of them — and each page waits 800 ms, so
        // the first call, with 3 s, runs out of time before its fourth.
        var spans   = new List<McpTraceTesting.Span>(1500);
        var needles = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 1500; i++)
        {
            bool needle = i % 100 == 50;
            var span = One(service, needle ? "needle" : "noise", t0 + i * Ms);
            if (needle) needles.Add(span.Trace.ToString());
            spans.Add(span);
        }
        McpTraceTesting.Write(host, [.. spans]);
        host.Engine.Slow(service, TimeSpan.FromMilliseconds(800));

        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow pages", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var shown = new List<string>();
        string? cursor = null;
        bool ranOut = false, ended = false;
        for (int call = 0; call < 10 && !ended; call++)
        {
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null
                ? Around(t0, ("filter", "{ name = \"needle\" }"))
                : Around(t0, ("filter", "{ name = \"needle\" }"), ("cursor", cursor)));
            Assert.False(error, page);
            shown.AddRange(Refs(page));
            if (page.Contains("note: the search ran out of its time budget", StringComparison.Ordinal))
            {
                ranOut = true;
                Assert.Matches(@"\nmore: call again with cursor=\S+\n$", page);
            }
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (more.Success) cursor = more.Groups[1].Value;
            else ended = page.EndsWith("\nend of results\n", StringComparison.Ordinal);
        }

        Assert.True(ranOut, "no call ran out of its time");
        Assert.True(ended, "the calls never came to the end of the results");
        // Each match once: none lost where a call stopped, none sent twice where the next began.
        Assert.Equal(needles.Count, shown.Count);
        Assert.Equal(needles, shown.ToHashSet());

        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        Assert.Contains(activity.GetProperty("calls").EnumerateArray(), static c => c.GetProperty("status").GetString() == "Timed out");
    }

    [Fact]
    public async Task MoreSpansInOneInstantThanAPageHolds_StopTheSearchThere_AndTheAnswerSaysSo()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(40));
        // 600 spans at one instant, and a match 10 ms under it: a page reads the 500 newest — all
        // at that instant — and the next page, asked from there, reads them again.
        var below = One(service, "needle", t0 - 10 * Ms);
        McpTraceTesting.Write(host, below);
        McpTraceTesting.Write(host, Noise(service, t0, 600, step: 0));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.Contains("note: the search could not move past one instant of the window. Narrow the window to read below it.\n", answer);
        Assert.DoesNotContain(below.Trace.ToString(), answer);
        // Not "none in this window": the window was not read below that instant.
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);
        Assert.DoesNotContain("cursor=", answer);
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
    public async Task ATraceWhoseReadTheBudgetCuts_IsNotSentInPart_AndTheNextCallSendsItWhole()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(100));
        // A one-span match, and under it a trace of two matching spans whose read by id stalls
        // after its first span, past the 3 s the call has.
        var above = One(service, "match", t0 + 20 * Ms);
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, above,
            new McpTraceTesting.Span(trace, root, service, "match", t0),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 + 10 * Ms) { Parent = root });
        host.Engine.SlowRead(trace, TimeSpan.FromSeconds(30));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cut read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        // The row sent before the read began, and a cursor after it; of the trace, nothing.
        Assert.Contains("note: the search ran out of its time budget", first);
        Assert.Equal([above.Trace.ToString()], Refs(first));
        Assert.DoesNotContain(trace.ToString(), first);
        string cursor = Regex.Match(first, @"\nmore: call again with cursor=(\S+)\n$").Groups[1].Value;
        Assert.NotEmpty(cursor);

        host.Engine.SlowRead(trace, TimeSpan.Zero);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Equal([trace.ToString()], Refs(next));
        Assert.Matches($@"(?m)^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", next);
        Assert.EndsWith("\nend of results\n", next);
    }
}
