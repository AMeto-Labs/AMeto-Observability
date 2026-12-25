using System.Buffers;
using System.Collections;
using System.Reflection;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Storage.Columnar;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// A page (<see cref="PageFormat"/>) does not know what its rows are. The log store keeps events in
/// it; another store keeps rows of its own, with columns of its own beside the properties that the
/// rows of both have. These tests are that other store: a row of theirs is a visit, which is a
/// moment, a place and a map of properties.
/// </summary>
public sealed class ColumnPageOwnerTests
{
    // Numbers no column of an event has; the second is the last one a reader can name.
    private const ChunkKind Moments = (ChunkKind)20, Places = (ChunkKind)63;

    private sealed record Visit(long Moment, string Place, byte[] Properties);

    private sealed class VisitReader : ColumnPage
    {
        private readonly Pooled<long> _moments = new();
        private readonly Strings      _places  = new();
        private bool _haveMoments;

        public VisitReader() : base(1UL << (int)Moments | 1UL << (int)Places) => OwnTexts = [_places];

        public ReadOnlySpan<long> AllMoments
        {
            get
            {
                if (!_haveMoments) LoadInts(Moments, RowCount, _moments);
                _haveMoments = true;
                return _moments.Span;
            }
        }

        public int PlaceText()
        {
            if (!_places.Loaded) LoadStrings(Places, RowCount, _places);
            return -1;
        }

        protected override void Forget()
        {
            base.Forget();
            _haveMoments = _places.Loaded = false;
        }

        public override void Release()
        {
            base.Release();
            _moments.Dispose();
            _places.Dispose();
        }
    }

    private static byte[] Map(params (string Key, object? Value)[] pairs)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buffer);
        w.WriteMapHeader(pairs.Length);
        foreach (var (key, value) in pairs)
        {
            w.Write(key);
            switch (value)
            {
                case null:     w.WriteNil();  break;
                case int n:    w.Write(n);    break;
                case double d: w.Write(d);    break;
                case bool b:   w.Write(b);    break;
                case float f:  w.Write(f);    break;
                default:       w.Write((string)value); break;
            }
        }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WritePage(PropertyColumnsBuilder properties, params Visit[] visits)
    {
        using var page   = new PageAssembler(ZstdCodec.StoredOnly);
        using var places = new StringColumnBuilder();
        using var output = new PooledBytes();
        foreach (var visit in visits)
        {
            places.Add(Encoding.UTF8.GetBytes(visit.Place));
            properties.Add(visit.Properties);
        }

        page.Begin();
        page.IntChunk(Moments, 0, visits.Select(static v => v.Moment).ToArray(), tryDelta: true);
        places.Encode(page, Places, 0);
        properties.WriteTo(page);
        page.Finish(visits.Length, visits.Min(static v => v.Moment), visits.Max(static v => v.Moment), output);
        properties.Clear();
        return output.Written.ToArray();
    }

    private static void AssertReads(VisitReader reader, byte[] page, params Visit[] visits)
    {
        reader.Open(page);
        Assert.Equal(visits.Length, reader.RowCount);
        Assert.Equal(page.Length, reader.PageLength);
        Assert.Equal(visits.Select(static v => v.Moment), reader.AllMoments.ToArray());

        int places = reader.PlaceText();
        using var row = new PooledBytes();
        for (int i = 0; i < visits.Length; i++)
        {
            Assert.Equal(visits[i].Place, Encoding.UTF8.GetString(reader.Text(places, reader.TextSlotOf(places, i))));
            row.Clear();
            reader.WriteProperties(i, row);
            Assert.Equal(Convert.ToHexString(visits[i].Properties), Convert.ToHexString(row.Written));
        }
    }

    [Fact]
    public void Rows_of_another_store_come_back_with_their_own_columns_and_their_properties()
    {
        Visit[] first =
        [
            new(700, "north gate", Map(("guide", "Ann"), ("adults", 2), ("paid", 12.5))),
            new(720, "south gate", Map(("guide", "Ann"), ("adults", 4), ("paid", 25.0))),
            new(710, "north gate", []),
            new(730, "north gate", Map(("speed", 1.5f), ("adults", 1))),   // a float of four bytes: a value kept as it came
            new(740, "",           [0xC1, 0x07]),                          // no map at all: a row kept whole
        ];
        Visit[] second =
        [
            new(100, "ferry", Map(("paid", true), ("guide", null))),
            new(90,  "ferry", Map(("adults", "none"))),
            new(95,  "ferry", [0xC1, 0x09, 0x0B]),                         // another one, for the column of them must be this page's too
        ];

        using var properties = new PropertyColumnsBuilder();
        using var reader     = new VisitReader();
        byte[] one = WritePage(properties, first), two = WritePage(properties, second);
        Assert.Equal(2, properties.RawRows);
        Assert.Equal(1, properties.RawValues);

        // One builder writes page after page and one reader reads page after page, in any order, and
        // none of them leaves the next anything of its own.
        AssertReads(reader, one, first);
        AssertReads(reader, two, second);
        AssertReads(reader, one, first);
        reader.Release();
        AssertReads(reader, two, second);

        using var alone = new PropertyColumnsBuilder();
        Assert.Equal(Convert.ToHexString(WritePage(alone, second)), Convert.ToHexString(two));
    }

    [Fact]
    public void A_property_and_an_own_column_of_text_are_read_side_by_side()
    {
        using var properties = new PropertyColumnsBuilder();
        using var reader     = new VisitReader();
        reader.Open(WritePage(properties,
            new Visit(1, "east", Map(("guide", "Ben"), ("adults", 3))),
            new Visit(2, "west", Map(("adults", "many"))),
            new Visit(3, "east", Map(("guide", "Cid")))));

        var kinds  = new PageValueKind[3];
        var values = new long[3];
        reader.ReadValues("adults"u8, kinds, values, out int adults);
        Assert.Equal([PageValueKind.Integer, PageValueKind.Text, PageValueKind.Absent], kinds);
        Assert.Equal(3, values[0]);
        Assert.True(adults >= 0);
        Assert.Equal("many", Encoding.UTF8.GetString(reader.Text(adults, (int)values[1])));

        int places = reader.PlaceText();
        Assert.Equal(3, reader.TextSlots(places));   // so few rows are kept one after another, not as a dictionary
        Assert.Equal("eastwesteast", Encoding.UTF8.GetString(reader.TextBytes(places)));
        Assert.Equal("many", Encoding.UTF8.GetString(reader.TextBytes(adults)));
    }

    [Fact]
    public void A_column_of_text_answers_only_for_the_page_it_was_unpacked_from()
    {
        using var properties = new PropertyColumnsBuilder();
        using var reader     = new VisitReader();
        byte[] page = WritePage(properties, new Visit(1, "east", []), new Visit(2, "west", []));

        reader.Open(page);
        Assert.Throws<InvalidDataException>(() => reader.TextSlots(-1));   // not unpacked yet
        Assert.Equal(2, reader.TextSlots(reader.PlaceText()));
        Assert.Throws<InvalidDataException>(() => reader.TextSlots(-2));   // a second one this store does not have
        Assert.Throws<InvalidDataException>(() => reader.TextSlots(0));    // the page has no property at all

        reader.Open(page);
        Assert.Throws<InvalidDataException>(() => reader.TextSlots(-1));   // unpacked, but of the page before
    }

    /// <summary>
    /// The buffers an object holds an array in, by the names of the fields that lead to them: its
    /// own, its base's, and those of the objects of these pages it is made of.
    /// </summary>
    private static List<string> BuffersHeldBy(object owner)
    {
        var held = new List<string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Walk(owner, "");
        return held;

        void Walk(object at, string path)
        {
            if (!seen.Add(at)) return;
            if (at is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i] is { } item && !item.GetType().IsValueType) Walk(item, $"{path}[{i}]");
                return;
            }

            for (var type = at.GetType(); type is not null && type != typeof(object); type = type.BaseType)
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.GetValue(at) is not { } value) continue;
                    string name = $"{path}/{type.Name}.{field.Name}";
                    bool pooled = type == typeof(PooledBytes) || type == typeof(ByteStringSet) ||
                                  type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Pooled<>);
                    if (pooled && value is Array { Length: > 0 }) held.Add(name);
                    else if (value is IList || value.GetType().Namespace is "Ameto.Columnar" or "Ameto.Storage.Columnar" && value.GetType().IsClass) Walk(value, name);
                }
        }
    }

    [Fact]
    public void A_reader_let_go_and_a_builder_done_with_keep_no_buffer()
    {
        byte[] properties = Map(("guide", "Ann"), ("adults", 2), ("paid", 12.5), ("late", true), ("speed", 1.5f), ("note", null));
        var reader = new PageReader();
        var page   = new PageBuilder();
        using var output = new PooledBytes();
        for (int i = 0; i < 40; i++)
            page.Add(new SegmentEventRef((ulong)i, i, LogLevel.Information, 0, (ulong)i % 2, (ulong)i % 2, "Visit {Place}", "gate",
                                         i == 7 ? [0xC1] : properties, i % 5 == 0 ? Map(("t", "E" + i)) : []));
        page.WriteTo(output);

        reader.Open(output.WrittenMemory);
        using var row = new PooledBytes();
        for (int i = 0; i < reader.RowCount; i++)
        {
            Assert.Equal(i, reader.Timestamps[i]);
            Assert.Equal(i, reader.Ids[i]);
            Assert.Equal((int)LogLevel.Information, reader.Levels[i]);
            Assert.False(reader.Template(i).IsEmpty || reader.Service(i).IsEmpty);
            Assert.Equal(i % 2 == 1, reader.TryGetTraceId(i, out _, out _));
            Assert.Equal((ulong)i % 2, reader.SpanId(i));
            Assert.Equal(i % 5 != 0, reader.ExceptionPayload(i).IsEmpty);
            reader.WriteProperties(i, row);
        }
        reader.ReadValues("adults"u8, new PageValueKind[40], new long[40], out _);

        // What this looks at is there to be seen, in the event's own part and in the shared one.
        var held = BuffersHeldBy(reader);
        Assert.Contains(held, static name => name.Contains("PageReader._timestamps", StringComparison.Ordinal));
        Assert.Contains(held, static name => name.Contains("PageReader._exceptions", StringComparison.Ordinal));
        Assert.Contains(held, static name => name.Contains("ColumnPage._columns[", StringComparison.Ordinal));
        Assert.Contains(BuffersHeldBy(page), static name => name.Contains("PropertyColumnsBuilder._columns[", StringComparison.Ordinal));

        reader.Release();
        Assert.Empty(BuffersHeldBy(reader));
        page.Dispose();
        Assert.Empty(BuffersHeldBy(page));

        // Let go of, a reader is as good as a new one.
        reader.Open(output.WrittenMemory);
        Assert.Equal(39, reader.Timestamps[39]);
        reader.Dispose();
        Assert.Empty(BuffersHeldBy(reader));
    }

    [Fact]
    public void A_page_is_opened_only_by_a_reader_that_has_every_column_of_it()
    {
        using var events = new PageReader();
        using var visits = new VisitReader();
        using var page   = new PageAssembler(ZstdCodec.StoredOnly);
        using var output = new PooledBytes();

        static bool Opens(ColumnPage reader, ReadOnlyMemory<byte> page)
        {
            try
            {
                reader.Open(page);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        for (int kind = 0; kind <= byte.MaxValue; kind++)
        {
            output.Clear();
            page.Begin();
            page.OpaqueChunk((ChunkKind)kind, 0, 1, [1]);
            page.Finish(1, 0, 0, output);

            // The properties are kept alike in every page: the schema, the shapes, the rows kept whole, the columns.
            bool ofProperties = kind is >= (int)ChunkKind.Schema and <= (int)ChunkKind.Property;
            Assert.True(Opens(events, output.WrittenMemory) == (ofProperties || kind is >= (int)ChunkKind.Timestamps and <= (int)ChunkKind.Exceptions),
                        $"a reader of events, a chunk of kind {kind}");
            Assert.True(Opens(visits, output.WrittenMemory) == (ofProperties || kind is (int)Moments or (int)Places),
                        $"a reader of visits, a chunk of kind {kind}");
        }
    }
}
