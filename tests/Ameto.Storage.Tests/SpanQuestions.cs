using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Storage.Tests;

/// <summary>What a store of <see cref="RandomSpans"/> can be asked, at random, and its answers put as text to be held against <see cref="SpanTruth"/>.</summary>
internal static class SpanQuestions
{
    public static string Text(SpanRecord s, bool attributes = true) =>
        $"{s.TraceId} {s.SpanId} {s.ParentSpanId} {s.StartTimeUnixNano} {s.DurationNanos} '{s.Name}' '{s.ServiceName}' {s.Kind} {s.Status} {s.HttpStatusCode} {(attributes ? Convert.ToHexString(s.AttributesBytes.Span) : "")}";

    public static string[] Texts(IEnumerable<SpanRecord> spans) => [.. spans.Select(static s => Text(s)).Order(StringComparer.Ordinal)];

    public static string[] Lines<TKey, TValue>(Dictionary<TKey, TValue> of) where TKey : notnull => [.. of.Select(static f => $"{f.Key}: {f.Value}").Order(StringComparer.Ordinal)];

    /// <summary>The least the reads that take a <see cref="DateTimeOffset"/> tell apart.</summary>
    public const long Millisecond = 1_000_000;

    /// <summary>From the start of one span to that of another, a unit more or less; now and then all of time.</summary>
    /// <param name="unit">The ends are whole multiples of it, in nanoseconds.</param>
    public static (long From, long To) Window(Random rng, List<SpanRecord> spans, long unit = 1)
    {
        if (rng.Next(4) == 0) return (long.MinValue, long.MaxValue);
        long a = End(), b = End();
        return a <= b ? (a, b) : (b, a);

        long End() => (spans[rng.Next(spans.Count)].StartTimeUnixNano / unit + rng.Next(-1, 2)) * unit;
    }

    // ── Filters ────────────────────────────────────────────────────────

    public static SpanPredicate Filter(Random rng, int depth)
    {
        if (depth == 0 || rng.Next(3) == 0) return Leaf(rng);
        return rng.Next(5) switch
        {
            0      => new NotPredicate(Filter(rng, depth - 1)),
            1 or 2 => new OrPredicate(Filter(rng, depth - 1), Filter(rng, depth - 1)),
            _      => new AndPredicate(Filter(rng, depth - 1), Filter(rng, depth - 1)),
        };
    }

    private static SpanPredicate Leaf(Random rng)
    {
        var    op      = (TraceQLOp)rng.Next(6);
        var    equal   = rng.Next(4) == 0 ? TraceQLOp.Neq : TraceQLOp.Eq;
        string service = new[] { "orders", "PAYMENTS", "gateway", "Склад", "mail", "nobody" }[rng.Next(6)];
        return rng.Next(19) switch
        {
            0 or 1 => TruePredicate.Instance,
            2 or 3 => new ServicePredicate(equal, service),
            4      => new NamePredicate(equal, rng.Next(2) == 0 ? "SELECT" : "get /orders/{ID}"),
            5      => new StatusPredicate(equal, (SpanStatusCode)rng.Next(3)),
            6      => new KindPredicate(equal, (SpanKind)rng.Next(6)),
            7      => new RootSpanPredicate(rng.Next(2) == 0),
            8      => new DurationPredicate(op, rng.Next(2) == 0 ? 1_000_000 : rng.NextInt64(3_000_000_000L)),
            9      => new HttpStatusCodePredicate(op, (short)(rng.Next(2, 6) * 100)),
            10     => new AttributePredicate("rows", op, TraceQLValue.FromNumber(rng.Next(1000))),
            11     => new AttributePredicate("url.path", equal, TraceQLValue.FromString("/orders/" + rng.Next(30))),
            12     => new AttributePredicate("host.name", equal, TraceQLValue.FromString("node-" + rng.Next(3))),
            13     => new AttributePresencePredicate("cached", rng.Next(2) == 0),
            14     => new SpanMorePredicate(SpanMoreField.StatusText, new AttributePresencePredicate("statusMessage", rng.Next(2) == 0)),
            15     => new SpanMorePredicate(SpanMoreField.EventName, new AttributePredicate("event:name", equal, TraceQLValue.FromString(rng.Next(2) == 0 ? "EXCEPTION" : "retry.scheduled"))),
            16     => new SpanMorePredicate(SpanMoreField.EventAttribute, new AttributePredicate("key." + rng.Next(3), op, TraceQLValue.FromNumber(rng.Next(50_000)))),
            17     => new SpanMorePredicate(SpanMoreField.EventAttribute, new RegexPredicate(RegexTarget.Attribute, "exception.message", "The bank.*", rng.Next(3) == 0)),
            _      => new RegexPredicate(RegexTarget.Name, null, rng.Next(2) == 0 ? "S.*" : ".*/.*", rng.Next(3) == 0),
        };
    }

    // ── A scan ────────────────────────────────────────────────────────

    /// <summary>
    /// Holds what a scan gave, and what it said of its reach, against a plain walk over <paramref name="spans"/>:
    /// above the height it stopped at it has every span the filter selects, and nothing else but a part of the
    /// spans of one instant, when it says that it cut one.
    /// </summary>
    /// <param name="spans">Each once: one sent again is the same span.</param>
    /// <returns>What stopped it, and whether it cut an instant.</returns>
    public static (SpanScanStop Stop, bool Cut) AssertScan(IEnumerable<SpanRecord> spans, SpanScan scan, List<SpanRecord> kept, SpanScanFloor floor, string what)
    {
        var evaluator = new SpanPredicateEvaluator(scan.Predicate);
        var selected  = spans.Where(s => s.StartTimeUnixNano >= scan.FromNano && s.StartTimeUnixNano <= scan.ToNano && evaluator.Evaluate(s) == true).ToList();
        var above     = selected.Where(s => s.StartTimeUnixNano > floor.StopFloorNano || floor.StopFloorNano == long.MinValue).ToList();
        Assert.True(kept.Zip(kept.Skip(1)).All(static p => p.First.StartTimeUnixNano >= p.Second.StartTimeUnixNano), what);
        Assert.Equal(kept.Count, floor.Selected);
        if (floor.InstantCut)
        {
            var ofInstant = kept.Where(s => s.StartTimeUnixNano == floor.StopFloorNano).ToList();
            Assert.InRange(ofInstant.Count, 1, selected.Count(s => s.StartTimeUnixNano == floor.StopFloorNano) - 1);
            Assert.Empty(Texts(ofInstant).Except(Texts(selected)));
            kept = kept.Except(ofInstant).ToList();
        }
        Assert.True(Texts(above).AsSpan().SequenceEqual(Texts(kept)), $"{what}: {above.Count} are above the floor {floor.StopFloorNano}, {kept.Count} came");
        Assert.InRange(floor.Selected, 0, 2L * scan.Limit);
        Assert.InRange(floor.Passed, floor.Selected, floor.Examined);
        switch (floor.StopCause)
        {
            case SpanScanStop.None:   Assert.Equal((selected.Count, floor.Examined), (kept.Count, floor.Passed)); break;
            case SpanScanStop.Limit:  Assert.True(floor.Selected >= scan.Limit, what); break;
            case SpanScanStop.Budget: Assert.True(floor.Examined >= scan.Budget, what); break;
            default:                  Assert.Fail(what); break;
        }
        return (floor.StopCause, floor.InstantCut);
    }

    // ── The list of traces ─────────────────────────────────────────────

    public static TraceListAsk Ask(Random rng, List<SpanRecord> spans, long unit = 1)
    {
        var (from, to) = Window(rng, spans, unit);
        return new TraceListAsk(from, to,
            rng.Next(3) == 0 ? new[] { "orders", "PAYMENTS", "Склад", "nobody" }[rng.Next(4)] : null,
            rng.Next(4) == 0 ? new[] { "ORD", "sel", "注文", "x" }[rng.Next(4)] : null,
            rng.Next(3) == 0 ? (SpanStatusCode)rng.Next(3) : null,
            rng.Next(4) == 0 ? rng.NextInt64(2_000_000_000L) : null,
            rng.Next(4) == 0 ? rng.NextInt64(3_000_000_000L) : null,
            new[] { 1, 3, 10, 1000 }[rng.Next(4)],
            rng.Next(4) == 0 ? new HttpStatusRange[] { new(200, 200), new(500, 599), new(0, 299), new(300, 100_000), new(-70_000, 70_000), new(600, 599) }[rng.Next(6)] : null);
    }

    /// <summary>What an ask says of a trace, its window and its limit aside.</summary>
    public static TraceListFilter FilterOf(TraceListAsk ask) => new(ask.Service, ask.Name, ask.Status, ask.Shortest, ask.Longest, ask.Http);

    /// <summary>Those of <paramref name="rows"/> the list is asked for, in their order.</summary>
    public static List<SpanTruth.ListRow> Asked(List<SpanTruth.ListRow> rows, TraceListAsk ask) => rows.FindAll(r =>
        r.Start >= ask.From && r.Start <= ask.To
        && (ask.Service is null || r.Services.Contains(ask.Service, StringComparer.OrdinalIgnoreCase))
        && (ask.Name is null || r.Name.Contains(ask.Name, StringComparison.OrdinalIgnoreCase))
        && (ask.Status is null || r.Status == ask.Status)
        && (ask.Http is not { } http || (r.Http != 0 && r.Http >= http.From && r.Http <= http.To))
        && (ask.Shortest is null || (r.Rooted && r.Duration >= ask.Shortest)) && (ask.Longest is null || (r.Rooted && r.Duration <= ask.Longest)));

    /// <summary>Holds a page of the list, read to its end or its limit, against the rows of all traces.</summary>
    public static void AssertPage(List<SpanTruth.ListRow> rows, TraceListAsk ask, TraceListPage page)
    {
        var expected = Asked(rows, ask);
        Assert.Equal(expected.Take(ask.Limit).Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));
        Assert.Equal((expected.Count > ask.Limit, false), (page.Capped, page.Unreadable));
        Assert.Equal(page.Capped ? expected[ask.Limit - 1].Start : long.MinValue, page.ScanFloorNano);
        Assert.Equal(page.ScanFloorNano, page.StopFloorNano);
    }
}
