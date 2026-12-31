using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Ameto.Alerts;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Integration.Tests;

/// <summary>
/// <see cref="TraceQLExecutor.AggregateAsync"/>: the spans a TraceQL filter selects, by group — read
/// from the bytes of each span's attributes, its keys named as the parser names fields, its text the
/// text a filter compares. The spans come from a provider that hands over exactly what a test gives
/// it, newest first, and stops where the limit says, as the engine's scan does.
/// </summary>
public sealed class SpanAggregationTests
{
    private static readonly DateTimeOffset To   = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = To.AddMinutes(-5);

    // ── Keys ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("service",                   SpanGroupField.Service,    null)]
    [InlineData("service.name",              SpanGroupField.Service,    null)]
    [InlineData("SERVICE",                   SpanGroupField.Service,    null)]
    [InlineData("name",                      SpanGroupField.Name,       null)]
    [InlineData("span.name",                 SpanGroupField.Name,       null)]
    [InlineData("kind",                      SpanGroupField.Kind,       null)]
    [InlineData("status",                    SpanGroupField.Status,     null)]
    [InlineData(".http.status_code",         SpanGroupField.HttpStatus, null)]
    [InlineData(".http.response.status_code", SpanGroupField.HttpStatus, null)]
    [InlineData(".http.route",               SpanGroupField.Attribute,  "http.route")]
    [InlineData("  .db.system  ",            SpanGroupField.Attribute,  "db.system")]
    [InlineData("tenant",                    SpanGroupField.Attribute,  "tenant")]
    public void A_key_is_named_as_the_parser_names_a_field(string text, SpanGroupField field, string? attribute)
    {
        var key = SpanGroupKey.Parse(text);
        Assert.Equal(field, key.Field);
        Assert.Equal(attribute, key.Attribute);
        Assert.Equal(text.Trim(), key.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("duration")]
    [InlineData(".")]
    [InlineData("service name")]
    [InlineData("{ service }")]
    [InlineData(".a = 1")]
    [InlineData("\"service\"")]
    public void A_key_that_is_not_one_field_or_attribute_is_refused(string text) =>
        Assert.Throws<TraceQLException>(() => SpanGroupKey.Parse(text));

    // ── Groups ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_built_in_field_reads_as_the_filter_reads_it()
    {
        var spans = new[]
        {
            Span(1, "checkout", "GET /pay", SpanKind.Server, SpanStatusCode.Error, http: 503),
            Span(2, "checkout", "GET /pay", SpanKind.Server, SpanStatusCode.Error, http: 503),
            Span(3, "billing",  "charge",   SpanKind.Client, SpanStatusCode.Unset, http: 0),
            Span(4, "billing",  "charge",   SpanKind.Consumer, SpanStatusCode.Ok,  http: 0),
        };
        var agg = await Aggregate(spans, "{}", ["service", "kind", "status", ".http.status_code"]);

        Assert.Equal(3, agg.GroupsFound);
        Assert.Equal(new[] { "V:checkout", "V:server", "V:error", "V:503" }, Parts(agg.Groups[0]));
        Assert.Equal(2, agg.Groups[0].Count);
        var rest = agg.Groups.Skip(1).Select(Parts).ToList();
        Assert.Contains(new[] { "V:billing", "V:client", "V:unset", "A" }, rest);
        Assert.Contains(new[] { "V:billing", "V:consumer", "V:ok", "A" }, rest);

        var byName = await Aggregate(spans, "{}", ["span.name"]);
        Assert.Equal(new[] { "V:GET /pay", "V:charge" }, byName.Groups.Select(g => Parts(g)[0]).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task An_attribute_reads_as_the_text_a_filter_compares_and_never_shows_a_complex_value()
    {
        var spans = new[]
        {
            Span(1, attrs: [("k", "text")]),
            Span(2, attrs: [("k", 42L)]),
            Span(3, attrs: [("k", 1.5)]),
            Span(4, attrs: [("k", true)]),
            Span(5, attrs: [("k", null)]),
            Span(6, attrs: [("other", "x")]),
            Span(7, attrs: [("k", new object[] { "secret", 1L })]),
            Span(8),
        };
        var agg = await Aggregate(spans, "{}", [".k"]);

        var parts = agg.Groups.Select(g => Parts(g)[0]).ToHashSet();
        Assert.Equal(
            new HashSet<string>
            {
                "V:text", "V:" + SpanAttributeBlob.InvariantText(42L), "V:" + SpanAttributeBlob.InvariantText(1.5),
                "V:" + bool.TrueString, "A", "C",
            },
            parts);
        // nil, a missing key and no attributes at all are one group: absent.
        Assert.Equal(3, agg.Groups.Single(g => g.Key[0].Kind == SpanKeyKind.Absent).Count);
        // An array is complex, and its content is nowhere in the answer.
        var complex = agg.Groups.Single(g => g.Key[0].Kind == SpanKeyKind.Complex);
        Assert.Null(complex.Key[0].Text);
    }

    /// <summary>
    /// A file hands over those attributes alone that the reader says it looks at. The groups are the same wherever the
    /// spans are.
    /// </summary>
    [Theory]
    [InlineData(".k")]
    [InlineData("service", ".k", ".other")]
    public async Task Spans_in_a_file_are_grouped_as_they_were_in_memory(params string[] keys)
    {
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-span-groups-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
            engine.LoadColdSegments();
            for (int i = 1; i <= 60; i++)
                Assert.True(engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(7, (ulong)i), SpanId = new SpanId((ulong)i), StartTimeUnixNano = (To.ToUnixTimeMilliseconds() - i * 10L) * 1_000_000L,
                    DurationNanos = 1_000_000, Name = "op", ServiceName = i % 2 == 0 ? "shop" : "bank", Kind = SpanKind.Server,
                    AttributesBytes = i % 5 == 0 ? [] : Blob(("k", $"value {i % 3}"), ("other", (long)(i % 2)), ("more", "nobody asks")),
                }));

            var inMemory = await Groups();
            engine.FlushHotTier();
            Assert.Equal((1, 0), (engine.ColdSegmentCountForTest, engine.HotSpansForTest.Count));
            Assert.Equal(inMemory, await Groups());
            Assert.Equal(keys.Length == 1 ? 4 : 8, inMemory.Count);
            Assert.Contains(inMemory, static group => group.Contains("V:value 2", StringComparison.Ordinal));

            async Task<List<string>> Groups()
            {
                var agg = await TraceQLExecutor.AggregateAsync(engine, TraceQLParser.Parse("{}"), From, To, keys.Select(SpanGroupKey.Parse).ToArray(), 1_000, 1_000, CancellationToken.None);
                return [.. agg.Groups.Select(static g => $"{string.Join(", ", Parts(g))}: {g.Count}").Order(StringComparer.Ordinal)];
            }
        }
        finally { TestDataDirectory.Delete(dir); }
    }

    [Fact]
    public async Task The_last_copy_of_a_key_is_the_one_that_counts()
    {
        var spans = new[]
        {
            SpanWithBlob(1, Blob(("k", "first"), ("k", "last"))),
            SpanWithBlob(2, Blob(("k", "first"), ("k", null))),
        };
        var agg = await Aggregate(spans, "{}", [".k"]);

        Assert.Equal(new[] { "V:last" }, Parts(agg.Groups.Single(g => g.Key[0].Kind == SpanKeyKind.Value)));
        Assert.Single(agg.Groups, g => g.Key[0].Kind == SpanKeyKind.Absent);
    }

    [Fact]
    public async Task A_record_built_from_a_dictionary_reads_as_its_bytes_would()
    {
        (string, object?)[] attrs = [("s", "text"), ("i", 7L), ("n", 3), ("d", 0.25), ("f", 2.5f), ("b", false), ("a", new[] { 1L }), ("z", null)];
        var fromBytes = await Aggregate([Span(1, attrs: attrs)], "{}", [".s", ".i", ".d", ".b"]);
        var fromMap   = await Aggregate([SpanWithMap(1, attrs)], "{}", [".s", ".i", ".d", ".b"]);
        Assert.Equal(Parts(fromBytes.Groups[0]), Parts(fromMap.Groups[0]));

        var odd = await Aggregate([SpanWithMap(2, attrs)], "{}", [".n", ".f", ".a", ".z"]);
        Assert.Equal(new[] { "V:3", "V:2.5", "C", "A" }, Parts(odd.Groups[0]));
    }

    [Fact]
    public async Task A_map_that_will_not_read_whole_is_asked_key_by_key_as_the_filter_asks_it()
    {
        // A uint64 past long.MaxValue under one key: the one-walk read refuses the whole map, a
        // key asked alone refuses only that key — as SpanPredicateEvaluator reads such a span.
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("big"); w.Write(ulong.MaxValue);
        w.Write("k");   w.Write("kept");
        w.Flush();
        var agg = await Aggregate([SpanWithBlob(1, buf.WrittenSpan.ToArray())], "{}", [".big", ".k"]);
        Assert.Equal(new[] { "A", "V:kept" }, Parts(agg.Groups.Single()));
    }

    // ── What is counted ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Only_a_span_the_filter_answers_true_for_is_counted()
    {
        var spans = new[]
        {
            Span(1, attrs: [("k", "a")]),
            Span(2, attrs: [("k", "b")]),
            Span(3),                      // no k: unknown to both filters below, so in neither
        };
        Assert.Equal(1, (await Aggregate(spans, "{ .k = \"a\" }", [])).SpansMatched);
        Assert.Equal(1, (await Aggregate(spans, "{ !(.k = \"a\") }", [])).SpansMatched);
        Assert.Equal(3, (await Aggregate(spans, "{ !(.k = \"a\") }", [])).SpansExamined);
    }

    [Fact]
    public async Task A_group_holds_its_count_errors_durations_longest_and_sum()
    {
        var spans = new[]
        {
            Span(1, status: SpanStatusCode.Error, durationMs: 3),
            Span(2, durationMs: 40),
            Span(3, status: SpanStatusCode.Error, durationMs: 700),
            Span(4, status: SpanStatusCode.Ok,    durationMs: 7),
        };
        var g = (await Aggregate(spans, "{}", [])).Groups.Single();

        Assert.Empty(g.Key);
        Assert.Equal(4, g.Count);
        Assert.Equal(2, g.Errors);
        Assert.Equal(700_000_000L, g.MaxDurationNanos);
        Assert.Equal(750_000_000d, g.TotalDurationNanos);
        var expected = new uint[HistogramBuckets.Count];
        foreach (var ms in new[] { 3, 40, 700, 7 }) expected[HistogramBuckets.IndexOf(ms * 1_000_000L)]++;
        Assert.Equal(expected, g.Buckets);
    }

    /// <summary>
    /// A service in any case is one group, as the engine compares a service; the group is named by the
    /// least of its spellings met, in ordinal order — the same name whichever spelling is met first.
    /// </summary>
    [Fact]
    public async Task A_service_in_any_case_is_one_group_named_by_the_least_of_its_spellings()
    {
        var spans = new[]
        {
            Span(1, service: "checkout"),
            Span(2, service: "Checkout"),
            Span(3, service: "billing"),
            Span(4, service: "CHECKOUT", name: "pay"),
            Span(5, service: "checkout", name: "pay"),
        };

        var agg = await Aggregate(spans, "{}", ["service"]);
        Assert.Equal(2, agg.GroupsFound);
        Assert.Equal(new[] { "V:CHECKOUT" }, Parts(agg.Groups[0]));
        Assert.Equal(4, agg.Groups[0].Count);
        Assert.Equal(new[] { "V:billing" }, Parts(agg.Groups[1]));

        var reversed = await Aggregate([.. Enumerable.Reverse(spans)], "{}", ["service"]);
        Assert.Equal(new[] { "V:CHECKOUT" }, Parts(reversed.Groups[0]));

        // With another key: the service folds, the name keeps its groups.
        var byBoth = await Aggregate(spans, "{}", ["name", "service"]);
        Assert.Equal(
            new[] { "V:op|V:CHECKOUT", "V:op|V:billing", "V:pay|V:CHECKOUT" },
            byBoth.Groups.Select(g => string.Join("|", Parts(g))).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>The name and the attributes are data: grouped by their exact text, not folded as the service is.</summary>
    [Fact]
    public async Task The_name_and_an_attribute_are_grouped_by_their_exact_text()
    {
        var spans = new[]
        {
            Span(1, name: "GET /pay", attrs: [("route", "/pay")]),
            Span(2, name: "get /pay", attrs: [("route", "/PAY")]),
        };
        Assert.Equal(2, (await Aggregate(spans, "{}", ["name"])).GroupsFound);
        Assert.Equal(2, (await Aggregate(spans, "{}", [".route"])).GroupsFound);
    }

    /// <summary>The most spans a call reads is what a search on the Traces page reads: 10 000, whatever the limit asked.</summary>
    [Fact]
    public async Task A_span_limit_above_ten_thousand_reads_ten_thousand()
    {
        Assert.Equal(10_000, TraceQLExecutor.MaxAggregateSpans);
        var spans = Enumerable.Range(1, 10_001).Select(i => Span(i)).ToArray();

        var agg = await Aggregate(spans, "{}", [], spanLimit: 50_000);

        Assert.True(agg.Truncated);
        Assert.Equal(SpanScanStop.Limit, agg.StopCause);
        Assert.Equal(10_000, agg.SpansMatched);
    }

    [Fact]
    public async Task A_read_that_stops_at_its_limit_says_so_and_how_many_spans_it_read()
    {
        var spans = Enumerable.Range(1, 5).Select(i => Span(i)).ToArray();

        var whole = await Aggregate(spans, "{}", [], spanLimit: 5);
        Assert.False(whole.Truncated);
        Assert.Equal(long.MinValue, whole.ScanFloorNano);

        var part = await Aggregate(spans, "{}", [], spanLimit: 3);
        Assert.True(part.Truncated);
        Assert.Equal(SpanScanStop.Limit, part.StopCause);
        Assert.Equal(3, part.SpansMatched);
        Assert.Equal(3, part.Groups.Single().Count);
        Assert.Equal(spans[3].StartTimeUnixNano, part.ScanFloorNano);
        Assert.Equal(spans[3].StartTimeUnixNano, part.StopFloorNano);
    }

    [Fact]
    public async Task The_largest_groups_are_kept_whenever_they_were_first_met_and_the_rest_are_counted()
    {
        // Newest first: "early" is met first and is the smallest; "big", met last, is the largest.
        var spans = new List<SpanRecord> { Span(1, service: "early") };
        for (int i = 0; i < 3; i++) spans.Add(Span(2 + i, service: "middle"));
        for (int i = 0; i < 5; i++) spans.Add(Span(5 + i, service: "big"));

        var agg = await Aggregate(spans, "{}", ["service"], groupLimit: 2);

        Assert.Equal(3, agg.GroupsFound);
        Assert.Equal(new[] { "V:big", "V:middle" }, agg.Groups.Select(g => Parts(g)[0]).ToArray());
        Assert.Equal(9, agg.SpansMatched);
    }

    [Fact]
    public async Task Cancelled_it_answers_nothing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TraceQLExecutor.AggregateAsync(
            new ListProvider([Span(1)]), TruePredicate.Instance, From, To, [], 10, 10, cts.Token));
    }

    [Fact]
    public async Task More_keys_than_it_takes_are_refused()
    {
        var keys = Enumerable.Range(0, TraceQLExecutor.MaxAggregateKeys + 1).Select(i => SpanGroupKey.Parse($".k{i}")).ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TraceQLExecutor.AggregateAsync(
            new ListProvider([]), TruePredicate.Instance, From, To, keys, 10, 10, CancellationToken.None));
    }

    /// <summary>
    /// Nothing is allocated for a span folded into a group already met: ten times the spans, the
    /// same few groups, the same allocation. Each span carries its key as an attribute, so the key
    /// is read from its bytes every time, and its service in one of two spellings, so every other
    /// span's service is folded into the group of the first.
    /// </summary>
    [Fact]
    public void Folding_a_span_into_a_group_it_has_met_allocates_nothing()
    {
        static SpanRecord Keyed(int i) => Span(i, service: i % 2 == 0 ? "svc" : "SVC", attrs: [("route", "/r" + (i % 3))]);
        var few  = Enumerable.Range(1, 1_000).Select(Keyed).ToArray();
        var many = Enumerable.Range(1, 10_000).Select(Keyed).ToArray();
        var keys = new[] { SpanGroupKey.Parse("service"), SpanGroupKey.Parse(".route") };
        var predicate = TraceQLParser.Parse("{ .route != \"/none\" }");

        AllocatedBy(few, predicate, keys, below: 1);   // warm: the code paths jitted, the pools filled

        // Both sides read in up to five windows (AllocationWindows), each at its fewest. The 1 000
        // spans are the baseline: their windows end only at one that reads nothing. The 10 000 end
        // at the first under the bound.
        var a = AllocatedBy(few,  predicate, keys, below: 1);
        var b = AllocatedBy(many, predicate, keys, below: a.Fewest + 4_096);

        Assert.True(b.Fewest - a.Fewest < 4_096,
            $"1 000 spans allocated {a.Fewest:N0} bytes, 10 000 spans {b.Fewest:N0}: {b.Fewest - a.Fewest:N0} more for 9 000 more spans " +
            $"(the windows: {a}; {b})");
    }

    private static AllocationReadings AllocatedBy(SpanRecord[] spans, SpanPredicate predicate, SpanGroupKey[] keys, long below)
    {
        var provider = new ListProvider(spans);
        var tasks = new Task<SpanAggregation>[AllocationWindows.Most];
        var readings = AllocationWindows.Measure(below, window =>
            tasks[window] = TraceQLExecutor.AggregateAsync(provider, predicate, From, To, keys, TraceQLExecutor.MaxAggregateSpans, 100, CancellationToken.None));
        for (int window = 0; window < readings.Count; window++)
        {
            Assert.True(tasks[window].IsCompletedSuccessfully);   // the provider yields synchronously: the whole read ran on this thread
            Assert.Equal(spans.Length, tasks[window].GetAwaiter().GetResult().SpansMatched);
        }
        return readings;
    }

    // ── A long key part (Д1) ────────────────────────────────────────────────────

    /// <summary>
    /// A PART PAST 1 024 CHARACTERS IS KEPT SHORTENED: its first 1 000, an ellipsis and 16 hex digits of the
    /// SHA-256 of the whole value's UTF-8 — the hash the alerts cut a part by — marked so, with its hash. The
    /// same value gives the same part from one read to the next.
    /// </summary>
    [Fact]
    public async Task A_key_part_past_its_length_is_kept_shortened_with_the_hash_of_the_whole_value()
    {
        string whole = LongValue("SELECT * FROM payments WHERE id = $1; ", 1_500);
        SpanRecord[] spans = [Span(1, attrs: [("stmt", whole)]), Span(2, attrs: [("stmt", whole)])];

        var agg = await Aggregate(spans, "{}", [".stmt"]);

        var group = Assert.Single(agg.Groups);
        var part  = Assert.Single(group.Key);
        Assert.Equal((2L, SpanKeyKind.Value, true, HashOf(whole)), (group.Count, part.Kind, part.Shortened, part.Hash));
        Assert.Equal(string.Concat(whole.AsSpan(0, 1_000), "… #", HashOf(whole)), part.Text);
        Assert.Equal(part, Assert.Single(Assert.Single((await Aggregate(spans, "{}", [".stmt"])).Groups).Key));

        string kept = LongValue("SELECT 1; ", 1_024);   // as long as a part is kept whole
        var short_ = Assert.Single(Assert.Single((await Aggregate([Span(1, attrs: [("stmt", kept)])], "{}", [".stmt"])).Groups).Key);
        Assert.Equal((kept, false, (string?)null), (short_.Text, short_.Shortened, short_.Hash));
    }

    /// <summary>Two long values that begin alike are two groups: the hash is of the whole value, not of what is kept.</summary>
    [Fact]
    public async Task Two_long_values_that_begin_alike_are_two_groups()
    {
        string a = LongValue("SELECT 1; ", 1_200) + "a", b = LongValue("SELECT 1; ", 1_200) + "b";

        var agg = await Aggregate([Span(1, attrs: [("stmt", a)]), Span(2, attrs: [("stmt", b)])], "{}", [".stmt"]);

        Assert.Equal(2, agg.GroupsFound);
        Assert.Equal(new[] { HashOf(a), HashOf(b) }.Order(), agg.Groups.Select(g => g.Key[0].Hash!).Order());
    }

    /// <summary>A short value written as a long one is shortened is a group of its own: the two read alike, and are told apart.</summary>
    [Fact]
    public async Task A_short_value_that_reads_as_a_shortened_one_is_a_group_of_its_own()
    {
        string whole = LongValue("SELECT * FROM payments; ", 1_500);
        string look  = string.Concat(whole.AsSpan(0, 1_000), "… #", HashOf(whole));   // 1 019 characters: kept whole

        var agg = await Aggregate([Span(1, attrs: [("stmt", whole)]), Span(2, attrs: [("stmt", look)])], "{}", [".stmt"]);

        Assert.Equal(2, agg.GroupsFound);
        Assert.Equal(new[] { false, true }, agg.Groups.Select(g => g.Key[0].Shortened).Order());
        Assert.All(agg.Groups, g => Assert.Equal(look, g.Key[0].Text));
    }

    /// <summary>
    /// Two spellings of a long service are one group, as every service is: named by the least spelling met, in
    /// ordinal order, and hashed as the alerts hash a service — its whole name upper-cased — so the hash is the
    /// same whichever spelling names the group.
    /// </summary>
    [Fact]
    public async Task Two_spellings_of_a_long_service_are_one_group_named_by_the_least_with_one_hash()
    {
        string lower = LongValue("checkout-service-", 1_100), upper = lower.ToUpperInvariant();

        var agg = await Aggregate([Span(1, service: lower), Span(2, service: upper)], "{}", ["service"]);

        var group = Assert.Single(agg.Groups);
        var part  = Assert.Single(group.Key);
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(upper)).AsSpan(0, 8));
        Assert.Equal((2L, true, hash), (group.Count, part.Shortened, part.Hash));
        Assert.Equal(string.Concat(upper.AsSpan(0, 1_000), "… #", hash), part.Text);   // 'C' is less than 'c'
    }

    /// <summary>A surrogate pair is not split where a part is cut: the part keeps 999 characters, not half a pair.</summary>
    [Fact]
    public async Task A_surrogate_pair_is_not_split_where_a_part_is_cut()
    {
        string whole = new string('x', 999) + "\U0001F600" + new string('y', 100);   // the pair at 999 and 1 000

        var agg = await Aggregate([Span(1, attrs: [("stmt", whole)])], "{}", [".stmt"]);

        Assert.Equal(string.Concat(whole.AsSpan(0, 999), "… #", HashOf(whole)), Assert.Single(Assert.Single(agg.Groups).Key).Text);
    }

    /// <summary>
    /// THE ALERTS' GROUP OF A KEY THE ENGINE SHORTENED IS THE GROUP OF ITS WHOLE VALUE: one id and one label either
    /// way, for an attribute as written and for a service folded — so a rule whose key is long keeps its groups
    /// across the release that shortens it. A surrogate pair across the alerts' own cut is not split either.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_alert_group_of_a_shortened_key_part_is_the_group_of_its_whole_value(bool service)
    {
        string text  = LongValue("SELECT * FROM payments WHERE id = $1; ", 1_400);
        string whole = string.Concat(text.AsSpan(0, 199), "\U0001F600", text.AsSpan(201));
        var span     = service ? Span(1, service: whole) : Span(1, attrs: [("stmt", whole)]);

        var agg  = await Aggregate([span], "{}", [service ? "service" : ".stmt"]);

        var part = Assert.Single(Assert.Single(agg.Groups).Key);
        Assert.True(part.Shortened);
        bool[] folded = [service];
        var fromWhole = AlertGroup.OfTrace([whole], folded);
        var fromPart  = AlertGroup.OfTrace([AlertEvaluator.PartOf(part)], folded);
        Assert.Equal((fromWhole.Id, fromWhole.Label), (fromPart.Id, fromPart.Label));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static Task<SpanAggregation> Aggregate(
        IReadOnlyList<SpanRecord> spans, string filter, string[] keys, int spanLimit = 1_000, int groupLimit = 1_000) =>
        TraceQLExecutor.AggregateAsync(
            new ListProvider(spans), TraceQLParser.Parse(filter), From, To,
            keys.Select(SpanGroupKey.Parse).ToArray(), spanLimit, groupLimit, CancellationToken.None);

    /// <summary><paramref name="seed"/> repeated to <paramref name="length"/> characters.</summary>
    private static string LongValue(string seed, int length)
    {
        var sb = new StringBuilder(length + seed.Length);
        while (sb.Length < length) sb.Append(seed);
        return sb.ToString(0, length);
    }

    /// <summary>16 hex digits of the SHA-256 of a value's UTF-8, worked out here and not by the engine.</summary>
    private static string HashOf(string whole) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(whole)).AsSpan(0, 8));

    /// <summary>A group's key as "V:text", "A" (absent) or "C" (complex), part by part.</summary>
    private static string[] Parts(SpanGroupStats g) => g.Key.Select(p => p.Kind switch
    {
        SpanKeyKind.Value  => "V:" + p.Text,
        SpanKeyKind.Absent => "A",
        _                  => "C",
    }).ToArray();

    /// <summary>
    /// The i-th span from the window's end, newest first: i × 10 ms before <see cref="To"/> — ten thousand and one
    /// of them inside the window's five minutes, which the scan reads to the nanosecond (Д1).
    /// </summary>
    private static SpanRecord Span(
        int i, string service = "svc", string name = "op", SpanKind kind = SpanKind.Server,
        SpanStatusCode status = SpanStatusCode.Unset, short http = 0, int durationMs = 1,
        (string Key, object? Value)[]? attrs = null) =>
        new()
        {
            TraceId = new TraceId(0, (ulong)i), SpanId = new SpanId((ulong)i),
            StartTimeUnixNano = (To.ToUnixTimeMilliseconds() - i * 10L) * 1_000_000L,
            DurationNanos = durationMs * 1_000_000L,
            ServiceName = service, Name = name, Kind = kind, Status = status, HttpStatusCode = http,
            AttributesBytes = attrs is null ? ReadOnlyMemory<byte>.Empty : Blob(attrs),
        };

    private static SpanRecord SpanWithBlob(int i, byte[] blob) => new()
    {
        TraceId = new TraceId(0, (ulong)i), SpanId = new SpanId((ulong)i),
        StartTimeUnixNano = (To.ToUnixTimeMilliseconds() - i * 10L) * 1_000_000L,
        DurationNanos = 1_000_000, ServiceName = "svc", Name = "op", AttributesBytes = blob,
    };

    private static SpanRecord SpanWithMap(int i, (string Key, object? Value)[] attrs) => new()
    {
        TraceId = new TraceId(0, (ulong)i), SpanId = new SpanId((ulong)i),
        StartTimeUnixNano = (To.ToUnixTimeMilliseconds() - i * 10L) * 1_000_000L,
        DurationNanos = 1_000_000, ServiceName = "svc", Name = "op",
        Attributes = attrs.ToDictionary(a => a.Key, a => a.Value),
    };

    /// <summary>A msgpack map, as the OTLP mapper writes one; an array value is written as an array.</summary>
    private static byte[] Blob(params (string Key, object? Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (k, v) in attrs)
        {
            w.Write(k);
            WriteValue(ref w, v);
        }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static void WriteValue(ref MessagePackWriter w, object? v)
    {
        switch (v)
        {
            case null:     w.WriteNil(); break;
            case string s: w.Write(s); break;
            case long l:   w.Write(l); break;
            case int n:    w.Write(n); break;
            case double d: w.Write(d); break;
            case float f:  w.Write((double)f); break;
            case bool b:   w.Write(b); break;
            case System.Collections.IList list:
                w.WriteArrayHeader(list.Count);
                foreach (var item in list) WriteValue(ref w, item);
                break;
            default: throw new ArgumentException($"no msgpack form for {v.GetType()}");
        }
    }

    /// <summary>
    /// Hands over the spans it holds, in the order given (newest first), up to the limit; stopped by
    /// the limit, it records where — every span above the next one's start was handed over — as the
    /// engine's scan does. It ignores the hints: callers post-filter, so the evaluator must.
    /// </summary>
    private sealed class ListProvider(IReadOnlyList<SpanRecord> spans) : ITraceProvider
    {
        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (int i = 0; i < spans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i == limit)
                {
                    scanFloor?.StoppedAbove(spans[i].StartTimeUnixNano);
                    yield break;
                }
                yield return spans[i];
            }
            await Task.CompletedTask;
        }
    }
}
