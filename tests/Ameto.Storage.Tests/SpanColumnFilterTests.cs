using System.Buffers;
using System.Globalization;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// A filter asked of a page's columns must select the rows <see cref="SpanPredicateEvaluator"/>
/// selects of the same spans, and neither the table of the pages nor a page's index may say "no" of
/// a page that has one. These tests put the two side by side over spans and filters made at random:
/// attribute maps and events as decoders write them and as nobody should, every comparison, every connective.
/// </summary>
public sealed class SpanColumnFilterTests(ITestOutputHelper log)
{
    // ── Pages ──────────────────────────────────────────────────────

    /// <summary>One page of spans, read, with what is known of it before it is.</summary>
    internal sealed class OnePage : IDisposable
    {
        public readonly SpanRecord[]  Spans;
        public readonly PageEntry     Entry;
        public readonly SpanPageIndex Index = new();
        public readonly SpanPage      Page  = new();
        public readonly byte[]        IndexBytes, PageBytes;

        /// <param name="spans">Of one trace, or of traces whose spans are together.</param>
        public OnePage(params SpanRecord[] spans) : this(null, spans) { }

        /// <param name="indexes">What makes the index, when it has made others.</param>
        public OnePage(SpanPageIndexBuilder? indexes, SpanRecord[] spans)
        {
            Spans = spans;
            using var builder = new SpanPageBuilder(1);
            using var table   = new PageAssembler(1);
            using var fresh   = new SpanPageIndexBuilder();
            using var bytes   = new PooledBytes();
            var rows = spans.InMemory();
            for (int i = 0; i < spans.Length; i++)
            {
                if (i == 0 || !spans[i].TraceId.Equals(spans[i - 1].TraceId)) builder.BeginTrace(spans[i].TraceId);
                builder.Add(rows.Rows, in rows[i]);
                if (i + 1 == spans.Length || !spans[i].TraceId.Equals(spans[i + 1].TraceId)) builder.EndTrace();
            }
            Entry = PageEntry.Of(builder);
            (indexes ?? fresh).Write(builder, table, bytes);
            Index.Open(IndexBytes = bytes.Written.ToArray());
            bytes.Clear();
            builder.WriteTo(bytes);
            Page.Open(PageBytes = bytes.Written.ToArray());
        }

        public void Dispose()
        {
            Index.Dispose();
            Page.Dispose();
        }
    }

    private static SpanRecord Span(ulong id, (byte[] Map, int ResourceBytes) attributes = default, string name = "GET /orders", string service = "orders",
                                   long duration = 1_000_000, SpanStatusCode status = SpanStatusCode.Unset, SpanKind kind = SpanKind.Server, short http = 0, ulong parent = 0, ulong trace = 1, byte[]? more = null) => new()
    {
        TraceId = new TraceId(trace, trace), SpanId = new SpanId(id), ParentSpanId = new SpanId(parent), StartTimeUnixNano = RandomSpans.Noon + (long)id * 1000,
        DurationNanos = duration, Name = name, ServiceName = service, Kind = kind, Status = status, HttpStatusCode = http,
        AttributesBytes = attributes.Map, ResourceBytes = attributes.ResourceBytes, MoreBytes = more,
    };

    /// <summary>The rows the filter keeps of <paramref name="rows"/>, or of all.</summary>
    internal static int[] Kept(SpanColumnFilter filter, SpanPage page, ulong[]? rows = null)
    {
        rows ??= All(page.RowCount);
        filter.Narrow(page, rows);
        return [.. Enumerable.Range(0, page.RowCount).Where(r => (rows[r >> 6] >> (r & 63) & 1) != 0)];
    }

    private static ulong[] All(int rows)
    {
        var all = new ulong[RowBits.Words(rows)];
        RowBits.SetAll(all, rows);
        return all;
    }

    private static int[] Selected(SpanPredicate predicate, SpanRecord[] spans)
    {
        var evaluator = new SpanPredicateEvaluator(predicate);
        return [.. Enumerable.Range(0, spans.Length).Where(r => evaluator.Evaluate(spans[r]) == true)];
    }

    /// <summary>The filter's rows are the evaluator's, and no page is ruled out that has one. Says whether a page without one was.</summary>
    private static (bool ByTable, bool ByIndex) AssertAnswers(OnePage of, SpanPredicate predicate, string what)
    {
        using var filter = new SpanColumnFilter(predicate, new SpanPredicateEvaluator(predicate).Budget);
        int[] selected   = Selected(predicate, of.Spans);
        int[] kept       = Kept(filter, of.Page);
        Assert.True(selected.AsSpan().SequenceEqual(kept), $"{what}: the evaluator selects [{string.Join(' ', selected)}], the columns [{string.Join(' ', kept)}]");

        bool byTable = !filter.May(in of.Entry), byIndex = !filter.May(in of.Entry, of.Index);
        if (selected.Length > 0) Assert.False(byTable || byIndex, $"{what}: ruled out by {(byTable ? "the table" : "the index")}, and rows [{string.Join(' ', selected)}] are selected");
        if (!filter.AsksIndex) Assert.Equal(byTable, byIndex);
        return (byTable, byIndex);
    }

    // ── Attribute maps nobody promised ────────────────────────────────────────

    private static readonly string[] Texts =
    [
        "5", "05", " 5 ", "5.0", "-3", "7", "1e3", "1,000", "(3)", "0", "-0", "NaN", "nan", "Infinity", "", " ", "abc", "ABC", "Abc", "abd", "ab", "true", "True", "false", "nil",
        "склад", "СКЛАД", "Склад", "\u212A", "k", "K", "ß", "ẞ", "σ", "ς", "Σ", "ı", "i", "I", "İ", "µ", "μ", "\uFFFD", "a\uFFFDb", "😀", "𐐨", "𐐀", "注文", "a\nb", "\u0000",
    ];

    internal static readonly string[] Keys = ["a", "b", "n", "http.route", "db.system", "Ключ", "A"];

    private sealed class Maps(Random rng, bool clean)
    {
        private readonly ArrayBufferWriter<byte> _bytes = new();
        private readonly List<byte[]> _resources = [], _mores = [];

        private void Raw(params ReadOnlySpan<byte> bytes) => _bytes.Write(bytes);

        private void Say(Action<MessagePackWriterBox> write)
        {
            var box = new MessagePackWriterBox(_bytes);
            write(box);
        }

        private void Key(string key)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(key);
            if (!clean && rng.Next(60) == 0) Raw(0xD9, (byte)utf8.Length);            // a longer header than it needs
            else Raw((byte)(0xA0 | utf8.Length));
            Raw(utf8);
        }

        private void Value(int depth = 0)
        {
            switch (rng.Next(clean ? 14 : 28))
            {
                case 0: Say(w => w.Nil()); break;
                case 1: Say(w => w.Bool(rng.Next(2) == 0)); break;
                case 2 or 3 or 4: Say(w => w.Long(rng.Next(-3, 9))); break;
                case 5: Say(w => w.Double(rng.Next(-3, 9))); break;
                case 6: Say(w => w.Double(rng.NextDouble() * 9)); break;
                case 7 or 8 or 9 or 10 or 11 or 12 or 13: Say(w => w.Text(Texts[rng.Next(Texts.Length)])); break;
                case 14: Say(w => w.Long(rng.NextInt64(long.MinValue, long.MaxValue))); break;
                case 15: Raw([0xCF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, (byte)rng.Next(256)]); break;   // no filter reads it
                case 16: Say(w => w.Double(new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 1e21, 0.1 }[rng.Next(6)])); break;
                case 17: Say(w => w.Float(rng.Next(4) * 0.1f)); break;
                case 18: Raw(0xA4, (byte)'a', 0xFF, (byte)'b', 0xC3); break;                                   // not UTF-8
                case 19: Raw(0xD2, 0, 0, 0, 5); break;                                                        // a five in five bytes
                case 20: Raw(0xD9, 3, (byte)'a', (byte)'B', (byte)'c'); break;
                case 21: Raw(0x92, 1, 0xA1, (byte)'x'); break;
                case 22: Raw(0xC4, 2, 1, 2); break;
                case 23: Raw(0xD6, 0xFF, 0, 0, 0, 1); break;
                case 24: Say(w => w.Text(new string((char)rng.Next('a', 'c'), 300))); break;
                default:
                    int pairs = rng.Next(3);
                    Raw((byte)(0x80 | pairs));
                    for (int i = 0; i < pairs; i++)
                    {
                        Key(Keys[rng.Next(Keys.Length)]);
                        if (depth < 7) Value(depth + 1);
                        else Raw(0xC0);
                    }
                    break;
            }
        }

        private byte[] Pairs(int count)
        {
            _bytes.ResetWrittenCount();
            for (int i = 0; i < count; i++)
            {
                if (!clean && rng.Next(80) == 0) Raw(0xC0);
                else if (!clean && rng.Next(150) == 0) Raw(0x07);        // a number for a key: no filter reads the map
                else Key(Keys[rng.Next(Keys.Length)]);
                Value();
            }
            return _bytes.WrittenSpan.ToArray();
        }

        public (byte[] Map, int ResourceBytes) Next()
        {
            if (_resources.Count == 0 || rng.Next(30) == 0) _resources.Add(Pairs(rng.Next(3)));
            switch (rng.Next(clean ? 40 : 20))
            {
                case 0: return default;
                case 1 when !clean: return ([0x80], 0);
                case 2 when !clean: return (rng.Next(4) switch { 0 => [0xC0], 1 => [0x05, 0x06], 2 => [0xA1], _ => [0x81] }, rng.Next(3));
            }
            int    index    = rng.Next(_resources.Count);
            byte[] resource = _resources[index];
            int    own      = rng.Next(5);
            byte[] pairs    = Pairs(own);
            int    count    = own + CountOf(resource);
            byte[] header   = clean || rng.Next(30) != 0 ? [(byte)(0x80 | count)] : [0xDE, 0, (byte)count];
            byte[] map      = [.. header, .. resource, .. pairs];
            int    known    = resource.Length;
            if (!clean)
                switch (rng.Next(40))
                {
                    case 0: map = map[..rng.Next(map.Length + 1)]; break;                                      // cut short
                    case 1: map = [.. map, 0xC0]; break;                                                       // something after the map
                    case 2: known = 0; break;
                    case 3: known = rng.Next(map.Length + 3); break;
                    case 4: map[0] = (byte)(0x80 | rng.Next(16)); break;
                }
            return (map, known);
        }

        /// <summary>A status text and some events, whose maps are like the spans'; the same again as often as not.</summary>
        public byte[] NextMore()
        {
            if (_mores.Count > 0 && rng.Next(2) == 0) return _mores[rng.Next(_mores.Count)];
            if (!clean && rng.Next(15) == 0) return rng.Next(3) switch { 0 => [0xC1], 1 => [0x92, 0xC0], _ => [0x91, 0x05] };      // not laid out as it should be
            var parts  = new List<byte> { 0x92 };
            byte[] text = Encoding.UTF8.GetBytes(Texts[rng.Next(Texts.Length)]);
            parts.AddRange(rng.Next(2) == 0 ? [0xC0] : [(byte)(0xA0 | text.Length), .. text]);
            int events = rng.Next(4);
            parts.Add((byte)(0x90 | events));
            for (; events > 0; events--)
            {
                byte[] name = Encoding.UTF8.GetBytes(Names[rng.Next(Names.Length)]);
                int    own  = rng.Next(4);
                parts.AddRange([0x93, 5, (byte)(0xA0 | name.Length), .. name, (byte)(0x80 | own), .. Pairs(own)]);
            }
            _mores.Add([.. parts]);
            return _mores[^1];
        }

        private static int CountOf(byte[] pairs)
        {
            int count = 0;
            for (int at = 0; at < pairs.Length; count++)
            {
                Assert.True(MsgPackCanon.TrySkip(pairs, ref at));
                Assert.True(MsgPackCanon.TrySkip(pairs, ref at));
            }
            return count;
        }
    }

    /// <summary>A <see cref="MessagePackWriter"/> cannot be captured; this writes one value with it at a time.</summary>
    private sealed class MessagePackWriterBox(IBufferWriter<byte> to)
    {
        public void Nil()           { var w = new MessagePackWriter(to); w.WriteNil(); w.Flush(); }
        public void Bool(bool v)     { var w = new MessagePackWriter(to); w.Write(v); w.Flush(); }
        public void Long(long v)     { var w = new MessagePackWriter(to); w.Write(v); w.Flush(); }
        public void Double(double v) { var w = new MessagePackWriter(to); w.Write(v); w.Flush(); }
        public void Float(float v)   { var w = new MessagePackWriter(to); w.Write(v); w.Flush(); }
        public void Text(string v)   { var w = new MessagePackWriter(to); w.Write(v); w.Flush(); }
    }

    private static readonly long[]   Lengths  = [0, 1, 1_000_000, 1_000_001, 5_000_000, long.MaxValue, -1, long.MinValue];
    private static readonly string[] Names    = ["GET /orders", "get /ORDERS", "200", "0200", "", "SELECT", "склад"];
    private static readonly string[] Services = ["orders", "Orders", "payments", "СКЛАД", "7"];

    internal static SpanRecord[] Spans(Random rng, int count, bool clean)
    {
        var maps  = new Maps(rng, clean);
        var spans = new SpanRecord[count];
        int  kinds = rng.Next(1, 7), names = rng.Next(1, Names.Length + 1), services = rng.Next(1, Services.Length + 1);
        bool http = rng.Next(3) != 0, errors = rng.Next(3) != 0, roots = rng.Next(4) != 0;
        int  none = rng.Next(4) switch { 0 => 1, 1 => 0, _ => 3 };                       // of the spans one in so many has events, or no span
        ulong trace = 1;
        for (int i = 0; i < count; i++)
        {
            if (rng.Next(5) == 0) trace++;
            spans[i] = Span((ulong)i + 1, maps.Next(), Names[rng.Next(names)], Services[rng.Next(services)], Lengths[rng.Next(rng.Next(Lengths.Length) + 1)],
                            (SpanStatusCode)rng.Next(errors ? 3 : 2), (SpanKind)rng.Next(kinds), http && rng.Next(2) == 0 ? new short[] { 200, 204, 404, 500, -1, short.MaxValue }[rng.Next(6)] : (short)0,
                            roots && rng.Next(3) == 0 ? 0UL : (ulong)rng.Next(1, count + 9), trace, none > 0 && rng.Next(none) == 0 ? maps.NextMore() : null);
        }
        return spans;
    }

    // ── Filters nobody would write ────────────────────────────────────────

    /// <summary>A predicate the filter cannot know: every third span, and of the others some cannot answer.</summary>
    private sealed class EveryThird : SpanPredicate
    {
        public override bool? Evaluate(SpanRecord span) => ((span.SpanId.RawValue + span.TraceId.Low) % 3, span.Attributes?.Count ?? 0) switch { (0, _) => true, (_, 0) => null, _ => false };
        public override string ToString() => "every third";
    }

    /// <summary>A predicate the filter cannot know, which says what it looks at; <paramref name="most"/> is told how many pairs each map had.</summary>
    private sealed class OfOneKey(SpanPredicate inner, string key, Action<int>? most = null) : SpanPredicate
    {
        public override SpanAttributeKeys? AttributesRead { get; } = SpanAttributeKeys.Of([key]);

        public override bool? Evaluate(SpanRecord span)
        {
            most?.Invoke(span.Attributes?.Count ?? 0);
            return inner.Evaluate(span);
        }
        public override string ToString() => $"of {key}";
    }

    private static readonly string[] Patterns = ["a.*", "[a-c]+", "\\d+(\\..*)?", ".*", "", "true|false", "скл.*", ".*orders", "NaN|Infinity", "(a|b){300}"];

    private static TraceQLOp Op(Random rng) => rng.Next(40) == 0 ? (TraceQLOp)17 : (TraceQLOp)rng.Next(6);

    /// <summary>A question about one value, and the same about the values that events have under its name, the events' names, or the status texts.</summary>
    private static (SpanPredicate, string) OfMore(Random rng, (SpanPredicate Asked, string Said) one) =>
        one.Asked is AttributePredicate or AttributePresencePredicate or RegexPredicate { Target: RegexTarget.Attribute } && rng.Next(3) == 0
            ? (SpanMoreField)rng.Next(3) is var field ? (new SpanMorePredicate(field, one.Asked), $"{field}: {one.Said}") : default
            : one;

    private static (SpanPredicate, string) Leaf(Random rng) => OfMore(rng, LeafOfASpan(rng));

    private static (SpanPredicate, string) LeafOfASpan(Random rng)
    {
        var    op  = Op(rng);
        string key = rng.Next(12) == 0 ? "nowhere" : Keys[rng.Next(Keys.Length)];
        string pattern = Patterns[rng.Next(Patterns.Length)];
        switch (rng.Next(26))
        {
            case 0 or 1: { long nanos = Lengths[rng.Next(Lengths.Length)]; return (new DurationPredicate(op, nanos), $"duration {op} {nanos}"); }
            case 2:      { var status = (SpanStatusCode)rng.Next(3); return (new StatusPredicate(op, status), $"status {op} {status}"); }
            case 3:      { var kind = (SpanKind)rng.Next(6); return (new KindPredicate(op, kind), $"kind {op} {kind}"); }
            case 4:      { bool root = rng.Next(2) == 0; return (new RootSpanPredicate(root), $"root {root}"); }
            case 5:      { short code = new short[] { 0, 200, 201, 404, 500, -1, short.MaxValue, short.MinValue }[rng.Next(8)]; return (new HttpStatusCodePredicate(op, code), $"http {op} {code}"); }
            case 6:      { bool has = rng.Next(2) == 0; return (new HttpStatusPresencePredicate(has), $"http is there: {has}"); }
            case 7:      { string name = rng.Next(4) == 0 ? "nobody" : Names[rng.Next(Names.Length)]; return (new NamePredicate(op, name), $"name {op} '{name}'"); }
            case 8:      { string service = rng.Next(4) == 0 ? "nobody" : Services[rng.Next(Services.Length)]; return (new ServicePredicate(op, service), $"service {op} '{service}'"); }
            case 9:      { bool not = rng.Next(2) == 0; var on = (RegexTarget)rng.Next(2); return (new RegexPredicate(on, null, pattern, not), $"{on} {(not ? "!~" : "=~")} '{pattern}'"); }
            case 10 or 11: { bool not = rng.Next(2) == 0; return (new RegexPredicate(RegexTarget.Attribute, key, pattern, not), $".{key} {(not ? "!~" : "=~")} '{pattern}'"); }
            case 12 or 13: { bool has = rng.Next(2) == 0; return (new AttributePresencePredicate(key, has), $".{key} is there: {has}"); }
            case 14:     return (TruePredicate.Instance, "true");
            case 15:     return (new EveryThird(), "every third");
            case <= 20:
            {
                double number = rng.Next(12) switch { 0 => double.NaN, 1 => double.PositiveInfinity, 2 => double.NegativeInfinity, 3 => -0.0, 4 => 1e21, 5 => 4.5, _ => rng.Next(-4, 10) };
                return (new AttributePredicate(key, op, rng.Next(5) == 0 ? TraceQLValue.FromDuration(number) : TraceQLValue.FromNumber(number)), $".{key} {op} {number}");
            }
            default:
            {
                string text = rng.Next(6) == 0 ? "nobody" : Texts[rng.Next(Texts.Length)];
                return (new AttributePredicate(key, op, rng.Next(5) == 0 ? TraceQLValue.FromIdent(text) : TraceQLValue.FromString(text)), $".{key} {op} '{text}'");
            }
        }
    }

    private static (SpanPredicate, string) Filter(Random rng, int depth)
    {
        if (depth == 0 || rng.Next(3) == 0) return Leaf(rng);
        var (first, said) = Filter(rng, depth - 1);
        if (rng.Next(4) == 0) return (new NotPredicate(first), $"!({said})");
        bool and = rng.Next(2) == 0;
        for (int more = rng.Next(1, 4); more > 0; more--)
        {
            var (next, saidNext) = Filter(rng, depth - 1);
            first = and ? new AndPredicate(first, next) : new OrPredicate(first, next);
            said  = $"({said} {(and ? "&&" : "||")} {saidNext})";
        }
        return (first, said);
    }

    // ── The answers ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    public void The_columns_select_what_the_spans_do(int seed, bool clean)
    {
        var rng = new Random(seed);
        int empty = 0, byTable = 0, byIndex = 0, asked = 0;
        for (int p = 0; p < 60; p++)
        {
            using var page = new OnePage(Spans(rng, rng.Next(6) switch { 0 => rng.Next(1, 4), 1 => rng.Next(64, 260), _ => rng.Next(1, 70) }, clean));
            for (int f = 0; f < 120; f++)
            {
                var (predicate, said) = Filter(rng, rng.Next(4));
                string what = $"seed {seed}, page {p}, filter {f}: {said}";
                var ruledOut = AssertAnswers(page, predicate, what);
                AssertAnswers(page, new NotPredicate(predicate), "not of " + what);
                asked++;
                if (Selected(predicate, page.Spans).Length > 0) continue;
                empty++;
                if (ruledOut.ByTable) byTable++;
                if (ruledOut.ByIndex) byIndex++;
            }
        }
        log.WriteLine($"{asked} questions, {empty} with no span to select: {byTable} ruled out by the table, {byIndex} with the index");
        Assert.True(byTable > 0 && byIndex * 4 > empty, "the table and the index rule out next to nothing");
    }

    [Fact]
    public void Only_the_rows_asked_about_are_kept()
    {
        var rng = new Random(11);
        for (int p = 0; p < 40; p++)
        {
            using var page = new OnePage(Spans(rng, rng.Next(1, 200), clean: false));
            for (int f = 0; f < 40; f++)
            {
                var (predicate, said) = Filter(rng, 3);
                using var filter = new SpanColumnFilter(predicate);
                ulong[] asked = All(page.Page.RowCount);
                for (int w = 0; w < asked.Length; w++) asked[w] &= (ulong)rng.NextInt64(long.MinValue, long.MaxValue);
                int[] expected = [.. Selected(predicate, page.Spans).Where(r => (asked[r >> 6] >> (r & 63) & 1) != 0)];
                Assert.True(expected.AsSpan().SequenceEqual(Kept(filter, page.Page, asked)), said);
            }
        }
    }

    /// <summary>One that has to be asked span by span and says which attributes it reads is asked of maps with no others, and answers the same.</summary>
    [Theory]
    [InlineData(21, false)]
    [InlineData(22, false)]
    [InlineData(23, true)]
    public void A_filter_that_names_its_attributes_selects_the_same_spans(int seed, bool clean)
    {
        var rng = new Random(seed);
        for (int p = 0; p < 40; p++)
        {
            using var page = new OnePage(Spans(rng, rng.Next(1, 150), clean));
            for (int f = 0; f < 40; f++)
            {
                string key = Keys[rng.Next(Keys.Length)], other = Keys[rng.Next(Keys.Length)];
                var one = new OfOneKey(new AttributePredicate(key, (TraceQLOp)rng.Next(6), TraceQLValue.FromString(Texts[rng.Next(Texts.Length)])), key);
                var two = new OfOneKey(new AttributePresencePredicate(other, rng.Next(2) == 0), other);
                AssertAnswers(page, rng.Next(2) == 0 ? new AndPredicate(one, two) : new OrPredicate(one, new NotPredicate(two)), $"seed {seed}, page {p}, filter {f}: {key}, {other}");
            }
        }
    }

    [Fact]
    public void A_filter_that_names_its_attributes_is_shown_no_others()
    {
        var bytes = new ArrayBufferWriter<byte>();
        var w     = new MessagePackWriter(bytes);
        w.WriteMapHeader(30);
        for (int i = 0; i < 30; i++) { w.Write($"key {i}"); w.Write(i); }
        w.Flush();
        using var page = new OnePage([.. Enumerable.Range(1, 200).Select(i => Span((ulong)i, (bytes.WrittenSpan.ToArray(), 0)))]);

        int asked = 0, pairs = 0;
        var one = new OfOneKey(new AttributePredicate("key 7", TraceQLOp.Eq, TraceQLValue.FromNumber(7)), "key 7", n => { asked++; pairs += n; });
        using var filter = new SpanColumnFilter(one);
        Assert.Equal(200, Kept(filter, page.Page).Length);
        Assert.Equal((200, 200), (asked, pairs));
    }

    [Fact]
    public void A_filter_is_asked_of_one_page_after_another()
    {
        var rng = new Random(12);
        for (int f = 0; f < 60; f++)
        {
            var (predicate, said) = Filter(rng, 3);
            using var filter = new SpanColumnFilter(predicate);
            for (int p = 0; p < 6; p++)
            {
                using var page = new OnePage(Spans(rng, rng.Next(1, 150), clean: false));
                Assert.True(Selected(predicate, page.Spans).AsSpan().SequenceEqual(Kept(filter, page.Page)), said);
            }
        }
    }

    [Fact]
    public void More_keys_than_are_kept_at_a_time_are_each_read()
    {
        var spans = Enumerable.Range(1, 90).Select(i => Span((ulong)i, One($"k{i % 9}", "yes"))).ToArray();
        using var page = new OnePage(spans);
        SpanPredicate any = new AttributePredicate("k0", TraceQLOp.Eq, TraceQLValue.FromString("yes"));
        for (int k = 1; k < 9; k++) any = new OrPredicate(any, new AttributePredicate($"k{k}", TraceQLOp.Eq, TraceQLValue.FromString("YES")));
        AssertAnswers(page, any, "any of nine keys");
        using var filter = new SpanColumnFilter(new AndPredicate(any, any));
        Assert.Equal(90, Kept(filter, page.Page).Length);
    }

    private static (byte[] Map, int ResourceBytes) One(string key, string value)
    {
        var bytes = new ArrayBufferWriter<byte>();
        var w     = new MessagePackWriter(bytes);
        w.WriteMapHeader(1);
        w.Write(key);
        w.Write(value);
        w.Flush();
        return (bytes.WrittenSpan.ToArray(), 0);
    }

    // ── What it costs ───────────────────────────────────────────────────

    /// <summary>
    /// A text many spans have is matched once, and a pattern is asked after everything cheaper. Never
    /// more matches than a span at a time makes.
    /// </summary>
    [Fact]
    public void A_pattern_is_matched_once_for_each_distinct_text()
    {
        var spans = Enumerable.Range(1, 500).Select(i => Span((ulong)i, One("route", $"/orders/{i % 5}"), name: $"name {i % 3}", duration: i)).ToArray();
        using var page = new OnePage(spans);
        Assert.Equal(5, Matches(new RegexPredicate(RegexTarget.Attribute, "route", "/orders/[12]", negated: false), page));
        Assert.Equal(3, Matches(new RegexPredicate(RegexTarget.Name, null, "name 1", negated: true), page));

        var rare = new AndPredicate(new RegexPredicate(RegexTarget.Name, null, "name 1", negated: false), new DurationPredicate(TraceQLOp.Eq, 7));
        Assert.Equal(1, Matches(rare, page));

        var rng = new Random(21);
        for (int p = 0; p < 30; p++)
        {
            using var random = new OnePage(Spans(rng, rng.Next(1, 120), clean: false));
            for (int f = 0; f < 60; f++)
            {
                var (predicate, said) = Filter(rng, 3);
                var evaluator = new SpanPredicateEvaluator(predicate);
                if (evaluator.Budget is null) continue;
                foreach (var span in random.Spans) evaluator.Evaluate(span);
                long matches = Matches(predicate, random);
                Assert.True(matches <= evaluator.Budget.MatchesForTest, $"{said}: {matches} matches over the columns, {evaluator.Budget.MatchesForTest} span by span");
            }
        }

        static long Matches(SpanPredicate predicate, OnePage page)
        {
            var budget = new TraceQLMatchBudget(TimeSpan.FromMinutes(1), TimeProvider.System);
            using var filter = new SpanColumnFilter(predicate, budget);
            Kept(filter, page.Page);
            return budget.MatchesForTest;
        }
    }

    [Fact]
    public void Patterns_past_their_time_end_the_query()
    {
        using var page   = new OnePage(Enumerable.Range(1, 9).Select(i => Span((ulong)i, name: $"name {i}")).ToArray());
        using var filter = new SpanColumnFilter(new RegexPredicate(RegexTarget.Name, null, "name.*", negated: false), new TraceQLMatchBudget(TimeSpan.Zero, TimeProvider.System));
        Assert.Throws<TraceQLException>(() => Kept(filter, page.Page));
        Assert.Null(TraceQLMatchBudget.Current);
    }

    /// <summary>A filter of thousands of terms takes no more stack than one of a few: on a thread with hardly any, it is compiled and asked.</summary>
    [Fact]
    public void A_long_chain_takes_no_more_stack()
    {
        using var page = new OnePage(Enumerable.Range(1, 70).Select(i => Span((ulong)i, One("a", $"t{i}"))).ToArray());
        SpanPredicate or = TruePredicate.Instance, and = TruePredicate.Instance;
        or = new NotPredicate(or);
        for (int i = 0; i < 20_000; i++)
        {
            or  = new OrPredicate(or, new AttributePredicate("a", TraceQLOp.Eq, TraceQLValue.FromString($"t{i * 7}")));
            and = new AndPredicate(and, new AttributePredicate("a", TraceQLOp.Neq, TraceQLValue.FromString($"t{i * 7}")));
        }
        int[] kept = [], left = [];
        bool may = false;
        var thread = new Thread(() =>
        {
            using var any = new SpanColumnFilter(or);
            using var all = new SpanColumnFilter(and);
            may  = any.May(in page.Entry, page.Index) && all.May(in page.Entry, page.Index);
            kept = Kept(any, page.Page);
            left = Kept(all, page.Page);
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.True(may);
        Assert.Equal([.. Enumerable.Range(0, 70).Where(static r => (r + 1) % 7 == 0)], kept);
        Assert.Equal([.. Enumerable.Range(0, 70).Where(static r => (r + 1) % 7 != 0)], left);
    }

    // ── What the index may be asked ────────────────────────────────────────

    private static bool RulesOut(OnePage page, SpanPredicate predicate)
    {
        using var filter = new SpanColumnFilter(predicate);
        Assert.True(filter.May(in page.Entry));
        Assert.True(filter.AsksIndex);
        return !filter.May(in page.Entry, page.Index);
    }

    private static SpanPredicate Is(string key, string value) => new AttributePredicate(key, TraceQLOp.Eq, TraceQLValue.FromString(value));

    [Fact]
    public void An_index_rules_a_page_out_by_a_value_none_of_its_spans_has()
    {
        var spans = Enumerable.Range(1, 200).Select(i => Span((ulong)i, One("size", $"{100 + i % 50}"), http: (short)(200 + i % 3))).ToArray();
        using var page = new OnePage(spans);
        AttributePredicate Size(TraceQLOp op, double than) => new("size", op, TraceQLValue.FromNumber(than));

        Assert.True(RulesOut(page, Is("nowhere", "x")));
        Assert.True(RulesOut(page, Is("size", "x")));
        Assert.True(RulesOut(page, Size(TraceQLOp.Eq, 99)));
        Assert.True(RulesOut(page, Size(TraceQLOp.Gt, 149)));
        Assert.True(RulesOut(page, Size(TraceQLOp.Gte, 149.5)));
        Assert.True(RulesOut(page, Size(TraceQLOp.Lt, 100)));
        Assert.True(RulesOut(page, new NotPredicate(Size(TraceQLOp.Gte, 100))));
        Assert.True(RulesOut(page, new NotPredicate(new AttributePredicate("size", TraceQLOp.Neq, TraceQLValue.FromString("7")))));
        Assert.True(RulesOut(page, new RegexPredicate(RegexTarget.Attribute, "nowhere", ".*", negated: true)));
        Assert.True(RulesOut(page, new AttributePresencePredicate("nowhere", present: true)));
        Assert.True(RulesOut(page, new NamePredicate(TraceQLOp.Eq, "nobody")));
        Assert.True(RulesOut(page, new ServicePredicate(TraceQLOp.Eq, "nobody")));
        Assert.True(RulesOut(page, new KindPredicate(TraceQLOp.Eq, SpanKind.Producer)));
        Assert.True(RulesOut(page, new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Ok)));
        Assert.True(RulesOut(page, new HttpStatusCodePredicate(TraceQLOp.Eq, 500)));
        Assert.True(RulesOut(page, new HttpStatusCodePredicate(TraceQLOp.Gte, 203)));

        Assert.False(RulesOut(page, Is("size", "0120")));
        Assert.False(RulesOut(page, Size(TraceQLOp.Gte, 149)));
        Assert.False(RulesOut(page, Size(TraceQLOp.Neq, 100)));
        Assert.False(RulesOut(page, new ServicePredicate(TraceQLOp.Eq, "ORDERS")));
        Assert.False(RulesOut(page, new HttpStatusCodePredicate(TraceQLOp.Lt, 201)));
        Assert.False(RulesOut(page, new HttpStatusPresencePredicate(present: true)));

        using var one = new OnePage([.. spans.Select(static s => Span(s.SpanId.RawValue, One("size", "7.0")))]);
        Assert.True(RulesOut(one, Size(TraceQLOp.Neq, 7)));
        Assert.True(RulesOut(one, new HttpStatusPresencePredicate(present: true)));
        Assert.True(RulesOut(one, new HttpStatusCodePredicate(TraceQLOp.Neq, 200)));

        // To have no status is not to have one that is low.
        using var some = new OnePage([.. spans.Select(static s => Span(s.SpanId.RawValue, http: (short)(s.SpanId.RawValue % 2 * 200)))]);
        Assert.False(RulesOut(some, new HttpStatusCodePredicate(TraceQLOp.Eq, 200)));
        Assert.True(RulesOut(some, new HttpStatusCodePredicate(TraceQLOp.Eq, 0)));
        Assert.True(RulesOut(some, new HttpStatusCodePredicate(TraceQLOp.Lt, 200)));
    }

    /// <summary>However many values a page has, its index has each of them.</summary>
    [Fact]
    public void An_index_has_every_value_of_very_many()
    {
        const int Count = 9000;
        using var page = new OnePage([.. Enumerable.Range(1, Count).Select(static i => Span((ulong)i, One("order", $"no-{i}")))]);
        using var room = new PooledBytes();
        ulong order    = SpanTerms.Key("order"u8);
        int   others   = 0;
        for (int i = 1; i <= Count; i++)
        {
            Assert.True(page.Index.MayHold(SpanTerms.Text(order, Encoding.UTF8.GetBytes($"no-{i}"), room)), $"no-{i} is there");
            if (page.Index.MayHold(SpanTerms.Text(order, Encoding.UTF8.GetBytes($"not-{i}"), room))) others++;
        }
        Assert.InRange(others, 0, Count / 50);
    }

    /// <summary>The table alone tells of errors, of roots, and of how long the roots took among the others.</summary>
    [Fact]
    public void The_table_rules_a_page_out_by_its_errors_its_roots_and_its_durations()
    {
        using var page = new OnePage(Span(1, duration: 100), Span(2, duration: 900, parent: 1), Span(3, duration: 50, parent: 1));
        Assert.False(May(new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error)));
        Assert.True(May(new StatusPredicate(TraceQLOp.Neq, SpanStatusCode.Error)));
        Assert.False(May(new DurationPredicate(TraceQLOp.Gt, 900)));
        Assert.True(May(new DurationPredicate(TraceQLOp.Gte, 900)));
        Assert.False(May(new AndPredicate(new RootSpanPredicate(true), new DurationPredicate(TraceQLOp.Gt, 100))));
        Assert.True(May(new AndPredicate(new RootSpanPredicate(false), new DurationPredicate(TraceQLOp.Gt, 100))));
        Assert.True(May(new OrPredicate(new RootSpanPredicate(true), new DurationPredicate(TraceQLOp.Gt, 900))));

        using var failed = new OnePage(Span(1, status: SpanStatusCode.Error, parent: 9));
        using var ok     = new SpanColumnFilter(new StatusPredicate(TraceQLOp.Neq, SpanStatusCode.Error));
        using var roots  = new SpanColumnFilter(new RootSpanPredicate(true));
        Assert.False(ok.May(in failed.Entry));
        Assert.False(roots.May(in failed.Entry));

        bool May(SpanPredicate predicate)
        {
            using var filter = new SpanColumnFilter(predicate);
            return filter.May(in page.Entry);
        }
    }

    /// <summary>
    /// An index made with another table of letters is asked for ASCII texts alone, and one this host
    /// folds otherwise than the table for none that has such a letter: its silence is no answer.
    /// </summary>
    [Fact]
    public void An_index_folded_otherwise_is_asked_only_what_folds_alike()
    {
        OnePage page;
        var table = CaseFold.CopyOfTable();
        for (char c = 'а'; c <= 'я'; c++) table[c] = c;                    // a table from before Cyrillic had cases
        using (CaseFold.UseTableForTest(table))
            page = new OnePage(Span(1, One("place", "СКЛАД"), service: "склад"), Span(2, One("place", "Yard"), service: "yard"));
        using (page)
        {
            page.Index.Open(page.IndexBytes);
            Assert.False(page.Index.SameFold);
            AssertAnswers(page, Is("place", "склад"), "an attribute");
            AssertAnswers(page, new ServicePredicate(TraceQLOp.Eq, "СКЛАД"), "a service");
            Assert.False(RulesOut(page, Is("place", "двор")));
            Assert.True(RulesOut(page, Is("place", "street")));
            Assert.False(RulesOut(page, Is("place", "YARD")));
        }

        using var same = new OnePage(Span(1, One("place", "Yard")));
        Assert.True(RulesOut(same, Is("place", "двор")));
        using (CaseFold.UseHostDriftForTest("в")) Assert.False(RulesOut(same, Is("place", "двор")));
        using (CaseFold.UseHostDriftForTest("s")) Assert.False(RulesOut(same, Is("place", "gate")));
    }

    /// <summary>What another version of the index has for an entry is not known here: it answers nothing.</summary>
    [Fact]
    public void An_index_of_another_version_rules_nothing_out()
    {
        using var table = new PageAssembler(1);
        using var bytes = new PooledBytes();
        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, SpanPageIndex.About, [SpanPageIndex.Version + 1, unchecked((long)CaseFold.Fingerprint)], tryDelta: false);
        table.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.Filter, 8, new byte[8]);
        table.IntChunk(ChunkKind.TableColumn, SpanPageIndex.More, [SpanPageIndex.MoreVersion], tryDelta: false);
        table.Finish(1, 0, 0, bytes);
        using var page  = new OnePage(Span(1, One("a", "x")));
        using var index = new SpanPageIndex();
        index.Open(bytes.Written.ToArray());
        using var filter = new SpanColumnFilter(Is("nowhere", "x"));
        Assert.True(filter.May(in page.Entry, index));
        Assert.False(filter.May(in page.Entry, page.Index));
        Assert.True(index.Disowns(SpanTerms.Unread) && index.Disowns(SpanTerms.Unfiled(5)));
        Assert.False(page.Index.Disowns(SpanTerms.Unread) || page.Index.Disowns(SpanTerms.Unfiled(5)));
        Assert.False(index.KnowsMore);                                                         // whatever that is in the other version
    }

    // ── What an index has of the events ─────────────────────────────────────

    private static SpanPredicate Ql(string filter) => TraceQLParser.Parse($"{{ {filter} }}");

    private static byte[] More(string? status, params SpanMoreSample.Event[] events) => new SpanMoreSample { Status = status, Events = [.. events] }.Bytes();

    [Fact]
    public void An_index_rules_a_page_out_by_what_no_event_of_its_spans_has()
    {
        string trace = new('x', SpanPageIndex.LongestFiled - 1);
        using var page = new OnePage([.. Enumerable.Range(1, 300).Select(i => Span((ulong)i, One("place", "Yard"), more: i % 50 != 0 ? null : More(i == 50 ? null : "No answer " + i,
            new(1, "exception", ("exception.type", "Timeout"), ("attempt", i), ("place", "deep")),
            new(2, "Retry",     ("wait", "0.50"), ("last", true), ("hosts", new object?[] { "a" }), ("exception.stacktrace", trace + (i == 50 ? "y" : "yz"))))))]);

        foreach (string absent in new[]
        {
            "event.nobody = 1", "event.nobody != nil", "event.nobody =~ \".*\"", "event.nobody !~ \"a.*\"", "!(event.nobody = 1)", "event.exception.type = Other", "!(event.exception.type != Other)", "event.exception.type =~ Other",
            "event.attempt = 51", "event.attempt = \"51\"", "event.wait = 0.6", "event.last = false", "event:name = timeout", "event:name = log", "statusMessage = \"No answer 50\"", "statusMessage = exception",
            "event.place = Yard", ".place = deep", "event.hosts = a && event.nobody = 1", "status = unset && event.nobody = 1", "event.nobody = 1 || event:name = log",
            "event.exception.stacktrace = other",                                       // though some are too long to be there: this one is not
            "event.hosts = a",                                                         // a list is no value
        })
        {
            Assert.True(RulesOut(page, Ql(absent)), absent);
            AssertAnswers(page, Ql(absent), absent);
        }

        foreach (string there in new[]
        {
            "event.exception.type = TIMEOUT", "event.exception.type != Timeout", "event.exception.type =~ \"T.*\"", "event.attempt = 100", "event.attempt = \"0100\"", "event.attempt > 1000", "event.wait = 0.5", "event.last = True",
            "event:name = Exception", "event:name = retry", "event:name != nil", "statusMessage = \"no answer 100\"", "statusMessage != nil", "event.place = DEEP",
            "event.hosts = 5",                                                         // and that it is a list, the index does not say
            $"event.exception.stacktrace = \"{trace}y\"",
            $"event.exception.stacktrace = \"{trace}zz\"",                              // a long text has no entry
        })
        {
            Assert.False(RulesOut(page, Ql(there)), there);
            AssertAnswers(page, Ql(there), there);
        }

        // The spans without events are an answer to these, and the index is not asked.
        foreach (string none in new[] { "event.attempt = nil", "event:name = nil", "statusMessage = nil", "!(event:name != nil)" })
        {
            using var filter = new SpanColumnFilter(Ql(none));
            Assert.False(filter.AsksIndex);
            Assert.True(filter.May(in page.Entry, page.Index));
            AssertAnswers(page, Ql(none), none);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void A_text_of_an_event_is_filed_up_to_a_kilobyte(int longer, bool filed)
    {
        string text = new('x', SpanPageIndex.LongestFiled + longer), other = new('y', text.Length);
        using var page = new OnePage(Span(1, One("a", "x"), more: More(text, new SpanMoreSample.Event(1, "exception", ("exception.stacktrace", text)))));
        foreach (string name in new[] { "event.exception.stacktrace", "statusMessage" })
        {
            Assert.Equal(filed, RulesOut(page, Ql($"{name} = {other}")));
            Assert.Equal(filed, RulesOut(page, Ql($"!({name} != {other})")));
            Assert.Equal(filed, RulesOut(page, Ql($"{name} = 5")));
            Assert.Equal(filed, RulesOut(page, Ql($"{name} = \"5\"")));
            Assert.Equal(filed, RulesOut(page, Ql($"{name} = {other[..(SpanPageIndex.LongestFiled / 3 + 1)]}")));
            Assert.True(RulesOut(page, Ql($"{name} = {other[..(SpanPageIndex.LongestFiled / 3)]}")));      // that is too short to be a long one in another case
            foreach (string there in new[] { $"{name} = {text}", $"{name} != other", $"{name} !~ \"y.*\"", $"{name} > other" })
            {
                Assert.False(RulesOut(page, Ql(there)), there);
                AssertAnswers(page, Ql(there), there);
            }
        }
    }

    /// <summary>A long text may read as a small number, and is found by it.</summary>
    [Fact]
    public void A_number_with_a_thousand_zeros_is_found()
    {
        using var page = new OnePage(Span(1, One("a", "x"), more: More(new string('0', SpanPageIndex.LongestFiled) + "5")));
        foreach (string there in new[] { "statusMessage = 5", "statusMessage > 4" })
        {
            Assert.Single(Selected(Ql(there), page.Spans));
            Assert.False(RulesOut(page, Ql(there)), there);
            AssertAnswers(page, Ql(there), there);
        }
    }

    /// <summary>
    /// Whether a question may be about a text that has no entry is told by its letters and not by its bytes: one in letters of two bytes may be
    /// equal, but for the case, to one in letters of three.
    /// </summary>
    [Theory]
    [InlineData(SpanPageIndex.LongestFiled / 3, true)]
    [InlineData(SpanPageIndex.LongestFiled / 3 + 1, false)]
    public void A_question_is_as_long_as_its_letters_may_be_in_another_case(int letters, bool filed)
    {
        string text = new('ⱥ', letters), asked = new('Ⱥ', letters), other = new('Ⱦ', letters);
        Assert.Equal((3 * letters, 2 * letters), (Encoding.UTF8.GetByteCount(text), Encoding.UTF8.GetByteCount(asked)));
        using var page = new OnePage(Span(1, One("a", "x"), more: More(text)));
        Assert.Single(Selected(Ql($"statusMessage = \"{asked}\""), page.Spans));
        Assert.False(RulesOut(page, Ql($"statusMessage = \"{asked}\"")));
        Assert.Equal(filed, RulesOut(page, Ql($"statusMessage = \"{other}\"")));
    }

    /// <summary>A page whose spans have none of it is not read for it, and one whose index was made before it was filed always is.</summary>
    [Fact]
    public void An_index_says_whether_it_has_anything_of_the_events()
    {
        using var without = new OnePage(Span(1, One("a", "x")));
        using var with    = new OnePage(Span(1, One("a", "x"), more: More("no answer", new SpanMoreSample.Event(1, "log", ("a", "x")))));
        Assert.True(without.Index.KnowsMore && with.Index.KnowsMore);
        foreach (string filter in new[] { "event.a = x", "event:name = log", "statusMessage = \"no answer\"", "event.a != nil" })
        {
            Assert.True(RulesOut(without, Ql(filter)), filter);
            Assert.False(RulesOut(with, Ql(filter)), filter);
        }

        foreach (int version in new[] { 0, SpanPageIndex.MoreVersion + 1 })                    // 0: it has not the column
        {
            using var older = new SpanPageIndex();
            older.Open(WithMoreOf(without.IndexBytes, version));
            Assert.False(older.KnowsMore);
            using var events = new SpanColumnFilter(Ql("event.a = x"));
            using var spans  = new SpanColumnFilter(Ql(".a = y"));
            Assert.True(events.May(in without.Entry, older));
            Assert.False(spans.May(in without.Entry, older));                                  // of the attributes it says what it said
            older.Open(with.IndexBytes);
            Assert.True(older.KnowsMore);
            older.Open(WithMoreOf(with.IndexBytes, version));
            Assert.False(older.KnowsMore);
        }
    }

    /// <summary>The same index, which says another thing of whether the events are filed, or nothing for 0.</summary>
    internal static byte[] WithMoreOf(byte[] index, int version)
    {
        using var table = new SpanTable();
        using var ints  = new Pooled<long>();
        using var fixeds = new PooledBytes();
        using var write = new PageAssembler(1);
        using var bytes = new PooledBytes();
        table.Open(index);
        write.Begin();
        write.IntChunk(ChunkKind.TableColumn, SpanPageIndex.About, table.Ints(SpanPageIndex.About, 2, ints), tryDelta: false);
        int length = table.Count(SpanPageIndex.Filter);
        table.Fixed(SpanPageIndex.Filter, length, 1, fixeds);
        write.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.Filter, length, fixeds.Written);
        foreach (int column in new[] { SpanPageIndex.RangeKeys, SpanPageIndex.RangeBounds, SpanPageIndex.Marks })
        {
            length = table.Count(column);
            if (length == 0) continue;
            table.Fixed(column, length, sizeof(ulong), fixeds);
            write.OpaqueChunk(ChunkKind.TableColumn, column, length, fixeds.Written);
        }
        if (version > 0) write.IntChunk(ChunkKind.TableColumn, SpanPageIndex.More, [version], tryDelta: false);
        write.Finish(1, 0, 0, bytes);
        return bytes.Written.ToArray();
    }

    /// <summary>What many spans have alike is asked once, and of a page that has nothing of it nothing is unpacked.</summary>
    [Fact]
    public void Events_that_spans_have_alike_are_asked_once()
    {
        using var page = new OnePage([.. Enumerable.Range(1, 500).Select(i => Span((ulong)i, duration: i, more: i % 2 == 0 ? null : More(null, new SpanMoreSample.Event(1, "exception", ("exception.type", "Error" + i % 5)))))]);
        Assert.Equal(5, Matches("event.exception.type =~ \"Error[12]\""));
        Assert.Equal(5, Matches("event:name =~ \"ex.*\""));                                  // one a distinct piece of it, whatever is the same in two
        Assert.Equal(1, Matches("duration = 7ns && event.exception.type =~ \"Error[12]\""));
        Assert.Equal(0, Matches("duration = 8ns && event.exception.type =~ \"Error[12]\""));
        Assert.Equal(0, Matches("event.other =~ \"Error[12]\""));

        long Matches(string filter)
        {
            var predicate = Ql(filter);
            var budget    = new TraceQLMatchBudget(TimeSpan.FromMinutes(1), TimeProvider.System);
            using var columns = new SpanColumnFilter(predicate, budget);
            Assert.Equal(Selected(predicate, page.Spans), Kept(columns, page.Page));
            return budget.MatchesForTest;
        }
    }

    /// <summary>One value of a map that cannot be read hides itself and nothing beside it.</summary>
    [Fact]
    public void A_value_no_filter_reads_does_not_hide_the_others()
    {
        byte[] big = [0xCF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        byte[] pairs = [0xA3, .. "big"u8, .. big, 0xA5, .. "place"u8, 0xA4, .. "Yard"u8];
        using var shared = new OnePage(Span(1, ([0x82, .. pairs], pairs.Length)));
        using var whole  = new OnePage(Span(1, ([0xDE, 0, 2, .. pairs], 0)));
        foreach (var page in new[] { shared, whole })
        {
            Assert.Equal((false, false), AssertAnswers(page, Is("place", "yard"), "the value beside it"));
            AssertAnswers(page, new AttributePresencePredicate("big", present: true), "it");
            AssertAnswers(page, new AttributePresencePredicate("big", present: false), "its absence");
        }
    }

    // ── What TraceQL has no use for ───────────────────────────────────────

    /// <summary>
    /// The query language finds in a map what TraceQL does not: a list's elements, what is nested, an integer past a
    /// <c>long</c>. Whatever it finds there, the index has it or says that it does not.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void What_the_language_finds_an_index_has_or_disowns(int seed)
    {
        var rng = new Random(seed);
        int had = 0, disowned = 0, inRange = 0, besideRange = 0, unread = 0;
        var odd = new HashSet<string>();
        using var room = new PooledBytes();
        for (int i = 0; i < 1500; i++)
        {
            using var page = new OnePage(Spans(rng, rng.Next(1, 12), clean: false));
            bool anyUnread = page.Index.Disowns(SpanTerms.Unread);
            if (anyUnread) unread++;
            odd.Clear();
            foreach (var span in page.Spans)
            {
                var pairs = new SpanAttributeBlob.Pairs(span.AttributesBytes);
                while (pairs.TryNext(out var name, out var there))
                    if (there.Kind is not (SpanAttrKind.Null or SpanAttrKind.Integer or SpanAttrKind.Float or SpanAttrKind.Boolean or SpanAttrKind.Utf8String))
                        odd.Add(Encoding.UTF8.GetString(name));
                Assert.True(anyUnread || new SpanAttributeBlob.Pairs(span.AttributesBytes).AreRead, "a map that does not read, and the page does not say so");
                if (anyUnread || LogEventSerializer.DeserializePropertiesMap(span.AttributesBytes.Span) is not { } map) continue;
                foreach (var (key, value) in map)
                {
                    // Neither a name nobody can spell nor one that decoding has changed is asked for, and an empty map has nothing to find.
                    if (value is null or Dictionary<string, object?> { Count: 0 } || key.Length == 0 || key.Contains('\uFFFD')) continue;
                    ulong bucket = SpanTerms.Key(Encoding.UTF8.GetBytes(key));
                    Assert.True(page.Index.MayHold(bucket), $"{key} is there");

                    double number = value switch { long l => l, double d => d, _ => double.NaN };
                    ulong? entry  = value switch
                    {
                        long or double => SpanTerms.Number(bucket, number),
                        bool flag      => SpanTerms.Text(bucket, flag ? "true"u8 : "false"u8, room),
                        string text    => SpanTerms.TryNumber(Encoding.UTF8.GetBytes(text), out double read) ? SpanTerms.Number(bucket, read)
                                                                                                             : SpanTerms.Text(bucket, Encoding.UTF8.GetBytes(text), room),
                        _              => null,
                    };
                    if (entry is { } filed && page.Index.MayHold(filed)) had++;
                    else
                    {
                        Assert.True(page.Index.Disowns(SpanTerms.Unfiled(bucket)), $"{key} = {value} ({value.GetType().Name}) has no entry, and nothing says so");
                        Assert.Null(entry);
                        disowned++;
                    }

                    if (!page.Index.TryRange(bucket, out double min, out double max)) continue;
                    if (value is string)
                    {
                        Assert.True(page.Index.Disowns(SpanTerms.TextsBesideRange(bucket)), $"{key} = '{value}' lies beside the numbers from {min} to {max}, and nothing says so");
                        besideRange++;
                    }
                    else if (!double.IsNaN(number))
                    {
                        Assert.InRange(number, min, max);
                        inRange++;
                    }
                }
            }
            foreach (string key in Keys) Assert.True(anyUnread || odd.Contains(key) || !page.Index.Disowns(SpanTerms.Unfiled(SpanTerms.Key(Encoding.UTF8.GetBytes(key)))), $"{key} has a mark for nothing");
        }
        log.WriteLine($"had {had}, disowned {disowned}, in a range {inRange}, texts beside one {besideRange}, pages with a map that does not read {unread}");
        Assert.True(had > 5000 && disowned > 1000 && inRange > 400 && besideRange > 400 && unread is > 100 and < 1000);
    }

    /// <summary>
    /// What a filter of the query language cannot do without is asked of the index alone, and a page where a span has it is never
    /// ruled out, wherever the page keeps it: in a column, with the resource, in a map it could not pull apart.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_page_with_what_is_sought_is_let_through(int seed)
    {
        var rng = new Random(seed);
        int found = 0, without = 0, ruledOut = 0, nestedOut = 0;
        for (int i = 0; i < 1200; i++)
        {
            using var page = new OnePage(Spans(rng, rng.Next(1, 10), clean: rng.Next(3) == 0));
            var maps = page.Spans.Select(static s => LogEventSerializer.DeserializePropertiesMap(s.AttributesBytes.Span)).Where(static m => m is not null).ToArray();
            for (int q = 0; q < 12; q++)
            {
                var sought = Sought(rng);
                bool isThere = maps.Any(map => Has(sought, map!)), isOut = RulesOut(page, sought);
                Assert.False(isThere && isOut, $"{sought.Key} in {sought.Within} = {sought.Value}, {sought.Least}..{sought.Greatest} is there");
                Assert.Equal(Enumerable.Range(0, page.Spans.Length), Selected(sought, page.Spans));     // of a span it says nothing
                if (isThere) found++;
                else without++;
                if (isOut) ruledOut++;
                if (isOut && sought.Key is null) nestedOut++;
            }
        }
        log.WriteLine($"found {found}, not there {without}, of which ruled out {ruledOut}, {nestedOut} of them for what can only be inside another");
        Assert.True(found > 3000 && ruledOut > without / 2 && nestedOut > 200);

        static SoughtAttributePredicate Sought(Random rng)
        {
            string? key = rng.Next(8) == 0 ? null : Keys[rng.Next(Keys.Length)];
            return new SoughtAttributePredicate
            {
                Key    = key,
                Within = key is null || rng.Next(5) == 0 ? Keys[rng.Next(Keys.Length)] : null,
                Value  = key is null || rng.Next(2) == 0 ? null : rng.Next(3) == 0 ? rng.Next(-3, 9).ToString(CultureInfo.InvariantCulture) : Texts[rng.Next(Texts.Length)],
                Least    = rng.Next(3) == 0 ? rng.Next(-4, 9) : double.NegativeInfinity,
                Greatest = rng.Next(3) == 0 ? rng.Next(-4, 9) : double.PositiveInfinity,
            };
        }

        static bool Has(SoughtAttributePredicate sought, Dictionary<string, object?> map)
        {
            if (sought.Within is not null && map.GetValueOrDefault(sought.Within) is Dictionary<string, object?> { Count: > 0 } or object?[]) return true;
            if (sought.Key is null || map.GetValueOrDefault(sought.Key) is not { } value) return false;
            return value switch
            {
                Dictionary<string, object?> { Count: 0 } => sought.Value is null && IsAnyNumber(sought),
                string text                              => sought.Value is null || text.Equals(sought.Value, StringComparison.OrdinalIgnoreCase),
                bool flag                                => sought.Value is { } word ? (flag ? "true" : "false").Equals(word, StringComparison.OrdinalIgnoreCase) : IsAnyNumber(sought),
                long number                              => HasNumber(sought, number),
                double number                            => HasNumber(sought, number),
                _                                        => true,
            };
        }

        // A value asked for is asked for alone, whatever the bounds beside it. A NaN is within none, and a bool neither.
        static bool HasNumber(SoughtAttributePredicate sought, double number) =>
            sought.Value is { } value ? double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out double wanted) && wanted.Equals(number)
                                      : IsAnyNumber(sought) || (number >= sought.Least && number <= sought.Greatest);

        static bool IsAnyNumber(SoughtAttributePredicate sought) => sought is { Least: double.NegativeInfinity, Greatest: double.PositiveInfinity };
    }

    /// <summary>Each thing that is known of what is sought rules a page out by itself: its key, its value, its bounds.</summary>
    [Fact]
    public void A_page_is_ruled_out_by_the_key_by_the_value_and_by_the_bounds_of_what_is_sought()
    {
        using var page = new OnePage([.. Enumerable.Range(0, 200).Select(static i => Span((ulong)i + 1, Size(100 + i % 50)))]);
        foreach (var (sought, isOut) in new (SoughtAttributePredicate, bool)[]
        {
            (new() { Key = "size" }, false),
            (new() { Key = "weight" }, true),
            (new() { Key = "size", Value = "120" }, false),
            (new() { Key = "size", Value = "99" }, true),
            (new() { Key = "size", Least = 149 }, false),
            (new() { Key = "size", Least = 150 }, true),
            (new() { Key = "size", Greatest = 100 }, false),
            (new() { Key = "size", Greatest = 99 }, true),
            (new() { Key = "size", Least = 60, Greatest = 70 }, true),
            (new() { Within = "size" }, true),                      // a number has nothing inside it
            (new() { Key = "weight", Within = "size" }, true),
            (new() { Key = "size", Within = "weight" }, false),
        })
        {
            Assert.True(isOut == RulesOut(page, sought), $"{sought.Key} in {sought.Within} = {sought.Value}, {sought.Least}..{sought.Greatest}");

            // Of a span it says nothing but "yes", so its opposite is true of none.
            Assert.Empty(Selected(new NotPredicate(sought), page.Spans));
            AssertAnswers(page, new NotPredicate(sought), $"not {sought.Key}");
        }

        static (byte[], int) Size(long size)
        {
            var bytes = new ArrayBufferWriter<byte>();
            var w     = new MessagePackWriter(bytes);
            w.WriteMapHeader(1);
            w.Write("size");
            w.Write(size);
            w.Flush();
            return (bytes.WrittenSpan.ToArray(), 0);
        }
    }

    /// <summary>One builder makes the indexes of a whole file, a page after another, and each is of its page alone.</summary>
    [Fact]
    public void An_index_has_nothing_of_the_page_before()
    {
        var rng = new Random(5);
        using var indexes = new SpanPageIndexBuilder();
        using var reader  = new SpanPageIndex();
        for (int i = 0; i < 300; i++)
        {
            var spans = Spans(rng, rng.Next(1, 40), clean: rng.Next(2) == 0);
            using var alone = new OnePage(spans);
            using var after = new OnePage(indexes, spans);
            Assert.Equal(alone.IndexBytes, after.IndexBytes);

            // Nor has what reads them.
            reader.Open(after.IndexBytes);
            Assert.Equal(alone.Index.Disowns(SpanTerms.Unread), reader.Disowns(SpanTerms.Unread));
            foreach (string key in Keys)
            {
                ulong bucket = SpanTerms.Key(Encoding.UTF8.GetBytes(key));
                Assert.Equal(alone.Index.Disowns(SpanTerms.Unfiled(bucket)), reader.Disowns(SpanTerms.Unfiled(bucket)));
                Assert.Equal((alone.Index.TryRange(bucket, out double min, out double max), min, max), (reader.TryRange(bucket, out double least, out double most), least, most));
            }
        }
    }

    /// <summary>A mark is there for the value it is about, wherever a page keeps that value, and for no other.</summary>
    [Fact]
    public void An_index_disowns_no_more_than_it_must()
    {
        ulong size = SpanTerms.Key("size"u8), list = SpanTerms.Key("list"u8);
        static byte[] Pair(string key, params byte[] value) => [(byte)(0xA0 + key.Length), .. Encoding.UTF8.GetBytes(key), .. value];
        byte[] five = Pair("size", 5), text = Pair("size", 0xA3, (byte)'b', (byte)'i', (byte)'g'), nil = Pair("size", 0xC0);

        using var plain = new OnePage(Span(1, ([0x81, .. five], 0)), Span(2, ([0x81, .. nil], 0)), Span(3, ([0x81, .. five], five.Length)));
        Assert.False(plain.Index.Disowns(SpanTerms.Unread));
        Assert.False(plain.Index.Disowns(SpanTerms.Unfiled(size)));

        byte[][] odd = [[0x91, 5], [0x81, 0xA1, (byte)'x', 5], [0xC4, 1, 5], [0xCF, 0xFF, 0, 0, 0, 0, 0, 0, 0], [0xD4, 1, 5]];
        foreach (byte[] value in odd)
        {
            byte[] pair = Pair("list", value);
            OnePage[] pages =
            [
                new(Span(1, ([0x82, .. five, .. pair], 0))),                                // a column of the page
                new(Span(1, ([0x82, .. pair, .. five], pair.Length))),                      // the resource's
                new(Span(1, ([0xDE, 0, 2, .. five, .. pair], 0))),                          // a map kept whole
            ];
            foreach (var page in pages)
            {
                Assert.True(page.Index.Disowns(SpanTerms.Unfiled(list)));
                Assert.False(page.Index.Disowns(SpanTerms.Unfiled(size)));
                Assert.False(page.Index.Disowns(SpanTerms.Unread));
                page.Dispose();
            }
        }

        using var numbers = new OnePage(Span(1, ([0x81, .. five], 0)), Span(2, ([0x81, .. five], 0)));
        using var mixed   = new OnePage(Span(1, ([0x81, .. five], 0)), Span(2, ([0x81, .. text], 0)));
        using var shared  = new OnePage(Span(1, ([0x81, .. five], 0)), Span(2, ([0x81, .. text], text.Length)));
        foreach (var page in new[] { numbers, mixed, shared })
        {
            Assert.True(page.Index.TryRange(size, out double min, out double max));
            Assert.Equal((5, 5), (min, max));
            Assert.Equal(page != numbers, page.Index.Disowns(SpanTerms.TextsBesideRange(size)));
            Assert.False(page.Index.Disowns(SpanTerms.Unfiled(size)));
        }

        // The texts are said of the key that has them, and not of the one that comes after it.
        foreach (string first in new[] { "a", "z" })
        {
            byte[] big = Pair(first, 0xA3, (byte)'b', (byte)'i', (byte)'g'), few = Pair(first, 5);
            using var two = new OnePage(Span(1, ([0x82, .. big, .. five], 0)), Span(2, ([0x82, .. few, .. five], 0)));
            Assert.True(two.Index.TryRange(size, out _, out _) && two.Index.TryRange(SpanTerms.Key(Encoding.UTF8.GetBytes(first)), out _, out _));
            Assert.True(two.Index.Disowns(SpanTerms.TextsBesideRange(SpanTerms.Key(Encoding.UTF8.GetBytes(first)))));
            Assert.False(two.Index.Disowns(SpanTerms.TextsBesideRange(size)));
        }

        // A key that is a number stops whoever walks the map, and what comes after it is not known.
        using var torn = new OnePage(Span(1, ([0x82, .. five, 7, 5], 0)));
        Assert.True(torn.Index.Disowns(SpanTerms.Unread));
        Assert.True(torn.Index.Disowns(SpanTerms.Unfiled(size)));
    }

    /// <summary>The marks of a page are a short list: with one more there is no telling the keys apart any longer.</summary>
    [Theory]
    [InlineData(SpanPageIndex.MostMarks,     false)]
    [InlineData(SpanPageIndex.MostMarks + 1, true)]
    public void Of_too_many_marks_one_is_left(int lists, bool isAll)
    {
        var map = new List<byte> { 0xDE, (byte)(lists + 1 >> 8), (byte)(lists + 1), 0xA5 };
        map.AddRange("plain"u8);
        map.Add(5);
        for (int i = 0; i < lists; i++)
        {
            map.Add(0xA4);
            map.AddRange(Encoding.UTF8.GetBytes($"k{i:D3}"));
            map.AddRange([0x91, 5]);
        }
        using var page = new OnePage(Span(1, ([.. map], 0)));
        for (int i = 0; i < lists; i++) Assert.True(page.Index.Disowns(SpanTerms.Unfiled(SpanTerms.Key(Encoding.UTF8.GetBytes($"k{i:D3}")))));
        Assert.Equal(isAll, page.Index.Disowns(SpanTerms.Unfiled(SpanTerms.Key("plain"u8))));
        Assert.Equal(isAll, page.Index.Disowns(SpanTerms.Unread));
        Assert.True(page.Index.MayHold(SpanTerms.Key("plain"u8)));
        Assert.False(page.Index.MayHold(SpanTerms.Key("other"u8)));
    }

    // ── Sets of numbers and of rows ────────────────────────────────────────

    [Fact]
    public void An_interval_has_what_its_comparison_is_true_of()
    {
        long[] values = [long.MinValue, long.MinValue + 1, -2, -1, 0, 1, 2, long.MaxValue - 1, long.MaxValue];
        foreach (long than in values)
            foreach (var op in new[] { TraceQLOp.Eq, TraceQLOp.Neq, TraceQLOp.Lt, TraceQLOp.Lte, TraceQLOp.Gt, TraceQLOp.Gte, (TraceQLOp)17 })
            {
                var predicate = new DurationPredicate(op, than);
                bool[] expected = [.. values.Select(v => predicate.Evaluate(new SpanRecord { DurationNanos = v }) == true)];
                foreach (bool others in new[] { false, true })
                {
                    var interval = others ? Interval.Of(op, than).Others : Interval.Of(op, than);
                    ulong[] set  = All(values.Length);
                    RowBits.Keep<long>(values, interval, set);
                    for (int i = 0; i < values.Length; i++)
                    {
                        Assert.Equal(expected[i] != others, (set[0] >> i & 1) != 0);
                        for (int j = i; j < values.Length; j++)
                        {
                            var range = new TimeRange { From = values[i], To = values[j] };
                            bool any  = Enumerable.Range(i, j - i + 1).Any(v => expected[v] != others);
                            if (any) Assert.True(interval.Meets(range), $"{op} {than}, others {others}: {values[i]}..{values[j]}");
                        }
                    }
                }
            }
        Assert.False(Interval.Everything.Meets(new TimeRange()));
        Assert.False(Interval.Of(TraceQLOp.Gt, 5).Meets(new TimeRange { From = 1, To = 5 }));
        Assert.False(Interval.Of(TraceQLOp.Neq, 5).Meets(new TimeRange { From = 5, To = 5 }));
        Assert.True(Interval.Of(TraceQLOp.Neq, 5).Meets(new TimeRange { From = 5, To = 6 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(200)]
    public void A_set_of_rows_has_the_rows_kept(int rows)
    {
        int[]   values = [.. Enumerable.Range(0, rows).Select(static r => r * 7 % 10)];
        ulong[] set    = All(rows);
        Assert.Equal(rows, RowBits.Count(set));
        Assert.False(RowBits.IsEmpty(set));
        RowBits.Keep<int>(values, new Interval(3, 5), set);
        Assert.Equal(values.Count(static v => v is >= 3 and <= 5), RowBits.Count(set));
        RowBits.Keep<int>(values, new Interval(3, 5, Outside: true), set);
        Assert.True(RowBits.IsEmpty(set));
    }
}
