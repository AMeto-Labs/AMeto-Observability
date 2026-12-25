using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// A filter is answered from a page's columns where they can answer it, and the rows it rules out
/// there are not built (<c>PageFilter</c>) — through the real executor, over a real flushed segment.
///
/// <para>Two kinds of claim, kept apart. ANSWERS: whatever the
/// filter and the direction, the rows are the ones a read of everything, filtered in memory by the
/// evaluator, gives. The fixture holds its properties as everything a property can be — an
/// integer, a float, text, a bool, nil, a list, a nested map, the name twice, not there, no
/// properties at all, text that is not UTF-8, a dotted name that is one key and a dotted name that
/// is a walk — because the page speaks for some of these and must leave the rest to the evaluator.
/// COUNTS, off <see cref="SegmentReader.RowsMaterialised"/> and
/// <see cref="SegmentReader.RowsRuledOut"/>: the rows ruled out were not built, which a test that
/// compares rows alone cannot tell from a scan that built them all and rejected each.
/// Process-wide counters, so this depends on the assembly's <c>DisableTestParallelization</c>.</para>
///
/// <para>The store is written once for the class (<see cref="Store"/>): no test here writes to it.</para>
/// </summary>
public sealed class PageFilterTests(PageFilterTests.Store store) : IClassFixture<PageFilterTests.Store>
{
    internal const int Rows = 6_000;

    private StorageEngine _engine => store.Engine;
    private QueryExecutor _query  => store.Query;

    internal static readonly long BaseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>What row <paramref name="i"/> of the fixture holds under <c>Elapsed</c>.</summary>
    internal enum Held { Integer, Double, Text, List, Nil, Map, Twice, NotThere, NoProperties, Float32 }

    internal static Held HeldBy(int i) => (i % 32) switch
    {
        0  => Held.NotThere,
        1  => Held.Text,
        2  => Held.Double,
        3  => Held.Twice,
        4  => Held.List,
        5  => Held.NoProperties,
        6  => Held.Nil,
        7  => Held.Map,
        8  => Held.Float32,
        9  => Held.Double,
        _  => Held.Integer,
    };

    /// <summary>The rows whose <c>Elapsed</c> a page hands out as one value, or as nothing: the rest it leaves, and they are built.</summary>
    internal static bool PageAnswersForElapsed(int i) =>
        HeldBy(i) is not (Held.List or Held.Map or Held.Twice or Held.Float32);

    /// <summary>The same for <c>Path</c>, which is a list in one row of sixty-four and one value or absent in the others.</summary>
    internal static bool PageAnswersForPath(int i) => i % 64 != 33 || HeldBy(i) == Held.NoProperties;

    private static readonly string[] Paths = ["/api/a", "/api/b", "/API/A", "/health", ""];

    private static (ulong Hi, ulong Lo) TraceOf(int i) => (0x1111_0000_0000_0000UL + (ulong)(i % 30), 0x2222_0000_0000_0000UL + (ulong)(i % 30));

    internal static string TraceHexOf(int i) => TraceHex(i);

    private static string TraceHex(int i)
    {
        var (hi, lo) = TraceOf(i);
        return TraceIdHelper.FormatTraceId(hi, lo)!;
    }

    /// <summary>
    /// The store the tests read: <see cref="Rows"/> rows, written and flushed once. Also the store
    /// of <see cref="AggregationColumnsTests"/>, which writes more rows after these and leaves
    /// them in the hot tier.
    /// </summary>
    public class Store : IAsyncLifetime
    {
        /// <summary>
        /// The index the fixture's segments get: the page index as a server builds it, unless a
        /// class that puts the same rows and filters to another says otherwise
        /// (<c>PageIndexShallowQueryTests</c>, whose builder flattens nothing).
        /// </summary>
        private protected virtual SegmentIndexSinkFactory Sink =>
            static () => new PageIndexBuilder();

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-pagefilter-" + Guid.NewGuid().ToString("N"));

        private StorageEngine _engine = null!;
        private QueryExecutor _query  = null!;

        internal StorageEngine Engine => _engine;
        internal QueryExecutor Query  => _query;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_dir);
            // No flush by age: a store shared by a class of tests outlives the five minutes a
            // tier is given, and the rows another class leaves hot must stay so.
            _engine = new StorageEngine(
                Options.Create(new ServerOptions { DataDirectory = _dir, HotTier = new HotTierOptions { MaxAge = TimeSpan.FromHours(6) } }),
                new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance);
            _engine.IndexSinkFactory = Sink;
            _query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);

            _templates =
            [
                _engine.TemplatePool.Intern("request {Row} took {Elapsed} ms"),
                _engine.TemplatePool.Intern("Request {Row} FAILED"),
                _engine.TemplatePool.Intern("cache miss for {Path}"),
            ];
            _services = [_engine.TemplatePool.Intern("Svc.Web"), _engine.TemplatePool.Intern("Svc.Api"), _engine.TemplatePool.Intern("svc.web"), -1];

            for (int i = 0; i < Rows; i++) WriteRow(i);
            // A flush writes a file for each level, so the fixture is four of them; a read of
            // everything puts their rows back in the order they were written, which is by time.
            await _engine.FlushHotTierAsync();
            Assert.Equal(4, _engine.ListSegments().Count);
        }

        private int[] _templates = [], _services = [];
        private static readonly LogLevel[] Levels = [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Debug, LogLevel.Information];

        private readonly ArrayBufferWriter<byte> _buf = new(1024), _body = new(1024);

        /// <summary>
        /// Writes row <paramref name="i"/> of the fixture to the engine. The first <see cref="Rows"/>
        /// are written and flushed before any test; a test that wants rows in the hot tier as well
        /// writes the ones after them.
        /// </summary>
        internal void WriteRow(int i)
        {
            _buf.ResetWrittenCount();
            if (HeldBy(i) != Held.NoProperties)
            {
                _body.ResetWrittenCount();
                int entries = WriteEntries(_body, i);
                var head = new MessagePackWriter(_buf);
                head.WriteMapHeader(entries);
                head.Flush();
                _buf.Write(_body.WrittenSpan);
            }

            var header = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = BaseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = Levels[i % Levels.Length],
                MessageTemplatePoolIndex = _templates[i % _templates.Length],
                ServiceNamePoolIndex     = _services[i % _services.Length],
            };
            if (i % 6 == 0) (header.TraceIdHi, header.TraceIdLo) = TraceOf(i);
            if (i % 9 == 0) header.SpanId = 0x5000UL + (ulong)(i % 20);

            Assert.True(_engine.TryWrite(header, _buf.WrittenSpan.ToArray()));
        }

        public async Task DisposeAsync()
        {
            try { await _engine.DisposeAsync(); } catch { }
            QuerySegmentFixtures.DeleteDataDirectory(_dir);
        }
    }

    /// <summary>The entries of row <paramref name="i"/>'s map, and how many were written.</summary>
    private static int WriteEntries(ArrayBufferWriter<byte> body, int i)
    {
        var w = new MessagePackWriter(body);
        int n = 0;
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        w.Write("Row"); w.Write(i); n++;

        switch (HeldBy(i))
        {
            case Held.Integer: w.Write("Elapsed"); w.Write(i); n++; break;
            case Held.Double:  w.Write("Elapsed"); w.Write(i + 0.5); n++; break;
            case Held.Text:    w.Write("Elapsed"); w.Write(i.ToString(inv)); n++; break;
            case Held.List:    w.Write("Elapsed"); w.WriteArrayHeader(2); w.Write(i); w.Write(1_000_000); n++; break;
            case Held.Nil:     w.Write("Elapsed"); w.WriteNil(); n++; break;
            case Held.Map:     w.Write("Elapsed"); w.WriteMapHeader(1); w.Write("ms"); w.Write(i); n++; break;
            case Held.Float32: w.Write("Elapsed"); w.Write((float)i); n++; break;
            case Held.Twice:   w.Write("Elapsed"); w.Write(-1); w.Write("Elapsed"); w.Write(i); n += 2; break;
        }

        // Path: one of five texts (two that differ in case only, and the empty one), a number, a
        // bool; and in one row of sixty-four a list.
        w.Write("Path"); n++;
        if (i % 64 == 33) { w.WriteArrayHeader(2); w.Write("/api/a"); w.Write("/x"); }
        else switch (i % 7)
        {
            case 5:  w.Write(404); break;
            case 6:  w.Write(i % 2 == 0); break;
            default: w.Write(Paths[i % 7]); break;
        }

        // RequestId: a text of its own for every row that has one.
        if (i % 13 != 4) { w.Write("RequestId"); w.Write("req-" + i.ToString("x8", inv)); n++; }

        // Note: text that is not UTF-8, and text outside ASCII in two cases.
        if (i % 10 == 0)
        {
            w.Write("Note");
            w.WriteStringHeader(3);
            w.WriteRaw([(byte)'a', 0xff, (byte)'b']);
            n++;
        }
        else if (i % 10 == 1) { w.Write("Note"); w.Write(i % 20 == 1 ? "ünïcödé-ΑΒΓ" : "ÜNÏCÖDÉ-αβγ"); n++; }

        // Ok: a bool, nil, not there, the text of a bool, a number.
        switch (i % 6)
        {
            case 0: w.Write("Ok"); w.Write(true); n++; break;
            case 1: w.Write("Ok"); w.Write(false); n++; break;
            case 2: w.Write("Ok"); w.WriteNil(); n++; break;
            case 4: w.Write("Ok"); w.Write("true"); n++; break;
            case 5: w.Write("Ok"); w.Write(1); n++; break;
        }

        // A dotted name as ONE key, the way an OTLP attribute arrives...
        if (i % 4 != 1) { w.Write("http.status"); w.Write(i % 8 == 0 ? 500 : 200); n++; }
        // ...and what a walk of the same name meets under its first segment: a map that has the
        // rest of the path, a map that has not, a text.
        switch (i % 16)
        {
            case 9: case 10: w.Write("http"); w.WriteMapHeader(2); w.Write("status"); w.Write(201); w.Write("method"); w.Write("GET"); n++; break;
            case 13: case 14: w.Write("http"); w.WriteMapHeader(1); w.Write("method"); w.Write("PUT"); n++; break;
            case 2:  w.Write("http"); w.Write("plain"); n++; break;
        }

        if (i % 20 == 7) { w.Write("Tags"); w.WriteArrayHeader(2); w.Write("alpha"); w.Write("beta"); n++; }
        if (i % 20 == 8) { w.Write("Tags"); w.Write("alpha"); n++; }

        // Longer than the evaluator's probe reads in place.
        if (i % 50 == 0) { w.Write("Big"); w.Write(new string('x', 600) + (i % 100 == 0 ? "needle" : "thread")); n++; }

        // Odd: what a sum must leave out and what it must read — not a number, the infinities,
        // minus zero, text that reads as a number and text that only looks like one. Every number
        // here is one a sum takes exactly, in whatever order.
        switch (i % 40)
        {
            case 3:  w.Write("Odd"); w.Write(double.NaN); n++; break;
            case 4:  w.Write("Odd"); w.Write(double.PositiveInfinity); n++; break;
            case 5:  w.Write("Odd"); w.Write(-0.0); n++; break;
            case 6:  w.Write("Odd"); w.Write(0.25); n++; break;
            case 7:  w.Write("Odd"); w.Write("NaN"); n++; break;
            case 8:  w.Write("Odd"); w.Write("1e3"); n++; break;
            case 9:  w.Write("Odd"); w.Write(" 5"); n++; break;
            case 10: w.Write("Odd"); w.Write("Infinity"); n++; break;
            case 11: w.Write("Odd"); w.Write(double.NegativeInfinity); n++; break;
            case 12: w.Write("Odd"); w.Write("0x10"); n++; break;
            case 13: w.Write("Odd"); w.Write("1,000"); n++; break;
        }
        // Wide: numbers past what a double holds exactly, and kinds a column does not hand out.
        switch (i % 40)
        {
            case 14: w.Write("Wide"); w.Write(9007199254740993L); n++; break;
            case 15: w.Write("Wide"); w.Write(long.MinValue); n++; break;
            case 16: w.Write("Wide"); w.Write(1e300); n++; break;
            case 17: w.Write("Wide"); w.Write(ulong.MaxValue - (ulong)(i % 3)); n++; break;
            case 18: w.Write("Wide"); w.Write(5f); n++; break;
        }

        w.Write("pad"); w.Write(new string((char)('a' + i % 26), 40)); n++;
        w.Flush();
        return n;
    }

    private Task<List<LogEvent>> RunAsync(string? filter, bool forward) =>
        QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, forward: forward);

    private static ulong[] Ids(IEnumerable<LogEvent> events) => events.Select(static e => e.Id.RawValue).ToArray();

    internal static readonly string[] AllFilters =
    [
        // ── A number compared: every operator, an integer and a fraction on the right.
        "Elapsed > 4500", "Elapsed >= 4500", "Elapsed < 300", "Elapsed <= 300.5", "Elapsed = 1210", "Elapsed != 1210",
        "Elapsed = 1186.5", "Elapsed > 2999.5", "Elapsed < -0.5", "Elapsed > 1000000",
        // Text that reads as the number, a list with the number in it, the name twice.
        "Elapsed = 4001", "Elapsed = 1000000", "Elapsed = -1", "Elapsed = 4003",
        // The number as text on the right, and ordered against text.
        "Elapsed = '4001'", "Elapsed = '1210'", "Elapsed > '4500'", "Elapsed = 'abc'", "Elapsed != 'abc'",
        // Under a not, where the rows without the name come back.
        "not (Elapsed > 300)", "not (Elapsed != 1210)", "not (not (Elapsed < 300))",
        // Numbers the two kinds of column must each compare in their own terms.
        "Elapsed > 9007199254740993", "Elapsed != 9007199254740993", "Elapsed = 10.0", "Elapsed = 2.5",

        // ── Text compared: equal without regard to case, ordered, the empty text, a number and a bool under the name.
        "Path = '/api/a'", "Path != '/api/a'", "Path = '/API/B'", "Path = ''", "Path != ''", "Path > '/api/a'", "Path <= '/api/a'",
        "Path = 404", "Path != 404", "Path = '404'", "Path > 400", "Path = true", "Path = 'TRUE'", "Path != false",
        "Path = '/x'", "not (Path = '/api/a')",
        "RequestId = 'req-00000a01'", "RequestId != 'req-00000a01'", "RequestId >= 'req-00001700'", "RequestId < 'REQ-00000010'",
        "RequestId = 'req-00000a01' or RequestId = 'req-00000a02'",

        // ── A list of values.
        "Path in ['/api/a', '/health']", "Path in ['/API/B', 404]", "Path in ['true', '']", "not (Path in ['/api/a', '/api/b'])",
        "RequestId in ['req-00000a01', 'req-00000a02', 'req-00000a03', 'none']", "Elapsed in [1210, 1211, '1186.5', 4001]",
        "Ok in [true, 1]", "Missing in ['a', '']", "Tags in ['alpha']",

        // ── Text predicates: the two cases, a pattern, text past ASCII, text that is not UTF-8, a long one.
        "startsWith(Path, '/api')", "ci_startsWith(Path, '/API')", "startsWith(Path, '/API')", "startsWith(Path, '')",
        "contains(RequestId, '00a0')", "ci_contains(RequestId, 'REQ-000001')", "contains(Path, '4')", "contains(Path, 'ru')",
        "endsWith(RequestId, 'f')", "ci_endsWith(RequestId, 'FF')", "endsWith(Path, '/A')", "endsWith(Elapsed, '.5')",
        "Path like '/api/%'", "Path like '%a'", "Path like '_api_b'", "Path like '%'", "RequestId like 'req-0000%f_'", "Elapsed like '12%'",
        "Ok like 'Tr%'", "not (Path like '/api/%')",
        "ci_contains(Note, 'αβγ')", "contains(Note, 'ΑΒΓ')", "Note = 'ünïcödé-αβγ'", "contains(Note, 'b')", "startsWith(Note, 'a')",
        "Note like 'a_b'", "Note != 'x'",
        "contains(Big, 'needle')", "endsWith(Big, 'thread')", "Big like 'x%needle'",
        "contains(Tags, 'alph')", "contains(Missing, 'x')", "not contains(Missing, 'x')",

        // ── There or not.
        "has(Elapsed)", "not has(Elapsed)", "has(Ok)", "isDefined(Ok)", "not isDefined(RequestId)", "has(Missing)", "has(Tags)",

        // ── A bool under the name, and what is not one.
        "Ok = true", "Ok = false", "Ok != true", "Ok = 'true'", "Ok = 1", "Ok = 'yes'", "not (Ok = true)",

        // ── A dotted name: one key, a walk, both.
        "http.status = 500", "http.status = 201", "http.status != 200", "http.status > 200", "has(http.status)", "not has(http.status)",
        "http.status in [201, 500]", "http.method = 'GET'", "http.method != 'GET'", "contains(http.method, 'U')", "http.status like '2%'",

        // ── The level, the service, the template, the time, the ids.
        "@l = 'Error'", "@l != 'Error'", "@l in ['Warning', 'error']", "Error", "not Error", "@l like 'W%'", "startsWith(@l, 'Info')",
        "@l > 'Error'", "has(@l)",
        "@service = 'Svc.Web'", "@service != 'svc.web'", "@service in ['Svc.Api', 'none']", "startsWith(@service, 'Svc')",
        "ci_startsWith(@service, 'svc')", "@service like '%.api'", "has(@service)", "not has(@service)", "@service > 'Svc.B'",
        "@mt = 'Request {Row} FAILED'", "@mt != 'request {row} failed'", "contains(@mt, 'miss')", "@mt like '%{Row}%'", "startsWith(@mt, 'request')",
        "@mt in ['cache miss for {Path}']", "has(@mt)",
        "@t >= '2026-07-30T01:00:00Z'", "@t < '2026-07-30T00:10:00Z'", "not (@t >= '2026-07-30T00:01:00Z')",
        "@t >= '2026-07-30T00:30:00Z' and @t < '2026-07-30T00:31:00Z'",
        $"@tr = '{TraceHex(6)}'", $"@tr != '{TraceHex(6)}'", $"not (@tr = '{TraceHex(12)}')", "@sp = '0000000000005003'", "@sp != '0000000000005003'",

        // ── Trees.
        "Elapsed > 2000 and Elapsed < 2100", "Elapsed > 2000 and Path = '/api/a'", "Elapsed > 5000 and Row < 5500",
        "not (Elapsed < 5900 or Path = '/api/b')", "Elapsed >= 100 and not (Elapsed >= 200)",
        "Elapsed > 5900 or Path = '/health'", "Elapsed > 5990 or @l = 'Error' and Path = '/api/a'",
        "(Path = '/api/a' or Path = '/api/b') and (Elapsed < 100 or Elapsed > 5900)",
        "not (Path = '/api/a' and @l = 'Error') and Row > 5000",
        "Path = '/api/a' and not (@service = 'Svc.Web' or Ok = true)",
        "Elapsed > 5900 and (Path = '/health' or request)", "Elapsed > 5900 or request", "not (Elapsed > 100 and miss)",
        "Missing > 5", "Missing != 5", "Missing = 5 and Elapsed > 0", "Missing != 5 or Elapsed > 5990",
        "@l = 'Error' and @service = 'Svc.Api' and Elapsed > 3000 and startsWith(Path, '/api')",
        "Tags = 'alpha' and Row > 100", "not (Tags = 'beta')", "Elapsed.ms > 5900",
    ];

    /// <summary>
    /// Any element of a list (<c>[%]</c>). No page vouches for a row under such a filter — what
    /// an element is, is the evaluator's to read — so these are held to the evaluator's answer
    /// with the rest, and kept out of the count of what pages vouch for.
    /// </summary>
    internal static readonly string[] AnyElementFilters =
    [
        "Tags[%] = 'alpha'", "Tags[%] = 'beta'", "Tags[%] != 'alpha'", "not (Tags[%] = 'beta')", "'beta' = Tags[%]",
        "Tags[%] in ['beta', 'gamma']", "Tags[%] not in ['alpha']", "contains(Tags[%], 'lph')", "not contains(Tags[%], 'et')",
        "has(Tags[%])", "not has(Tags[%])", "isDefined(Tags[%])",
        "Path[%] = '/x'", "Path[%] = '/api/a'", "startsWith(Path[%], '/x')", "Path[%] like '/a%'", "Path[%] = 404",
        "Elapsed[%] = 1000000", "Elapsed[%] > 999999", "Elapsed[%] < 10", "not (Elapsed[%] > 5)",
        "Missing[%] = 1", "not (Missing[%] = 1)", "Elapsed.ms[%] > 0",
        "Tags[%] = 'alpha' and Row > 100", "Elapsed[%] > 999999 or Path[%] = '/x'", "Tags[%] = 'beta' and Path = '/api/a'",
    ];

    /// <summary>
    /// The spellings the query language has beside a filter's own: the source said first, a test
    /// for nothing, a property said by name. Each is read into a tree of the nodes above before any
    /// page is asked, so the pages answer for it as they answer for those — held to the evaluator
    /// here with the rest.
    /// </summary>
    internal static readonly string[] QueryLanguageFilters =
    [
        "from events where Elapsed is null", "from events where Elapsed is not null", "from events where Missing is null",
        "from events where Path is not null and Elapsed is null", "from events where not (Ok is null)",
        "from events where http.status is null", "from events where @service is not null",
        "from events where Elapsed is not null and Elapsed > 4500", "Elapsed > 100 and Path is null",
        "@Properties['Elapsed'] > 4500", "@Properties['Path'] = '/api/a'", "@Properties['http.status'] = 500",
        "@Properties.Elapsed < 300", "from events where @Properties['Missing'] is null",
        "from events where @Properties['RequestId'] = 'req-00000a01' and Ok is not null",
    ];

    public static TheoryData<string> Filters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in AllFilters) data.Add(filter);
        foreach (string filter in AnyElementFilters) data.Add(filter);
        foreach (string filter in QueryLanguageFilters) data.Add(filter);
        return data;
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatches_InBothDirections(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        Assert.Equal(Rows, everything.Count);

        var compiled = CompiledFilter.Compile(filter);
        ulong[] owed = Ids(everything.Where(compiled.Matches));

        Assert.Equal(owed, Ids(await RunAsync(filter, forward: true)));
        Array.Reverse(owed);
        Assert.Equal(owed, Ids(await RunAsync(filter, forward: false)));
    }

    // ── What a page vouches for ──────────────────────────────────────────────
    //
    // A reader that wants a count of the matching rows and not the rows takes the page's word
    // that a row matches (PageRowSink), so that word is put to the evaluator here, row by row.

    /// <summary>Takes what <paramref name="wants"/> says of each row offered, and remembers when each taken row was logged.</summary>
    private sealed class Taking(Func<long, bool>? wants = null, int fullAfterPages = int.MaxValue) : PageRowSink
    {
        public readonly List<long> Ticks = [];
        public int Pages;

        public override bool Full => Pages >= fullAfterPages;

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            Pages++;
            var ticks = page.Timestamps;
            for (int r = 0; r < page.RowCount; r++)
            {
                ulong bit = 1UL << (r & 63);
                if ((rows[r >> 6] & bit) == 0 || (wants is not null && !wants(ticks[r]))) continue;
                Ticks.Add(ticks[r]);
                rows[r >> 6] &= ~bit;
            }
        }
    }

    private async Task<List<LogEvent>> StreamAsync(QueryRequest request, PageRowSink sink)
    {
        var events = new List<LogEvent>();
        await foreach (var ev in _query.ExecuteAsync(request, sink)) events.Add(ev);
        return events;
    }

    private static QueryRequest Request(string? filter, bool forward = false) => new()
    {
        Filter    = filter,
        Count     = int.MaxValue,
        Direction = forward ? QueryDirection.Forward : QueryDirection.Backward,
    };

    private static long[] Sorted(IEnumerable<long> ticks)
    {
        long[] sorted = ticks.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAPageVouchesForAreTheEvaluatorsToo(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);
        long[] owed    = Sorted(everything.Where(compiled.Matches).Select(static e => e.Timestamp.UtcTicks));

        // Every row a sink is handed is a match, and the stream holds the matches it was not
        // handed: each row once, by one of the two ways. (A row's time is its own in the fixture.)
        var all    = new Taking();
        var stream = await StreamAsync(Request(filter), all);
        Assert.Equal(owed, Sorted(all.Ticks.Concat(stream.Select(static e => e.Timestamp.UtcTicks))));
        if (compiled.PageVouch is null) Assert.Empty(all.Ticks);

        // A sink that leaves half of what it is offered gets the other half as events.
        var half = new Taking(static ticks => (ticks / TimeSpan.TicksPerSecond) % 2 == 0);
        stream   = await StreamAsync(Request(filter, forward: true), half);
        Assert.Equal(owed, Sorted(half.Ticks.Concat(stream.Select(static e => e.Timestamp.UtcTicks))));
        Assert.All(half.Ticks, static ticks => Assert.Equal(0, (ticks / TimeSpan.TicksPerSecond) % 2));
    }

    /// <summary>
    /// The premise of the theory above: pages do vouch. Most of the filters have rows handed over
    /// as columns, and across them most of the matching rows are.
    /// </summary>
    [Fact]
    public async Task MostOfWhatMatchesIsVouchedFor()
    {
        var everything = await RunAsync(null, forward: true);
        int vouching = 0;
        long matched = 0, taken = 0;
        foreach (string filter in AllFilters)
        {
            var sink = new Taking();
            await StreamAsync(Request(filter), sink);
            if (sink.Ticks.Count > 0) vouching++;
            taken   += sink.Ticks.Count;
            matched += everything.Count(CompiledFilter.Compile(filter).Matches);
        }
        Assert.True(vouching >= AllFilters.Length * 8 / 10, $"{vouching} of {AllFilters.Length} filters had rows vouched for");
        Assert.True(taken >= matched * 8 / 10, $"{taken:N0} of {matched:N0} matching rows were vouched for");
    }

    /// <summary>With no filter every row matches, and with a sink that takes them none is built.</summary>
    [Fact]
    public async Task WithNoFilterEveryRowIsHandedOverAndNoneIsBuilt()
    {
        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        var sink = new Taking();
        Assert.Empty(await StreamAsync(Request(null), sink));

        Assert.Equal(Rows, sink.Ticks.Count);
        Assert.Equal(Rows, sink.Ticks.Distinct().Count());
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Rows, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>
    /// A read that hands whole pages to a sink yields no row, and still hands its consumer a
    /// pending step by the query's pace (<see cref="ScanPace"/>) — here set to be due at every
    /// page, on a fixture far too small to take the default's 50 ms.
    /// </summary>
    [Fact]
    public async Task AReadThatYieldsNoRowStillPauses()
    {
        var paced = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance)
        {
            ScanYieldInterval = TimeSpan.Zero,
        };

        var sink = new Taking();
        await using var scan = paced.ExecuteAsync(Request(null), sink).GetAsyncEnumerator();
        ValueTask<bool> only = scan.MoveNextAsync();
        Assert.False(only.IsCompleted, "the scan of every page ran inside one synchronous step");
        Assert.False(await only);
        Assert.Equal(Rows, sink.Ticks.Count);

        // The same read at the default pace has no reason to pause on so little, and need not.
        var steady = new Taking();
        Assert.Empty(await StreamAsync(Request(null), steady));
        Assert.Equal(Rows, steady.Ticks.Count);
    }

    /// <summary>
    /// A row the columns answer for is handed over when it matches and ruled out when it does
    /// not; what is built is the rows they do not answer for, matching or not.
    /// </summary>
    [Theory]
    [InlineData("Elapsed > 4500")]
    [InlineData("not (Elapsed > 4500)")]
    [InlineData("Elapsed > 2000 and Elapsed < 2100 or Elapsed = 5")]
    public async Task OnlyTheRowsTheColumnsDoNotAnswerForAreBuilt(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);

        int answered = 0, left = 0;
        for (int i = 0; i < everything.Count; i++)
        {
            if (!PageAnswersForElapsed(i)) left++;
            else if (compiled.Matches(everything[i])) answered++;
        }
        Assert.True(answered > 0 && left > 0);

        long made = SegmentReader.RowsMaterialised;
        var sink = new Taking();
        await StreamAsync(Request(filter), sink);

        Assert.Equal(answered, sink.Ticks.Count);
        Assert.Equal(left, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>The time window is the read's, not the filter's: a row outside it is offered to nobody.</summary>
    [Fact]
    public async Task ARowOutsideTheWindowIsNotHandedOver()
    {
        var from = new DateTimeOffset(BaseTicks + 1000 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(BaseTicks + 1999 * TimeSpan.TicksPerSecond, TimeSpan.Zero);

        var sink   = new Taking();
        var stream = await StreamAsync(new QueryRequest { Filter = "has(Row)", Count = int.MaxValue, FromUtc = from, ToUtc = to }, sink);

        // Row is in every row that has properties; the rows that have none are ruled out.
        int owed = Enumerable.Range(1000, 1000).Count(static i => HeldBy(i) != Held.NoProperties);
        Assert.Equal(owed, sink.Ticks.Count + stream.Count);
        Assert.True(sink.Ticks.Count > owed / 2);
        Assert.All(sink.Ticks, ticks => Assert.InRange(ticks, from.UtcTicks, to.UtcTicks));
    }

    /// <summary>
    /// A level set of the request's own, or a cursor, narrows by more than the filter a page
    /// vouches for: such a request is read as if it had no sink.
    /// </summary>
    [Fact]
    public async Task ARequestThatNarrowsByMoreThanItsFilterHandsNothingOver()
    {
        var sink   = new Taking();
        var stream = await StreamAsync(
            new QueryRequest { Filter = "has(Row)", Count = int.MaxValue, Levels = [LogLevel.Error] }, sink);
        Assert.Empty(sink.Ticks);
        Assert.NotEmpty(stream);
        Assert.All(stream, static e => Assert.Equal(LogLevel.Error, e.Level));

        var after = stream[10];
        stream = await StreamAsync(
            new QueryRequest { Filter = "has(Row)", Count = int.MaxValue, AfterTimestampTicks = after.Timestamp.UtcTicks, AfterEventId = after.Id }, sink);
        Assert.Empty(sink.Ticks);
        Assert.NotEmpty(stream);
    }

    /// <summary>A sink that has enough ends the read: no further page is opened for it.</summary>
    [Fact]
    public async Task AFullSinkEndsTheRead()
    {
        var sink = new Taking(fullAfterPages: 2);
        await StreamAsync(Request(null), sink);

        Assert.Equal(2, sink.Pages);
        Assert.InRange(sink.Ticks.Count, 1, Rows - 1);
        Assert.Equal(sink.Ticks.Count, sink.Ticks.Distinct().Count());
    }

    /// <summary>What can never be vouched for: a filter every match of which passes something the columns do not hold.</summary>
    [Theory]
    [InlineData("request took")]
    [InlineData("Elapsed > 5 and request")]
    [InlineData("contains(@tr, '11')")]
    [InlineData("startsWith(@t, '2026')")]
    [InlineData("Tags[0] = 'alpha'")]
    [InlineData("Elapsed = Row")]
    public void AFilterTheColumnsCannotAnswerVouchesForNothing(string filter) =>
        Assert.Null(CompiledFilter.Compile(filter).PageVouch);

    /// <summary>And what can: an "or" vouches by either side, an "and" only by both.</summary>
    [Theory]
    [InlineData("Elapsed > 5900 or request")]
    [InlineData("not (Elapsed > 5 and request)")]
    [InlineData(null)]
    [InlineData("")]
    public void AFilterOneSideOfWhichTheColumnsAnswerVouchesByThatSide(string? filter) =>
        Assert.NotNull(CompiledFilter.Compile(filter).PageVouch);

    /// <summary>
    /// The premise of the theory above: its filters do split the fixture. One that matched every
    /// row, or none, would pass whatever the page did — a few are meant to (a name no row has),
    /// and no more than a few.
    /// </summary>
    [Fact]
    public async Task TheFiltersSplitTheFixture()
    {
        var everything = await RunAsync(null, forward: true);
        var flat = new List<string>();
        foreach (string filter in AllFilters)
        {
            int matched = everything.Count(CompiledFilter.Compile(filter).Matches);
            if (matched == 0 || matched == Rows) flat.Add($"{filter} ({matched})");
        }
        Assert.True(flat.Count <= 24, $"{flat.Count} of the filters match all rows or none: {string.Join("; ", flat)}");
    }

    /// <summary>
    /// The premise of the fixture: every one of its files is several pages, so that a page's
    /// answers are put together with its neighbours'.
    /// </summary>
    [Fact]
    public void EveryFileIsSeveralPages()
    {
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            Assert.True(reader.BlockCount >= 3, $"{reader.BlockCount} pages for {segment.EventCount} rows");
        }
    }

    // Filters no index has a hint for (an ordering, a `!=`, a not), so that the scan reads every
    // page whole and what is built is decided by the columns alone: the rows that match, and the
    // rows the page does not answer for.
    [Theory]
    [InlineData("Elapsed > 4500", true)]
    [InlineData("Elapsed > 4500", false)]
    [InlineData("Elapsed < 300", false)]
    [InlineData("Elapsed > 2000 and Elapsed < 2100", false)]
    [InlineData("not (Elapsed != 1210)", true)]
    [InlineData("Elapsed >= 100 and not (Elapsed >= 200)", false)]
    [InlineData("Elapsed > '5990'", false)]
    public async Task ARowTheColumnsRuleOutIsNotBuilt_ANumber(string filter, bool forward) =>
        await AssertBuiltAsync(filter, forward, PageAnswersForElapsed, atMost: Rows / 2);

    [Theory]
    [InlineData("Path > '/api/b'", true)]
    [InlineData("Path != '/api/a' and Path != '/api/b' and Path != ''", false)]
    [InlineData("not (Path != '/health')", false)]
    [InlineData("not (Path != 404)", true)]
    [InlineData("endsWith(Path, 'h')", false)]
    [InlineData("Path like '/h_a%'", true)]
    public async Task ARowTheColumnsRuleOutIsNotBuilt_AText(string filter, bool forward) =>
        await AssertBuiltAsync(filter, forward, PageAnswersForPath, atMost: Rows / 2);

    // The level, the service, the template, the time and the ids are columns every row has, so
    // what is built is the rows that match and no other.
    [Theory]
    [InlineData("not (@service != 'Svc.Api')", true)]
    [InlineData("not has(@service)", false)]
    [InlineData("@service > 'Svc.B'", false)]
    [InlineData("not (@mt != 'Request {Row} FAILED')", false)]
    [InlineData("not (@sp != '0000000000005003')", true)]
    public async Task ARowTheColumnsRuleOutIsNotBuilt_AFieldEveryRowHas(string filter, bool forward) =>
        await AssertBuiltAsync(filter, forward, static _ => true, atMost: Rows / 2);

    // A level in the filter can leave a whole file unread (each holds one level), and its rows
    // are then neither built nor ruled out by a page: what is built is still the rows that match.
    [Theory]
    [InlineData("@l > 'Information'", true)]
    [InlineData("not (@l != 'Error') and not (@service != 'Svc.Web')", false)]
    [InlineData("not Error and @service > 'Svc.B'", false)]
    public async Task ARowTheColumnsRuleOutIsNotBuilt_BesideALevel(string filter, bool forward) =>
        await AssertBuiltAsync(filter, forward, static _ => true, atMost: Rows / 2, everyFileIsRead: false);

    private async Task AssertBuiltAsync(string filter, bool forward, Func<int, bool> pageAnswersFor, int atMost, bool everyFileIsRead = true)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);
        Assert.NotNull(compiled.PageFilter);

        // The row's number is its place in the fixture, which is the order a forward read of
        // everything gives.
        int owed = 0, built = 0;
        for (int i = 0; i < everything.Count; i++)
        {
            bool matches = compiled.Matches(everything[i]);
            if (matches) owed++;
            if (matches || !pageAnswersFor(i)) built++;
        }

        long made = SegmentReader.RowsMaterialised, ruledOut = SegmentReader.RowsRuledOut;
        var rows = await RunAsync(filter, forward);

        Assert.Equal(owed, rows.Count);
        Assert.Equal(built, SegmentReader.RowsMaterialised - made);
        if (everyFileIsRead) Assert.Equal(Rows - built, SegmentReader.RowsRuledOut - ruledOut);
        Assert.True(built <= atMost, $"{built} of {Rows} rows were built");
    }

    /// <summary>
    /// A name no row has is absent from every row, and an ordering holds for none: nothing is
    /// built. Against a text the columns turn every row away; against a number no page is opened
    /// at all — no group has the name, and its index says so.
    /// </summary>
    [Fact]
    public async Task AComparisonOfANameNoRowHasBuildsNothing()
    {
        long made = SegmentReader.RowsMaterialised, ruledOut = SegmentReader.RowsRuledOut;
        Assert.Empty(await RunAsync("Missing > 'a'", forward: false));
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Rows, SegmentReader.RowsRuledOut - ruledOut);

        made     = SegmentReader.RowsMaterialised;
        ruledOut = SegmentReader.RowsRuledOut;
        long opened = SegmentReader.PagesOpened;
        Assert.Empty(await RunAsync("Missing > 5", forward: false));
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(0, SegmentReader.RowsRuledOut - ruledOut);
        Assert.Equal(0, SegmentReader.PagesOpened - opened);
    }

    /// <summary>
    /// A dotted name is answered where its first segment is not something to walk into, and left
    /// where it is: the rows with a map under <c>http</c> are built, the others only if they match.
    /// </summary>
    [Fact]
    public async Task ADottedNameIsReadAsOneKeyWhereThereIsNothingToWalkInto()
    {
        const string filter = "not (http.status != 500)";
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);

        int owed = 0, built = 0;
        for (int i = 0; i < everything.Count; i++)
        {
            bool matches = compiled.Matches(everything[i]);
            bool walked  = HeldBy(i) != Held.NoProperties && (i % 16) is 9 or 10 or 13 or 14;
            if (matches) owed++;
            if (matches || walked) built++;
        }
        Assert.True(owed > 100);

        long made = SegmentReader.RowsMaterialised;
        Assert.Equal(owed, (await RunAsync(filter, forward: false)).Count);
        Assert.Equal(built, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>
    /// An or rules a row out only where both of its sides do; one side the columns cannot read,
    /// and it rules out none. Free text they read only for where it does NOT hold
    /// (<see cref="FreeTextOnColumnsTests"/>), so under a not it rules out none either.
    /// </summary>
    [Theory]
    [InlineData("Elapsed > 5900 or contains(@tr, '11')")]
    [InlineData("Elapsed = Row")]
    [InlineData("not request")]
    [InlineData("not (request took)")]
    [InlineData("contains(@tr, '11')")]
    [InlineData("startsWith(@t, '2026')")]
    [InlineData("Tags[0] = 'alpha'")]
    [InlineData("not (Elapsed > 5 and request)")]
    public void AFilterTheColumnsCannotRuleOutARowOfHasNoPagePart(string filter) =>
        Assert.Null(CompiledFilter.Compile(filter).PageFilter);

    /// <summary>
    /// Such parts beside something the columns do read: the page part is there, and reads what
    /// it can. What it rules out is counted of the rows the read wanted — for the last filter the
    /// rows of the pages the index left for its word, and not the whole fixture.
    /// </summary>
    [Theory]
    [InlineData("Elapsed > 5900 and (Path = '/health' or request)", Rows / 2)]
    [InlineData("Elapsed > 5900 and request", Rows / 2)]
    [InlineData("not (Elapsed <= 5900 or request)", Rows / 2)]
    [InlineData("(Elapsed > 5900 or Path = '/health') and request", Rows / 3)]
    public async Task APartTheColumnsCannotReadLeavesTheRestToThem(string filter, int atLeast)
    {
        Assert.NotNull(CompiledFilter.Compile(filter).PageFilter);

        long ruledOut = SegmentReader.RowsRuledOut;
        await RunAsync(filter, forward: false);
        Assert.True(SegmentReader.RowsRuledOut - ruledOut > atLeast, $"{SegmentReader.RowsRuledOut - ruledOut} rows ruled out");
    }
}
