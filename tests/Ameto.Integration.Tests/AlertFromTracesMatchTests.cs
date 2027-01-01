using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// A RULE MADE FROM A TRACES SEARCH COUNTS WHAT THE LIST SHOWS (design canvas «Алерты»,
/// Alerts-from-traces, Alerts-count-traces).
///
/// <para>A RULE OF THE SEARCH ITSELF (<c>traceSearch</c>) gives the list's number whatever the fields are. The rest is of a
/// rule of the query nearest to it, which a page or a script from before such rules makes, and a release before them
/// reads.</para>
///
/// <para>The Traces page's Filter mode lists TRACES — by their root span's name, duration and HTTP code,
/// and by a service or an error on any of their spans — and its Alert button writes the search as
/// TraceQL, which matches SPANS. The client writes the root's fields with the root test,
/// <c>nestedSetParent &lt; 0</c>, so a rule counts one span a trace, its root. The spellings are the
/// table <c>client/src/app/shared/utils/traceql-filter-spellings.json</c>, which the client's
/// <c>traceql.spec.ts</c> checks it writes; here the server reads each one, and over the same traces
/// the list (<c>GET /api/traces</c>, as the page asks for it) and the rule (<c>POST /api/alerts/preview</c>)
/// give one number for every row that counts traces without a status. Where they cannot — a status,
/// which the rule reads off the root alone; a service, or a status alone, or nothing, where the rule
/// counts spans — the difference itself is pinned.</para>
///
/// <para>The traces: roots with children, an OK root whose child failed, a trace whose root never
/// arrived, durations of 0, of 0.5 ms and a nanosecond either side of it, on a bound; names with the
/// signs a pattern reads, beside the names an unescaped pattern would also find; names a space before
/// or after "pay" tells from <c>GET /pay</c>, as the list, which trims no name, tells them; a line feed
/// in a name; HTTP codes just past a class, 300 and 600; an Unset root whose child failed. A trace with
/// two roots has a host of its own (<see cref="AlertFromTracesTwoRootsTests"/>).</para>
/// </summary>
public sealed class AlertFromTracesMatchTests : IClassFixture<AmetoWebAppFactory>
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private const long Ms = 1_000_000L;

    /// <summary>Each host is seeded once, whichever test of the class comes first: every test reads all the traces.</summary>
    private static readonly ConditionalWeakTable<AmetoWebAppFactory, Task> Seeded = new();

    private readonly AmetoWebAppFactory _factory;
    public AlertFromTracesMatchTests(AmetoWebAppFactory factory) => _factory = factory;

    private HttpClient Admin()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        return client;
    }

    // ── The table ────────────────────────────────────────────────────────────────

    internal sealed record Row(string Service, string Name, string Status, string? MinMs, string? MaxMs, string Http, string Query, string Counts, string Address)
    {
        public override string ToString() =>
            $"service={Service} name={Name} status={Status} min={MinMs} max={MaxMs} http={Http} → {Query}";
    }

    private static readonly string TablePath = Path.Combine("client", "src", "app", "shared", "utils", "traceql-filter-spellings.json");

    /// <summary>The client's table, a bound as the text the page sends — the number as the file writes it.</summary>
    private static List<Row> Table()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, TablePath))) d = d.Parent;
        Assert.NotNull(d);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(d!.FullName, TablePath)));
        var rows = new List<Row>();
        foreach (var r in doc.RootElement.GetProperty("rows").EnumerateArray())
        {
            var f = r.GetProperty("fields");
            string Text(string key) => f.TryGetProperty(key, out var v) ? v.GetString()! : "";
            string? Number(string key) => f.TryGetProperty(key, out var v) ? v.GetRawText() : null;
            rows.Add(new Row(Text("service"), Text("name"), Text("status"), Number("minMs"), Number("maxMs"), Text("http"),
                r.GetProperty("query").GetString()!, r.GetProperty("counts").GetString()!, r.GetProperty("address").GetString()!));
        }
        Assert.NotEmpty(rows);
        return rows;
    }

    private static Row Find(string query) => Assert.Single(Table(), r => r.Query == query);

    // ── The traces ───────────────────────────────────────────────────────────────

    private sealed record SpanSeed(string Name, string Service, long DurationNanos, SpanStatusCode Status = SpanStatusCode.Ok, short Http = 0);

    private static SpanSeed Ok(string name, double ms, short http = 0, string service = "web") => new(name, service, (long)(ms * Ms), SpanStatusCode.Ok, http);

    /// <summary>The traces every row is read over: a root and its children, or with no root a span whose parent never arrived.</summary>
    private static readonly (SpanSeed? Root, SpanSeed[] Others)[] Traces =
    [
        (Ok("GET /pay", 200, 500, "checkout"),             [Ok("SELECT pay", 5, service: "db")]),
        (Ok("POST /PAYMENT", 250, 503),                    [new("charge", "payments", 3 * Ms, SpanStatusCode.Error)]),   // an OK root, a failed child
        (new("GET /pay/status", "checkout", 500_000, SpanStatusCode.Error, 200), []),                                     // 0.5 ms exactly
        (new("GET /health", "web", 0, SpanStatusCode.Unset, 200), []),                                                    // 0
        (null,                                             [new("pay later", "checkout", 300 * Ms, SpanStatusCode.Error, 500)]),   // no root
        (new("GET /axb", "web", 499_999, SpanStatusCode.Ok, 404), []),                                                    // a nanosecond under 0.5 ms
        (new("a.b", "web", 500_001, SpanStatusCode.Ok, 404), [Ok("a.b", 1, 404)]),                                       // a nanosecond over
        (Ok("x`y.z", 1), []),
        (Ok("say \"hi\"", 2.5, 201),                       [Ok("lookup", 1, 404)]),
        (Ok("C:\\new", 2), []),
        (Ok("C:/new", 5), []),
        (Ok("a\\\"b", 5), []),
        (Ok("foo()", 5), []),
        (Ok("foo", 5), []),                                                                                               // what `foo()` unescaped finds
        (Ok("[v2]*", 5), []),
        (Ok("v2", 5), []),                                                                                                // what `[v2]*` unescaped finds
        (Ok("checkout", 10, 200, "checkout"),              [Ok("pay", 2, service: "checkout")]),                           // a child named pay
        (new("GET /fail", "web", 5 * Ms, SpanStatusCode.Error), [new("db fail", "db", Ms, SpanStatusCode.Error)]),
        (Ok("pay now", 5), []),                                                                                           // "pay ", which GET /pay is not
        (Ok("send pay", 5), []),                                                                                          // " pay", which GET /pay is not
        (new("GET /unset", "web", 3 * Ms, SpanStatusCode.Unset, 204), [new("unset child", "web", Ms, SpanStatusCode.Error)]),  // an Unset root, a failed child
        (Ok("GET /moved", 5, 300), []),                                                                                   // just past 2xx
        (Ok("GET /odd", 5, 600), []),                                                                                     // just past 5xx
        (Ok("x^y$z+w?{1}|q", 5), []),                                                                                     // the signs a pattern reads; no decoy: see below
        (Ok("a.\nb", 5), []),                                                                                             // a line feed in the name
        (Ok("a.\nb!", 5), []),                                                                                            // and another, so the row tells from a.b
    ];

    /// <summary>Every trace twenty minutes ago, ten milliseconds apart, its spans a millisecond after its root.</summary>
    private static async Task SeedAsync(AmetoWebAppFactory factory)
    {
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);
        long start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 20 * 60_000L) * Ms;
        for (int t = 0; t < Traces.Length; t++)
        {
            var (root, others) = Traces[t];
            ulong trace = (ulong)(t + 1) * 100;
            if (root is not null) Write(engine, trace, trace, default, start + t * 10 * Ms, root);
            for (int k = 0; k < others.Length; k++)
                // A child's parent is the root; with no root, a span nobody sent.
                Write(engine, trace, trace + 1 + (ulong)k, new SpanId(trace + (root is null ? 99UL : 0UL)), start + t * 10 * Ms + Ms, others[k]);
        }

        static void Write(TraceStorageEngine engine, ulong trace, ulong id, SpanId parent, long startNano, SpanSeed s) =>
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, trace), SpanId = new SpanId(id), ParentSpanId = parent,
                StartTimeUnixNano = startNano, DurationNanos = s.DurationNanos,
                Name = s.Name, ServiceName = s.Service, Kind = SpanKind.Server, Status = s.Status, HttpStatusCode = s.Http,
            }));
    }

    private Task Seed() => Seeded.GetValue(_factory, SeedAsync);

    // ── The two counts ───────────────────────────────────────────────────────────

    /// <summary>The rows the Traces page lists for the row's fields, asked for as the page asks: the last hour.</summary>
    internal static async Task<int> ListCount(HttpClient client, Row row)
    {
        var now = DateTimeOffset.UtcNow;
        var q = new StringBuilder($"/api/traces?limit=1000&from={Uri.EscapeDataString(now.AddHours(-1).ToString("O"))}"
                                + $"&to={Uri.EscapeDataString(now.AddMinutes(1).ToString("O"))}");
        void Add(string key, string? value) { if (!string.IsNullOrEmpty(value)) q.Append('&').Append(key).Append('=').Append(Uri.EscapeDataString(value)); }
        Add("service", row.Service);
        Add("name", row.Name);
        Add("status", row.Status);
        Add("minDurationMs", row.MinMs);
        Add("maxDurationMs", row.MaxMs);
        Add("httpStatus", row.Http);
        using var response = await client.GetAsync(q.ToString());
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{row}: {(int)response.StatusCode} {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetArrayLength();
    }

    /// <summary>What a count rule on the row's query reads over the last hour, as the rule editor's preview asks for it.</summary>
    internal static Task<int> RuleCount(HttpClient client, Row row) => Preview(client, row, new
    {
        source = "Trace", filter = row.Query, measure = new { kind = "count" }, threshold = 1.0, windowSeconds = 3600, stringEscapes = true,
    });

    /// <summary>What a rule of the row's fields themselves counts over it.</summary>
    internal static Task<int> TraceRuleCount(HttpClient client, Row row) => Preview(client, row, new
    {
        source = "Trace", threshold = 1.0, windowSeconds = 3600,
        traceSearch = new
        {
            service = row.Service, name = row.Name, status = row.Status, httpStatus = row.Http, minDurationMs = MsOf(row.MinMs), maxDurationMs = MsOf(row.MaxMs),
        },
    });

    private static double? MsOf(string? written) => written is null ? null : double.Parse(written, CultureInfo.InvariantCulture);

    private static async Task<int> Preview(HttpClient client, Row row, object rule)
    {
        using var response = await client.PostAsJsonAsync("/api/alerts/preview", rule);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{row}: {(int)response.StatusCode} {body}");
        using var doc = JsonDocument.Parse(body);
        return (int)doc.RootElement.GetProperty("value").GetDouble();
    }

    // ── The facts ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Every_spelling_the_client_writes_is_a_filter_the_server_takes()
    {
        using var admin = Admin();
        foreach (var row in Table())
        {
            using var response = await admin.PostAsJsonAsync("/api/alerts/validate", new
            {
                source = "Trace", filter = row.Query, measure = new { kind = "count" }, stringEscapes = true,
            });
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{row}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    /// <summary>
    /// Whatever the fields are, a status and a service too: one walk finds the list's rows and the rule's number.
    /// </summary>
    [Fact]
    public async Task A_rule_of_the_search_itself_counts_the_traces_the_list_shows()
    {
        await Seed();
        using var admin = Admin();
        foreach (var row in Table())
        {
            Assert.Equal((await ListCount(admin, row), row), (await TraceRuleCount(admin, row), row));
            // And the query it is stored with counts what the page's own does.
            Assert.Equal((await RuleCount(admin, row), row), (await RuleCount(admin, row with { Query = Near(row) }), row));
        }
    }

    private static string Near(Row row) => Search(row).NearQuery();

    private static AlertTraceSearch Search(Row row) => new AlertTraceSearch
    {
        Service = row.Service, Name = row.Name, Status = row.Status, HttpStatus = row.Http, MinDurationMs = MsOf(row.MinMs), MaxDurationMs = MsOf(row.MaxMs),
    }.Tidied();

    /// <summary>
    /// Such a rule is stored with the query nearest to it, for a release that does not know the search: the one that the page
    /// of that release wrote.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("ru-RU")]   // a decimal comma
    public void The_query_nearest_to_a_search_is_the_one_the_client_writes_and_its_address_the_one_it_reads(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            foreach (var row in Table())
            {
                Assert.Equal(row.Query.Replace("1e-7ms", "1E-07ms"), Near(row));   // an exponent as this language spells it

                // And the page's address with the search, which the client is shown to read back as its fields.
                var    to    = new DateTimeOffset(2027, 1, 1, 12, 15, 30, TimeSpan.FromHours(5));
                string after = (row.Address.Length == 0 ? "" : row.Address + "&") + "range=custom&cfrom=2027-01-01T07:10:30Z&cto=2027-01-01T07:15:30Z";
                Assert.Equal("https://x.test/traces?" + after, Search(row).LinkOn("https://x.test", to.AddMinutes(-5), to));
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    /// <summary>The number of traces each row of the root's fields finds — none of them 0, so no row agrees by finding nothing.</summary>
    public static TheoryData<string, int> RootRows => new()
    {
        { """{ nestedSetParent < 0 && name =~ ".*pay.*" }""", 5 },                 // the roots of pay, PAYMENT, pay/status, pay now and send pay, not the child named pay
        { """{ nestedSetParent < 0 && name =~ ".*PAY.*" }""", 5 },
        { """{ nestedSetParent < 0 && name =~ ".*pay.*" && duration >= 200ms && .http.status_code >= 500 && .http.status_code < 600 }""", 2 },
        { "{ nestedSetParent < 0 && duration >= 0.5ms }", 23 },                    // all 25 roots but 0 and 0.5 ms less a nanosecond
        { "{ nestedSetParent < 0 && duration <= 0ms }", 1 },
        { "{ nestedSetParent < 0 }", 25 },                                         // a minimum of 0: every trace whose root arrived
        { "{ nestedSetParent < 0 && duration >= 0.5ms && duration <= 0.5ms }", 1 },
        { "{ nestedSetParent < 0 && duration >= 1ms && duration <= 2.5ms }", 3 },
        { "{ nestedSetParent < 0 && duration >= 1e-7ms }", 24 },                   // an exponent, as String(ms) writes it: all but 0
        { "{ nestedSetParent < 0 && .http.status_code = 404 }", 2 },               // not the children of 404
        { "{ nestedSetParent < 0 && .http.status_code >= 200 && .http.status_code < 300 }", 5 },   // not 300
        { "{ nestedSetParent < 0 && .http.status_code >= 500 && .http.status_code < 600 }", 2 },   // not 600, nor the rootless 500
        { "{ nestedSetParent < 0 && name =~ `.*a\\.b.*` }", 1 },                   // not GET /axb
        { "{ nestedSetParent < 0 && name =~ \".*x`y\\\\.z.*\" }", 1 },
        { "{ nestedSetParent < 0 && name =~ \".*say \\\"hi\\\".*\" }", 1 },
        { "{ nestedSetParent < 0 && name =~ `.*C:\\\\new.*` }", 1 },               // not C:/new
        { "{ nestedSetParent < 0 && name =~ `.*a\\\\\"b.*` }", 1 },
        { "{ nestedSetParent < 0 && name =~ `.*foo\\(\\).*` }", 1 },               // not foo
        { "{ nestedSetParent < 0 && name =~ `.*\\[v2\\]\\*.*` }", 1 },             // not v2
        // The list trims no name: the spaces around one are its own, and a blank one is none.
        { """{ nestedSetParent < 0 && name =~ ".*pay .*" }""", 1 },                // pay now, not GET /pay or send pay
        { """{ nestedSetParent < 0 && name =~ ".* pay.*" }""", 1 },                // send pay, not GET /pay or the child SELECT pay
        { "{ nestedSetParent < 0 && duration >= 200ms }", 2 },                     // a blank service and name: pay and PAYMENT, not the rootless 300 ms
        // No decoy beside it, unlike foo() and [v2]*: any of these signs left unescaped loses the name
        // itself (0 for 1), and a decoy that pattern found — q… for |, x^y$z+w?|q for {1} — would make
        // it 1 for 1 again. A lone { is a letter to .NET (\?{1\} reads ?{1}): only the client's checks,
        // which compare the text, see it.
        { "{ nestedSetParent < 0 && name =~ `.*x\\^y\\$z\\+w\\?\\{1\\}\\|q.*` }", 1 },   // | is a sign, not a choice
        { """{ nestedSetParent < 0 && name =~ ".*a\\.\nb.*" }""", 2 },             // both, not a.b
    };

    [Theory]
    [MemberData(nameof(RootRows))]
    public async Task A_rule_of_the_root_fields_counts_the_traces_the_list_shows(string query, int traces)
    {
        await Seed();
        using var admin = Admin();
        var row = Find(query);
        Assert.Equal("traces", row.Counts);
        Assert.Equal(traces, await ListCount(admin, row));
        Assert.Equal(traces, await RuleCount(admin, row));
    }

    /// <summary>Every row that counts traces without a status is above: none of the table goes untried.</summary>
    [Fact]
    public void Every_row_of_the_root_fields_is_counted_both_ways()
    {
        var tried = RootRows.Select(r => (string)r[0]).ToHashSet();
        Assert.All(Table().Where(r => r.Counts == "traces" && r.Status.Length == 0), r => Assert.Contains(r.Query, tried));
    }

    /// <summary>
    /// The one place a rule of the root's fields and the list differ, pinned: a status. The list shows a
    /// trace as Error where any span failed, the rule reads the root's own — so the trace of an OK root
    /// whose child failed is the list's under Error, and the rule's under Ok. The editor says so.
    /// </summary>
    [Theory]
    [InlineData("""{ nestedSetParent < 0 && status = error && name =~ ".*pay.*" }""", 2, 1)]   // the list: PAYMENT and pay/status; the rule: pay/status
    [InlineData("""{ nestedSetParent < 0 && status = ok && name =~ ".*pay.*" }""",    3, 4)]   // the list: pay, pay now and send pay; the rule: PAYMENT too
    [InlineData("{ nestedSetParent < 0 && status = unset && .http.status_code >= 200 && .http.status_code < 300 }", 1, 2)]   // the list: health; the rule: unset too
    public async Task A_status_beside_the_root_fields_is_the_roots_own(string query, int listed, int counted)
    {
        await Seed();
        using var admin = Admin();
        var row = Find(query);
        Assert.Equal("traces", row.Counts);
        Assert.Equal((listed, counted), (await ListCount(admin, row), await RuleCount(admin, row)));
    }

    /// <summary>
    /// A service, a status alone, or nothing: the rule counts spans, and the list traces — pinned. No
    /// root test beside a service: one deep in its traces has no root span, and the rule would count 0.
    /// </summary>
    [Theory]
    [InlineData("""{ service = "checkout" && status = error && name =~ ".*pay.*" }""", 1, 2)]   // pay/status; and the span of the trace with no root
    [InlineData("""{ service = "checkout" }""",                                       3, 5)]   // its traces whose root arrived; each of its spans
    [InlineData("{ status = error }",                                                 5, 6)]   // a trace with an error; each failed span
    [InlineData("",                                                                    26, 33)] // every trace; every span
    public async Task A_service_or_a_status_alone_counts_spans(string query, int listed, int counted)
    {
        await Seed();
        using var admin = Admin();
        var row = Find(query);
        Assert.Equal("spans", row.Counts);
        Assert.Equal((listed, counted), (await ListCount(admin, row), await RuleCount(admin, row)));
    }
}

/// <summary>
/// A TRACE WITH TWO ROOTS — two spans with no parent. The list reads one of them, the first it meets:
/// here, with both still in memory, the first stored (once on disk, a segment holds its spans in start
/// order, and the memory is read before the segments); a rule of the root's fields counts each. The
/// difference pinned (docs/API.md, «From the Traces page»), on a host of its own: beside the traces of
/// <see cref="AlertFromTracesMatchTests"/> it would move every count of theirs that takes both roots.
/// </summary>
public sealed class AlertFromTracesTwoRootsTests : IClassFixture<AmetoWebAppFactory>
{
    private const long Ms = 1_000_000L;
    private static readonly ConditionalWeakTable<AmetoWebAppFactory, Task> Seeded = new();

    private readonly AmetoWebAppFactory _factory;
    public AlertFromTracesTwoRootsTests(AmetoWebAppFactory factory) => _factory = factory;

    /// <summary>One trace twenty minutes ago: the root GET /alpha, stored first, and the root beta a millisecond after it.</summary>
    private static async Task SeedAsync(AmetoWebAppFactory factory)
    {
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        long start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 20 * 60_000L) * Ms;
        Write(7001, "GET /alpha", start);
        Write(7002, "beta", start + Ms);

        void Write(ulong id, string name, long startNano) =>
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, 7000), SpanId = new SpanId(id), ParentSpanId = default,
                StartTimeUnixNano = startNano, DurationNanos = 5 * Ms,
                Name = name, ServiceName = "web", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
            }));
    }

    [Theory]
    [InlineData("""{ nestedSetParent < 0 && name =~ ".*beta.*" }""", "beta", null, 0, 1)]   // the list reads GET /alpha alone
    [InlineData("{ nestedSetParent < 0 }",                            "",     "0",  1, 2)]   // a minimum of 0: the trace once; each root
    public async Task The_list_reads_the_first_root_and_the_rule_each(string query, string name, string? minMs, int listed, int counted)
    {
        await Seeded.GetValue(_factory, SeedAsync);
        using var admin = _factory.CreateClient();
        admin.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        var row = new AlertFromTracesMatchTests.Row("", name, "", minMs, null, "", query, "traces", Address: "");
        Assert.Equal((listed, counted, listed),
            (await AlertFromTracesMatchTests.ListCount(admin, row), await AlertFromTracesMatchTests.RuleCount(admin, row), await AlertFromTracesMatchTests.TraceRuleCount(admin, row)));
    }
}
