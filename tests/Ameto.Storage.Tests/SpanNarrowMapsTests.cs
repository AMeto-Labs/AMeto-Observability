using Ameto.Columnar;
using Ameto.Core.Serialization;
using Ameto.Tracing;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;
using OnePage = Ameto.Storage.Tests.SpanColumnFilterTests.OnePage;

namespace Ameto.Storage.Tests;

/// <summary>
/// A reader that names the attributes it looks at is given maps with no others
/// (<see cref="NarrowMaps"/>). Under its keys it has to find what the whole map says, whatever the map is,
/// and it is spared the other pairs wherever a page can tell a key's value by itself.
/// </summary>
public sealed class SpanNarrowMapsTests(ITestOutputHelper log)
{
    private static readonly string[] Keys = [.. SpanColumnFilterTests.Keys, "nowhere"];

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void Under_its_keys_a_reader_finds_what_the_whole_map_has(int seed, bool clean)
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
                maps.Start(page.Page);
                foreach (int row in Enumerable.Range(0, page.Page.RowCount).OrderBy(_ => rng.Next()))
                {
                    few.Clear();
                    whole.Clear();
                    int ofFew = maps.Write(row, few), ofWhole = page.Page.WriteAttributes(row, whole);
                    foreach (string key in asked)
                        Assert.Equal(Found(whole.WrittenMemory, key), Found(few.WrittenMemory, key));

                    if (few.Written.SequenceEqual(whole.Written)) { same++; Assert.Equal(ofWhole, ofFew); continue; }
                    if (asked.Length == 0) { none++; Assert.Equal((0, 0), (ofFew, few.Length)); continue; }     // it need not read to its end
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
    [Fact]
    public void The_maps_of_many_pages_take_no_more_than_those_of_one()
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
                maps.Start(page.Page);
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
        maps.Start(page.Page);
        for (int row = 0; row < page.Page.RowCount; row++)
        {
            Assert.Equal(0, maps.Write(row, few));
            Assert.Equal(0, few.Length);
        }
    }
}
