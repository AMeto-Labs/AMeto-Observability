using System.Buffers;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// The spans in memory (<see cref="SpanRows"/>, <see cref="SpanTier"/>): what was put in comes back as it was, what spans share is there once and is
/// weighed once, and a reader beside the ingest needs no lock.
/// </summary>
public sealed class SpanRowsTests(ITestOutputHelper output)
{
    private const long Noon = 1_785_000_000_000_000_000L;

    /// <summary>A span as it is given to the rows. <paramref name="Resource"/> is what was said of the resource's length, right or wrong.</summary>
    private readonly record struct Given(SpanHeader Span, string Name, bool IsNamePooled, string Service, byte[] Map, int Resource, byte[] More);

    // ── What comes back ─────────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Spans_come_back_byte_for_byte_whatever_their_attributes_are(int seed)
    {
        var rng   = new Random(seed);
        var maps  = new RandomMaps(rng);
        var rows  = new SpanRows();
        var given = new List<Given>();
        var runs  = new List<SpanRun> { rows.All };
        for (int life = 0; life < 2; life++)                      // the second in the room of the first
        {
            int count = rng.Next(1_000, 3_000);
            for (int i = 0; i < count; i++)
            {
                var one = maps.Next();
                var resource = rows.MakeRoom(one.Service, isServicePooled: true, one.Map, one.Resource, one.More);
                if (rng.Next(10) == 0) continue;                  // what the caller does between the halves has failed
                rows.Add(one.Span, one.Name, one.IsNamePooled, resource, one.Map, one.More, before: given.Count);
                given.Add(one);
                if (given.Count % 512 < 2 || rng.Next(300) == 0) runs.Add(rows.All);
            }
            runs.Add(rows.All);
            Assert.Equal(given.Count, rows.Count);
            foreach (var run in runs) AssertSays(run, given);
            AssertSaysOfAFewKeys(rows.All, rng);
            AssertWeighs(rows, given);

            rows.Clear();
            Assert.Equal((0, 0L), (rows.Count, rows.Bytes));
            given.Clear();
            runs = [rows.All];
        }
    }

    /// <summary>A merge puts one small page after another through the same rows: if they went on where the page before ended, they would take more room with each.</summary>
    [Fact]
    public void After_a_clear_spans_lie_where_the_first_ones_lay()
    {
        var maps  = new RandomMaps(new Random(11));
        var given = Enumerable.Range(0, 2_000).Select(_ => maps.Next()).ToList();
        var rows  = new SpanRows();
        var first = Places();
        Assert.Contains(Enumerable.Range(0, rows.Count), i => SpanTail.Bytes(rows[i].TailLength) > 1 << 14);   // long ones have places of their own
        Assert.Contains(first, static place => place >> 16 > 2);              // and the others are more than one piece
        for (int life = 0; life < 2; life++)
        {
            rows.Clear();
            Assert.Equal(first, Places());
        }

        uint[] Places()
        {
            foreach (var one in given) rows.Add(one.Span, one.Name, one.IsNamePooled, rows.MakeRoom(one.Service, isServicePooled: true, one.Map, one.Resource, one.More), one.Map, one.More);
            return [.. Enumerable.Range(0, rows.Count).Select(i => rows[i].Place)];
        }
    }

    /// <summary>A merge has one page with long spans and a thousand without: what the long ones had is not held until the end of it.</summary>
    [Fact]
    public void What_long_spans_had_is_let_go_by_a_clear()
    {
        var  rows   = new SpanRows();
        var  map    = Map(0, 1).Concat(new byte[200_000]).ToArray();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        for (int i = 0; i < 100; i++) Add(rows, "orders", map, said: 0);
        Assert.True(GC.GetTotalMemory(forceFullCollection: true) - before > 15_000_000);
        rows.Clear();
        Assert.True(GC.GetTotalMemory(forceFullCollection: true) - before < 5_000_000);
        GC.KeepAlive(rows);
    }

    private static void AssertSays(SpanRun run, List<Given> given)
    {
        using var draft = new SpanDraft();
        using var map   = new PooledBytes();
        int at = 0;
        foreach (ref readonly var row in run)
        {
            var (span, name, _, service, bytes, said, more) = given[at];
            Assert.Equal((span.TraceId, span.SpanId, span.ParentSpanId, span.StartTimeUnixNano, span.DurationNanos, span.Kind, span.Status, span.HttpStatusCode, name, service, at),
                         (row.TraceId, row.SpanId, row.ParentSpanId, row.StartTimeUnixNano, row.DurationNanos, row.Kind, row.Status, row.HttpStatusCode, row.Name, row.Resource.Service, row.Before));
            Assert.True(bytes.AsSpan().SequenceEqual(run.Rows.MapOf(in run[at])), $"span {at}");

            // What a span has of its own and what it shares make up what it had. What it has besides lies behind that, with its length.
            Assert.True(more.AsSpan().SequenceEqual(run.Rows.MoreOf(in run[at])), $"span {at}");
            Assert.Equal(bytes.Length + (more.Length == 0 ? 0 : more.Length + 4), SpanTail.Bytes(row.TailLength) + row.Resource.Pairs.Length);
            Assert.Equal(bytes.Length, run.Rows.OwnOf(in row).Length + row.Resource.Pairs.Length);
            Assert.True(row.Resource.Pairs.Length == said || row.Resource.Pairs.Length == 0);

            var record = run.Rows.RecordOf(in row);
            Assert.Equal((span.TraceId, span.SpanId, span.ParentSpanId, span.StartTimeUnixNano, span.DurationNanos, span.Kind, span.Status, span.HttpStatusCode, name, service, row.Resource.Pairs.Length),
                         (record.TraceId, record.SpanId, record.ParentSpanId, record.StartTimeUnixNano, record.DurationNanos, record.Kind, record.Status, record.HttpStatusCode, record.Name, record.ServiceName, record.ResourceBytes));
            Assert.True(bytes.AsSpan().SequenceEqual(record.AttributesBytes.Span), $"span {at}");
            Assert.True(record.MoreBytes.IsEmpty);
            Assert.True(more.AsSpan().SequenceEqual(run.Rows.RecordOf(in row, more: SpanMorePart.Whole).MoreBytes.Span), $"span {at}");

            map.Clear();
            run.Rows.WriteMap(in row, map);
            Assert.True(bytes.AsSpan().SequenceEqual(map.Written), $"span {at}");
            var asked = draft.Of(run.Rows, in row, attributes: true, more: true);
            Assert.Equal(SpanQuestions.Text(record), SpanQuestions.Text(asked));
            Assert.True(more.AsSpan().SequenceEqual(asked.MoreBytes.Span), $"span {at}");
            asked = draft.Of(run.Rows, in row, attributes: false, more: false);
            Assert.Equal(SpanQuestions.Text(run.Rows.RecordOf(in row, attributes: false)), SpanQuestions.Text(asked));
            Assert.True(asked.MoreBytes.IsEmpty);
            Assert.True(run.Rows.RecordOf(in row, attributes: false).AttributesBytes.IsEmpty);
            at++;
        }
        Assert.Equal(run.Count, at);
    }

    /// <summary>
    /// A reader that names the attributes it looks at finds under those names what the whole map has, and is spared the others: the map has them, in the order they
    /// came, and nothing else. One that does not come apart it is given whole.
    /// </summary>
    private void AssertSaysOfAFewKeys(SpanRun run, Random rng)
    {
        int narrow = 0, none = 0, whole = 0, ofBoth = 0;
        foreach (ref readonly var row in run)
        {
            string[] names = [.. Enumerable.Range(0, rng.Next(1, 7)).Select(_ => rng.Next(3) == 0 ? "own." + rng.Next(12) : "resource." + rng.Next(14) + "." + rng.Next(8)).Distinct()];
            var all  = run.Rows.RecordOf(in row);
            var some = run.Rows.RecordOf(in row, keys: SpanAttributeKeys.Of(names));
            Assert.Equal(SpanQuestions.Text(all, attributes: false), SpanQuestions.Text(some, attributes: false));
            if (PairsOf(all.AttributesBytes.Span) is not { } pairs)
            {
                Assert.True(all.AttributesBytes.Span.SequenceEqual(some.AttributesBytes.Span));
                Assert.Equal(all.ResourceBytes, some.ResourceBytes);
                whole++;
                continue;
            }
            var asked  = pairs.Where(pair => names.Contains(pair.Name)).ToList();
            int shared = pairs.Take(row.Resource.Count).Where(pair => names.Contains(pair.Name)).Sum(static pair => pair.Bytes.Length);
            Assert.Equal(shared, some.ResourceBytes);
            if (asked.Count == 0) { Assert.True(some.AttributesBytes.IsEmpty); none++; continue; }
            Assert.Equal(asked.Select(static pair => Convert.ToHexString(pair.Bytes)), PairsOf(some.AttributesBytes.Span)!.Select(static pair => Convert.ToHexString(pair.Bytes)));
            narrow++;
            if (shared > 0 && asked.Sum(static pair => pair.Bytes.Length) > shared) ofBoth++;
        }
        output.WriteLine($"of {run.Count} maps {narrow} have some of the names, {ofBoth} of them in the resource and beside it, {none} have none; {whole} do not come apart");
        Assert.True(narrow > 100 && ofBoth > 5 && none > 50 && whole > 100);
    }

    /// <summary>The pairs of a map, name by name. Null when it is not a map with text for names, so many as it says and nothing behind them.</summary>
    private static List<(string Name, byte[] Bytes)>? PairsOf(ReadOnlySpan<byte> map)
    {
        var pairs = new List<(string, byte[])>();
        int at = 0;
        if (map.IsEmpty) return pairs;
        if (!MsgPackCanon.TryReadMapHeader(map, ref at, out int count)) return null;
        for (int i = 0; i < count; i++)
        {
            int from = at;
            if (!MsgPackCanon.TryReadString(map, ref at, out int start, out int length) || !MsgPackCanon.TrySkip(map, ref at)) return null;
            pairs.Add((System.Text.Encoding.UTF8.GetString(map.Slice(start, length)), map[from..at].ToArray()));
        }
        return at == map.Length ? pairs : null;
    }

    /// <summary>The length that is kept says so, and not the bytes: those of the attributes may end as those of a span that has more.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public void A_span_may_have_attributes_alone(int length)
    {
        byte[] bytes = [1, 2, 3, 1, 0, 0, 0];
        Assert.Equal(length, SpanTail.LengthOf(length, more: 0));
        Assert.Equal(bytes[..length], SpanTail.Attributes(bytes.AsSpan(0, length), length).ToArray());
        Assert.True(SpanTail.More(bytes.AsSpan(0, length), length).IsEmpty);
        Assert.True(SpanTail.More(bytes.AsMemory(0, length), length).IsEmpty);
    }

    /// <summary>Of a name that is there twice both come, for the last is the one that counts; and of more than fifteen pairs the header is a longer one.</summary>
    [Fact]
    public void A_few_attributes_are_a_map_as_any_other()
    {
        var rows = new SpanRows();
        var map  = new byte[][] { [0xde, 0, 40], [.. Enumerable.Range(0, 40).SelectMany(static i => new byte[] { 0xa1, (byte)('a' + i % 5), (byte)i })] }.SelectMany(static part => part).ToArray();
        Add(rows, "orders", map, said: 3 * 15);
        AssertHas(["a"], shared: 9, 0, 5, 10, 15, 20, 25, 30, 35);
        AssertHas(["b", "c", "e"], shared: 27, [.. Enumerable.Range(0, 40).Where(static i => i % 5 is 1 or 2 or 4)]);
        AssertHas(["f", "aa", ""], shared: 0);
        Assert.Equal((0, 0), (rows.RecordOf(in rows[0], keys: SpanAttributeKeys.None).AttributesBytes.Length, rows.RecordOf(in rows[0], attributes: false, SpanAttributeKeys.Of(["a"])).AttributesBytes.Length));

        void AssertHas(string[] keys, int shared, params int[] values)
        {
            var record = rows.RecordOf(in rows[0], keys: SpanAttributeKeys.Of(keys));
            byte[] header = values.Length == 0 ? [] : values.Length < 16 ? [(byte)(0x80 | values.Length)] : [0xde, 0, (byte)values.Length];
            Assert.Equal([.. header, .. values.SelectMany(static i => new byte[] { 0xa1, (byte)('a' + i % 5), (byte)i })], record.AttributesBytes.ToArray());
            Assert.Equal(shared, record.ResourceBytes);
        }
    }

    /// <summary>Each thing that is there once is weighed once.</summary>
    private static void AssertWeighs(SpanRows rows, List<Given> given)
    {
        long expected  = 0;
        var  resources = new HashSet<SpanResource>(ReferenceEqualityComparer.Instance);
        var  distinct  = new HashSet<(string, string, int)>();
        var  filled    = new long[1 + given.Count];                 // of each piece of the bytes: how far
        int  pieces    = 0;
        for (int i = 0; i < given.Count; i++)
        {
            var row = rows[i];
            int length = SpanTail.Bytes(row.TailLength);
            expected += SpanRows.BytesOfRow + length + (given[i].IsNamePooled ? 0 : SpanStringPools.UnpooledStringBytes(given[i].Name));
            resources.Add(row.Resource);
            distinct.Add((row.Resource.Service, Convert.ToHexString(row.Resource.Pairs), row.Resource.Count));
            if (length is 0 or > 1 << 14) continue;
            pieces = (int)(row.Place >> 16) + 1;
            filled[pieces - 1] = (row.Place & 0xFFFF) + length;
        }
        for (int i = 0; i < pieces - 1; i++) expected += (1 << 16) - filled[i];
        Assert.Equal(distinct.Count, resources.Count);
        foreach (var resource in resources) expected += SpanRows.BytesOfResource + resource.Pairs.Length;
        // Some were given for spans that were not added in the end.
        Assert.InRange(rows.Bytes, expected, expected + 40 * (SpanRows.BytesOfResource + 400));
    }

    /// <summary>
    /// Maps as decoders write them, and others: with what is said of the resource wrong, with a header that is not the shortest or says another number of pairs, long ones, and
    /// bytes that are no map at all.
    /// </summary>
    private sealed class RandomMaps
    {
        private readonly Random _rng, _ofMore;
        private readonly (string Service, byte[] Pairs, int Count)[] _resources = new (string, byte[], int)[14];
        private ulong _spans;

        public RandomMaps(Random rng)
        {
            _rng    = rng;
            _ofMore = new Random(11);
            for (int i = 0; i < _resources.Length; i++)
            {
                int count = rng.Next(4) == 0 ? 0 : rng.Next(1, 14);
                _resources[i] = ("service-" + i % 9, Pairs("resource." + i, count), count);
            }
        }

        private byte[] Pairs(string prefix, int count, int longest = 12)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var w      = new MessagePackWriter(buffer);
            for (int i = 0; i < count; i++)
            {
                w.Write(prefix + "." + i);
                switch (_rng.Next(5))
                {
                    case 0:  w.Write(_rng.Next(100_000)); break;
                    case 1:  w.Write(_rng.NextDouble()); break;
                    case 2:  w.WriteNil(); break;
                    case 3:  w.WriteArrayHeader(2); w.Write(1); w.Write("two"); break;
                    default: w.Write(new string('v', _rng.Next(longest))); break;
                }
            }
            w.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        public Given Next()
        {
            var (service, pairs, inResource) = _resources[_rng.Next(_resources.Length)];
            int    count = _rng.Next(6) == 0 ? _rng.Next(10, 20) : _rng.Next(6);
            byte[] own   = Pairs("own", count);
            int    said  = pairs.Length;
            byte[] header = Header(inResource + count);
            switch (_rng.Next(14))
            {
                case 0:  said = 0; break;                                                                 // nobody has said
                case 1:  said = Math.Max(0, said + _rng.Next(-3, 4)); break;                              // not where a pair ends
                case 2:  said = _rng.Next(1, 100_000); break;
                case 3:  header = Header(_rng.Next(20)); break;                                           // more pairs than it says, or fewer
                case 4:  header = [0xde, 0, (byte)_rng.Next(16)]; break;                                  // not the shortest there is
                case 5:  own = Pairs("long", 1, 40_000); header = Header(inResource + 1); break;
                case 6:  own = new byte[16_384 - header.Length + _rng.Next(-1, 2)]; break;                // about where one gets an array to itself
                case 7:  own = new byte[_rng.Next(60_000, 70_000)]; break;
                case 8:  header = []; pairs = []; own = []; break;                                        // none at all, whatever was said
                case 9:  header = []; pairs = []; own = new byte[_rng.Next(200)]; _rng.NextBytes(own); break;
            }
            byte[] map  = [.. header, .. pairs, .. own];
            byte[] more = _ofMore.Next(5) switch
            {
                0 when _ofMore.Next(5) == 0 => new byte[Math.Max(1, 16_384 - 4 - header.Length - own.Length + _ofMore.Next(-1, 2))],       // again about where one gets an array to itself
                0                           => SpanMoreSample.BytesOf(_ofMore, 60_000),
                _                           => [],
            };
            bool isPooled = _rng.Next(5) != 0;
            string name = "GET /orders/" + _rng.Next(30);
            return new Given(new SpanHeader
            {
                TraceId           = new TraceId((ulong)_rng.NextInt64(), (ulong)_rng.NextInt64()),
                SpanId            = new SpanId(++_spans),
                ParentSpanId      = new SpanId((ulong)_rng.NextInt64(3)),
                StartTimeUnixNano = Noon + _rng.NextInt64(-1_000_000, 1_000_000),
                DurationNanos     = _rng.NextInt64(),
                Kind              = (SpanKind)_rng.Next(8),
                Status            = (SpanStatusCode)_rng.Next(3),
                HttpStatusCode    = (short)_rng.Next(600),
            }, name, isPooled, service, map, said, more);
        }

        private static byte[] Header(int count) => count < 16 ? [(byte)(0x80 | count)] : [0xde, (byte)(count >> 8), (byte)count];
    }

    /// <summary>Of a piece the next span does not fit in, the end is taken all the same: spans of some size would weigh a third more than they say.</summary>
    [Fact]
    public void What_is_left_of_a_piece_is_weighed_when_the_next_is_begun()
    {
        var rows = new SpanRows();
        var map  = Map(0, 1).Concat(new byte[14_000]).ToArray();
        for (int i = 0; i < 40; i++) Add(rows, "orders", map, said: 0);
        long pieces = 1 + rows[39].Place / (1 << 16);
        Assert.Equal(10, pieces);                                  // four in each, and 9 KB beside them
        Assert.Equal(40 * SpanRows.BytesOfRow + SpanRows.BytesOfResource + 9 * (1L << 16) + 4 * map.Length, rows.Bytes);
    }

    // ── What is shared ─────────────────────────────────────────────────────

    private static byte[] Map(int resource, int own, string text = "x")
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(resource + own);
        for (int i = 0; i < resource; i++) { w.Write("r" + i); w.Write(text); }
        for (int i = 0; i < own; i++)      { w.Write("o" + i); w.Write(i); }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>What <see cref="Map"/> has of its resource, in bytes.</summary>
    private static int BytesOf(int resource, string text = "x") => resource * (3 + 1 + text.Length);

    private static SpanResource Add(SpanRows rows, string service, byte[] map, int said)
    {
        rows.Add(new SpanHeader { SpanId = new SpanId((ulong)rows.Count + 1) }, "op", isNamePooled: true, rows.MakeRoom(service, isServicePooled: true, map, said, []), map, []);
        Assert.True(map.AsSpan().SequenceEqual(rows.MapOf(in rows[rows.Count - 1])));
        return rows[rows.Count - 1].Resource;
    }

    [Fact]
    public void What_spans_share_is_there_once_whoever_comes_between()
    {
        var rows   = new SpanRows();
        var orders = Add(rows, "orders", Map(3, 2), BytesOf(3));
        Assert.Equal((3, BytesOf(3), "orders"), (orders.Count, orders.Pairs.Length, orders.Service));
        long bytes = rows.Bytes;

        Assert.Same(orders, Add(rows, "orders", Map(3, 5), BytesOf(3)));
        Assert.Equal(bytes + SpanRows.BytesOfRow + Map(0, 5).Length, rows.Bytes);

        // Of another service, of one that is written in another way, or of another host.
        var others = new[] { Add(rows, "mail", Map(3, 2), BytesOf(3)), Add(rows, "Orders", Map(3, 2), BytesOf(3)), Add(rows, "orders", Map(3, 2, "y"), BytesOf(3)), Add(rows, "orders", Map(4, 2), BytesOf(4)), Add(rows, "orders", Map(3, 2), 0) };
        Assert.Equal(6, others.Append(orders).Distinct(ReferenceEqualityComparer.Instance).Count());
        for (int i = 0; i < 2; i++)
        {
            Assert.Same(orders,    Add(rows, "orders", Map(3, 1), BytesOf(3)));
            Assert.Same(others[0], Add(rows, "mail",   Map(3, 1), BytesOf(3)));
            Assert.Same(others[2], Add(rows, "orders", Map(3, 1, "y"), BytesOf(3)));
            Assert.Same(others[4], Add(rows, "orders", Map(0, 1), 0));
        }
    }

    /// <summary>What is said of the length is believed where whole pairs end there, as many as the map has at the most. Else all of it is the span's.</summary>
    [Fact]
    public void Attributes_that_do_not_come_apart_where_it_is_said_are_all_the_spans_own()
    {
        var rows = new SpanRows();
        Assert.Equal(BytesOf(2), Add(rows, "orders", Map(2, 3), BytesOf(2)).Pairs.Length);
        foreach (var (map, said, what) in new (byte[] Map, int Said, string What)[]
                 {
                     (Map(2, 3), BytesOf(2) + 1, "in the middle of a name"),
                     (Map(2, 3), BytesOf(2) - 1, "in the middle of a value"),
                     (Map(2, 3), BytesOf(2) + 3, "between a name and its value"),
                     (Map(2, 3), 1_000, "behind the end"),
                     ([0x81, .. Map(2, 0).AsSpan(1)], BytesOf(2), "with fewer pairs in the header than there are"),
                     ([0x81, .. Map(2, 0).AsSpan(1)], BytesOf(2), "again, now that a span like it is there"),
                     ([0xde, 0, 5, .. Map(2, 3).AsSpan(1)], BytesOf(2), "behind a header that is not the shortest"),
                     ([], BytesOf(2), "of nothing"),
                 })
        {
            var resource = Add(rows, "orders", map, said);
            Assert.True(resource.Pairs.Length == 0 && resource.Count == 0, what);
        }
        Assert.Equal(BytesOf(2), Add(rows, "orders", Map(2, 3), BytesOf(2)).Pairs.Length);
    }

    // ── A tier, and readers beside the ingest ────────────────────────────────

    /// <summary>
    /// Readers take a view under the lock and go through it when others have been taken in long since: each finds the spans there were when it
    /// looked, all of a trace and in the order they came, though several traces share a bucket.
    /// </summary>
    [Fact]
    public async Task Readers_beside_the_ingest_find_the_spans_there_were_when_they_looked()
    {
        const int Count = 150_000, Traces = 50_000;
        var tier  = new SpanTier();
        var gate  = new Lock();
        var ofAll = new List<int>[Traces];
        for (int t = 0; t < Traces; t++) ofAll[t] = [];
        var traceOf = new int[Count];
        var order   = new Random(5);
        for (int i = 0; i < Count; i++) ofAll[traceOf[i] = i < 40_000 && order.Next(3) > 0 ? order.Next(20) : order.Next(Traces)].Add(i);

        bool over    = false;
        var  readers = new Task<int>[3];
        for (int r = 0; r < readers.Length; r++)
        {
            var rng = new Random(r);
            readers[r] = Task.Run(() =>
            {
                using var found = new Pooled<int>();
                int looks = 0, last = 0;
                do
                {
                    last = Volatile.Read(ref over) ? 1 : 0;
                    SpanTierView view;
                    lock (gate) view = tier.View;
                    for (int k = 0; k < 40; k++)
                    {
                        int t = k % 2 == 0 ? rng.Next(20) : rng.Next(Traces);
                        view.Find(IdOf(t), found);
                        int expected = CountBelow(ofAll[t], view.Count);
                        Assert.True(found.Span.SequenceEqual(CollectionsMarshalSpan(ofAll[t])[..expected]), $"trace {t} among {view.Count}: {found.Count} for {expected}");
                        if (expected > 0) AssertIsSpan(view, found[rng.Next(expected)]);
                    }
                    if (view.Count > 0) AssertIsSpan(view, rng.Next(view.Count));
                    if (view.Count > 0) AssertIsSpan(view, view.Count - 1);
                    looks++;
                } while (last == 0);
                return looks;
            });
        }
        for (int i = 0; i < Count; i++)
        {
            byte[] map = Map(2, i % 5, "s" + i % 7);
            lock (gate)
                tier.Add(new SpanHeader { TraceId = IdOf(traceOf[i]), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = Noon + i, ResourceByteLength = (ushort)BytesOf(2, "s" + i % 7) },
                         "op", isNamePooled: true, "orders", isServicePooled: true, map, []);
        }
        Volatile.Write(ref over, true);
        int[] seen = await Task.WhenAll(readers);
        output.WriteLine($"looks: {string.Join(", ", seen)}; {tier.Traces:N0} traces for {ofAll.Count(static t => t.Count > 0):N0}");
        Assert.InRange(tier.Traces, ofAll.Count(static t => t.Count > 0), Count);
        Assert.Equal(7, Enumerable.Range(0, Count).Select(i => tier.View.Spans[i].Resource).Distinct(ReferenceEqualityComparer.Instance).Count());

        static TraceId IdOf(int trace) => new((ulong)trace * 0x9E3779B97F4A7C15UL, (ulong)trace + 1);
        static ReadOnlySpan<int> CollectionsMarshalSpan(List<int> list) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
        static int CountBelow(List<int> spans, int end)
        {
            int at = spans.BinarySearch(end);
            return at < 0 ? ~at : at;
        }
        void AssertIsSpan(SpanTierView view, int at)
        {
            ref readonly var row = ref view.Spans[at];
            Assert.True(row.SpanId.RawValue == (ulong)at + 1 && row.TraceId.Equals(IdOf(traceOf[at])) && row.StartTimeUnixNano == Noon + at, $"span {at} is another");
            Assert.True(view.Spans.Rows.MapOf(in row).AsSpan().SequenceEqual(Map(2, at % 5, "s" + at % 7)), $"the attributes of span {at} are others");
        }
    }

    // ── What it weighs ─────────────────────────────────────────────────────

    /// <summary>
    /// What a tier says it weighs is what it takes: a budget is held against it. And what is a resource's is not in memory again for each span, which for
    /// spans as SDKs send them is as much as they have of their own.
    /// </summary>
    [Theory]
    [InlineData("nothing",           60_000, 0,   0, 80,  100)]
    [InlineData("eight of its own",  40_000, 0,   8, 0, 0)]
    [InlineData("ten and ten",       40_000, 10, 10, 0, 0)]
    [InlineData("a statement",        2_000, 10,  1, 0, 0)]
    public void A_tier_says_what_it_weighs(string shape, int count, int resource, int own, int least, int most)
    {
        var maps = new byte[64][];
        for (int i = 0; i < maps.Length; i++)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var w      = new MessagePackWriter(buffer);
            w.WriteMapHeader(resource + own);
            for (int k = 0; k < resource; k++) { w.Write($"resource.attribute.{k}"); w.Write($"value-{i % 12}-of-{k}"); }
            for (int k = 0; k < own; k++)      { w.Write($"attribute.number.{k}"); w.Write(shape == "a statement" ? new string('s', 9_000 + i) : $"value {i * k:D12}"); }
            w.Flush();
            maps[i] = own + resource == 0 ? [] : buffer.WrittenSpan.ToArray();
        }
        int said = 0;
        if (resource > 0) said = maps[0].Length - Rest(maps[0], resource);

        long before = GC.GetTotalMemory(forceFullCollection: true);
        var  tier   = new SpanTier();
        for (int i = 0; i < count; i++)
        {
            byte[] map = maps[i % maps.Length];
            tier.Add(new SpanHeader { TraceId = new TraceId((ulong)i / 8, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = Noon + i * 1_000L, ResourceByteLength = (ushort)(resource > 0 ? map.Length - Rest(map, resource) : 0) },
                     "op", isNamePooled: true, "orders", isServicePooled: true, map, []);
        }
        long taken = GC.GetTotalMemory(forceFullCollection: true) - before;
        output.WriteLine($"{shape}: {count:N0} spans take {taken:N0} B and say {tier.Bytes:N0}: {(double)taken / count:N1} and {(double)tier.Bytes / count:N1} B a span; a map is {maps[0].Length} B, {said} of the resource");
        GC.KeepAlive(tier);

        // Beside the spans there are the pieces that are not full, the index of the traces and that of the starts: a quarter of a megabyte.
        Assert.InRange(taken, tier.Bytes * 0.97, tier.Bytes * 1.12 + 300_000);
        if (most > 0) Assert.InRange((double)tier.Bytes / count, least, most);
        if (shape == "ten and ten") Assert.True((double)tier.Bytes / count < SpanRows.BytesOfRow + maps[0].Length - said + 10, "the resource's attributes are weighed for each span");

        static int Rest(byte[] map, int pairs)
        {
            int at = 0;
            Assert.True(MsgPackCanon.TryReadMapHeader(map, ref at, out _));
            int first = at;
            for (int i = 0; i < 2 * pairs; i++) Assert.True(MsgPackCanon.TrySkip(map, ref at));
            return map.Length - (at - first);
        }
    }

    // ── A filter that does not look at attributes, or at what there is beside them ─────

    /// <summary>For a span in memory a filter is given the attributes, and its events, only when it says it may look at them, and answers as if it had them.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_filter_that_says_it_does_not_look_at_attributes_does_not(int seed)
    {
        var rng   = new Random(seed);
        var spans = new RandomSpans(seed).Next(60, RandomSpans.Noon, 60).InMemory();
        using var whole = new SpanDraft();
        using var bare  = new SpanDraft();
        int selected = 0;
        var filters  = new int[4];
        for (int i = 0; i < 3_000; i++)
        {
            var  filter     = SpanQuestions.Filter(rng, rng.Next(4));
            var  evaluator  = new SpanPredicateEvaluator(filter);
            bool attributes = evaluator.LooksAtAttributes, more = evaluator.LooksAtMore;
            filters[(attributes ? 1 : 0) + (more ? 2 : 0)]++;
            if (attributes && more) continue;
            for (int k = 0; k < 20; k++)
            {
                int at  = rng.Next(spans.Count);
                var its = evaluator.Evaluate(whole.Of(spans.Rows, in spans[at], attributes: true, more: true));
                Assert.Equal(its, evaluator.Evaluate(bare.Of(spans.Rows, in spans[at], attributes, more)));
                if (its == true) selected++;
            }
        }
        Assert.True(filters.Min() > 200 && selected > 1_000, $"{string.Join(", ", filters)} filters look at neither, at the attributes, at the events, at both; {selected} spans selected");
    }

    /// <summary>And it does not say so without need: the attributes of each span in memory would be put together for it.</summary>
    [Theory]
    [InlineData("{ }", false)]
    [InlineData("{ duration > 1s && status = error }", false)]
    [InlineData("{ service = \"orders\" || kind = server }", false)]
    [InlineData("{ name =~ \"GET .*\" && !(.http.status_code >= 500) }", false)]
    [InlineData("{ .db.system = \"mssql\" }", true)]
    [InlineData("{ duration > 1s && (status = error || .db.system =~ \"ms.*\") }", true)]
    [InlineData("{ .db.system != nil }", true)]
    public void Only_a_filter_that_names_an_attribute_says_that_it_looks_at_them(string query, bool looks) =>
        Assert.Equal(looks, new SpanPredicateEvaluator(TraceQLParser.Parse(query)).LooksAtAttributes);

    /// <summary>A filter of another's making is taken at its word: it looks at any of them, at some, or at none.</summary>
    [Fact]
    public void A_filter_that_is_not_of_this_language_says_itself_what_it_looks_at()
    {
        foreach (var (keys, looks) in new[] { (null, true), (SpanAttributeKeys.Of(["http.route"]), true), (SpanAttributeKeys.None, false) })
        {
            var other = new Other(keys);
            Assert.Equal(looks, new SpanPredicateEvaluator(other).LooksAtAttributes);
            Assert.Equal(looks, new SpanPredicateEvaluator(new AndPredicate(TruePredicate.Instance, new NotPredicate(other))).LooksAtAttributes);
            Assert.Equal(looks, new SpanPredicateEvaluator(new OrPredicate(other, new DurationPredicate(TraceQLOp.Gt, 5))).LooksAtAttributes);
        }
    }

    private sealed class Other(SpanAttributeKeys? keys) : SpanPredicate
    {
        public override SpanAttributeKeys? AttributesRead => keys;
        public override bool? Evaluate(SpanRecord span) => true;
    }
}
