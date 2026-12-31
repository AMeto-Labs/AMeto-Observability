using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Tools;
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
/// cuts short (Д1): a page whose budget of spans to ask its filter about runs out among spans that
/// do not match, an instant holding more matching spans or more traces than a page — up to the
/// largest page and past it, and the traces under it —, a millisecond above a cursor full of
/// traces already sent, a stored file that holds the floor while it cannot be read just then and
/// one that cannot be read at all, a span written between two pages, a trace whose matching spans
/// lie far apart, one whose spans straddle two pages of the call after the one that sent it, one a
/// span written as it is read moves onto the next row's instant, one a span written between two
/// pages of a call moves down, and one its read places above the row sent before it. The engine
/// below hands over the matching spans as its scan does; a test makes its pages smaller
/// (<see cref="RecordingTraces.Shrink"/>), its budget smaller (<see cref="RecordingTraces.Budget"/>),
/// or a stored file fail (<see cref="RecordingTraces.Fault"/>), to cut them where its case needs.
/// Each test reads a window of its own, a few minutes from the others. The calls the time budget
/// cuts are <see cref="McpTraceScanBudgetTests"/>'.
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

        /// <summary>The window statistics the trace tools are given: the engine's, or what a test makes of them.</summary>
        public RecordingStats Stats { get; } = new();

        /// <summary>The clock an AI call takes its now from: the system's, until a test fixes it.</summary>
        public CallClock Clock { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Registered last: the ITraceProvider the trace tools and the preview are given, and the
            // ITraceStatsProvider the trace tools are.
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ITraceProvider>(sp => Engine.Over(sp.GetRequiredService<TraceStorageEngine>()));
                services.AddSingleton<ITraceStatsProvider>(sp => Stats.Over(sp.GetRequiredService<TraceStorageEngine>()));
                services.AddKeyedSingleton<TimeProvider>(McpToolHost.ClockKey, Clock);
            });
        }
    }

    /// <summary>The system's clock, or the instant a test fixes it at (<see cref="Fixed"/>).</summary>
    public sealed class CallClock : TimeProvider
    {
        private long _fixedTicks;   // 0: not fixed

        public DateTimeOffset? Fixed
        {
            get => Interlocked.Read(ref _fixedTicks) is var ticks && ticks != 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
            set => Interlocked.Exchange(ref _fixedTicks, value?.UtcTicks ?? 0);
        }

        public override DateTimeOffset GetUtcNow() => Fixed ?? base.GetUtcNow();
    }

    /// <summary>
    /// The engine's window statistics, or — while a test sets <see cref="Reading"/> — what the test
    /// makes of them: a read that counted spans whole across an edge of the window, or that could not
    /// read a part of it, which the engine does not make on demand; and — while a test sets
    /// <see cref="After"/> — a read that comes back late, or never.
    /// </summary>
    public sealed class RecordingStats : ITraceStatsProvider
    {
        private ITraceStatsProvider _inner = null!;
        private volatile Func<TraceStatsRead, TraceStatsRead>? _reading;
        private volatile Func<CancellationToken, Task>? _after;

        internal RecordingStats Over(ITraceStatsProvider inner)
        {
            _inner = inner;
            return this;
        }

        /// <summary>What a read of a window is made of the engine's; null: the engine's read as it is.</summary>
        public Func<TraceStatsRead, TraceStatsRead>? Reading
        {
            get => _reading;
            set => _reading = value;
        }

        /// <summary>
        /// What a read of a window waits for once the engine has read it, before it comes back,
        /// given the call's token: a wait the call's time cuts, or one that lets the read come back
        /// after the time has run out. Null: none.
        /// </summary>
        public Func<CancellationToken, Task>? After
        {
            get => _after;
            set => _after = value;
        }

        public QueryAvailability Availability => _inner.Availability;

        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
            _inner.GetAggregateStatsAsync(from, to, ct);

        public async Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            var read = await _inner.GetWindowStatsAsync(from, to, ct);
            if (_after is { } after) await after(ct);
            return _reading is { } reading ? reading(read) : read;
        }
    }

    /// <summary>A call has 3 s: for the tests of a call the budget cuts (<see cref="McpTraceScanBudgetTests"/>).</summary>
    public sealed class ShortBudgetHost : Host
    {
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3) };
    }

    /// <summary>
    /// The engine, with a record of every page asked of it — the span scan of a search page, as the
    /// executor asks it, and the search of the fields tool: the service the engine reads through its
    /// index, as it takes it from the predicate, the window of the page, and what stopped its scan —
    /// and, for one service, a wait before each page, a span written before one of them, a stored
    /// file each page meets and cannot read, a part of the store lost, or a page smaller, or with a
    /// smaller budget, than the executor asks for; for one trace, a wait in the middle of reading it
    /// whole, a span written as it is read, or a span its read leaves out.
    /// </summary>
    public sealed class RecordingTraces : ITraceProvider
    {
        /// <summary>
        /// A page asked of the engine: the service it reads through, its window, and how many spans it
        /// may hand over — the selected spans the executor asks a scan for, or the spans of a search.
        /// </summary>
        public sealed record Asked(string? Service, DateTimeOffset? From, DateTimeOffset? To, int Limit)
        {
            /// <summary>What set the page's floor, once it is read (<see cref="SpanScanFloor.StoppedBy"/>): its scan's own stop, or a file that did not open just then; none: the window read out.</summary>
            public SpanScanStop StoppedBy { get; set; }

            /// <summary>Where the page's scan left its floor, once it is read (<see cref="SpanScanFloor.FloorNano"/>).</summary>
            public long Floor { get; set; } = long.MinValue;

            /// <summary>The page's scan cut the instant it stopped at (<see cref="SpanScanFloor.InstantCut"/>).</summary>
            public bool InstantCut { get; set; }

            /// <summary>The nanosecond the page is asked up to, which <see cref="To"/> rounds up to its millisecond.</summary>
            public long ToNano { get; init; }
        }

        private readonly ConcurrentQueue<Asked> _asked = new();
        private readonly ConcurrentDictionary<string, TimeSpan> _waits = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (int Page, Action<DateTimeOffset> Write)> _before = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (long Nano, bool Permanent, bool First)> _faults = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _lost = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _shrink = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _budgets = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<TraceId, TimeSpan> _slowReads = new();
        private readonly ConcurrentDictionary<TraceId, Action> _onRead = new();
        private readonly ConcurrentDictionary<TraceId, long[]> _leftOut = new();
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
        /// Each read of <paramref name="trace"/> by id leaves out its spans that start at
        /// <paramref name="startNanos"/>, as a read leaves out the spans of a stored file it cannot
        /// open; a page's scan still meets them.
        /// </summary>
        public void LeaveOut(TraceId trace, params long[] startNanos) => _leftOut[trace] = startNanos;

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index meets, at <paramref name="nano"/>,
        /// a stored file it cannot read — at the top of the page, when the page is asked lower. When
        /// <paramref name="permanent"/>, the page is said to be unreadable there, with no floor, as the
        /// engine's scan reports a corrupt segment it keeps meeting: nothing below it waits to be read,
        /// and the scan reads on under it. Else a floor at the file's top, to ask again above
        /// (<see cref="SpanScanStop.Fault"/>), as it reports a file a merge is handing over, or a mount
        /// that blinked; <see cref="long.MinValue"/> undoes it. That floor is set after the page's
        /// scan, unless <paramref name="first"/>: then before it, as when the walk meets the file before
        /// it stops at the same height — the cause that reaches a height first is the one it says.
        /// </summary>
        public void Fault(string service, long nano, bool permanent = true, bool first = false) => _faults[service] = (nano, permanent, first);

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index hands over a
        /// <paramref name="divisor"/>-th of the selected spans the executor asks its scan for — at least
        /// one, four times as many once the page is asked four times larger: a page as small as a test
        /// needs, its floor the first selected span it turns away. A page of the executor hands over
        /// ten selected spans a trace it keeps, so that a test would need hundreds of matches to fill it.
        /// </summary>
        public void Shrink(string service, int divisor) => _shrink[service] = divisor;

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index asks its filter about at most
        /// <paramref name="budget"/> spans, where a page asks about some 100 000
        /// (<see cref="SpanScan.DefaultBudget"/>): once it has, the page stops at the top of the next
        /// part of the store it would read — in the hot tier, a block of 128 spans in the order they
        /// came, so that where it stops is known to that block, not to the span.
        /// </summary>
        public void Budget(string service, int budget) => _budgets[service] = budget;

        /// <summary>
        /// Each page asked through <paramref name="service"/>'s index — or only page <paramref name="page"/>
        /// (from 0) — is said to be unreadable, with no floor of its own, as the engine says of a window
        /// over a stored file it lost, and of every window while a file it could not load at start is
        /// missing: its pages stop where they would.
        /// </summary>
        public void LoseRegion(string service, int page = -1) => _lost[service] = page;

        private int _forced = -1;

        /// <summary>The store's state as the tools are told it, when a test sets one; else the engine's own.</summary>
        public QueryAvailability? Forced
        {
            get => Volatile.Read(ref _forced) is var forced && forced >= 0 ? (QueryAvailability)forced : null;
            set => Volatile.Write(ref _forced, value is { } state ? (int)state : -1);
        }

        public QueryAvailability Availability => Forced ?? _inner.Availability;

        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            if (_onRead.TryRemove(traceId, out var write)) write();
            _slowReads.TryGetValue(traceId, out var wait);
            bool leaves = _leftOut.TryGetValue(traceId, out var leftOut);
            bool first = true;
            await foreach (var span in _inner.GetTraceAsync(traceId, ct))
            {
                if (leaves && Array.IndexOf(leftOut!, span.StartTimeUnixNano) >= 0) continue;
                yield return span;
                if (first && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                first = false;
            }
        }

        /// <summary>
        /// A page's scan, as the executor asks it (Д1): recorded as the search before it was — the
        /// service the engine reads through, taken from the predicate's hints, and the window in
        /// milliseconds —, read by the engine's own scan, smaller or with a smaller budget when a test
        /// sets one, and its floor then met by the stored file or the lost part a test sets.
        /// </summary>
        public async IAsyncEnumerable<SpanRecord> ScanSpansAsync(
            SpanScan scan, SpanScanFloor floor, [EnumeratorCancellation] CancellationToken ct = default)
        {
            string? serviceName = Ameto.Tracing.TraceQL.TraceQLExecutor.ExtractHints(scan.Predicate).ServiceName;
            var from = DateTimeOffset.FromUnixTimeMilliseconds(Math.DivRem(scan.FromNano, Ms, out long fr) - (fr < 0 ? 1 : 0));
            var to   = DateTimeOffset.FromUnixTimeMilliseconds(Math.DivRem(scan.ToNano, Ms, out long tr) + (tr > 0 ? 1 : 0));
            int page = serviceName is null ? -1 : AskedFor(serviceName).Count;
            if (serviceName is not null && _before.TryGetValue(serviceName, out var before) && before.Page == page) before.Write(to);
            var asked = new Asked(serviceName, from, to, scan.Limit) { ToNano = scan.ToNano };
            _asked.Enqueue(asked);
            if (serviceName is not null && _waits.TryGetValue(serviceName, out var wait)) await Task.Delay(wait, ct);

            int divisor = 0, budget = 0;
            bool narrowed = serviceName is not null
                            && (_shrink.TryGetValue(serviceName, out divisor) | _budgets.TryGetValue(serviceName, out budget));
            var read = !narrowed ? scan : new SpanScan
            {
                FromNano       = scan.FromNano,
                ToNano         = scan.ToNano,
                Predicate      = scan.Predicate,
                Limit          = divisor > 0 ? Math.Max(1, scan.Limit / divisor) : scan.Limit,
                Budget         = budget > 0 ? budget : scan.Budget,
                Stop           = scan.Stop,
                AttributesRead = scan.AttributesRead,
                Evaluator      = scan.Evaluator,
            };
            var fault = serviceName is not null && _faults.TryGetValue(serviceName, out var set) && set.Nano != long.MinValue
                ? set : ((long Nano, bool Permanent, bool First)?)null;
            if (fault is { Permanent: false, First: true } early) floor.StoppedAbove(Math.Min(early.Nano, scan.ToNano), SpanScanStop.Fault);
            await foreach (var span in _inner.ScanSpansAsync(read, floor, ct)) yield return span;

            if (fault is { } late && !(late is { Permanent: false, First: true }))
            {
                long at = Math.Min(late.Nano, scan.ToNano);
                if (late.Permanent) floor.MetUnreadable(at);
                else                floor.StoppedAbove(at, SpanScanStop.Fault);
            }
            if (serviceName is not null && _lost.TryGetValue(serviceName, out int lost) && (lost < 0 || lost == page))
                floor.MetUnreadable(scan.ToNano);
            asked.StoppedBy  = floor.StoppedBy;
            asked.Floor      = floor.FloorNano;
            asked.InstantCut = floor.InstantCut;
        }

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            int page = serviceName is null ? -1 : AskedFor(serviceName).Count;
            if (serviceName is not null && _before.TryGetValue(serviceName, out var before) && before.Page == page && to is { } top)
                before.Write(top);
            _asked.Enqueue(new Asked(serviceName, from, to, limit));
            if (serviceName is not null && _waits.TryGetValue(serviceName, out var wait)) await Task.Delay(wait, ct);

            await foreach (var span in _inner.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, limit, attrHints, rootOnly, scanFloor, ct))
                yield return span;

            if (serviceName is not null && to is { } ceiling)
            {
                long highest = ceiling.ToUnixTimeMilliseconds() * Ms;
                if (_faults.TryGetValue(serviceName, out var fault))
                {
                    long at = Math.Min(fault.Nano, highest);
                    if (fault.Permanent) scanFloor?.MetUnreadable(at);
                    else                 scanFloor?.StoppedAbove(at);
                }
                if (_lost.TryGetValue(serviceName, out int lost) && (lost < 0 || lost == page)) scanFloor?.MetUnreadable(highest);
            }
        }
    }

    internal const long Ms = McpTraceTesting.Ms;

    internal static McpTraceTesting.Span One(string service, string name, long start) =>
        new(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, name, start);

    /// <summary><paramref name="count"/> one-span traces that match nothing, <paramref name="step"/> apart from <paramref name="first"/> up.</summary>
    internal static McpTraceTesting.Span[] Noise(string service, long first, int count, long step = Ms) =>
        [.. Enumerable.Range(0, count).Select(i => One(service, "noise", first + i * step))];

    /// <summary>
    /// <paramref name="traces"/> traces named "crowd" of <paramref name="each"/> spans, a root and its
    /// children, all of which start at <paramref name="at"/>; and the traces.
    /// </summary>
    internal static (List<McpTraceTesting.Span> Spans, List<TraceId> Traces) Crowd(string service, long at, int traces, int each)
    {
        var spans = new List<McpTraceTesting.Span>(traces * each);
        var ids   = new List<TraceId>(traces);
        for (int k = 0; k < traces; k++)
        {
            var trace = McpTraceTesting.NewTraceId();
            var root  = McpTraceTesting.NewSpanId();
            spans.Add(new McpTraceTesting.Span(trace, root, service, "crowd", at));
            for (int c = 1; c < each; c++)
                spans.Add(new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "crowd", at) { Parent = root });
            ids.Add(trace);
        }
        return (spans, ids);
    }

    internal static string Iso(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).ToString("O");

    /// <summary>The two minutes around <paramref name="t0"/>, and the arguments given.</summary>
    internal static (string Key, object? Value)[] Around(long t0, params (string Key, object? Value)[] args) =>
        [("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 60_000 * Ms)), .. args];

    internal static List<string> Refs(string answer) =>
        [.. Regex.Matches(answer, "^([0-9a-f]{32}) ", RegexOptions.Multiline).Select(static m => m.Groups[1].Value)];

    /// <summary>The lines of the rows: a ref, then the row's cells.</summary>
    internal static IEnumerable<string> Rows(string answer) =>
        answer.Split('\n').Where(static l => Regex.IsMatch(l, "^[0-9a-f]{32} "));

    /// <summary>The window an answer's first line names.</summary>
    internal static string Window(string answer) => Regex.Match(answer, @"^\d+ traces? · (.+? UTC) · ").Groups[1].Value;

    /// <summary>
    /// The note of a search that could not move past <paramref name="at"/>, held there by
    /// <paramref name="cause"/>, as the last page's scan said it: the largest page's limit — a crowd
    /// of matches —, its budget, or a stored file that did not open just then.
    /// </summary>
    internal static string StallNote(long at, SpanScanStop cause) =>
        $"\nnote: the search could not move past {McpTraceTesting.Stamp(at)} UTC: " + cause switch
        {
            SpanScanStop.Fault =>
                "a stored file there could not be read just then. Call again.\n",
            SpanScanStop.Budget =>
                "the page spent its budget before it got under that instant: its filter was asked about some 100 000 spans of " +
                "the services the search reads, matching or not. Narrow the filter by service, status or duration, which a page " +
                "tests first and does not count, or the window to end at least a millisecond before it.\n",
            SpanScanStop.Limit =>
                "within a millisecond of that instant lie more than 1 000 matching traces, or more than 10 000 matching spans — " +
                "more than the largest page holds. Narrow the window to end at least a millisecond before it, or narrow the filter, " +
                "so that fewer traces match there.\n",
            _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, "no stall is held by it"),
        };

    /// <summary>Why a read by id comes back short or empty, as the notes say it: both of the ways the search knows of.</summary>
    internal const string Causes =
        "a stored file the read could not open, or a store that changed between the scan and the read: a merge, or retention";

    /// <summary>
    /// The note naming the traces a call met under the cursor it began from whose reads by id did
    /// not return the spans the scan met them by, or none: in no answer of the search.
    /// </summary>
    internal static string NamedNote(params TraceId[] traces) => traces.Length == 1
        ? $"\nnote: 1 trace this search met is not in these results: {traces[0]}. Its read by id came back without a span the search met, " +
          $"or empty — {Causes}, which may have taken the trace. traces_get reads a trace by id, and called later may read it whole.\n"
        : $"\nnote: {traces.Length} traces this search met are not in these results: {string.Join(", ", traces)}. Their reads by id came back " +
          $"without a span the search met, or empty — {Causes}, which may have taken a trace. traces_get reads a trace by id, and called " +
          "later may read them whole.\n";

    /// <summary>The same, of traces met at or above that cursor: an earlier answer may have sent them.</summary>
    internal static string NamedAboveNote(params TraceId[] traces) => traces.Length == 1
        ? $"\nnote: 1 trace this search met where an earlier answer of it had reached may not be in its results: {traces[0]}. Its read by id " +
          $"came back without a span the search met, or empty — {Causes}, which may have taken the trace —, so whether an earlier answer " +
          "sent it is not known; this one does not. traces_get reads a trace by id, and called later may read it whole.\n"
        : $"\nnote: {traces.Length} traces this search met where an earlier answer of it had reached may not be in its results: " +
          $"{string.Join(", ", traces)}. Their reads by id came back without a span the search met, or empty — {Causes}, which may have " +
          "taken a trace —, so whether an earlier answer sent them is not known; this one does not. traces_get reads a trace by id, and " +
          "called later may read them whole.\n";

    /// <summary>The note of every answer after one that named such traces.</summary>
    internal const string NamedBefore =
        "\nnote: an earlier answer of this search named traces that may be missing from its results: their reads by id came back without " +
        "a span the search met, or empty.\n";

    /// <summary>The note naming the rows of an answer whose reads by id did not return every span the scan met them by.</summary>
    internal static string ShortNote(params TraceId[] traces) => traces.Length == 1
        ? $"\nnote: 1 of the rows below was read short by id: {traces[0]}. Its read came back without a span the search met — {Causes}. " +
          "Its spans and services may be fewer than the trace has, it may stand out of order, and it may come again in a later answer.\n"
        : $"\nnote: {traces.Length} of the rows below were read short by id: {string.Join(", ", traces)}. Their reads came back without a " +
          $"span the search met — {Causes}. Their spans and services may be fewer than the traces have, they may stand out of order, " +
          "and they may come again in a later answer.\n";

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
        // Three matches, under 600 spans that do not match. A page's scan hands over only the spans
        // the filter selects (Д1), but asks its filter about every span of the service it reads, up
        // to its budget — here 300, of some 100 000 —: the first page spends it on the others, and
        // stops at the top of the next part of the store it would read, with no row.
        McpTraceTesting.Span[] needles = [.. Enumerable.Range(0, 3).Select(i => One(service, "needle", t0 + i * Ms))];
        McpTraceTesting.Write(host, needles);
        McpTraceTesting.Write(host, Noise(service, t0 + 10 * Ms, 600));
        host.Engine.Budget(service, 300);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "paged", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.StartsWith("3 traces · ", answer);
        Assert.Equal(needles.Select(static n => n.Trace.ToString()).Reverse(), Refs(answer));
        Assert.EndsWith("\nend of results\n", answer);
        Assert.DoesNotContain("note:", answer);

        // One call, two pages at least: the second asked from the first one's floor — among the
        // others, over every match — not from the top again, nor stopped.
        var pages = host.Engine.AskedFor(service);
        Assert.True(pages.Count >= 2, $"{pages.Count} page(s)");
        Assert.Equal(SpanScanStop.Budget, pages[0].StoppedBy);
        long secondTo = pages[1].To!.Value.ToUnixTimeMilliseconds() * Ms;
        Assert.InRange(secondTo, t0 + 10 * Ms, t0 + 609 * Ms);
    }

    [Fact]
    public async Task MoreMatchingSpansAtOneInstantThanAPageHandsOver_AreReadPast_ByThePageAskedAgainLarger()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(40));
        // One trace of 1 001 matching spans at one instant, and a match 10 ms under it. A page of
        // the default limit hands over 500 matching spans, and as many again of the instant it
        // stops at: past them it cuts the instant, and its floor is the instant, which the trace
        // is placed at — the page cannot send it. The next page, asked from there, is cut the same
        // way. It is asked again four times larger, hands over the instant whole and the match
        // under it, and sends both.
        var crowd = McpTraceTesting.NewTraceId();
        var below = One(service, "needle", t0 - 10 * Ms);
        McpTraceTesting.Write(host, below);
        McpTraceTesting.Write(host,
            [.. Enumerable.Range(0, 1_001).Select(_ => new McpTraceTesting.Span(crowd, McpTraceTesting.NewSpanId(), service, "needle", t0))]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        Assert.Equal([crowd.ToString(), below.Trace.ToString()], Refs(answer));
        Assert.Matches($@"(?m)^{crowd}\s+{Regex.Escape(McpTraceTesting.Stamp(t0))}\s+10 ms\s+{service}\s+needle\s+ok\s+1001\s", answer);
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        // The window's top and the instant, each cut there, and the instant again with a page four
        // times larger.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal([500, 500, 2_000], asked.Select(static a => a.Limit));
        Assert.Equal([true, true, false], asked.Select(static a => a.InstantCut));
    }

    /// <summary>
    /// An instant with more matching spans than two of the largest pages hold — 20 traces of 1 001
    /// spans each, 20 020 — 0.6 ms past a whole millisecond; a match a millisecond above it, and
    /// under it: a nanosecond under, half a millisecond under, in the instant's own millisecond, and
    /// <paramref name="unders"/> a millisecond apart from 10 ms under. Every page asked at the instant
    /// cuts it, the largest too, which hands over 20 000 of its spans, some of each trace: the search
    /// sends the traces of it that page met — every one of them, read whole —, says traces of it may
    /// be missing, and goes on strictly under it, the rest of its millisecond included.
    /// <paramref name="limit"/> rows a call: 22 end the first call on the match a nanosecond under
    /// the instant, and the next two go on without asking a page above their cursors, each saying
    /// the instant an earlier one went under; 8 end the first call and the next inside the instant,
    /// each going on from the trace of it sent last.
    /// </summary>
    [Theory]
    [InlineData(22, 22, 425)]
    [InlineData(8, 1, 430)]
    public async Task AnInstantWithMoreMatchingSpansThanTwoOfTheLargestPages_IsSentAsFarAsAPageHoldsIt_AndTheSearchGoesOnStrictlyUnderIt(
        int limit, int unders, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        long at = t0 + 600_000L;
        var (spans, traces) = Crowd(service, at, traces: 20, each: 1_001);
        var crowd = traces.ConvertAll(static t => t.ToString());
        var over  = One(service, "crowd", at + Ms);
        var just  = One(service, "crowd", at - 1);
        var inMs  = One(service, "crowd", at - Ms / 2);
        McpTraceTesting.Span[] under = [.. Enumerable.Range(0, unders).Select(k => One(service, "crowd", t0 - (10 + k) * Ms))];
        spans.AddRange([over, just, inMs, .. under]);
        McpTraceTesting.Write(host, [.. spans]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"an instant past two of the largest pages, {limit} a call", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", limit)), static answer =>
        {
            Assert.DoesNotContain("could not move past", answer);
            Assert.DoesNotContain("read short", answer);
            Assert.DoesNotContain("passed over", answer);
            Assert.DoesNotContain("not in these results", answer);
            Assert.DoesNotContain("may not be in its results", answer);
        });

        // Each trace once, in order: the one above, the instant's by id, highest first, then those
        // under it.
        Assert.Equal(
            [over.Trace.ToString(), .. crowd.OrderDescending(StringComparer.Ordinal), just.Trace.ToString(), inMs.Trace.ToString(),
             .. under.Select(static u => u.Trace.ToString())],
            answers.SelectMany(Refs));
        Assert.EndsWith("\nend of results\n", answers[^1]);
        var asked = host.Engine.AskedFor(service);
        if (limit == 22)
        {
            // The first call: the window's top, cut at the instant; the instant at each size up to
            // the largest, the last one cut too; then under it, a nanosecond under. The next call
            // asks no page above its cursor, the nanosecond under the instant; nor does the one
            // after it, its cursor at the 21st trace under, whose answer says the cut too.
            Assert.Equal(3, answers.Count);
            Assert.Contains(CutNote(at), answers[0]);
            Assert.DoesNotContain(CutBefore, answers[0]);
            Assert.All(answers.Skip(1), a => Assert.Contains(CutBefore, a));
            Assert.All(answers.Skip(1), a => Assert.DoesNotContain(CutNote(at), a));
            Assert.Equal([500, 500, 2_000, 8_000, 10_000, 10_000, 500, 500], asked.Select(static a => a.Limit));
            Assert.Equal([true, true, true, true, true, false, false, false], asked.Select(static a => a.InstantCut));
            Assert.Equal([at - 1, at - 1, under[20].Start], asked.Skip(5).Select(static a => a.ToNano));
        }
        else
        {
            // Three calls, each meeting the cut at the largest page, and the last going on under it.
            // The second and the third say too that an earlier answer named one, whatever they meet.
            Assert.Equal(3, answers.Count);
            Assert.All(answers, a => Assert.Contains(CutNote(at), a));
            Assert.DoesNotContain(CutBefore, answers[0]);
            Assert.All(answers.Skip(1), a => Assert.Contains(CutBefore, a));
            Assert.Equal(at - 1, asked[^1].ToNano);
            Assert.All(asked.SkipLast(1), a => Assert.True(a.ToNano >= at, $"a page asked up to {a.ToNano}, under the instant, before the last"));
        }
    }

    /// <summary>
    /// An instant the largest page cuts at the window's start, to the millisecond: three traces of
    /// 100 matching spans start there, on pages that hand over a hundredth of what the executor asks
    /// for — the largest, 100 and as many again of the instant. The traces of the instant that page
    /// met are read whole, the answer says the others may be missing, and the search ends there:
    /// under the instant lies no part of the window, and no page is asked there. Unless
    /// <paramref name="readEmpty"/>, a match 5 ms above them, and the traces of the instant go out;
    /// else every read of them comes back empty: they are named, and the answer, without a row, says
    /// no other trace matches in the part of the window that was read — not in the window.
    /// </summary>
    [Theory]
    [InlineData(false, 440)]
    [InlineData(true, 455)]
    public async Task AnInstantTheLargestPageCutsAtTheWindowsStart_IsSentAsFarAsAPageHoldsIt_AndNoPageIsAskedUnderTheWindow(
        bool readEmpty, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long at = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        var (spans, traces) = Crowd(service, at, traces: 3, each: 100);
        var crowd = traces.ConvertAll(static t => t.ToString());
        var above = One(service, "crowd", at + 5 * Ms);
        if (!readEmpty) spans.Add(above);
        McpTraceTesting.Write(host, [.. spans]);
        host.Engine.Shrink(service, 100);
        if (readEmpty)
            foreach (var trace in traces) host.Engine.LeaveOut(trace, at);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"an instant cut at the window's start, read empty: {readEmpty}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            [("from", Iso(at)), ("to", Iso(at + 10 * Ms)), ("filter", "{ name = \"crowd\" }")]);
        Assert.False(error, answer);
        Assert.Contains(CutNote(at), answer);
        Assert.DoesNotContain("could not move past", answer);
        Assert.DoesNotContain("cursor=", answer);
        // The window's top, cut at the instant; the instant at each size up to the largest, cut;
        // nothing under it.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal([500, 500, 2_000, 8_000, 10_000], asked.Select(static a => a.Limit));
        Assert.All(asked, a => Assert.True(a.ToNano >= at, $"a page asked up to {a.ToNano}, under the window"));
        // The instant's traces that page met: 200 spans of 100 each are two of them at least.
        var refs = Refs(answer);
        if (readEmpty)
        {
            Assert.Empty(refs);
            var named = Regex.Match(answer, @"\nnote: (\d) traces this search met are not in these results: ([0-9a-f, ]+)\. ");
            Assert.True(named.Success, answer);
            Assert.InRange(named.Groups[1].Value[0] - '0', 2, 3);
            Assert.Subset(crowd.ToHashSet(), named.Groups[2].Value.Split(", ").ToHashSet());
            Assert.EndsWith("\nNo other traces match in the part of the window that was read.\n", answer);
            return;
        }
        // The match above, then the instant's traces, highest id first.
        Assert.Equal(above.Trace.ToString(), refs[0]);
        Assert.InRange(refs.Count - 1, 2, 3);
        Assert.Subset(crowd.ToHashSet(), refs.Skip(1).ToHashSet());
        Assert.Equal(refs.Skip(1).OrderDescending(StringComparer.Ordinal), refs.Skip(1));
        Assert.EndsWith("\nend of results\n", answer);
    }

    /// <summary>
    /// An instant pages cut — three traces of 100 matching spans 0.6 ms past t0, on pages that hand
    /// over a hundredth of what the executor asks for — at which a stored file the store could not
    /// read just then holds the page first: the page is held by the file, not by its cut. It is
    /// asked again once, as it was, not larger, and the search stops there while the file stays shut:
    /// it does not go on under the instant, which would pass the file's spans under it without a word.
    /// </summary>
    [Fact]
    public async Task AnInstantThePagesCutWhereAStoredFileCouldNotBeReadJustThen_StopsTheSearchThere_NotGoneUnder()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(445));
        long at = t0 + 600_000L;
        var (spans, _) = Crowd(service, at, traces: 3, each: 100);
        var top   = One(service, "crowd", t0 + 5 * Ms);
        var under = One(service, "crowd", t0 - 10 * Ms);
        McpTraceTesting.Write(host, [.. spans, top, under]);
        host.Engine.Shrink(service, 100);
        host.Engine.Fault(service, at, permanent: false, first: true);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "an instant cut at a file shut just then", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"crowd\" }")));
        Assert.False(error, answer);
        Assert.Equal([top.Trace.ToString()], Refs(answer));
        Assert.Contains(StallNote(at, SpanScanStop.Fault), answer);
        Assert.DoesNotContain(CutNote(at), answer);
        // The window's top, then the page at the instant and that page asked again: each cuts the
        // instant, and each is held by the file.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal([500, 500, 500], asked.Select(static a => a.Limit));
        Assert.All(asked, static a => Assert.True(a.InstantCut));
        Assert.All(asked, static a => Assert.Equal(SpanScanStop.Fault, a.StoppedBy));
    }

    /// <summary>
    /// An instant above the cursor a call goes on from, in the cursor's own millisecond, that the
    /// largest page cuts: three traces of 100 matching spans written there after the call before
    /// passed it, on pages that hand over a hundredth of what the executor asks for. Its traces are
    /// above the cursor — an earlier answer's —, and no page under the cursor gets past them: the
    /// search stops at the cursor and says so, and hands on no cursor. It does not go on under the
    /// instant, as it does under an instant cut at the cursor: the boundary would move up to it, and
    /// a call that stopped then would hand on a cursor above rows an earlier answer sent.
    /// </summary>
    [Fact]
    public async Task AnInstantTheLargestPageCutsAboveTheCursorACallGoesOnFrom_StopsTheSearchAtTheCursor()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(450));
        long at = t0 + 600_000L, mark = t0 + 300_000L;
        var over  = One(service, "crowd", t0 + 5 * Ms);
        var first = One(service, "crowd", at);
        var last  = One(service, "crowd", mark);
        var under = One(service, "crowd", t0 - 10 * Ms);
        McpTraceTesting.Write(host, over, first, last, under);
        host.Engine.Shrink(service, 100);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "an instant cut above the cursor", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", 3));
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(error, answer);
        Assert.Equal([over.Trace.ToString(), first.Trace.ToString(), last.Trace.ToString()], Refs(answer));
        string cursor = Regex.Match(answer, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
        Assert.NotEmpty(cursor);

        McpTraceTesting.Write(host, [.. Crowd(service, at, traces: 3, each: 100).Spans]);
        int pages = host.Engine.AskedFor(service).Count;
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Empty(Refs(next));
        Assert.Contains(StallNote(mark, SpanScanStop.Limit), next);
        Assert.DoesNotContain(CutNote(at), next);
        Assert.DoesNotContain("cursor=", next);
        Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", next);
        // The cursor's millisecond at each size up to the largest, each cut at the instant above it.
        var asked = host.Engine.AskedFor(service).Skip(pages).ToList();
        Assert.Equal([500, 2_000, 8_000, 10_000], asked.Select(static a => a.Limit));
        Assert.All(asked, a => Assert.Equal(at, a.Floor));
        Assert.All(asked, static a => Assert.True(a.InstantCut));
    }

    /// <summary>
    /// Two instants the largest page cuts — three traces of 100 matching spans at each, on pages
    /// that hand over a hundredth of what the executor asks for: the largest, 100, and as many again
    /// of the instant —, I1 0.6 ms past t0 and I2 19.7 ms under it; a match 5 ms above I1, four
    /// between the two a millisecond apart from 1 ms under t0, and one 30 ms under t0. The search
    /// sends the traces of each instant the largest page met, and goes on strictly under each.
    /// <paramref name="limit"/> rows a call: 50 read the window in one call, whose answer names both
    /// instants, not the last alone; 7 end the first call between the two, naming I1, and the
    /// second, which cuts I2, names it and says too that an earlier answer named one.
    /// </summary>
    [Theory]
    [InlineData(50, 460)]
    [InlineData(7, 465)]
    public async Task TwoInstantsTheLargestPageCuts_AreEachNamed_ByTheAnswerThatReachesIt_AndSaidAgainByEveryLaterOne(int limit, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        long i1 = t0 + 600_000L, i2 = t0 - 20 * Ms + 300_000L;
        var (first, firstTraces) = Crowd(service, i1, traces: 3, each: 100);
        var (second, secondTraces) = Crowd(service, i2, traces: 3, each: 100);
        var over  = One(service, "crowd", t0 + 5 * Ms);
        McpTraceTesting.Span[] between = [.. Enumerable.Range(1, 4).Select(k => One(service, "crowd", t0 - k * Ms))];
        var under = One(service, "crowd", t0 - 30 * Ms);
        McpTraceTesting.Write(host, [.. first, .. second, over, .. between, under]);
        host.Engine.Shrink(service, 100);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"two instants cut, {limit} a call", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", limit)), static answer =>
        {
            Assert.DoesNotContain("could not move past", answer);
            Assert.DoesNotContain("read short", answer);
            Assert.DoesNotContain("passed over", answer);
            Assert.DoesNotContain("not in these results", answer);
        });

        // Each trace once, in order: the match above, the traces of I1 the largest page met — 200
        // spans of 100 each are two of them at least —, highest id first, the four between, those
        // of I2, the match under.
        List<string> refs = [.. answers.SelectMany(Refs)];
        var crowd1 = firstTraces.ConvertAll(static t => t.ToString()).ToHashSet();
        var crowd2 = secondTraces.ConvertAll(static t => t.ToString()).ToHashSet();
        var met1 = refs.FindAll(crowd1.Contains);
        var met2 = refs.FindAll(crowd2.Contains);
        Assert.InRange(met1.Count, 2, 3);
        Assert.InRange(met2.Count, 2, 3);
        Assert.Equal(
            [over.Trace.ToString(), .. met1.Distinct().OrderDescending(StringComparer.Ordinal), .. between.Select(static b => b.Trace.ToString()),
             .. met2.Distinct().OrderDescending(StringComparer.Ordinal), under.Trace.ToString()],
            refs);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        var asked = host.Engine.AskedFor(service);
        if (limit == 50)
        {
            // One call: the window's top, cut at I1; I1 at each size up to the largest — 60 traces
            // at first, for 50 rows —, the last one cut too; under I1, a page that moves to I2, cut
            // there; I2 again at the largest size, cut; under I2. Its answer names both instants, in
            // one note.
            string answer = Assert.Single(answers);
            Assert.Contains(CutsNote(i1, i2), answer);
            Assert.DoesNotContain(CutNote(i1), answer);
            Assert.DoesNotContain(CutNote(i2), answer);
            Assert.DoesNotContain(CutBefore, answer);
            Assert.Equal([600, 600, 2_400, 9_600, 10_000, 10_000, 10_000, 10_000], asked.Select(static a => a.Limit));
            Assert.Equal([true, true, true, true, true, true, true, false], asked.Select(static a => a.InstantCut));
            Assert.Equal([i1 - 1, t0 - 19 * Ms, i2 - 1], asked.Skip(5).Select(static a => a.ToNano));
            return;
        }
        // Two calls: the first ends between the two, and names I1 alone; the second cuts I2, names
        // it, and says too that an earlier answer named one — whatever it meets itself.
        Assert.Equal(2, answers.Count);
        Assert.Contains(CutNote(i1), answers[0]);
        Assert.DoesNotContain(CutBefore, answers[0]);
        Assert.DoesNotContain(McpTraceTesting.Stamp(i2), answers[0]);
        Assert.Contains(CutNote(i2), answers[1]);
        Assert.Contains(CutBefore, answers[1]);
        Assert.DoesNotContain(McpTraceTesting.Stamp(i1), answers[1]);
        Assert.Equal([500, 500, 2_000, 8_000, 10_000, 10_000, 500, 500, 2_000, 8_000, 10_000, 10_000], asked.Select(static a => a.Limit));
    }

    /// <summary>
    /// An instant the largest page cuts — three traces of 100 matching spans 0.6 ms past t0, on pages
    /// that hand over a hundredth of what the executor asks for — under <paramref name="above"/>
    /// one-span matches, read with the smallest answer budget, which holds 21 rows of these. The
    /// first call reads through the instant, and the size budget cuts its answer. Under 25, above
    /// the instant: that answer does not name it — none of its rows reach it —, nor does its cursor,
    /// above it, carry it; the second call meets the instant again, and its answer, which shows its
    /// traces, names it, and no earlier one. Under 19, among the instant's traces: that answer names
    /// it, and its cursor carries it; the second call goes on inside the instant, cut again, names
    /// it, and says too that an earlier answer named one.
    /// </summary>
    [Theory]
    [InlineData(25, 470)]
    [InlineData(19, 475)]
    public async Task AnInstantTheLargestPageCuts_InAnAnswerTheSizeBudgetCuts_IsNamedByTheAnswerWhoseRowsReachIt(int above, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        long at = t0 + 600_000L;
        var (spans, traces) = Crowd(service, at, traces: 3, each: 100);
        var crowd = traces.ConvertAll(static t => t.ToString()).ToHashSet();
        McpTraceTesting.Span[] over = [.. Enumerable.Range(1, above).Select(k => One(service, "crowd", t0 + (10 + k) * Ms))];
        var under = One(service, "crowd", t0 - 10 * Ms);
        McpTraceTesting.Write(host, [.. spans, .. over, under]);
        host.Engine.Shrink(service, 100);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"an instant cut, {above} over it, the size budget cut", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
            Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", 50)), static _ => { });
            Assert.Equal(2, answers.Count);
            Assert.Contains("\nmore: the answer reached its size budget. call again with the same arguments and cursor=", answers[0]);
            Assert.Contains(CutNote(at), answers[1]);
            Assert.DoesNotContain(CutBefore, answers[0]);
            if (above == 25)
            {
                Assert.DoesNotContain(Refs(answers[0]), crowd.Contains);
                Assert.DoesNotContain("more matching spans start", answers[0]);
                Assert.DoesNotContain(CutBefore, answers[1]);
            }
            else
            {
                Assert.Contains(Refs(answers[0])[^1], crowd);
                Assert.Contains(CutNote(at), answers[0]);
                Assert.Contains(CutBefore, answers[1]);
            }
            // Every row once, in order: those above, the instant's traces the largest page met,
            // highest id first, the match under.
            List<string> refs = [.. answers.SelectMany(Refs)];
            var met = refs.FindAll(crowd.Contains);
            Assert.InRange(met.Count, 2, 3);
            Assert.Equal(
                [.. over.Reverse().Select(static s => s.Trace.ToString()), .. met.Distinct().OrderDescending(StringComparer.Ordinal), under.Trace.ToString()],
                refs);
            Assert.EndsWith("\nend of results\n", answers[^1]);
        }
        finally
        {
            using var back = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 8_000 });
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }
    }

    /// <summary>
    /// A STOP OF THE FILTER WHILE A TRACE READ WHOLE WAITS TO BE SENT LEAVES IT UNDER THE CURSOR. W at the
    /// top, nine one-span traces a millisecond apart under it; as the page that meets them all reads W, a
    /// span of W is written 10 ms under it, under the nine: W, read and placed there, waits while they are
    /// read and sent. Every match costs a millisecond (<see cref="MatchBudgetForTest"/>): the page's ten,
    /// W's read two, then one a trace — the fifth one's read is the 17th match, past a limit of 16. The
    /// answer sends four, and its cursor stands under the fourth, above W, which the call that goes on meets
    /// by its new span, reads and sends last. A cursor handed on under W would lose the five above it; one
    /// with W sent would send it twice.
    /// </summary>
    [Fact]
    public async Task AStopOfTheFilterWhileATraceReadWholeWaitsToBeSent_LeavesItUnderTheCursor_AndTheNextCallSendsIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long top = McpTraceTesting.Ago(TimeSpan.FromMinutes(495));
        var waits   = One(service, "GET /", top);
        var between = Enumerable.Range(1, 9).Select(k => One(service, "GET /" + k, top - k * Ms)).ToList();
        McpTraceTesting.Write(host, [waits, .. between]);
        host.Engine.OnRead(waits.Trace, () => McpTraceTesting.Write(host,
            new McpTraceTesting.Span(waits.Trace, McpTraceTesting.NewSpanId(), service, "GET /early", top - 10 * Ms) { Parent = waits.Id }));
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "a trace waits as the filter stops", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(top, ("filter", "{ name =~ \"GET.*\" }"));

        (string Text, bool IsError) first, next;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(16), TimeSpan.FromMilliseconds(1)))
        {
            first = await McpTraceTesting.Call(client, "traces_search", args);
            next  = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", Regex.Match(first.Text, @"cursor=(\S+)").Groups[1].Value)]);
        }

        Assert.False(first.IsError, first.Text);
        Assert.Equal(between.Take(4).Select(static s => s.Trace.ToString()), Refs(first.Text));
        Assert.Contains(McpTraceMatchBudgetTests.PartNote + "The regular expressions of this query ran longer than 16 ms in all, over 17 matches",
                        first.Text);
        Assert.False(next.IsError, next.Text);
        Assert.Equal([.. between.Skip(4).Select(static s => s.Trace.ToString()), waits.Trace.ToString()], Refs(next.Text));
        Assert.EndsWith("\nend of results\n", next.Text);
        var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString());
        Assert.Equal(["OK", "Trimmed"], statuses.Order(StringComparer.Ordinal));
    }

    /// <summary>The note of a call that went on under an instant the largest page cut at <paramref name="at"/>, and under no other.</summary>
    internal static string CutNote(long at) =>
        $"\nnote: more matching spans start at {McpTraceTesting.Stamp(at)} UTC than the largest page reads — about 20 000 —, so traces with a " +
        "matching span at that instant may be missing from these results; the search goes on below it. Narrow the filter, by service, status, " +
        "duration or an attribute, to read them all.\n";

    /// <summary>The note of a call that went on under each of several instants the largest page cut, <paramref name="instants"/>, highest first.</summary>
    internal static string CutsNote(params long[] instants) =>
        $"\nnote: more matching spans start than the largest page reads — about 20 000 — at each of {instants.Length} instants: " +
        string.Join(", ", instants.Select(McpTraceTesting.Stamp)) + " UTC. Traces with a matching span at them may be missing from these " +
        "results; the search goes on below each. Narrow the filter, by service, status, duration or an attribute, to read them all.\n";

    /// <summary>The note of every later call of a search an answer of which named an instant it could not show whole.</summary>
    internal const string CutBefore =
        "\nnote: an earlier answer of this search named one or more instants at which more matching spans start than the largest page " +
        "reads; traces with a matching span at them may be missing from the results of this search.\n";

    /// <summary>
    /// <paramref name="lost"/>: on a store that says every page is unreadable — one that lost a part
    /// of its files —, which a search says too: the trace passed over is said to be all the same.
    /// </summary>
    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 65)]
    public async Task ASpanWrittenAboveTheCursorBetweenTwoPages_IsSaidToBePassedOver(bool lost, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        if (lost) host.Engine.LoseRegion(service);
        // 600 spans that do not match, half a millisecond past each whole one, and a page budget of
        // 400 of them: the first page asks its filter about the newest 400 or so, and stops at the
        // start of one of them — the top of the next part of the store it would read —; the second
        // page is asked up to the millisecond above it, and reads the rest. The band between was
        // the first page's, and is not sent again.
        McpTraceTesting.Write(host, Noise(service, t0 + Ms / 2, 600));
        host.Engine.Budget(service, 400);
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
        var pages = host.Engine.AskedFor(service);
        Assert.Equal(2, pages.Count);
        Assert.Equal(SpanScanStop.Budget, pages[0].StoppedBy);
        Assert.NotNull(late);
        Assert.DoesNotContain(late.Trace.ToString(), answer);
        Assert.Contains("note: a part of the window was passed over by the scan; some traces in it may be missing from these results.", answer);
        Assert.Equal(lost, answer.Contains(
            "\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n", StringComparison.Ordinal));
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
        // A trace with a matching span at each end — its root at t0, a failed child 600 ms later —
        // under a one-span match, on pages that hand over two selected spans (Shrink 250): a page
        // from the top holds the match above and the child, and meets the trace by its child alone;
        // read whole, the trace stands at its root, under that page's floor, and waits for the page
        // that reaches it. Another one-span match lies between the two, that page's floor; and one
        // more matching span of the trace lies outside the window, which is not the search's.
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
        host.Engine.Shrink(service, 250);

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
        // The pages: the first call's one; the second call's two — the first meets the trace by its
        // child and stops at the match between, the second meets it by its root and sends that
        // match —; the third call's one, which sends the trace.
        Assert.Equal(4, host.Engine.AskedFor(service).Count);
    }

    [Fact]
    public async Task ATraceAnEarlierCallSent_WhoseSpansStraddleTwoOfItsPages_IsNotSentAgainByTheNext_NorSaidToBePassedOver()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(90));
        // Two milliseconds, each with a one-span match a quarter past it and a span of trace T half
        // past it: T's root in the upper one, over U; T's child in the lower one, over V. Pages hand
        // over two selected spans (Shrink 250), so T's spans straddle two pages of the first call:
        // its first page holds T's root and U, and meets T by its root alone — read whole, T stands
        // at its child, that page's floor, and waits —; its second page holds T's child and V, and
        // sends T, the call's second row.
        var u = One(service, "match", t0 + 10 * Ms + Ms / 4);
        var v = One(service, "match", t0 + 5 * Ms + Ms / 4);
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, u, v,
            new McpTraceTesting.Span(trace, root, service, "match", t0 + 10 * Ms + Ms / 2),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 + 5 * Ms + Ms / 2) { Parent = root });
        host.Engine.Shrink(service, 250);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "straddling", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // Two rows a call. The next call's page is asked up to the millisecond above the cursor —
        // T's place, its child's start —, so it reads again a band the first call read, and meets
        // T by its child alone, at the cursor: T was sent, and is neither sent again nor said to be
        // passed over. T is placed by its earliest span, and no page of any call places it
        // elsewhere.
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 2)),
            static answer => Assert.DoesNotContain("passed over", answer));
        List<string> shown = [.. answers.SelectMany(Refs)];
        Assert.Equal([u.Trace.ToString(), trace.ToString(), v.Trace.ToString()], shown);
        Assert.Equal(2, answers.Count);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        string row = Assert.Single(answers.SelectMany(Rows), l => l.StartsWith(trace.ToString(), StringComparison.Ordinal));
        Assert.Matches($@"^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 10 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", row);
        // The first call's two pages, and the next call's one.
        Assert.Equal(3, host.Engine.AskedFor(service).Count);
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
        // traces and no further — as many as POST /api/traces/query reads —: its scan then hands over
        // the instant whole and the match under it, and the executor still cuts the instant. None of
        // them is sent: the page does not say which of the instant it left out. Nothing under them
        // is sent.
        McpTraceTesting.Span[] crowd = [.. Enumerable.Range(0, 1_001).Select(_ => One(service, "crowd", t0))];
        var below = One(service, "crowd", t0 - 10 * Ms);
        McpTraceTesting.Write(host, [.. crowd, below]);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a crowd at one instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"crowd\" }")));
        Assert.False(error, answer);
        Assert.StartsWith("0 traces · ", answer);
        Assert.Contains(StallNote(t0, SpanScanStop.Limit), answer);
        // Nothing says a file is lost.
        Assert.DoesNotContain("in files that could not be read", answer);
        // Not "none in this window": the window was not read below that instant.
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);
        Assert.DoesNotContain("cursor=", answer);
        // The window's top, then the instant at each size up to the largest: no page more.
        Assert.Equal([500, 500, 2_000, 8_000, 10_000], host.Engine.AskedFor(service).Select(static a => a.Limit));
    }

    [Fact]
    public async Task MoreSpansToTestWithinAMillisecondThanAPageTests_StopTheSearchThere_NotAskedLarger_AndTheAnswerSaysHowToPassThem()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(415));
        // A match 10 ms under t0, and 1 000 spans that do not match within the half millisecond
        // above it; a page budget of 300 of them. The first page asks its filter about some 300 of
        // the newest and stops at the top of the next part of the store it would read, inside that
        // half millisecond. The next, asked up to the millisecond above, asks about the same ones,
        // and stops there again: no larger page has more budget, and it is not asked one. The
        // answer says why, and how to pass them.
        var needle = One(service, "needle", t0 - 10 * Ms);
        McpTraceTesting.Write(host, needle);
        McpTraceTesting.Write(host, Noise(service, t0 + Ms / 2_000, 1_000, step: Ms / 2_000));
        host.Engine.Budget(service, 300);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a budget spent within a millisecond", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"needle\" }")));
        Assert.False(error, answer);
        var asked = host.Engine.AskedFor(service);
        Assert.Equal([500, 500], asked.Select(static a => a.Limit));
        Assert.All(asked, static a => Assert.Equal(SpanScanStop.Budget, a.StoppedBy));
        long at = asked[0].Floor;
        Assert.Equal(at, asked[1].Floor);
        Assert.InRange(at, t0 + 1, t0 + Ms / 2);
        Assert.StartsWith("0 traces · ", answer);
        Assert.Contains(StallNote(at, SpanScanStop.Budget), answer);
        Assert.DoesNotContain("in files that could not be read", answer);
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);

        // The advice holds: a window that ends a millisecond before that instant is read out.
        var (under, underError) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(at - Ms)), ("filter", "{ name = \"needle\" }"));
        Assert.False(underError, under);
        Assert.Equal([needle.Trace.ToString()], Refs(under));
        Assert.DoesNotContain("note:", under);
        Assert.EndsWith("\nend of results\n", under);
    }

    /// <summary>
    /// 1 001 matching traces at one instant, as above, on a store that says the call's first page
    /// is unreadable (<paramref name="everyPage"/> false), or every page — a store that lost a part
    /// of its files, or could not load one at start, says so of every page until a restart.
    /// </summary>
    [Theory]
    [InlineData(false, 280)]
    [InlineData(true, 295)]
    public async Task AStopAtACrowdedMillisecond_AfterPagesSaidToBeUnreadable_SaysHowToPassIt_AndTheUnreadablePartApart(bool everyPage, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // A part of the store that cannot be read at all holds no floor (Д1): the pages read on
        // under it, and only the crowd holds them — as the last page's scan says, whether it was
        // said to be unreadable or not. The answer says how to pass the crowd, and the unreadable
        // part apart.
        McpTraceTesting.Span[] crowd = [.. Enumerable.Range(0, 1_001).Select(_ => One(service, "crowd", t0))];
        McpTraceTesting.Write(host, crowd);
        host.Engine.LoseRegion(service, page: everyPage ? -1 : 0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"unreadable over a crowd, every page: {everyPage}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"crowd\" }")));
        Assert.False(error, answer);
        Assert.Contains("\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n", answer);
        Assert.Contains(StallNote(t0, SpanScanStop.Limit), answer);
        Assert.Equal([500, 500, 2_000, 8_000, 10_000], host.Engine.AskedFor(service).Select(static a => a.Limit));

        // The advice holds: a window that ends a millisecond before the instant is read out.
        var (under, underError) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 - Ms)), ("filter", "{ name = \"crowd\" }"));
        Assert.False(underError, under);
        Assert.DoesNotContain("could not move past", under);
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
        // past the crowd, and is asked again larger, up to the largest, until the search stops
        // there; each meets the three, and none of them reads a trace.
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
        string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n").Groups[1].Value;
        Assert.NotEmpty(cursor);

        int reads = host.Engine.Reads, pages = host.Engine.AskedFor(service).Count;
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Empty(Refs(next));
        Assert.Contains(StallNote(t0, SpanScanStop.Limit), next);
        Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", next);
        // The first page, which moves, and four that cannot: the same size, then 200, 800 and
        // 1 000 traces.
        Assert.Equal([500, 500, 2_000, 8_000, 10_000], host.Engine.AskedFor(service).Skip(pages).Select(static a => a.Limit));
        Assert.Equal(3, host.Engine.Reads - reads);
    }

    /// <summary>
    /// A stored file that every page meets at t0 and the store could not read just then — a merge
    /// handing it over, a mount that blinked —: its top is the page's floor (Д1,
    /// <see cref="SpanScanStop.Fault"/>), whatever the page's size, while the fault lasts. The page
    /// that cannot move past it is asked again once, as it was, as the engine bids: the next read
    /// usually opens the file. <paramref name="heals"/>: it does, before that page.
    /// </summary>
    [Theory]
    [InlineData(false, 250)]
    [InlineData(true, 410)]
    public async Task AStoredFileThatCouldNotBeReadJustThen_HoldsThePagesFloor_IsAskedAgainOnce_AndStopsTheSearchWhileItHolds(
        bool heals, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // A match above the file and one under it.
        var top   = One(service, "match", t0 + 5 * Ms);
        var under = One(service, "match", t0 - 10 * Ms);
        McpTraceTesting.Write(host, top, under);
        host.Engine.Fault(service, t0, permanent: false);
        if (heals) host.Engine.Before(service, page: 2, _ => host.Engine.Fault(service, long.MinValue, permanent: false));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"a file shut just then, heals {heals}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"));
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(error, answer);
        // The first page sends the match above the file; the second cannot move past it, and is
        // asked again as it was — not larger: a larger page meets the same file. Nothing says a
        // part of the window is lost: the file is not.
        Assert.Equal([500, 500, 500], host.Engine.AskedFor(service).Select(static a => a.Limit));
        Assert.DoesNotContain("in files that could not be read", answer);
        if (heals)
        {
            // Asked again, the file reads: the search goes on under it.
            Assert.Equal([top.Trace.ToString(), under.Trace.ToString()], Refs(answer));
            Assert.DoesNotContain("note:", answer);
            Assert.EndsWith("\nend of results\n", answer);
            return;
        }
        Assert.Equal([top.Trace.ToString()], Refs(answer));
        Assert.Contains(StallNote(t0, SpanScanStop.Fault), answer);

        // A row was sent before the stop: the answer hands on a cursor where the search stopped,
        // so that calling again does not send it again. The call that goes on from there meets the
        // stop at once and moves nowhere — asked again once —: no cursor, and not "end of results":
        // the window under that instant was not read.
        string cursor = Regex.Match(answer, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
        Assert.NotEmpty(cursor);
        int pages = host.Engine.AskedFor(service).Count;
        var (again, againError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(againError, again);
        Assert.Equal(2, host.Engine.AskedFor(service).Count - pages);
        Assert.Empty(Refs(again));
        Assert.Contains(StallNote(t0, SpanScanStop.Fault), again);
        Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", again);
        Assert.DoesNotContain("cursor=", again);

        // No window passes the file, and the answer does not say one would: a window narrowed to end
        // a millisecond before it reaches into its time, and its first page stops at its own top —
        // the file's top or the page's, the lower (Д1) —, is asked again once, and the search
        // stops there, with the match under the file unread.
        pages = host.Engine.AskedFor(service).Count;
        var (narrow, narrowError) = await McpTraceTesting.Call(client, "traces_search",
            [("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 - Ms)), ("filter", "{ name = \"match\" }")]);
        Assert.False(narrowError, narrow);
        Assert.Equal(2, host.Engine.AskedFor(service).Count - pages);
        Assert.Empty(Refs(narrow));
        Assert.Contains(StallNote(t0 - Ms, SpanScanStop.Fault), narrow);
        Assert.DoesNotContain("narrow the window", narrow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cursor=", narrow);
        Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", narrow);

        // The advice holds: once the file reads, the same call goes on under it, and sends nothing
        // twice.
        host.Engine.Fault(service, long.MinValue, permanent: false);
        var (later, laterError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(laterError, later);
        Assert.Equal([under.Trace.ToString()], Refs(later));
        Assert.DoesNotContain("note:", later);
        Assert.EndsWith("\nend of results\n", later);
    }

    /// <summary>
    /// Two stored files the store could not read just then, one under the other. The page held by
    /// the first is asked again once, and moves: the first file reads by then, and the page meets the
    /// second. The page held by the second is asked again once too — a call asks a page again once
    /// after each page that moves, not once a call —, and the second reads by then.
    /// </summary>
    [Fact]
    public async Task AStoredFileThatCouldNotBeReadJustThen_UnderAPageThatMovedPastAnother_IsAskedAgainOnceToo()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(435));
        long second = t0 - 75 * Ms;
        // A match above the first file, at t0; one between the two; one under the second.
        var top   = One(service, "match", t0 + 5 * Ms);
        var mid   = One(service, "match", t0 - 50 * Ms);
        var under = One(service, "match", t0 - 100 * Ms);
        McpTraceTesting.Write(host, top, mid, under);
        host.Engine.Fault(service, t0, permanent: false);
        host.Engine.Before(service, page: 2, _ =>
        {
            host.Engine.Fault(service, second, permanent: false);
            host.Engine.Before(service, page: 4, _ => host.Engine.Fault(service, long.MinValue, permanent: false));
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "two files shut just then, one under the other", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([top.Trace.ToString(), mid.Trace.ToString(), under.Trace.ToString()], Refs(answer));
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        // The window's top, held by the first file; the page at it, held again; that page asked
        // again, held by the second; the page at the second, held again; that page asked again,
        // which reads the window out.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal([500, 500, 500, 500, 500], asked.Select(static a => a.Limit));
        Assert.Equal(
            [SpanScanStop.Fault, SpanScanStop.Fault, SpanScanStop.Fault, SpanScanStop.Fault, SpanScanStop.None],
            asked.Select(static a => a.StoppedBy));
        Assert.Equal([t0, t0, second, second, long.MinValue], asked.Select(static a => a.Floor));
    }

    [Fact]
    public async Task AStoredFileThatCannotBeReadAtAll_HoldsNoFloor_TheSearchReadsOnUnderIt_AndSaysAPartIsMissing()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(170));
        // A match above a stored file every page meets at t0 and the store takes as lost or
        // corrupt, and one under it. No later read makes the file good, and nothing under it is
        // waiting to be read: its top holds no floor (Д1), and one page reads the window out —
        // both matches, and the file said to be a part not read.
        var top   = One(service, "match", t0 + 5 * Ms);
        var under = One(service, "match", t0 - 10 * Ms);
        McpTraceTesting.Write(host, top, under);
        host.Engine.Fault(service, t0, permanent: true);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "an unreadable file", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([top.Trace.ToString(), under.Trace.ToString()], Refs(answer));
        Assert.Contains("\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n", answer);
        Assert.DoesNotContain("could not move past", answer);
        Assert.EndsWith("\nend of results\n", answer);
        Assert.Single(host.Engine.AskedFor(service));
    }

    /// <summary>
    /// Matches over a stored file that every page meets at t0 and the store cannot read just then,
    /// for the whole test — asked again once, it holds: two, which fill a first call of two, so that
    /// the second sends none and meets the stop; or 25, which a first
    /// call of 30 sends all of before it meets the stop, under the smallest answer budget, which
    /// holds 21 of them — so that the answer that says where the search stopped is cut, the next
    /// one sends the rest, says it again and hands on a cursor where it stopped, and the one after
    /// that meets the stop at once.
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
        host.Engine.Fault(service, t0, permanent: false);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a stop under the rows", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        if (smallestBudget)
            using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
                Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", limit)),
                static answer => Assert.DoesNotContain("passed over", answer));
            Assert.Equal(smallestBudget ? 3 : 2, answers.Count);
            Assert.Equal([.. over.Reverse().Select(static s => s.Trace.ToString())], answers.SelectMany(Refs));

            string stop = StallNote(t0, SpanScanStop.Fault);
            if (smallestBudget)
            {
                // Cut by the size budget after 21 rows, the answer says where the search stopped
                // under the rows it did not send, and hands on a cursor to them. The next sends
                // the four and meets the stop: it hands on a cursor there, so that calling again
                // does not send them again.
                Assert.Equal(21, Refs(answers[0]).Count);
                Assert.Contains(stop, answers[0]);
                Assert.Contains("\nmore: the answer reached its size budget. call again with the same arguments and cursor=", answers[0]);
                Assert.Equal(4, Refs(answers[1]).Count);
                Assert.Contains(stop, answers[1]);
                Assert.Matches(@"\nmore: call again with the same arguments and cursor=\S+\n$", answers[1]);
            }
            else
            {
                Assert.DoesNotContain(stop, answers[0]);
                Assert.Matches(@"\nmore: call again with the same arguments and cursor=\S+\n$", answers[0]);
            }
            // Not "end of results", and not "no traces match": the window under t0 was not read.
            Assert.Empty(Refs(answers[^1]));
            Assert.Contains(stop, answers[^1]);
            Assert.EndsWith("\nThe search stopped at that instant: the window below it was not read.\n", answers[^1]);
            Assert.DoesNotContain("cursor=", answers[^1]);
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
        // at 350, K at 100; pages that hand over one matching span each. The first page hands over
        // J's span at 900 and stops at its span at 400 — J's place, where its read puts it —, so J
        // waits. Then J's root is written at 300, and the second page, asked up to 400, meets J
        // there and reads it at 300, under its floor at H: J waits again. The third sends H, the
        // fourth J. Were the first page's read of J kept, J would go out at 400 after H at 350, and
        // the cursor — at J, at 400 — would have the next call send H again.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        var h    = One(service, "match", t0 + 350 * Ms);
        var k    = One(service, "match", t0 + 100 * Ms);
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 900 * Ms) { Parent = root },
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 400 * Ms) { Parent = root },
            h, k);
        host.Engine.Shrink(service, 500);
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
        // X, Y and Z come once each, and in that order. The answer that sends Y says its read was
        // short; no other says anything.
        var (x, y, z) = WriteXYZ(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"placed above by its read, {limit} a call", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", limit)), static _ => { });
        Assert.Equal([x.Trace.ToString(), y.ToString(), z.Trace.ToString()], answers.SelectMany(Refs));
        Assert.Equal(limit == 1 ? 3 : 2, answers.Count);
        Assert.EndsWith("\nend of results\n", answers[^1]);
        foreach (string answer in answers)
            if (Refs(answer).Contains(y.ToString())) Assert.Contains(ShortNote(y), answer);
            else Assert.DoesNotContain("note:", answer);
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
        // once, from the call that shows it, and that answer alone says its read was short.
        var over = Enumerable.Range(1, above).Select(k => One(service, "match", t0 + (700 + k) * Ms)).ToArray();
        McpTraceTesting.Write(host, over);
        var (x, y, z) = WriteXYZ(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"cut with {above} over a row placed above", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
            Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 30)), static _ => { });
            Assert.Equal(2, answers.Count);
            List<string> first = [.. over.Reverse().Select(static s => s.Trace.ToString()), x.Trace.ToString()];
            List<string> second = [z.Trace.ToString()];
            if (above == 19) first.Add(y.ToString());
            else second.Insert(0, y.ToString());
            Assert.Equal(first, Refs(answers[0]));
            Assert.Contains("\nmore: the answer reached its size budget. call again with the same arguments and cursor=", answers[0]);
            Assert.Equal(second, Refs(answers[1]));
            Assert.EndsWith("\nend of results\n", answers[^1]);
            var (shows, other) = above == 19 ? (answers[0], answers[1]) : (answers[1], answers[0]);
            Assert.Contains(ShortNote(y), shows);
            Assert.DoesNotContain("note:", other);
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
        // after W, of the higher id —, not at its root, where it would go before W; and the answer
        // says its read was short.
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
        if (leftOut) Assert.Contains(ShortNote(s), answer);
        else         Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        // The row is the root's either way.
        Assert.Matches($@"(?m)^{s}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 700 * Ms))}\s", answer);
    }

    [Theory]
    [InlineData(false, 357)]
    [InlineData(true, 359)]
    public async Task ARowWhoseReadLacksASpanThePageMet_ThoughMatchesWrittenSinceMakeUpTheCount_IsSaidToBeShort(bool rootLost, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // X at 500 ms past t0, W at 450, Z at 100; S of a root and a child, both matching, both met
        // by the page. S's read leaves one of them out, and matches of S written as it is read —
        // after the scan — make up the count: the read has as many matches where the page met S's
        // as the page met.
        //   The child lost — S's root at 700, its child at 300, a match written at 600: the read
        // has the row's own span, but places S at 600, above W's 450, where the page met it. The
        // root lost — S's root at 400, its child at 350, matches written at 450 and 460: the read
        // places S at its child, under where the page met it, but has not the span of the row.
        // Short either way, and said to be; S stands no higher than the page met it, after W.
        var x = One(service, "match", t0 + 500 * Ms);
        var z = One(service, "match", t0 + 100 * Ms);
        var one = McpTraceTesting.NewTraceId();
        var two = McpTraceTesting.NewTraceId();
        var (w, s) = string.CompareOrdinal(one.ToString(), two.ToString()) > 0 ? (one, two) : (two, one);
        var root = McpTraceTesting.NewSpanId();
        long rootAt  = t0 + (rootLost ? 400 : 700) * Ms;
        long childAt = t0 + (rootLost ? 350 : 300) * Ms;
        McpTraceTesting.Write(host, x, z,
            new McpTraceTesting.Span(w, McpTraceTesting.NewSpanId(), service, "match", t0 + 450 * Ms),
            new McpTraceTesting.Span(s, root, service, "match", rootAt),
            new McpTraceTesting.Span(s, McpTraceTesting.NewSpanId(), service, "match", childAt) { Parent = root });
        host.Engine.LeaveOut(s, rootLost ? rootAt : childAt);
        long[] since = rootLost ? [t0 + 450 * Ms, t0 + 460 * Ms] : [t0 + 600 * Ms];
        host.Engine.OnRead(s, () => McpTraceTesting.Write(host,
            [.. since.Select(at => new McpTraceTesting.Span(s, McpTraceTesting.NewSpanId(), service, "match", at) { Parent = root })]));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"made up by matches written since, root lost: {rootLost}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([x.Trace.ToString(), w.ToString(), s.ToString(), z.Trace.ToString()], Refs(answer));
        // The row is made of what the read returned, the matches written since among them: the
        // root's with the match at 600, or the child's — the root gone — with those at 450 and 460.
        var (shownAt, matches) = rootLost ? (childAt, 3) : (rootAt, 2);
        Assert.Matches($@"(?m)^{s}\s+{Regex.Escape(McpTraceTesting.Stamp(shownAt))}\s+10 ms\s+{service}\s+match\s+ok\s+{matches}\s+{service}$", answer);
        Assert.Contains(ShortNote(s), answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    /// <summary>
    /// X's root at 500.2 ms past <paramref name="t0"/>, and 96 children of it from 600 to 695. J's
    /// root at 500.5 and its child at 430, a read of J by id leaving the child out. I's root at 450
    /// and its child at 375.05. All of them match.
    /// </summary>
    private (McpTraceTesting.Span X, TraceId J, TraceId I) WriteXJI(string service, long t0)
    {
        var x = One(service, "match", t0 + 500 * Ms + Ms / 5);
        TraceId j;
        do j = McpTraceTesting.NewTraceId(); while (string.CompareOrdinal(j.ToString(), x.Trace.ToString()) <= 0);
        var i     = McpTraceTesting.NewTraceId();
        var jRoot = McpTraceTesting.NewSpanId();
        var iRoot = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x,
            new McpTraceTesting.Span(j, jRoot, service, "match", t0 + 500 * Ms + Ms / 2),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = jRoot },
            new McpTraceTesting.Span(i, iRoot, service, "match", t0 + 450 * Ms),
            new McpTraceTesting.Span(i, McpTraceTesting.NewSpanId(), service, "match", t0 + 375 * Ms + Ms / 20) { Parent = iRoot });
        McpTraceTesting.Write(host,
            [.. Enumerable.Range(0, 96).Select(k => new McpTraceTesting.Span(x.Trace, McpTraceTesting.NewSpanId(), service, "match", t0 + (600 + k) * Ms) { Parent = x.Id })]);
        host.Engine.LeaveOut(j, t0 + 430 * Ms);
        return (x, j, i);
    }

    [Fact]
    public async Task ARowItsReadPlacesAboveWhereItsPageMetIt_AtTheCursorACallGoesOnFrom_IsNamed()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(270));
        // A row a call; pages that hand over 100 matching spans each. The first call's page hands
        // over X's 96 children, J's root, X's root, I's root and J's child at 430, and stops at I's
        // child: it meets I by its root and puts I before J, met by its child at 430; it sends X,
        // and stops there, its cursor at X.
        //   The next call's page, asked up to 501, is under X's children, and reads deeper, down to
        // a stored file it cannot read just then, at 300, which holds its floor: it meets I by its
        // child and puts I after J — no row before J now starts under the cursor,
        // and J's read, one of the two spans the page met, places it at 500.5, above where the page
        // met it. Placed no higher than the rows before it, J stands at X's instant with a higher
        // id: at the cursor, as if the call before had sent it. Whether it did, the search cannot
        // tell — the read that would say left a span out. Sent, it would stand at the cursor, which
        // does not move up: a call that sends one row would send it again, and hand on the same
        // cursor, for ever. It is named instead, as a trace a stored file kept from its read, with
        // what reads it; the page sends I, and hands on a cursor under it. The file reads again for
        // the call after; every later answer says an earlier one named traces; none says a part was
        // passed over.
        var (x, j, i) = WriteXJI(service, t0);
        host.Engine.Shrink(service, 5);
        host.Engine.Before(service, page: 1, _ =>
        {
            host.Engine.Fault(service, t0 + 300 * Ms, permanent: false);
            host.Engine.Before(service, page: 2, _ => host.Engine.Fault(service, long.MinValue, permanent: false));
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "at the cursor by a short read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1)), static _ => { });
        Assert.Equal(3, answers.Count);
        Assert.Equal([x.Trace.ToString()], Refs(answers[0]));
        Assert.DoesNotContain("note:", answers[0]);
        Assert.Equal([i.ToString()], Refs(answers[1]));
        Assert.Contains(NamedAboveNote(j), answers[1]);
        Assert.DoesNotContain("are not in these results", answers[1]);
        Assert.Empty(Refs(answers[2]));
        Assert.Contains(NamedBefore, answers[2]);
        Assert.DoesNotContain(j.ToString(), answers[2]);
        Assert.DoesNotContain("passed over", string.Concat(answers));
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }

    [Fact]
    public async Task ATraceWhoseReadLeavesOutItsOnlyMatchInTheWindow_IsNamed_NotLeftOutWithoutAWord()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(300));
        // As above, over the window up to 500 ms past t0 — narrowed as a note advised: the page
        // meets J by its child at 430, its one match in the window; J's read leaves the child out,
        // and its root is above the window. Nothing of J is left to make a row of: J is named.
        var (_, j, i) = WriteXJI(service, t0);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "none of its matches read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 500 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.Equal([i.ToString()], Refs(answer));
        Assert.Contains(NamedNote(j), answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Fact]
    public async Task ATraceWhoseReadByIdReturnsNoneOfItsMatches_IsNamedByTheAnswerThatMetIt_AndEveryLaterAnswerSaysSo()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(290));
        // X at 500 ms past t0; E at 300, one span, which its read by id leaves out, as a read leaves
        // out a stored file it cannot open; Z at 100, W at 50 and V at 25. A row a call. The call
        // that sends Z meets E and reads nothing of it: E is named there, and every call after —
        // the one after that too — says an earlier answer named traces.
        var x = One(service, "match", t0 + 500 * Ms);
        var e = One(service, "match", t0 + 300 * Ms);
        var z = One(service, "match", t0 + 100 * Ms);
        var w = One(service, "match", t0 + 50 * Ms);
        var v = One(service, "match", t0 + 25 * Ms);
        McpTraceTesting.Write(host, x, e, z, w, v);
        host.Engine.LeaveOut(e.Trace, e.Start);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a read of none", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1)), static _ => { });
        Assert.Equal(4, answers.Count);
        Assert.Equal([x.Trace.ToString()], Refs(answers[0]));
        Assert.Equal([z.Trace.ToString()], Refs(answers[1]));
        Assert.Equal([w.Trace.ToString()], Refs(answers[2]));
        Assert.Equal([v.Trace.ToString()], Refs(answers[3]));
        Assert.DoesNotContain("note:", answers[0]);
        Assert.Contains(NamedNote(e.Trace), answers[1]);
        Assert.DoesNotContain(NamedBefore, answers[1]);
        Assert.Contains(NamedBefore, answers[2]);
        Assert.Contains(NamedBefore, answers[3]);
        Assert.DoesNotContain(e.Trace.ToString(), answers[2]);
        Assert.DoesNotContain(e.Trace.ToString(), answers[3]);
        Assert.EndsWith("\nend of results\n", answers[^1]);
    }

    [Fact]
    public async Task ARowWhoseReadReturnsFewerMatchesThanItsPageMet_IsSaidToBeShort_ThoughItStandsWhereThePageMetIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(305));
        // X at 700 ms past t0; R's root at 600 and its child at 400, a read of R leaving the child
        // out; Z at 100. The page shows R's row at its root, and the read places R there too — not
        // above where the page met it —, but with one match of the two the page met: the answer
        // says the row is short.
        var x    = One(service, "match", t0 + 700 * Ms);
        var z    = One(service, "match", t0 + 100 * Ms);
        var r    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x, z,
            new McpTraceTesting.Span(r, root, service, "match", t0 + 600 * Ms),
            new McpTraceTesting.Span(r, McpTraceTesting.NewSpanId(), service, "match", t0 + 400 * Ms) { Parent = root });
        host.Engine.LeaveOut(r, t0 + 400 * Ms);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "fewer than its page met", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([x.Trace.ToString(), r.ToString(), z.Trace.ToString()], Refs(answer));
        Assert.Contains(ShortNote(r), answer);
        Assert.Matches($@"(?m)^{r}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 600 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+1\s+{service}$", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Fact]
    public async Task ARowWhoseShortReadPlacesItUnderWhereItsPageMetIt_StandsWhereItsReadPlacesIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(320));
        // X at 700 ms past t0; R's root at 600, its children at 450 — which a read of R leaves
        // out — and 400; Z at 300. The page shows R's row at its root, with three matches; the
        // read returns two, and places R at 400, under where the page met it: R stands at 400, the
        // answer says its read was short, and a call of two rows hands on its cursor there. The
        // call after it sends Z alone, and says nothing of R.
        var x    = One(service, "match", t0 + 700 * Ms);
        var z    = One(service, "match", t0 + 300 * Ms);
        var r    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x, z,
            new McpTraceTesting.Span(r, root, service, "match", t0 + 600 * Ms),
            new McpTraceTesting.Span(r, McpTraceTesting.NewSpanId(), service, "match", t0 + 450 * Ms) { Parent = root },
            new McpTraceTesting.Span(r, McpTraceTesting.NewSpanId(), service, "match", t0 + 400 * Ms) { Parent = root });
        host.Engine.LeaveOut(r, t0 + 450 * Ms);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "short, under its page", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client, Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 2)), static _ => { });
        Assert.Equal(2, answers.Count);
        Assert.Equal([x.Trace.ToString(), r.ToString()], Refs(answers[0]));
        Assert.Contains(ShortNote(r), answers[0]);
        Assert.Matches($@"(?m)^{r}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 600 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", answers[0]);
        Assert.Contains($"\nmore: call again with the same arguments and cursor=t1.{t0 + 400 * Ms}.0.{r}.", answers[0]);
        Assert.Equal([z.Trace.ToString()], Refs(answers[1]));
        Assert.DoesNotContain("note:", answers[1]);
        Assert.EndsWith("\nend of results\n", answers[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyTracesWhoseReadsLeaveThemOut_AreNamedFiveAndHowManyMore_AndShortRowsInOneNote(bool rows)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(rows ? 325 : 327));
        // Seven one-span traces 10 ms apart from 600 ms past t0 down, each left out by its read:
        // met, and nothing of them read — named, the five met first and how many more. With rows:
        // A and B under them, each a root and a child its read leaves out, are rows said to be
        // short in one note; without, the answer says no OTHER trace matches.
        var gone = Enumerable.Range(0, 7).Select(k => One(service, "match", t0 + (600 - 10 * k) * Ms)).ToArray();
        McpTraceTesting.Write(host, gone);
        foreach (var g in gone) host.Engine.LeaveOut(g.Trace, g.Start);
        var a = McpTraceTesting.NewTraceId();
        var b = McpTraceTesting.NewTraceId();
        if (rows)
        {
            var aRoot = McpTraceTesting.NewSpanId();
            var bRoot = McpTraceTesting.NewSpanId();
            McpTraceTesting.Write(host,
                new McpTraceTesting.Span(a, aRoot, service, "match", t0 + 300 * Ms),
                new McpTraceTesting.Span(a, McpTraceTesting.NewSpanId(), service, "match", t0 + 250 * Ms) { Parent = aRoot },
                new McpTraceTesting.Span(b, bRoot, service, "match", t0 + 200 * Ms),
                new McpTraceTesting.Span(b, McpTraceTesting.NewSpanId(), service, "match", t0 + 150 * Ms) { Parent = bRoot });
            host.Engine.LeaveOut(a, t0 + 250 * Ms);
            host.Engine.LeaveOut(b, t0 + 150 * Ms);
        }

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"many left out, rows {rows}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Contains(
            "\nnote: 7 traces this search met are not in these results: " +
            $"{string.Join(", ", gone.Take(5).Select(static g => g.Trace))}, and 2 more. Their reads by id came back without a span the search met, " +
            $"or empty — {Causes}, which may have taken a trace. traces_get reads a trace by id, and called later may read them whole.\n",
            answer);
        const string Legend = " A row a note above says was read short is made of the spans its read returned, and stands no higher than where the search met it.)\n";
        if (rows)
        {
            Assert.Equal([a.ToString(), b.ToString()], Refs(answer));
            Assert.Contains(ShortNote(a, b), answer);
            Assert.Contains(Legend, answer);
            Assert.EndsWith("\nend of results\n", answer);
        }
        else
        {
            Assert.Empty(Refs(answer));
            Assert.DoesNotContain("of the rows below", answer);
            Assert.EndsWith("\nNo other traces match in this window.\n", answer);
        }
    }

    [Fact]
    public async Task ATraceAPageNamed_ThatALaterPageOfTheCallReadsWhole_IsSent_AndNotNamed()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(330));
        // J's one match in the window up to 500 ms past t0 at 430, its root above the window; a
        // stored file the first page cannot read just then holds its floor at 300. The first page
        // meets J, and J's read leaves its match out: J is named. Before the second page the file
        // reads again, J's read leaves nothing out, and a match of J is written at 100: the second
        // page meets J by it, and reads J whole. J is sent, and the answer names nothing.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, root, service, "root", t0 + 900 * Ms),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = root });
        host.Engine.LeaveOut(j, t0 + 430 * Ms);
        host.Engine.Fault(service, t0 + 300 * Ms, permanent: false);
        host.Engine.Before(service, page: 1, _ =>
        {
            host.Engine.Fault(service, long.MinValue, permanent: false);
            host.Engine.LeaveOut(j, long.MinValue);
            McpTraceTesting.Write(host,
                new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 100 * Ms) { Parent = root });
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "named, then read whole", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 500 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(host.Engine.AskedFor(service).Count >= 2, answer);
        Assert.Equal([j.ToString()], Refs(answer));
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Theory]
    [InlineData(false, 340)]
    [InlineData(true, 342)]
    public async Task ATraceAPageReadShort_ThatALaterPageOfTheCallMeetsLowerAndReadsAsItMetIt_IsSentShort(bool rowKept, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // J's matches at 430 ms past t0 and at 100, under a root past the window's end; each read
        // of J leaves the one at 430 out. The first page hands over one matching span, J's at 430,
        // and stops at the one at 100: it meets J at 430, and reads it short — the match at 100
        // alone, at the page's floor, where J now stands; the next page sends it. That page meets
        // J at 100, and the read returns all that page met: one match of one. Held to that page
        // alone, J goes out whole; held to the first page too, it lacks the match that page met,
        // and its row says so.
        //   Or J has a match at 450 too, which each read leaves out, and keeps the one at 430; the
        // pages hand over two matching spans each: the first page meets J at both, and its row is
        // the match at 430's; the read returns that one and the one at 100 — as many as the page
        // met, the one at 100 under the row's start, where the page met nothing of J. Short all the
        // same, and so is its row on the next page.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        long lost = rowKept ? t0 + 450 * Ms : t0 + 430 * Ms;
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, root, service, "root", t0 + 900 * Ms),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = root },
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 100 * Ms) { Parent = root });
        if (rowKept)
            McpTraceTesting.Write(host, new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", lost) { Parent = root });
        host.Engine.Shrink(service, rowKept ? 250 : 500);
        host.Engine.LeaveOut(j, lost);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"short, then met lower, row kept {rowKept}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 500 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(host.Engine.AskedFor(service).Count >= 2, answer);
        Assert.Equal([j.ToString()], Refs(answer));
        Assert.Matches(
            $@"^{j}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 100 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+{(rowKept ? 2 : 1)}\s+{service}$",
            Rows(answer).Single());
        Assert.Contains(ShortNote(j), answer);
        Assert.DoesNotContain("in these results:", answer);
        Assert.DoesNotContain("may not be in its results", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Fact]
    public async Task ATraceAPageReadWhole_WhoseReadOnALaterPageOfTheCallLacksASpanThatPageMet_IsSentShort()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(344));
        // J's matches at 430 ms past t0 and at 100, under a root past the window's end; pages that
        // hand over one matching span each. The first page hands over J's at 430 and stops at the
        // one at 100: it meets J at 430, and reads it whole — placed at 100, at the page's floor;
        // the next page sends it. Before that page, the store loses the match at 430. The page
        // meets J at 100, and the read returns all that page met; held to the first page too, it
        // lacks the match that page met, and its row says so.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, root, service, "root", t0 + 900 * Ms),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = root },
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 100 * Ms) { Parent = root });
        host.Engine.Shrink(service, 500);
        host.Engine.Before(service, page: 1, _ => host.Engine.LeaveOut(j, t0 + 430 * Ms));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "whole, then short lower", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        int reads = host.Engine.Reads;
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 500 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(host.Engine.AskedFor(service).Count >= 2, answer);
        Assert.True(host.Engine.Reads - reads >= 2, $"J was read {host.Engine.Reads - reads} times");
        Assert.Equal([j.ToString()], Refs(answer));
        Assert.Matches($@"^{j}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 100 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+1\s+{service}$",
            Rows(answer).Single());
        Assert.Contains(ShortNote(j), answer);
        Assert.DoesNotContain("in these results:", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Theory]
    [InlineData(true, true, 400, 362)]
    [InlineData(true, false, 400, 364)]
    [InlineData(false, true, 400, 366)]
    [InlineData(false, false, 400, 368)]
    [InlineData(true, true, 800, 374)]
    public async Task ATraceAPageMetNoHigherThanItsFloorAndDidNotRead_ReadLaterWithoutASpanThatPageMet_IsSentShort(
        bool rootInWindow, bool lost, int kAt, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // T's child at 300 ms past t0 and a span at 850 — its root, or, with the root past the
        // window's end, a second child —; K, a trace of one span, at 400 — or at 800, the floor
        // itself —; all of them match. A stored file the first page cannot read just then holds
        // its floor at 800, while its scan gives the spans under the floor as well: the page meets
        // K, and then T — its row the root's, or the earliest span's —, and the lowest start of its
        // rows up to T's lies at or under the floor: it reads neither. Before the second page the
        // file reads again. That page, asked up to the floor, meets K, and T by its child at 300
        // alone. T's read leaves out the span at 850 — the first page met it; the second does not
        // reach it — and returns the child: a row whole by the second page's meeting alone. Held to
        // the first page's too, it lacks the span that page met, and says so.
        //   Or the read leaves nothing out: T comes whole, and no row is said to be short — the
        // first page's count for a row it did not read is a lower bound, never a false alarm.
        var t    = McpTraceTesting.NewTraceId();
        var k    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        long high = t0 + 850 * Ms;
        McpTraceTesting.Write(host,
            rootInWindow
                ? new McpTraceTesting.Span(t, root, service, "match", high)
                : new McpTraceTesting.Span(t, root, service, "root", t0 + 5_000 * Ms),
            new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", t0 + 300 * Ms) { Parent = root },
            new McpTraceTesting.Span(k, McpTraceTesting.NewSpanId(), service, "match", t0 + kAt * Ms));
        if (!rootInWindow)
            McpTraceTesting.Write(host, new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", high) { Parent = root });
        if (lost) host.Engine.LeaveOut(t, high);
        host.Engine.Fault(service, t0 + 800 * Ms, permanent: false);
        host.Engine.Before(service, page: 1, _ => host.Engine.Fault(service, long.MinValue, permanent: false));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"met under the floor, root {rootInWindow}, lost {lost}, K at {kAt}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        int reads = host.Engine.Reads;
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 1_000 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(host.Engine.AskedFor(service).Count >= 2, answer);
        // The first page read neither trace: each was read once, by the second.
        Assert.Equal(2, host.Engine.Reads - reads);
        Assert.Equal([k.ToString(), t.ToString()], Refs(answer));
        if (lost) Assert.Contains(ShortNote(t), answer);
        else      Assert.DoesNotContain("note:", answer);
        Assert.DoesNotContain("in these results:", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Theory]
    [InlineData(true, 376)]
    [InlineData(false, 378)]
    public async Task ATraceAPageMetNoHigherThanItsFloorAndDidNotRead_ReadLaterByAPageThatStopsAboveASpanThatPageMet_IsHeldToWhereThatPageMetIt(
        bool lost, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // T's root at 30 s past t0 and a child at 40 s before it — another host's clock, or a span
        // sent ahead of its parent —; K, a trace of one span, at 5 s before t0; all of them match.
        // A stored file the first page cannot read just then holds its floor at t0, while its scan
        // gives the spans under the floor as well: the page meets K, and then T by its root's row,
        // and the lowest start of its rows up to T's is the child's, under the floor: it reads
        // neither. Before the second page the file reads again, T gets a child at 2 s before t0,
        // and the pages hand over two matching spans each: the second page, asked up to t0, hands
        // over T's new child and K, and stops at the child at 40 s — its scan does not reach it. T's
        // read leaves that child out, and returns the root and the new child: whole by the page's
        // own meeting, and, by the first page's, the span of its row and as many matches in its band
        // as it met. It places T at 2 s before t0, higher than the first page met it: held to where
        // that page met it, the read is short, and T comes said to be so.
        //   Or the read leaves nothing out: T stands at its child at 40 s, at the second page's
        // floor, comes whole from the page after it, and no row is said to be short.
        var  t     = McpTraceTesting.NewTraceId();
        var  k     = McpTraceTesting.NewTraceId();
        var  root  = McpTraceTesting.NewSpanId();
        long early = t0 - 40_000 * Ms;
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(t, root, service, "match", t0 + 30_000 * Ms),
            new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", early) { Parent = root },
            new McpTraceTesting.Span(k, McpTraceTesting.NewSpanId(), service, "match", t0 - 5_000 * Ms));
        if (lost) host.Engine.LeaveOut(t, early);
        host.Engine.Fault(service, t0, permanent: false);
        host.Engine.Before(service, page: 1, _ =>
        {
            host.Engine.Fault(service, long.MinValue, permanent: false);
            host.Engine.Shrink(service, 250);
            McpTraceTesting.Write(host, new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", t0 - 2_000 * Ms) { Parent = root });
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"met under the floor, read by a page that stops above it, lost {lost}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        int reads = host.Engine.Reads;
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 10)));
        Assert.False(error, answer);
        // Page 0 held by the file; page 1, up to t0, stopped by its limit at the child at 40 s;
        // page 2 under it.
        var asked = host.Engine.AskedFor(service);
        Assert.Equal(3, asked.Count);
        Assert.Equal((SpanScanStop.Fault, t0), (asked[0].StoppedBy, asked[0].Floor));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms), asked[1].To);
        Assert.Equal((SpanScanStop.Limit, early), (asked[1].StoppedBy, asked[1].Floor));
        if (lost)
        {
            // Each trace read once, by page 1: T sent short, and K.
            Assert.Equal(2, host.Engine.Reads - reads);
            Assert.Equal([t.ToString(), k.ToString()], Refs(answer));
            Assert.Contains(ShortNote(t), answer);
        }
        else
        {
            // T read by page 1, placed at its floor, and read again by page 2, which sends it.
            Assert.Equal(3, host.Engine.Reads - reads);
            Assert.Equal([k.ToString(), t.ToString()], Refs(answer));
            Assert.DoesNotContain("note:", answer);
        }
        Assert.DoesNotContain("in these results:", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Fact]
    public async Task ATraceTwoPagesOfOneCallMeet_AndReadEmptyEachTime_IsNamedOnce()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(345));
        // J's matches at 430 ms past t0 and at 100, under a root past the window's end; each read
        // of J leaves both out. Pages that hand over one matching span each: the first stops at the
        // match at 100 and meets J at 430, the second meets it at 100. Each reads it empty, and
        // names it. The answer names it once.
        var j    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(j, root, service, "root", t0 + 900 * Ms),
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 430 * Ms) { Parent = root },
            new McpTraceTesting.Span(j, McpTraceTesting.NewSpanId(), service, "match", t0 + 100 * Ms) { Parent = root });
        host.Engine.Shrink(service, 500);
        host.Engine.LeaveOut(j, t0 + 430 * Ms, t0 + 100 * Ms);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "named by two pages", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        int reads = host.Engine.Reads;
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t0 - 60_000 * Ms)), ("to", Iso(t0 + 500 * Ms)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(host.Engine.AskedFor(service).Count >= 2, answer);
        Assert.True(host.Engine.Reads - reads >= 2, $"J was read {host.Engine.Reads - reads} times");
        Assert.Empty(Refs(answer));
        Assert.Contains(NamedNote(j), answer);
        Assert.EndsWith("\nNo other traces match in this window.\n", answer);
    }

    [Fact]
    public async Task ARowOfARootThatStartsAfterAMatchOfItsTrace_ReadWhole_IsNotShort()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(355));
        // K's root at 300 ms past t0, and a child that starts before it, at 200 — another host's
        // clock, or a span sent ahead of its parent. The page meets both and gives K the root's
        // row, at the root's start; the read returns both: as many as the page met, the child
        // under the row's start. K is whole, and placed at the child.
        var k    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(k, root, service, "match", t0 + 300 * Ms),
            new McpTraceTesting.Span(k, McpTraceTesting.NewSpanId(), service, "match", t0 + 200 * Ms) { Parent = root });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a root after its child", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
        Assert.False(error, answer);
        Assert.Equal([k.ToString()], Refs(answer));
        Assert.Matches($@"^{k}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 300 * Ms))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$",
            Rows(answer).Single());
        Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
    }

    [Theory]
    [InlineData(false, 335)]
    [InlineData(true, 337)]
    public async Task ARowWhoseReadReturnsFewerMatchesThanItsPageMet_SentLastInACall_IsNotNamedByTheCallAfter(bool emptied, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // Two rows a call. X at 400 ms past t0; R's root at 300 and its child at 200; Y at 100. Each
        // read of R leaves its child out: R goes out short, the last row of the first call, and the
        // cursor stands at its place, 300, and its id. Or R's child is at 300 too, R is read whole,
        // and every read of it after the first call returns nothing: both its spans left out.
        //   The next call's page meets R by both its spans, at and under the cursor's instant, and
        // reads it short, or empty, again: placed at the cursor, at R's own id. The cursor names R
        // as sent — and it was: the answer neither sends nor names it, and goes on to Y.
        var x    = One(service, "match", t0 + 400 * Ms);
        var y    = One(service, "match", t0 + 100 * Ms);
        var r    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        long child = emptied ? t0 + 300 * Ms : t0 + 200 * Ms;
        McpTraceTesting.Write(host, x, y,
            new McpTraceTesting.Span(r, root, service, "match", t0 + 300 * Ms),
            new McpTraceTesting.Span(r, McpTraceTesting.NewSpanId(), service, "match", child) { Parent = root });
        if (!emptied) host.Engine.LeaveOut(r, child);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"sent last, then read short, emptied {emptied}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 2));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        Assert.Equal([x.Trace.ToString(), r.ToString()], Refs(first));
        if (emptied) Assert.DoesNotContain("note:", first);
        else         Assert.Contains(ShortNote(r), first);
        string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
        Assert.StartsWith($"t1.{t0 + 300 * Ms}.0.{r}.", cursor);

        if (emptied) host.Engine.LeaveOut(r, t0 + 300 * Ms);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Equal([y.Trace.ToString()], Refs(next));
        Assert.DoesNotContain("note:", next);
        Assert.EndsWith("\nend of results\n", next);
    }

    // ── The window a cursor goes on in ────────────────────────────────────────

    [Theory]
    [InlineData(null, 60, true)]       // the default window
    [InlineData("-1h", 60, true)]      // a relative one, passed again with the cursor
    [InlineData("-90m", 90, false)]    // one the call that goes on leaves out: the cursor's is read
    public async Task ACallGoingOnFromACursor_ReadsTheWindowTheCursorWasHandedOnIn_AndSaysSoWhenItsOwnDiffers(
        string? from, int minutes, bool passedAgain)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        // The last hour — by default or as -1h — or hour and a half, two rows a call. The next call,
        // 30 s later, goes on in the same window: B, ten seconds above its bottom, comes, and T — its
        // root five seconds above the bottom, its child five minutes under its top, above the
        // cursor — stands at its root, where it stood in the first call. Resolved against the later
        // clock, or as the default window, the window would have lost B, and placed T at its child,
        // above the cursor, as if sent.
        var now     = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        long top    = now.ToUnixTimeMilliseconds() * Ms;
        long bottom = top - minutes * 60_000L * Ms;
        var x    = One(service, "match", top - 600_000 * Ms);
        var y    = One(service, "match", top - 1_200_000 * Ms);
        var b    = One(service, "match", bottom + 10_000 * Ms);
        var t    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, x, y, b,
            new McpTraceTesting.Span(t, root, service, "match", bottom + 5_000 * Ms),
            new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", top - 300_000 * Ms) { Parent = root });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"the cursor's window, from {from ?? "the default"}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        (string Key, object? Value)[] args = from is null
            ? [("filter", "{ name = \"match\" }"), ("limit", 2)]
            : [("from", from), ("filter", "{ name = \"match\" }"), ("limit", 2)];
        try
        {
            host.Clock.Fixed = now;
            var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
            Assert.False(firstError, first);
            Assert.Equal([x.Trace.ToString(), y.Trace.ToString()], Refs(first));
            string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
            Assert.NotEmpty(cursor);

            host.Clock.Fixed = now.AddSeconds(30);
            (string Key, object? Value)[] again = passedAgain ? args : [("filter", "{ name = \"match\" }"), ("limit", 2)];
            var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. again, ("cursor", cursor)]);
            Assert.False(nextError, next);
            Assert.Equal(Window(first), Window(next));
            Assert.Equal([b.Trace.ToString(), t.ToString()], Refs(next));
            Assert.Matches($@"(?m)^{t}\s+{Regex.Escape(McpTraceTesting.Stamp(bottom + 5_000 * Ms))}\s", next);
            Assert.DoesNotContain("note:", next);
            Assert.EndsWith("\nend of results\n", next);

            // A window of its own with the cursor: the call goes on over it, and says so.
            var (own, ownError) = await McpTraceTesting.Call(client, "traces_search",
                [("from", "-30m"), ("filter", "{ name = \"match\" }"), ("limit", 2), ("cursor", cursor)]);
            Assert.False(ownError, own);
            Assert.Contains(
                $"\nnote: this is not the window the cursor was handed on in, {McpTraceTesting.Stamp(bottom)} … {McpTraceTesting.Stamp(top)} UTC: ", own);
            Assert.Empty(Refs(own));

            // One that only ends earlier, as the note of a stop advises: the call goes on over it,
            // loses nothing, and says so in fewer words.
            var (earlier, earlierError) = await McpTraceTesting.Call(client, "traces_search",
                [("from", Iso(bottom)), ("to", Iso(top - 60_000 * Ms)), ("filter", "{ name = \"match\" }"), ("limit", 2), ("cursor", cursor)]);
            Assert.False(earlierError, earlier);
            Assert.Contains(
                $"\nnote: this window ends before the one the cursor was handed on in, {McpTraceTesting.Stamp(bottom)} … {McpTraceTesting.Stamp(top)} UTC; " +
                "the search goes on in this one.\n", earlier);
            Assert.Equal([b.Trace.ToString(), t.ToString()], Refs(earlier));
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task ACursorThatCarriesAWindowWiderThanTheProfileMayAskFor_IsHeldToTheWidest_AndSaysSo()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        // A cursor no answer gave — thirty days, the profile's widest is one —, passed alone: the
        // call reads the cursor's last day, and says it narrowed the window, and that it is not
        // the one the cursor carries.
        long toMs   = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long fromMs = toMs - 30L * 86_400_000;
        string print  = TraceCursor.Print("{ name = \"match\" }", null);
        string forged = $"t1.{toMs * Ms}.0..{toMs}.{fromMs}.{toMs}.{print}";
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a cursor's window, held", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search", [("filter", "{ name = \"match\" }"), ("cursor", forged)]);
        Assert.False(error, answer);
        static string Second(long ms) =>
            DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"{Second(toMs - 86_400_000)} … {Second(toMs)} UTC", Window(answer));
        Assert.Contains("\nnote: window narrowed to its last 1 d, the widest this profile may ask for\n", answer);
        Assert.Contains($"\nnote: this is not the window the cursor was handed on in, {McpTraceTesting.Stamp(fromMs * Ms)} … ", answer);
        Assert.Empty(Refs(answer));

        // A window that ends before it begins, and an instant no time can hold: not a cursor.
        foreach (string bad in new[] { $"t1.{toMs * Ms}.0..{toMs}.{toMs + 1}.{toMs}.{print}", $"t1.{toMs * Ms}.0..{long.MaxValue}.{fromMs}.{toMs}.{print}" })
        {
            var (refused, refusedError) = await McpTraceTesting.Call(client, "traces_search", [("filter", "{ name = \"match\" }"), ("cursor", bad)]);
            Assert.True(refusedError, refused);
            Assert.Contains("'cursor' is not a cursor from an earlier answer.", refused);
        }
    }

    [Fact]
    public async Task ACallGoingOnFromACursorThatNamesOneEnd_TakesTheOtherFromTheCursorsWindow()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        // The default window — the last hour —, a row a call. The first call sends A, 10 s under
        // the top, and the cursor stands at A. The next one names only an end 20 s under the top,
        // as the note of a stop advises: the window's bottom is the cursor's, the call says in few
        // words that the window ends earlier, and goes on from that end down — B, 15 s under the
        // top, lies above it and is not asked for, nor said to be missing; C, 30 s under it, comes.
        // One that names an end a minute past the top reads a window the cursor was not handed on
        // in, and says so in full; it goes on from the cursor: B.
        var now     = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        long top    = now.ToUnixTimeMilliseconds() * Ms;
        long bottom = top - 3_600_000 * Ms;
        var a = One(service, "match", top - 10_000 * Ms);
        var b = One(service, "match", top - 15_000 * Ms);
        var c = One(service, "match", top - 30_000 * Ms);
        McpTraceTesting.Write(host, a, b, c);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one end with the cursor", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        (string Key, object? Value)[] args = [("filter", "{ name = \"match\" }"), ("limit", 1)];
        static string Second(long nano) =>
            DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            host.Clock.Fixed = now;
            var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
            Assert.False(firstError, first);
            Assert.Equal([a.Trace.ToString()], Refs(first));
            string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
            Assert.NotEmpty(cursor);

            host.Clock.Fixed = now.AddSeconds(30);
            var (earlier, earlierError) = await McpTraceTesting.Call(client, "traces_search",
                [.. args, ("to", Iso(top - 20_000 * Ms)), ("cursor", cursor)]);
            Assert.False(earlierError, earlier);
            Assert.Equal($"{Second(bottom)} … {Second(top - 20_000 * Ms)} UTC", Window(earlier));
            Assert.Contains(
                $"\nnote: this window ends before the one the cursor was handed on in, {McpTraceTesting.Stamp(bottom)} … {McpTraceTesting.Stamp(top)} UTC; " +
                "the search goes on in this one.\n", earlier);
            Assert.DoesNotContain("not the window", earlier);
            Assert.DoesNotContain("in these results:", earlier);
            Assert.Equal([c.Trace.ToString()], Refs(earlier));
            Assert.EndsWith("\nend of results\n", earlier);

            var (later, laterError) = await McpTraceTesting.Call(client, "traces_search",
                [.. args, ("to", Iso(top + 60_000 * Ms)), ("cursor", cursor)]);
            Assert.False(laterError, later);
            Assert.Equal($"{Second(bottom)} … {Second(top + 60_000 * Ms)} UTC", Window(later));
            Assert.Contains(
                $"\nnote: this is not the window the cursor was handed on in, {McpTraceTesting.Stamp(bottom)} … {McpTraceTesting.Stamp(top)} UTC: ", later);
            Assert.DoesNotContain("ends before", later);
            Assert.Equal([b.Trace.ToString()], Refs(later));
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task AThirdCallOnRelativeTimes_ReadsTheWindowOfTheFirst()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        // From -1h, a row a call, the clock 30 s on before each call after the first. A call that
        // goes on resolves -1h against the instant the first call was made, and hands that instant
        // on in its own cursor, not its own: C, 10 s above the first call's bottom, comes in the
        // third call, which reads the first call's window.
        var now     = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        long top    = now.ToUnixTimeMilliseconds() * Ms;
        long bottom = top - 3_600_000 * Ms;
        var a = One(service, "match", top - 600_000 * Ms);
        var b = One(service, "match", top - 1_200_000 * Ms);
        var c = One(service, "match", bottom + 10_000 * Ms);
        McpTraceTesting.Write(host, a, b, c);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "three calls on relative times", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        (string Key, object? Value)[] args = [("from", "-1h"), ("filter", "{ name = \"match\" }"), ("limit", 1)];
        try
        {
            var answers = new List<string>();
            string? cursor = null;
            for (int i = 0; i < 3; i++)
            {
                host.Clock.Fixed = now.AddSeconds(30 * i);
                var (answer, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null ? args : [.. args, ("cursor", cursor)]);
                Assert.False(error, answer);
                answers.Add(answer);
                cursor = Regex.Match(answer, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
            }
            Assert.Equal([a.Trace.ToString()], Refs(answers[0]));
            Assert.Equal([b.Trace.ToString()], Refs(answers[1]));
            Assert.Equal([c.Trace.ToString()], Refs(answers[2]));
            Assert.All(answers, answer => Assert.Equal(Window(answers[0]), Window(answer)));
            Assert.All(answers, answer => Assert.DoesNotContain("note:", answer));
            Assert.EndsWith("\nend of results\n", answers[2]);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task ACursorNoAnswerGave_IsRefused_AndOneOfAnotherSearch_IsRefusedSayingSo()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(350));
        var a = One(service, "match", t0 + 20 * Ms);
        var b = One(service, "match", t0 + 10 * Ms);
        McpTraceTesting.Write(host, a, b);
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cursors refused", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        const string Filter = "{ name = \"match\" }";
        var args = Around(t0, ("filter", Filter), ("limit", 1));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        Assert.Equal([a.Trace.ToString()], Refs(first));
        string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
        string[] parts = cursor.Split('.');
        Assert.Equal(8, parts.Length);                         // t1, then seven parts
        Assert.Equal(TraceCursor.Print(Filter, null), parts[7]);

        string With(int index, string value) => string.Join('.', parts.Select((p, i) => i == index ? value : p));
        string beyond = (long.MaxValue / 1_000_000 + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string before = (long.MinValue / 1_000_000 - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] bad =
        [
            $"t1.{parts[1]}.0.",                               // as an earlier release gave it: the instant, the flags, the id
            $"t1.{parts[1]}.0.{a.Trace}",
            string.Join('.', parts[..7]),                      // as the release before this one gave it: no print
            string.Join('.', parts[..5]),                      // cut short
            cursor + ".0",                                     // a part too many
            With(2, "16"),                                     // flags no answer sets
            With(2, "-1"),
            With(3, new string('g', 32)),                      // not a trace id
            With(3, a.Trace.ToString()[..31]),
            With(4, beyond),                                   // an instant no span's time can hold
            With(5, before),
            With(6, beyond),
            string.Join('.', parts.Select((p, i) => i == 5 ? parts[6] : i == 6 ? parts[5] : p)),   // a window that ends before it begins
            With(7, parts[7][..7]),                            // a print of another length, or not as an answer writes it
            With(7, parts[7] + "0"),
            With(7, "zzzzzzzz"),
            With(7, "ABCDEF01"),
        ];
        foreach (string text in bad)
        {
            var (refused, refusedError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", text)]);
            Assert.True(refusedError, $"{text}: {refused}");
            Assert.Contains("'cursor' is not a cursor from an earlier answer.", refused);
        }

        // One handed on by a search with another filter, or narrowed to a service the first was
        // not: the traces above it are, for this search, other ones. Refused, saying so.
        (string Key, object? Value)[][] others =
        [
            Around(t0, ("filter", "{ name = \"other\" }"), ("limit", 1)),
            [.. args, ("service", service)],
        ];
        foreach (var other in others)
        {
            var (refused, refusedError) = await McpTraceTesting.Call(client, "traces_search", [.. other, ("cursor", cursor)]);
            Assert.True(refusedError, refused);
            Assert.Contains("'cursor' was handed on by a search with another filter or service.", refused);
        }

        // With one end of the window, the other is the cursor's: the same window, without a word.
        // With one that leaves the window empty against the cursor's other end: refused, saying so.
        (string Key, object? Value)[] search = [("filter", Filter), ("limit", 1), ("cursor", cursor)];
        var (fromOnly, fromOnlyError) = await McpTraceTesting.Call(client, "traces_search", [.. search, ("from", Iso(t0 - 60_000 * Ms))]);
        Assert.False(fromOnlyError, fromOnly);
        Assert.Equal(Window(first), Window(fromOnly));
        Assert.DoesNotContain("note:", fromOnly);
        Assert.Equal([b.Trace.ToString()], Refs(fromOnly));
        var (lateFrom, lateFromError) = await McpTraceTesting.Call(client, "traces_search", [.. search, ("from", Iso(t0 + 120_000 * Ms))]);
        Assert.True(lateFromError, lateFrom);
        Assert.Contains(
            $"'from' is later than the end of the window the cursor was handed on in, {McpTraceTesting.Stamp(t0 + 60_000 * Ms)} UTC. " +
            "Pass 'to' as well, or an earlier 'from'.", lateFrom);
        var (earlyTo, earlyToError) = await McpTraceTesting.Call(client, "traces_search", [.. search, ("to", Iso(t0 - 120_000 * Ms))]);
        Assert.True(earlyToError, earlyTo);
        Assert.Contains(
            $"'to' is earlier than the start of the window the cursor was handed on in, {McpTraceTesting.Stamp(t0 - 60_000 * Ms)} UTC. " +
            "Pass 'from' as well, or a later 'to'.", earlyTo);

        // As the answer gave it, with its filter: the search goes on.
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Equal([b.Trace.ToString()], Refs(next));
        Assert.EndsWith("\nend of results\n", next);
    }

    [Fact]
    public void APrint_IsOfTheFilterAsTheServerReadsIt_AndOfTheServiceAsWritten_PartByPart_AndTheSameInEveryProcess()
    {
        // FNV-1a over each part's length, a colon and its characters: the same on every server and
        // in every process, so that a cursor one server handed on goes on on another.
        Assert.Equal("281a7003", TraceCursor.Print("{ name = \"match\" }", null));
        Assert.Equal("faea63b5", TraceCursor.Print(null, null));
        Assert.Equal("17a1e75e", TraceCursor.Print("name = \"match\"", "payments-api"));

        // The filter as the server reads it: its ends trimmed, in its braces. Other spaces inside
        // it make another print.
        Assert.Equal(TraceCursor.Print("{ name = \"match\" }", null), TraceCursor.Print("  name = \"match\"\n", null));
        Assert.NotEqual(TraceCursor.Print("{ name = \"match\" }", null), TraceCursor.Print("{ name=\"match\" }", null));

        // The service as the call wrote it, in its own case: one named in another case has another
        // print, though the engine, which compares names case aside, would find the same traces — the
        // safe side. No change of case is the engine's: OrdinalIgnoreCase takes neither ſ for an s nor
        // the Kelvin sign for a k, while an upper case makes an S of ſ, and a lower case a k of the
        // Kelvin sign; with the case left as written, a print never takes one service for another.
        Assert.NotEqual(TraceCursor.Print(null, "checkout"), TraceCursor.Print(null, "Checkout"));
        Assert.NotEqual(TraceCursor.Print(null, "checkout"), TraceCursor.Print(null, "CHECKOUT"));
        Assert.False(string.Equals("\u017Fhop", "shop", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(TraceCursor.Print(null, "shop"), TraceCursor.Print(null, "\u017Fhop"));
        Assert.NotEqual(TraceCursor.Print(null, "SHOP"), TraceCursor.Print(null, "\u017Fhop"));
        Assert.False(string.Equals("\u212Aafka", "kafka", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(TraceCursor.Print(null, "kafka"), TraceCursor.Print(null, "\u212Aafka"));
        Assert.NotEqual(TraceCursor.Print(null, "Kafka"), TraceCursor.Print(null, "\u212Aafka"));

        // No part ends where another begins: a line break or a colon in the filter does not make it
        // another filter and service.
        Assert.NotEqual(TraceCursor.Print("{ X }\nY", "Z"), TraceCursor.Print("{ X }", "Y\nZ"));
        Assert.NotEqual(TraceCursor.Print("{ X }:Y", "Z"), TraceCursor.Print("{ X }", "Y:Z"));
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(1L, 1L)]
    [InlineData(999_999L, 1L)]
    [InlineData(1_000_000L, 1L)]
    [InlineData(1_000_001L, 2L)]
    [InlineData(-1L, 0L)]
    [InlineData(-999_999L, 0L)]
    [InlineData(-1_000_000L, -1L)]
    [InlineData(-1_000_001L, -1L)]
    [InlineData(-1_500_000L, -1L)]
    [InlineData(long.MinValue, -9_223_372_036_854L)]
    [InlineData(9_223_372_036_854_000_000L, 9_223_372_036_854L)]
    public void AnInstantIsCeiledToTheMillisecondAboveIt_ExactlyForEitherSign(long nano, long ms)
    {
        // The lowest millisecond the instant does not sit above: a page is asked up to it. The
        // last one a span's time can hold, 2262-04-11 23:47:16.854 UTC, among them.
        Assert.True(TraceTools.TryCeilToMillisecond(nano, out var ceiling));
        Assert.Equal(ms, ceiling.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(9_223_372_036_854_000_001L)]
    [InlineData(long.MaxValue)]
    public void AnInstantPastTheLastMillisecondASpansTimeCanHold_HasNoCeiling(long nano) =>
        Assert.False(TraceTools.TryCeilToMillisecond(nano, out _));

    [Theory]
    [InlineData("traces_search")]
    [InlineData("traces_overview")]
    [InlineData("traces_fields")]
    public async Task AWindowPastWhatASpansTimeCanHold_IsRefused(string tool)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"past span time, {tool}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A span's time is a count of nanoseconds since 1970, which ends at 2262-04-11 23:47:16.854
        // UTC: a window past it would wrap round, and the answer read another under its name.
        // Refused; one that ends at that instant is read.
        foreach (var (from, to) in new[] { ("2609-06-01T00:00:00Z", "2609-06-01T01:00:00Z"), ("2262-04-11T23:00:00Z", "2262-04-11T23:47:16.855Z") })
        {
            var (refused, refusedError) = await McpTraceTesting.Call(client, tool, ("from", from), ("to", to), ("service", service));
            Assert.True(refusedError, refused);
            Assert.Contains(
                "'from' and 'to' must lie between 1677-09-21 and 2262-04-11 UTC: a span's time is a count of nanoseconds since 1970, " +
                "and no other time can be told.", refused);
        }
        var (last, lastError) = await McpTraceTesting.Call(client, tool,
            ("from", "2262-04-11T23:00:00Z"), ("to", "2262-04-11T23:47:16.854Z"), ("service", service));
        Assert.False(lastError, last);
        // Read to its end, which is that last instant: no page stops at it, and nothing is said of
        // it — the search's answer holds no note at all; the overview's names the profile's services.
        Assert.DoesNotContain("could not move past", last);
        if (tool == "traces_search") Assert.DoesNotContain("note:", last);
    }

    // ── The store's state ─────────────────────────────────────────────────────

    internal const string LoadingNote =
        "\nnote: the trace store was still reading what it holds on disk, so older spans may be missing from this answer.\n";

    internal const string DegradedNote =
        "\nnote: the trace store could not read a part of what it holds on disk, so spans may be missing from this answer.\n";

    [Theory]
    [InlineData(QueryAvailability.Loading, true, 310)]
    [InlineData(QueryAvailability.Loading, false, 311)]
    [InlineData(QueryAvailability.Degraded, true, 312)]
    [InlineData(QueryAvailability.Degraded, false, 313)]
    public async Task AStoreNotWholeAsTheSearchBeginsOrByItsEnd_IsSaidToBeSo(QueryAvailability state, bool asItBegins, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        McpTraceTesting.Write(host, One(service, "other", t0));
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, $"{state}, as it begins {asItBegins}", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // Not whole as the search begins, and whole by its first page; or whole as it begins, and
        // not by its first page: either is said, and the answer does not say the window holds none.
        host.Engine.Forced = asItBegins ? state : null;
        host.Engine.Before(service, 0, _ => host.Engine.Forced = asItBegins ? null : state);
        try
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
            Assert.False(error, answer);
            Assert.Equal(asItBegins ? null : (QueryAvailability?)state, host.Engine.Forced);
            Assert.Contains(state == QueryAvailability.Loading ? LoadingNote : DegradedNote, answer);
            Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);
        }
        finally
        {
            host.Engine.Forced = null;
        }
    }

    [Fact]
    public async Task ATraceAndTheFieldsReadWhileTheStoreWasLoading_SaySo_ThoughTheStoreIsLoadedByTheirEnd()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(314));
        var span = One(service, "other", t0);
        McpTraceTesting.Write(host, span);
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "get and fields while loading", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            // The store loads as the trace is read: traces_get took its state before.
            host.Engine.Forced = QueryAvailability.Loading;
            host.Engine.OnRead(span.Trace, () => host.Engine.Forced = null);
            var (trace, traceError) = await McpTraceTesting.Call(client, "traces_get", ("trace", span.Trace.ToString()));
            Assert.False(traceError, trace);
            Assert.Null(host.Engine.Forced);
            Assert.Contains(LoadingNote, trace);

            // The store loads as the spans are read: traces_fields took its state before.
            host.Engine.Forced = QueryAvailability.Loading;
            host.Engine.Before(service, 0, _ => host.Engine.Forced = null);
            var (fields, fieldsError) = await McpTraceTesting.Call(client, "traces_fields", Around(t0, ("service", service)));
            Assert.False(fieldsError, fields);
            Assert.Null(host.Engine.Forced);
            Assert.Contains(LoadingNote, fields);
        }
        finally
        {
            host.Engine.Forced = null;
        }
    }

    private const string Unseen = ", and no span of this trace that this profile sees was in what it read. Whether the trace is there is not known: ";
    private const string WhileLoading = "The trace store was still reading what it holds on disk" + Unseen + "call again once the store has read what it holds.";
    private const string WhileDegraded = "The trace store could not read a part of what it holds on disk" + Unseen + "it may lie in the part the store could not read.";
    private const string WhileBoth =
        "The trace store was still reading what it holds on disk, and could not read a part of it" + Unseen + "call again once the store has read what it holds.";

    /// <summary>The refusal of a trace none of whose spans the profile sees in what the store can read.</summary>
    private const string NoSuchTrace =
        "There is no trace with this id among the traces this profile sees, in what the trace store can read. The id comes from a " +
        "traces_search row or a log event's @tr; the trace may also have passed its retention, or lie in a stored file the store " +
        "could not read — the server's log names such files.";

    /// <summary>
    /// The kind the record of calls sorts the profile's last call under (<c>RefusalKind</c>), as
    /// <c>GET /api/mcp/activity</c> gives it: what an alert rule on the kind would see. Null for a
    /// call that was not refused.
    /// </summary>
    private static async Task<string?> LastRefusalKind(HttpClient admin, string profileId)
    {
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}&count=1");
        var call = Assert.Single(activity.GetProperty("calls").EnumerateArray());
        return call.TryGetProperty("refusalKind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
    }

    [Theory]
    [InlineData(QueryAvailability.Loading, null, WhileLoading)]
    [InlineData(null, QueryAvailability.Loading, WhileLoading)]
    [InlineData(QueryAvailability.Degraded, null, WhileDegraded)]
    [InlineData(null, QueryAvailability.Degraded, WhileDegraded)]
    [InlineData(QueryAvailability.Loading, QueryAvailability.Degraded, WhileBoth)]
    public async Task ATraceNotFoundWhileTheStoreWasNotWhole_IsNotSaidToBeAbsent_AndIsRecordedAsTheStores(
        QueryAvailability? before, QueryAvailability? after, string said)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, $"get, {before} before, {after} after", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A trace the store does not hold, asked for while the store is not whole — as the read
        // begins, by its end, or both: the trace may lie in what the store had not read, and the
        // store is to answer for it (unavailable). Once it is whole, there is no such trace for
        // this profile (scope).
        var trace = McpTraceTesting.NewTraceId();
        host.Engine.Forced = before;
        host.Engine.OnRead(trace, () => host.Engine.Forced = after);
        try
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
            Assert.True(error, answer);
            Assert.Equal(after, host.Engine.Forced);
            Assert.Equal(said, answer);
            Assert.Equal("unavailable", await LastRefusalKind(admin, profileId));

            host.Engine.Forced = null;
            var (absent, absentError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
            Assert.True(absentError, absent);
            Assert.Equal(NoSuchTrace, absent);
            Assert.Equal("scope", await LastRefusalKind(admin, profileId));
        }
        finally
        {
            host.Engine.Forced = null;
        }
    }

    /// <summary>The refusal of a span not among those a read of its trace returned, when the read was not whole: whole, from why on.</summary>
    private static string SpanNotRead(SpanId span, string why) =>
        $"Span {span} is not among the spans of this trace that this call read, and whether the trace holds it is not known: {why}";

    /// <summary>The refusal of a span a whole read of its trace did not return, to a profile that sees the trace.</summary>
    private static string NoSuchSpan(SpanId span) =>
        $"The trace has no span {span} among the spans this profile sees, in what the trace store can read. Span ids are the " +
        "bracketed ones of a traces_get line; a span may also lie in a stored file the store could not read — the server's " +
        "log names such files.";

    [Theory]
    [InlineData(QueryAvailability.Loading, null,
        "the trace store was still reading what it holds on disk. Call again once the store has read what it holds.")]
    [InlineData(null, QueryAvailability.Degraded,
        "the trace store could not read a part of what it holds on disk. It may lie in the part the store could not read.")]
    [InlineData(QueryAvailability.Loading, QueryAvailability.Degraded,
        "the trace store was still reading what it holds on disk, and could not read a part of it. Call again once the store has read what it holds.")]
    public async Task ASpanNotInWhatAReadReturned_WhileTheStoreWasNotWhole_IsNotSaidToBeAbsent_AndIsRecordedAsTheStores(
        QueryAvailability? before, QueryAvailability? after, string said)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(370));
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, root, service, "root", t0),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "child", t0 + Ms) { Parent = root });
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, $"span, {before} before, {after} after", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A span the trace does not hold, asked for while the store is not whole — as the read
        // begins, by its end, or both: the span may lie in what the store had not read, and the
        // store is to answer for it (unavailable). The refusal says why, and what to do — once:
        // a store still reading is called again, whatever else it could not read —, and of no cut
        // the trace did not have. Once the store is whole, the trace has no such span in what it
        // can read (scope).
        var other = McpTraceTesting.NewSpanId();
        host.Engine.Forced = before;
        host.Engine.OnRead(trace, () => host.Engine.Forced = after);
        try
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", other.ToString()));
            Assert.True(error, answer);
            Assert.Equal(after, host.Engine.Forced);
            Assert.Equal(SpanNotRead(other, said), answer);
            Assert.Equal("unavailable", await LastRefusalKind(admin, profileId));

            host.Engine.Forced = null;
            var (absent, absentError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", other.ToString()));
            Assert.True(absentError, absent);
            Assert.Equal(NoSuchSpan(other), absent);
            Assert.Equal("scope", await LastRefusalKind(admin, profileId));
        }
        finally
        {
            host.Engine.Forced = null;
        }
    }

    [Fact]
    public async Task ASpanPastTheSpansOneAnswerReadsOfItsTrace_IsNotSaidToBeAbsent_AndIsRecordedAsTheAnswersLimit_UnlessTheStoreWasNotWhole()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(372));
        // A trace of one span more than one answer reads: the store hands its spans over by their
        // start, and the call stops at the first 10 000. A span not among those it read — the last
        // by its start, or one the trace does not hold at all — may be among the spans it did not:
        // whether the trace holds it is not known. The store is whole: what kept the span out is
        // the limit of one answer (limit), and the refusal says nothing of the store.
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        var spans = new McpTraceTesting.Span[TraceTools.MaxTraceSpans + 1];
        spans[0] = new McpTraceTesting.Span(trace, root, service, "root", t0);
        for (int i = 1; i < spans.Length; i++)
            spans[i] = new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "child", t0 + i * 1_000L) { Parent = root };
        McpTraceTesting.Write(host, spans);
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "a span past what one answer reads", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        string cut = $"the trace has more spans than one answer reads, and only the first {TraceTools.MaxTraceSpans} by their start were read";
        string noMore = $" No answer reads more than {TraceTools.MaxTraceSpans} spans of one trace.";

        foreach (var asked in (SpanId[])[spans[^1].Id, McpTraceTesting.NewSpanId()])
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", asked.ToString()));
            Assert.True(error, answer);
            Assert.Equal(SpanNotRead(asked, cut + "." + noMore), answer);
            Assert.Equal("limit", await LastRefusalKind(admin, profileId));
        }

        // Cut, and asked for while the store could not read a part of what it holds: the span may
        // lie in that part as well, and the store is to answer for it (unavailable).
        host.Engine.Forced = QueryAvailability.Degraded;
        try
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", spans[^1].Id.ToString()));
            Assert.True(error, answer);
            Assert.Equal(SpanNotRead(spans[^1].Id,
                "the trace store could not read a part of what it holds on disk; " + cut + ". It may lie in the part the store could not read." + noMore),
                answer);
            Assert.Equal("unavailable", await LastRefusalKind(admin, profileId));
        }
        finally
        {
            host.Engine.Forced = null;
        }

        // The last span the call reads is shown.
        var (lastRead, lastReadError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", spans[^2].Id.ToString()));
        Assert.False(lastReadError, lastRead);
        Assert.Contains($"[{spans[^2].Id}] ", lastRead);

        // The trace itself is shown, the cut said.
        var (whole, wholeError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(wholeError, whole);
        Assert.Contains($"\nnote: the trace has more spans than one answer reads; the first {TraceTools.MaxTraceSpans} are below.\n", whole);
    }

    [Fact]
    public async Task AStoreThatCouldNotReadAPartOfWhatItHolds_IsSaidToBeSo_NotToBeStillReading()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(315));
        McpTraceTesting.Write(host, One(service, "other", t0));
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "degraded", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        const string Degraded = "\nnote: the trace store could not read a part of what it holds on disk, so spans may be missing from this answer.\n";
        host.Engine.Forced = QueryAvailability.Degraded;
        try
        {
            var (answer, error) = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", "{ name = \"match\" }")));
            Assert.False(error, answer);
            Assert.Contains(Degraded, answer);
            Assert.DoesNotContain("still reading", answer);
            Assert.EndsWith("\nNo traces match in the part of the window that was read.\n", answer);

            var (overview, overviewError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0));
            Assert.False(overviewError, overview);
            Assert.Contains(Degraded, overview);
            Assert.DoesNotContain("still reading", overview);
        }
        finally
        {
            host.Engine.Forced = null;
        }
    }

    /// <summary>
    /// <paramref name="read"/>, with <paramref name="outside"/> of <paramref name="service"/>'s spans
    /// counted whole across an edge, and the spans counted said to have started from
    /// <paramref name="from"/> to <paramref name="to"/>.
    /// </summary>
    private static TraceStatsRead Outside(TraceStatsRead read, string service, uint outside, long from, long to) => read with
    {
        Services =
        [
            .. read.Services.Select(s => !s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase) ? s : new ServiceSegmentStats
            {
                ServiceName      = s.ServiceName,
                SpanCount        = s.SpanCount,
                ErrorCount       = s.ErrorCount,
                MinDurationNanos = s.MinDurationNanos,
                MaxDurationNanos = s.MaxDurationNanos,
                Buckets          = s.Buckets,
                OutsideAtMost    = outside,
                DurationSumNanos = null,
            }),
        ],
        CoveredFromNano = from,
        CoveredToNano   = to,
        OutsideAtMost   = read.OutsideAtMost + outside,
    };

    /// <summary>
    /// Services of as many spans stand by their names, and so do the calls made as often. The store counts both in the order it
    /// meets them in, which spans of services the profile does not see have a part in: in that order the answer would tell of them.
    /// </summary>
    [Theory]
    [InlineData(460, "012")]
    [InlineData(465, "210")]
    [InlineData(470, "120")]
    public async Task ServicesAndCallsOfOneCount_StandByTheirNames_NotAsTheStoreMetThem(int minutesAgo, string met)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string[] names = [.. Enumerable.Range(0, 3).Select(static _ => McpTesting.NewService()).Order(StringComparer.Ordinal)];
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        foreach (int i in met.Select(static c => c - '0'))
        {
            // Each calls both others, the one after it first: four spans of every service, and six calls between them.
            foreach (int step in new[] { 1, 2 })
            {
                var call = One(names[i], "call", t0);
                McpTraceTesting.Write(host, call,
                    new McpTraceTesting.Span(call.Trace, McpTraceTesting.NewSpanId(), names[(i + step) % 3], "called", t0) { Parent = call.Id });
            }
        }
        // The profile names them last first, and is read service by service in that order.
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "rows of one count", [.. Enumerable.Reverse(names)]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        string any = $"(?:{string.Join('|', names.Select(Regex.Escape))})";

        var (overview, overviewError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0));
        Assert.False(overviewError, overview);
        Assert.Equal(names, Matches(overview, $@"^({any})\s+4\s+0\s"));
        Assert.Equal(names.SelectMany(from => names.Where(to => to != from).Select(to => from + " " + to)), Matches(overview, $@"^({any}\s+{any})\s+1\s+0\s"));

        var (fields, fieldsError) = await McpTraceTesting.Call(client, "traces_fields", Around(t0));
        Assert.False(fieldsError, fields);
        Assert.Contains($"\nservices in these spans: {names[0]} 4 · {names[1]} 4 · {names[2]} 4\n", fields);

        static string[] Matches(string text, string pattern) =>
            [.. Regex.Matches(text, pattern, RegexOptions.Multiline).Select(static m => Regex.Replace(m.Groups[1].Value, @"\s+", " "))];
    }

    [Fact]
    public async Task AnOverview_SaysWhatItsCountsByServiceVouchFor_AsTheStoresReadOfTheWindowSaysIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService(), caller = McpTesting.NewService(), callee = McpTesting.NewService(), other = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(382));
        var call = One(caller, "call", t0 + 2 * Ms);
        McpTraceTesting.Write(host,
            One(service, "a", t0), One(service, "b", t0 + Ms), call,
            new McpTraceTesting.Span(call.Trace, McpTraceTesting.NewSpanId(), callee, "called", t0 + 3 * Ms) { Parent = call.Id },
            One(other, "c", t0 + 4 * Ms));
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "what an overview vouches for", [service, caller, callee]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A profile that sees every service: the one told between which instants a span counted
        // whole may have started, which the store's read says over every service.
        var (_, everyKey) = await McpTraceTesting.ProfileAsync(admin, "what an overview vouches for, to every service", []);
        await using var every = await McpTesting.ConnectAsync(host, everyKey);
        const string Exact = "\nnote: the counts by service are exact: each span counted started in the window, and the whole window was read.\n";
        const string UpTo2 = "\nnote: up to 2 of the spans counted by service may have started outside the window";
        const string Why   = ": the store counted a part of its spans whole across an edge of the window, where it could not place them one by one.\n";
        const string Unread = "\nnote: a part of the window could not be read (a stored file lost or unreadable, or not yet loaded after a start): " +
                              "the spans there are missing from the counts by service, not estimated.\n";

        // Each span placed by its own start: the counts by service are exact, and so are the calls
        // from one service to another, of which nothing is said.
        var (all, allError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0));
        Assert.False(allError, all);
        Assert.Matches($@"(?m)^{service}\s+2\s+0\s+0%\s", all);
        Assert.Matches($@"(?m)^{caller}\s+1\s+0\s+0%\s", all);
        Assert.Matches($@"(?m)^{callee}\s+1\s+0\s+0%\s", all);
        Assert.Matches($@"(?m)^{caller}\s+{callee}\s+1\s+0\s", all);
        Assert.Contains(Exact, all);
        Assert.DoesNotContain("calls from one service to another include", all);
        Assert.DoesNotContain(other, all);

        var (exact, exactError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0, ("service", service)));
        Assert.False(exactError, exact);
        Assert.Matches($@"(?m)^{service}\s+2\s+0\s+0%\s", exact);
        Assert.Contains(Exact, exact);
        Assert.DoesNotContain("calls from one service to another", exact);
        Assert.DoesNotContain("calls between services", exact);

        long coveredFrom = t0 - 3_600_000 * Ms - Ms / 2, coveredTo = t0 + 120_000 * Ms + Ms / 2;
        try
        {
            // A read that counted whole the spans of a service the profile sees and the call did not
            // ask for, and of one it does not see: the counts shown are exact all the same.
            host.Stats.Reading = read => Outside(Outside(read, caller, 5, coveredFrom, coveredTo), other, 7, coveredFrom, coveredTo);
            var (theirs, theirsError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0, ("service", service)));
            Assert.False(theirsError, theirs);
            Assert.Contains(Exact, theirs);
            Assert.DoesNotContain("outside the window", theirs);

            // Its own: how many may have started outside the window — and, to a profile that sees
            // every service, between which instants, out to whole milliseconds.
            string between = $", between {McpTraceTesting.Stamp(coveredFrom - Ms / 2)} and {McpTraceTesting.Stamp(coveredTo + Ms / 2)} UTC";
            host.Stats.Reading = read => Outside(read, service, 2, coveredFrom, coveredTo);
            var (outside, outsideError) = await McpTraceTesting.Call(every, "traces_overview", Around(t0, ("service", service)));
            Assert.False(outsideError, outside);
            Assert.Contains(UpTo2 + between + Why, outside);
            Assert.DoesNotContain(Exact, outside);
            Assert.DoesNotContain("could not be read", outside);

            // The instants are the read's over every service: a profile that sees some of them is told
            // how many of its spans may lie outside, and not where — the instants would tell it when a
            // span of a service it does not see may have started.
            var (some, someError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0, ("service", service)));
            Assert.False(someError, some);
            Assert.Contains(UpTo2 + Why, some);
            Assert.DoesNotContain(", between ", some);

            // A read that cannot bound them — every span counted whole —, or bounds them on one side
            // only: how many, and not where, to a profile that sees every service too.
            host.Stats.Reading = read => TraceStatsRead.CountedWhole(read.Services);
            var (whole, wholeError) = await McpTraceTesting.Call(every, "traces_overview", Around(t0, ("service", service)));
            Assert.False(wholeError, whole);
            Assert.Contains(UpTo2 + Why, whole);
            host.Stats.Reading = read => Outside(read, service, 2, long.MinValue, coveredTo);
            var (half, halfError) = await McpTraceTesting.Call(every, "traces_overview", Around(t0, ("service", service)));
            Assert.False(halfError, half);
            Assert.Contains(UpTo2 + Why, half);

            // A part of the window not read: said, beside what was counted whole...
            host.Stats.Reading = read => Outside(read, service, 2, coveredFrom, coveredTo) with { Unreadable = true };
            var (both, bothError) = await McpTraceTesting.Call(every, "traces_overview", Around(t0, ("service", service)));
            Assert.False(bothError, both);
            Assert.Contains(UpTo2 + between + Why[..^1] + Unread, both);
            Assert.Matches($@"(?m)^{service}\s+2\s+0\s+0%\s", both);

            // ...and alone, where a read of no span is not "no spans".
            host.Stats.Reading = read => read with { Services = [], Unreadable = true };
            var (unread, unreadError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0, ("service", service)));
            Assert.False(unreadError, unread);
            Assert.Contains(Unread, unread);
            Assert.DoesNotContain(Exact, unread);
            Assert.DoesNotContain("\nnote: up to ", unread);
            Assert.EndsWith("\nNo spans in the part of the window that was read.\n", unread);
        }
        finally
        {
            host.Stats.Reading = null;
        }
    }
}
