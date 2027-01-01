using Ameto.Columnar;
using Ameto.Core.Serialization;
using Ameto.Tracing;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.TraceReadStore;
using OnePage = Ameto.Storage.Tests.SpanColumnFilterTests.OnePage;

namespace Ameto.Storage.Tests;

/// <summary>
/// A reader that names the attributes it looks at is given maps with no others
/// (<see cref="NarrowMaps"/>). Under its keys it has to find what the whole map says, whatever the map is,
/// and it is spared the other pairs wherever a page can tell a key's value by itself, or can pull the span's own map apart.
/// </summary>
public sealed class SpanNarrowMapsTests(ITestOutputHelper log)
{
    private static readonly string[] Keys = [.. SpanColumnFilterTests.Keys, "nowhere"];

    /// <summary>How many rows a reader says it may ask for: so few that each is read by itself, or so many that the keys' columns are.</summary>
    private const int Few = 0, Many = int.MaxValue;

    [Theory]
    [InlineData(1, false, Many)]
    [InlineData(2, false, Many)]
    [InlineData(3, false, Many)]
    [InlineData(4, true,  Many)]
    [InlineData(1, false, Few)]
    [InlineData(2, false, Few)]
    [InlineData(3, false, Few)]
    [InlineData(4, true,  Few)]
    public void Under_its_keys_a_reader_finds_what_the_whole_map_has(int seed, bool clean, int rows)
    {
        var rng = new Random(seed);
        int same = 0, narrowed = 0, none = 0;
        using PooledBytes few = new(), whole = new();
        for (int reader = 0; reader < 80; reader++)
        {
            string[] asked = [.. Keys.OrderBy(_ => rng.Next()).Take(rng.Next(5))];
            using var maps = new NarrowMaps(SpanAttributeKeys.Of(asked)!);
            for (int p = 0; p < 3; p++)      // the maps of one page after another
            {
                using var page = new OnePage(SpanColumnFilterTests.Spans(rng, rng.Next(1, 120), clean));
                maps.Start(page.Page, rows);
                foreach (int row in Enumerable.Range(0, page.Page.RowCount).OrderBy(_ => rng.Next()))
                {
                    few.Clear();
                    whole.Clear();
                    int ofFew = maps.Write(row, few), ofWhole = page.Page.WriteAttributes(row, whole);
                    foreach (string key in asked)
                        Assert.Equal(Found(whole.WrittenMemory, key), Found(few.WrittenMemory, key));

                    if (few.Written.SequenceEqual(whole.Written)) { same++; Assert.Equal(ofWhole, ofFew); continue; }
                    if (asked.Length == 0) { none++; Assert.Equal((0, 0), (ofFew, few.Length)); continue; }     // it need not read to its end
                    Assert.NotEqual("80", Convert.ToHexString(few.Written));      // a span with none of the keys has no map, not an empty one
                    // Not the whole: then the pairs of the resource first, as they were, and behind them the span's own; no key but those asked for.
                    var (left, fromResource) = (Pairs(few.Written), Pairs(whole.Written).Where(pair => pair.At < ofWhole && asked.Contains(pair.Key)).ToArray());
                    Assert.Equal(fromResource.Select(static pair => pair.Bytes), left.Where(pair => pair.At < ofFew).Select(static pair => pair.Bytes));
                    Assert.Equal(ofFew, fromResource.Sum(static pair => pair.Bytes.Length / 2));
                    Assert.All(left, pair => Assert.Contains(pair.Key, asked));
                    if (few.Length == 0) none++;
                    else narrowed++;
                }
            }
        }
        log.WriteLine($"{narrowed} maps with the pairs asked for, {none} left out, {same} whole");
        Assert.True(narrowed > 1000 && none > 1000);
    }

    /// <summary>What a reader of spans and a reader of the query language find under the key.</summary>
    private static string Found(ReadOnlyMemory<byte> map, string key)
    {
        string bySpans = SpanAttributeBlob.TryFind(map, System.Text.Encoding.UTF8.GetBytes(key), out var value)
            ? $"{value.Kind} {Convert.ToHexString(value.Utf8.Span)} {value.Integer} {BitConverter.DoubleToInt64Bits(value.Float)} {value.Boolean}" : "nothing";
        string byLanguage = LogEventSerializer.TryReadProperty(map, key, out object? read) ? System.Text.Json.JsonSerializer.Serialize(Plain(read)) : "nothing";
        return $"{key}: {bySpans}; {byLanguage}";

        // JSON has no word for these.
        static object? Plain(object? value) => value switch
        {
            double d => BitConverter.DoubleToInt64Bits(d),
            float f  => BitConverter.SingleToInt32Bits(f),
            IDictionary<string, object?> map => map.ToDictionary(static p => p.Key, static p => Plain(p.Value)),
            object?[] list => Array.ConvertAll(list, Plain),
            _ => value,
        };
    }

    /// <summary>The pairs of a map a page could pull apart, and where behind its header each begins.</summary>
    private static List<(string Key, int At, string Bytes)> Pairs(ReadOnlySpan<byte> map)
    {
        var pairs = new List<(string, int, string)>();
        int at = 0;
        if (!MsgPackCanon.TryReadMapHeader(map, ref at, out int count)) return pairs;
        int header = at;
        for (int i = 0; i < count; i++)
        {
            int pair = at;
            Assert.True(MsgPackCanon.TryReadString(map, ref at, out int key, out int length) && MsgPackCanon.TrySkip(map, ref at));
            pairs.Add((System.Text.Encoding.UTF8.GetString(map.Slice(key, length)), pair - header, Convert.ToHexString(map[pair..at])));
        }
        Assert.Equal(map.Length, at);
        return pairs;
    }

    [Fact]
    public void Only_so_many_keys_are_told_apart()
    {
        string[] many = [.. Enumerable.Range(0, SpanAttributeKeys.Most).Select(static i => $"k{i}")];
        Assert.Equal(SpanAttributeKeys.Most, SpanAttributeKeys.Of([.. many, .. many])!.Utf8.Length);
        Assert.Null(SpanAttributeKeys.Of([.. many, "one more"]));
        Assert.Empty(SpanAttributeKeys.Of([])!.Utf8);
    }

    /// <summary>What a reader keeps of a page's resources it lets go of with the page: a scan goes over thousands.</summary>
    [Theory]
    [InlineData(Many)]
    [InlineData(Few)]
    public void The_maps_of_many_pages_take_no_more_than_those_of_one(int rows)
    {
        byte[] pair = [0xA4, .. "text"u8, 0xDA, 4000 >> 8, 4000 & 0xFF, .. Enumerable.Repeat((byte)'x', 4000)];
        using var page = new OnePage(new SpanRecord
        {
            TraceId = new TraceId(1, 1), SpanId = new SpanId(1), StartTimeUnixNano = RandomSpans.Noon, DurationNanos = 1, Name = "n", ServiceName = "s", AttributesBytes = (byte[])[0x81, .. pair], ResourceBytes = pair.Length,
        });
        using var maps = new NarrowMaps(SpanAttributeKeys.Of(["text"])!);
        using var few  = new PooledBytes();
        Go(3);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Go(4000);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);         // they would be 16 MB

        void Go(int pages)
        {
            long ofResource = 0;
            for (int i = 0; i < pages; i++)
            {
                maps.Start(page.Page, rows);
                few.Clear();
                ofResource += maps.Write(0, few);
            }
            Assert.Equal((pages * (long)pair.Length, 1 + pair.Length), (ofResource, few.Length));
        }
    }

    /// <summary>A page is not asked for anything while no row's map is, nor by a reader that looks at none.</summary>
    [Fact]
    public void A_reader_of_no_attributes_is_given_none()
    {
        using var page = new OnePage(SpanColumnFilterTests.Spans(new Random(5), 90, clean: true));
        using var maps = new NarrowMaps(SpanAttributeKeys.Of([])!);
        using var few  = new PooledBytes();
        foreach (int rows in new[] { Few, Many })
        {
            maps.Start(page.Page, rows);
            for (int row = 0; row < page.Page.RowCount; row++)
            {
                Assert.Equal(0, maps.Write(row, few));
                Assert.Equal(0, few.Length);
            }
        }
    }

    /// <summary>Looks at one attribute, and selects the spans that are without it.</summary>
    private sealed class Without(string key) : SpanPredicate
    {
        public override bool? Evaluate(SpanRecord span) => span.Attributes?.ContainsKey(key) != true;
        public override SpanAttributeKeys? AttributesRead { get; } = SpanAttributeKeys.Of([key]);
    }

    /// <summary>
    /// A key's column is unpacked for all the spans of a page. Whoever reads the spans, those of them that are few are read by
    /// themselves: of a column that none of them has a value in, here one that cannot be read, they need nothing.
    /// </summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void A_few_spans_of_a_page_are_read_without_the_columns_of_the_others(int count, bool byThemselves)
    {
        const int All = 80;
        using var stores = new TraceReadStore();
        var e    = stores.Engine(page: All);
        var rng  = new Random(1);
        var text = new byte[1500];
        for (int i = 0; i < All; i++)
        {
            rng.NextBytes(text);
            Write(e, Trace(i / 8), (ulong)i + 1, BaseNano + i * Ms, name: i < count ? "one of a few" : "one of the others",
                  attrs: i < count ? Attrs(("short", "" + i)) : Attrs(("short", "" + i), ("long", Convert.ToBase64String(text))));
        }
        Flush(e);
        var file = Assert.Single(Files(e));
        Damage(file, at: Assert.Single(file.Pages).Length / 2);      // nearly all of the page is the long texts

        var keys     = SpanAttributeKeys.Of(["short", "long"]);
        var selected = new NamePredicate(TraceQLOp.Eq, "one of a few");
        ulong[] expected = byThemselves ? [.. Enumerable.Range(1, count).Select(static i => (ulong)i)] : [];

        // By a scan, by a fold, and by a filter that asks a predicate of another's making.
        var floor = new SpanScanFloor();
        var came  = e.ScanSpansAsync(new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = selected, Limit = All, Budget = All, AttributesRead = keys }, floor)
                     .ToBlockingEnumerable().ToList();
        Assert.Equal(expected, came.Select(static s => s.SpanId.RawValue).Order());
        Assert.Equal(!byThemselves, floor.UnreadableAboveNano is not null);
        Assert.All(came, static s => Assert.Equal("" + (s.SpanId.RawValue - 1), Assert.Single(s.Attributes!).Value));

        foreach (var fold in new SpanFold[]
                 {
                     new() { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = selected, AttributesRead = keys },
                     new() { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = new AndPredicate(selected, new Without("long")), AttributesRead = SpanAttributeKeys.None },
                 })
        {
            var ids    = new List<ulong>();
            var report = new TraceReadReport();
            e.FoldSpans(fold, (span, _) => { ids.Add(span.SpanId.RawValue); return true; }, report);
            Assert.Equal(expected, ids.Order());
            Assert.Equal(byThemselves ? TraceReadGaps.None : TraceReadGaps.Unreadable, report.Gaps);
        }
    }
}
