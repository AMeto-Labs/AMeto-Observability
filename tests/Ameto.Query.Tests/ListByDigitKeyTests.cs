using System.Buffers;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// A LIST READ THROUGH A KEY OF DIGITS, BESIDE A MAP THAT HAS THE KEY.
///
/// <para><c>P['0']</c> and <c>P.0</c> reach a list's first element as <c>P[0]</c> does
/// (<see cref="PropertyPath.TryReadPosition"/>), and a map's value under the key <c>"0"</c>. The
/// index files the two apart: a list's elements under the list's own name, <c>P</c>, a map's value
/// under <c>P.0</c>. So such a path names no one bucket, and a filter on it is answered by reading
/// the group (<see cref="CompiledFilter"/>'s <c>TryIndexKey</c>). Each filter here is put to the hot
/// tier, then to the flushed segment — uncached, through the index cache and from its memo — and
/// every answer must be the rows the evaluator matches.</para>
/// </summary>
public sealed class ListByDigitKeyTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-digitkey-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) await engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    // ── The rows: a list and a map under one name, in one group ──────────────

    private static readonly (string Row, string? Property, object? Value)[] Rows =
    [
        ("list",    "P", new List<object?> { "v", "w" }),
        ("map",     "P", new Dictionary<string, object?> { ["0"] = "x", ["1"] = "v" }),
        ("text",    "P", "v"),
        ("none",    null, null),
        ("deep",    "Q", new Dictionary<string, object?> { ["Items"] = new List<object?> { "v" } }),
        ("deepmap", "Q", new Dictionary<string, object?> { ["Items"] = new Dictionary<string, object?> { ["0"] = "z" } }),
        ("named",   "Q", new Dictionary<string, object?> { ["Items"] = new List<object?> { new Dictionary<string, object?> { ["Name"] = "n" } } }),
        ("namedmap","Q", new Dictionary<string, object?> { ["Items"] = new Dictionary<string, object?> { ["0"] = new Dictionary<string, object?> { ["Name"] = "m" } } }),
    ];

    /// <summary>The filter, and the rows it is known to return — so that a case cannot pass by matching nothing in both tiers.</summary>
    public static TheoryData<string, string[]> Filters() => new()
    {
        { "P['0'] = 'v'",                  ["list"] },
        { "P.0 = 'v'",                     ["list"] },
        { "P[0] = 'v'",                    ["list"] },
        { "P['0'] = 'V'",                  ["list"] },
        { "P['0'] in ['v']",               ["list"] },
        { "P['0'] = 'v' and Row = 'list'", ["list"] },
        { "P['1'] = 'w'",                  ["list"] },
        { "P['0'] = 'x'",                  ["map"] },
        { "P['1'] = 'v'",                  ["map"] },
        { "P[0] = 'x'",                    [] },
        { "P['0'] = 'none of them'",       [] },
        { "Q.Items['0'] = 'v'",            ["deep"] },
        { "Q.Items.0 = 'v'",               ["deep"] },
        { "Q.Items[0] = 'v'",              ["deep"] },
        { "Q.Items['0'] = 'z'",            ["deepmap"] },
        { "Q.Items.0 = 'z'",               ["deepmap"] },
        { "Q.Items.0.Name = 'n'",          ["named"] },
        { "Q.Items['0'].Name = 'n'",       ["named"] },
        { "Q.Items[0].Name = 'n'",         ["named"] },
        { "Q.Items.0.Name = 'm'",          ["namedmap"] },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task A_list_element_read_through_a_digit_key_is_returned_from_the_segment_as_from_the_hot_tier(string filter, string[] owed)
    {
        var (engine, query) = Store("fixed");
        for (int i = 0; i < Rows.Length; i++) Write(engine, i, Rows[i].Row, Rows[i].Property, Rows[i].Value);

        // The evaluator's word first: what the fixture is meant to hold.
        var compiled = CompiledFilter.Compile(filter);
        var hot      = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
        Assert.Equal(Rows.Length, hot.Count);
        Assert.Equal(owed, hot.Where(compiled.Matches).Select(RowOf));
        Assert.Equal(owed, await RowsAsync(query, filter));

        await engine.FlushHotTierAsync();
        AssertOneGroupOf(engine, Rows.Length);

        using var cache = new SegmentIndexCache(16L * 1024 * 1024);
        var cached = new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance, cache);
        Assert.Equal(owed, await RowsAsync(query, filter));
        Assert.Equal(owed, await RowsAsync(cached, filter));
        Assert.Equal(owed, await RowsAsync(cached, filter));     // from the cache's memo
        string[] back = [.. owed];
        Array.Reverse(back);
        Assert.Equal(back, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: false)).Select(RowOf));
    }

    /// <summary>
    /// The rule, put to the compiled filter: no hint, equality, one-value <c>in</c> or bloom, for a path whose segment
    /// after the first reads as a position without being a subscript — wherever it stands in the path. A subscript
    /// (<c>[0]</c>, <c>[%]</c>) reaches only a list, a name of letters only a map: those keep theirs. The trigram index
    /// holds text and no bucket, so a substring hint on any of them stays.
    /// </summary>
    [Theory]
    [InlineData("P['0'] = 'v'",              false)]
    [InlineData("P.0 = 'v'",                 false)]
    [InlineData("P[' 0'] = 'v'",             false)]
    [InlineData("P['+1'] = 'v'",             false)]
    [InlineData("P['0'] in ['v']",           false)]
    [InlineData("Q.Items['0'] = 'v'",        false)]
    [InlineData("Q.Items.0.Name = 'v'",      false)]
    [InlineData("Q.0.Items.Name = 'v'",      false)]
    [InlineData("Items[%]['0'] = 'v'",       false)]
    [InlineData("['0'].Name = 'v'",         true)]
    [InlineData("P[0] = 'v'",                true)]
    [InlineData("P.a = 'v'",                 true)]
    [InlineData("P['a0'] = 'v'",             true)]
    [InlineData("P['0a'] = 'v'",             true)]
    [InlineData("Q.Items[0].Name = 'v'",     true)]
    [InlineData("Items[%].Sku = 'v'",        true)]
    public void A_path_that_may_reach_a_list_through_a_digit_key_gives_no_hint_to_the_index(string filter, bool hinted)
    {
        var compiled = CompiledFilter.Compile(filter);
        Assert.Equal(hinted, compiled.GetInvertedHints().Count > 0);
        Assert.Equal(hinted, compiled.TryGetIndexHint(out _, out _));
    }

    [Theory]
    [InlineData("contains(P['0'], 'abc')")]
    [InlineData("Q.Items.0.Name like 'abc%'")]
    [InlineData("startsWith(P.1, 'abc')")]
    public void A_substring_on_such_a_path_keeps_its_trigram_hint(string filter) =>
        Assert.Single(CompiledFilter.Compile(filter).GetTrigramHints());

    /// <summary>
    /// Beside such a path, another condition keeps its own hint, and only that one: the filter's rows are narrowed by
    /// <c>R</c>, and nothing is asked of a bucket for <c>P['0']</c>.
    /// </summary>
    [Fact]
    public void Beside_such_a_path_another_condition_keeps_its_own_hint_and_no_other()
    {
        var compiled = CompiledFilter.Compile("P['0'] = 'v' and R = 'w'");
        var (property, value) = Assert.Single(compiled.GetInvertedHints());
        Assert.Equal(("R", "w"), (property, value as string));
        Assert.True(compiled.TryGetIndexHint(out string bloomProperty, out object? bloomValue));
        Assert.Equal(("R", "w"), (bloomProperty, bloomValue as string));
    }

    /// <summary>
    /// A substring on such a path is answered from the trigram index, which holds a list's elements and a map's values
    /// as text under no bucket: put to the flushed segment, each filter gives the rows the evaluator matches, a list's
    /// and a map's alike.
    /// </summary>
    [Theory]
    [InlineData("contains(P['0'], 'bcd')",          new[] { "list" })]
    [InlineData("contains(P.0, 'yzz')",             new[] { "map" })]
    [InlineData("startsWith(P['0'], 'abc')",        new[] { "list" })]
    [InlineData("P['0'] like 'abc%'",               new[] { "list" })]
    [InlineData("contains(P['1'], 'qrs')",          new[] { "list", "map" })]
    [InlineData("contains(Q.Items.0.Name, 'nop')",  new[] { "named", "namedmap" })]
    [InlineData("contains(P['0'], 'none of them')", new string[0])]
    public async Task A_substring_on_an_element_read_through_a_digit_key_is_returned_from_the_segment(string filter, string[] owed)
    {
        (string Row, string Property, object Value)[] rows =
        [
            ("list",     "P", new List<object?> { "abcdef", "pqrst" }),
            ("map",      "P", new Dictionary<string, object?> { ["0"] = "xyzzy", ["1"] = "qrstu" }),
            ("text",     "P", "abcdef"),
            ("named",    "Q", new Dictionary<string, object?> { ["Items"] = new List<object?> { new Dictionary<string, object?> { ["Name"] = "lmnop" } } }),
            ("namedmap", "Q", new Dictionary<string, object?> { ["Items"] = new Dictionary<string, object?> { ["0"] = new Dictionary<string, object?> { ["Name"] = "nopqr" } } }),
        ];
        var (engine, query) = Store("text");
        for (int i = 0; i < rows.Length; i++) Write(engine, i, rows[i].Row, rows[i].Property, rows[i].Value);

        // The premise: the filter asks the trigram index, and the evaluator says which rows hold the text.
        var compiled = CompiledFilter.Compile(filter);
        Assert.Single(compiled.GetTrigramHints());
        var hot = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
        Assert.Equal(owed, hot.Where(compiled.Matches).Select(RowOf));

        await engine.FlushHotTierAsync();
        AssertOneGroupOf(engine, rows.Length);

        using var cache = new SegmentIndexCache(16L * 1024 * 1024);
        var cached = new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance, cache);
        Assert.Equal(owed, await RowsAsync(query, filter));
        Assert.Equal(owed, await RowsAsync(cached, filter));
        Assert.Equal(owed, await RowsAsync(cached, filter));     // from the cache's memo
    }

    /// <summary>
    /// Random trees under one name — lists, maps with keys of digits and of letters, text — and random paths through
    /// them, digits in the middle of a path as at its end: every filter's rows from the flushed segment are the rows the
    /// evaluator matches.
    /// </summary>
    [Fact]
    public async Task Random_paths_through_lists_and_maps_are_answered_by_the_segment_as_by_the_evaluator()
    {
        var rng = new Random(2026_12_18);
        var (engine, query) = Store("random");
        const int RowCount = 60;
        for (int i = 0; i < RowCount; i++) Write(engine, i, "r" + i, "P", Tree(rng, 0));

        var hot = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
        Assert.Equal(RowCount, hot.Count);

        string[] steps  = [".0", ".1", ".a", "['0']", "['1']", "[0]", "[1]"];
        string[] values = ["v", "w", "x"];
        var filters = new List<(string Filter, string[] Owed)>();
        int middle = 0, last = 0;
        for (int i = 0; i < 400; i++)
        {
            int n     = rng.Next(1, 4);
            var picks = Enumerable.Range(0, n).Select(_ => steps[rng.Next(steps.Length)]).ToArray();
            string path   = "P" + string.Concat(picks);
            string value  = values[rng.Next(values.Length)];
            string filter = rng.Next(4) == 0 ? $"{path} in ['{value}']" : $"{path} = '{value}'";
            // A digit step right after a subscript or another digit step is read as a number (P[0].1, P.0.1): not a
            // path, and not this question.
            CompiledFilter compiled;
            try { compiled = CompiledFilter.Compile(filter); }
            catch (FormatException) { continue; }
            string[] owed = [.. hot.Where(compiled.Matches).Select(RowOf)];
            filters.Add((filter, owed));
            if (owed.Length == 0) continue;
            for (int s = 0; s < n; s++)
                if (picks[s] is ".0" or ".1" or "['0']" or "['1']")
                {
                    if (s < n - 1) middle++; else last++;
                }
        }
        Assert.True(filters.Count >= 250, $"{filters.Count} of 400 random paths parse");
        // The premise: the paths that matter, a key of digits before another step and at the end, really match rows.
        Assert.True(middle >= 20, $"{middle} matching filters with digits in the middle");
        Assert.True(last >= 20, $"{last} matching filters with digits at the end");

        await engine.FlushHotTierAsync();
        AssertOneGroupOf(engine, RowCount);

        var wrong = new List<string>();
        foreach (var (filter, owed) in filters)
        {
            string[] got = await RowsAsync(query, filter);
            if (!owed.AsSpan().SequenceEqual(got)) wrong.Add($"`{filter}`: expected [{string.Join(", ", owed)}], got [{string.Join(", ", got)}]");
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    /// <summary>A value three levels deep at most: text, a list of one to three, or a map with keys of digits and letters.</summary>
    private static object? Tree(Random rng, int level)
    {
        string[] leaves = ["v", "w", "x"];
        int kind = level >= 3 ? 0 : rng.Next(4);
        switch (kind)
        {
            case 0: return leaves[rng.Next(leaves.Length)];
            case 1: return Enumerable.Range(0, rng.Next(1, 4)).Select(_ => Tree(rng, level + 1)).ToList();
            default:
                var map = new Dictionary<string, object?>();
                foreach (string key in new[] { "0", "1", "a" }.Where(_ => rng.Next(2) == 0)) map[key] = Tree(rng, level + 1);
                if (map.Count == 0) map["0"] = Tree(rng, level + 1);
                return map;
        }
    }

    // ── Fixture ───────────────────────────────────────────────────────────────

    /// <summary>An engine wired to the production index builder, and an executor with no index cache.</summary>
    private (StorageEngine Engine, QueryExecutor Query) Store(string name)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir };
        var engine  = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        engine.IndexSinkFactory = static (events, terms) => new SegmentIndexBuilder(events, 5, terms);
        return (engine, new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance));
    }

    /// <summary>The premise: all the rows share ONE index group, so the list and the map met in it.</summary>
    private static void AssertOneGroupOf(StorageEngine engine, int rows)
    {
        var segment = Assert.Single(engine.ListSegments());
        using var reader = SegmentReader.Open(segment.FilePath);
        Assert.Equal(1, reader.Groups.Length);
        Assert.Equal((uint)rows, reader.Groups[0].EventCount);
    }

    private static async Task<string[]> RowsAsync(QueryExecutor query, string filter) =>
        [.. (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf)];

    private static string RowOf(LogEvent ev) => (string)ev.Properties!["Row"]!;

    /// <summary>One row, a second after the one before it; every row a Warning, so a flush leaves them in one group.</summary>
    private static void Write(StorageEngine engine, int ordinal, string row, string? property, object? value)
    {
        var buf = new ArrayBufferWriter<byte>(128);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(property is null ? 1 : 2);
        w.Write("Row"); w.Write(row);
        if (property is not null) { w.Write(property); WriteValue(ref w, value); }
        w.Flush();

        const string Template = "row {Row}";
        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, (uint)ordinal).RawValue,
            TimestampUtcTicks        = baseTicks + ordinal * TimeSpan.TicksPerSecond,
            Level                    = LogLevel.Warning,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(Template),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("Ledger.API"),
        }, buf.WrittenSpan, Template, default));
    }

    private static void WriteValue(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:     w.WriteNil(); break;
            case string s: w.Write(s); break;
            case List<object?> list:
                w.WriteArrayHeader(list.Count);
                foreach (var item in list) WriteValue(ref w, item);
                break;
            case Dictionary<string, object?> map:
                w.WriteMapHeader(map.Count);
                foreach (var (k, v) in map) { w.Write(k); WriteValue(ref w, v); }
                break;
            default: throw new NotSupportedException(value.GetType().Name);
        }
    }
}
