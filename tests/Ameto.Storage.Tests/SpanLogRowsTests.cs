using Ameto.Columnar;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Storage.Tests;

/// <summary>
/// The rows of a frame of the span log: a span comes back as it was given, whatever its bytes are, and what a row has in common
/// with the one before is written once.
/// </summary>
public sealed class SpanLogRowsTests
{
    private static byte[] RowsOf(SpanIngestItem[] spans, int from = 0, int? count = null)
    {
        var batch = new ItemSpanBatch(spans);
        using var scratch = new PooledBytes();
        using var rows    = new PooledBytes();
        SpanLogRows.Write(ref batch, from, count ?? spans.Length - from, scratch, rows);
        batch.Dispose();
        return rows.Written.ToArray();
    }

    private static List<SpanIngestItem> Read(byte[] rows, int count)
    {
        var spans = new List<SpanIngestItem>();
        using var before = new PooledBytes(16);
        using var now    = new PooledBytes(16);
        SpanLogRows.Read(rows, count, before, now, (in span, name, service, attributes, more) => spans.Add(SpanLogFiles.ItemOf(in span, name, service, attributes, more)));
        return spans;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Any_spans_come_back_as_they_were_given(int seed)
    {
        var rng = new Random(seed);
        for (int round = 0; round < 300; round++)
        {
            var spans = SpanLogFiles.Random(rng, rng.Next(1, 40));
            int from  = rng.Next(spans.Length), count = rng.Next(1, spans.Length - from + 1);
            var found = Read(RowsOf(spans, from, count), count);
            SpanLogFiles.AssertSame(spans[from..(from + count)], found, $"seed {seed}, round {round}");
            Assert.Equal(spans[from..(from + count)].Select(static s => s.ResourceBytes), found.Select(static s => s.ResourceBytes));
        }
    }

    [Fact]
    public void What_a_request_says_of_its_resource_is_there_once()
    {
        byte[] resource = [.. Enumerable.Range(0, 300).Select(static i => (byte)(i * 7))];
        var spans = Enumerable.Range(0, 20).Select(i => new SpanIngestItem
        {
            TraceId = new TraceId(1, 2), SpanId = new SpanId((ulong)i + 1), ParentSpanId = new SpanId(1),
            StartTimeUnixNano = 1_790_000_000_000_000_000L + i, DurationNanos = 5, Name = "op", ServiceName = "a service with a name",
            // Another number of pairs, so another head, and sometimes one of the two that are longer.
            AttributesBytes = (i % 4) switch
            {
                2 => [0xDE, 0, (byte)(i + 1), .. resource, (byte)i],
                3 => [0xDF, 0, 0, 0, (byte)(i + 1), .. resource, (byte)i],
                _ => [(byte)(0x80 | (i & 7)), .. resource, (byte)i],
            },
        }).ToArray();

        int one = RowsOf(spans[..1]).Length, all = RowsOf(spans).Length;
        Assert.True(one > 300);
        Assert.True(all - one < 19 * 32, $"nineteen more spans take {all - one} bytes");
        SpanLogFiles.AssertSame(spans, Read(RowsOf(spans), 20));
    }

    /// <summary>How long the resource is stands in the first row of a request, and nowhere when nobody has said it. One longer than there is room to say is not said.</summary>
    [Fact]
    public void How_long_the_resource_is_is_said_once()
    {
        SpanIngestItem[] Of(params int[] resources) =>
            [.. resources.Select(static (r, i) => new SpanIngestItem { TraceId = new TraceId(1, 2), SpanId = new SpanId((ulong)i + 1), Name = "op", ServiceName = "s", ResourceBytes = r })];

        int none = RowsOf(Of(0, 0, 0)).Length;
        Assert.Equal(none + 1, RowsOf(Of(90, 90, 90)).Length);
        Assert.Equal(none + 1, RowsOf(Of(0, 90, 90)).Length);
        Assert.Equal(none + 2, RowsOf(Of(90, 90, 0)).Length);
        Assert.Equal([ushort.MaxValue, 0, 0, 7], Read(RowsOf(Of(ushort.MaxValue, ushort.MaxValue + 1, -1, 7)), 4).Select(static s => s.ResourceBytes));
    }

    /// <summary>
    /// The checksum of a frame is asked before its rows are read, so nothing here is met by a log that was only cut off or damaged. Should
    /// it be met all the same, it is refused as what it is, and nothing is read that is not there.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Rows_that_are_not_ones_are_refused(int seed)
    {
        var rng = new Random(seed);
        int refused = 0;
        for (int round = 0; round < 2_000; round++)
        {
            var spans   = SpanLogFiles.Random(rng, rng.Next(1, 8));
            byte[] rows = RowsOf(spans);
            int count   = spans.Length;
            switch (rng.Next(5))
            {
                case 0: rows[rng.Next(rows.Length)] ^= (byte)rng.Next(1, 256); break;
                case 1: rows = rows[..rng.Next(rows.Length)]; break;
                case 2: rows = [.. rows, (byte)rng.Next(256)]; break;
                case 3: count += rng.Next(1, 3); break;
                default: rng.NextBytes(rows.AsSpan(rng.Next(rows.Length))); break;
            }
            var thrown = Record.Exception(() => Read(rows, count));
            if (thrown is null) continue;
            Assert.True(thrown is InvalidDataException, $"seed {seed}, round {round}: {thrown}");
            refused++;
        }
        Assert.InRange(refused, 1_000, 2_000);
    }

    [Fact]
    public void A_frame_that_is_cut_or_has_more_than_its_rows_is_refused()
    {
        byte[] rows = RowsOf(SpanLogFiles.Random(new Random(5), 3));
        for (int length = 0; length < rows.Length; length++)
            Assert.Throws<InvalidDataException>(() => Read(rows[..length], 3));
        Assert.Throws<InvalidDataException>(() => Read([.. rows, 0], 3));
        Assert.Throws<InvalidDataException>(() => Read(rows, 2));
        Assert.Equal(3, Read(rows, 3).Count);
    }

    /// <summary>The first row has none before it, so one that says it has is damaged: what it would be read with is not of this frame.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void The_first_row_has_nothing_in_common_with_one_before(byte bit)
    {
        byte[] rows = RowsOf([new SpanIngestItem { TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "a", ServiceName = "b" }]);
        Assert.Equal(0, rows[0]);
        rows[0] = bit;
        Assert.Contains("one before it", Assert.Throws<InvalidDataException>(() => Read(rows, 1)).Message);
    }

    /// <summary>
    /// What a span has besides its attributes lies at the end of its row, and a row of a span that has nothing says nothing of it: such a row is one of
    /// version 4, to the byte.
    /// </summary>
    [Fact]
    public void What_a_span_has_besides_its_attributes_is_at_the_end_of_its_row()
    {
        static SpanIngestItem Of(ulong id, byte[] more) => new()
        {
            TraceId = new TraceId(1, 2), SpanId = new SpanId(id), Name = "a", ServiceName = "b", AttributesBytes = [0x81, 1, 2], ResourceBytes = 90, MoreBytes = more,
        };
        byte[] more = [.. Enumerable.Range(0, 200).Select(static i => (byte)i)];
        byte[] none = RowsOf([Of(3, []), Of(4, [])]), some = RowsOf([Of(3, more), Of(4, [])]), last = RowsOf([Of(3, []), Of(4, [7])]);

        int first = RowsOf([Of(3, [])]).Length;
        Assert.Equal(64, none[0]);
        Assert.Equal([64 | 128, .. none.AsSpan(1, first - 1), 200, 1, .. more, .. none.AsSpan(first)], some);
        Assert.Equal([.. none.AsSpan(0, first), (byte)(none[first] | 128), .. none.AsSpan(first + 1), 1, 7], last);
        SpanLogFiles.AssertSame([Of(3, more), Of(4, [])], Read(some, 2));
        SpanLogFiles.AssertSame([Of(3, []), Of(4, [7])], Read(last, 2));
    }

    /// <summary>
    /// The one row of a span that has nothing to say, but for what is given here. Written by hand, for <see cref="SpanLogRows.Write"/> makes none of these.
    /// </summary>
    /// <param name="what">1: the trace is the one before's. 16: so is the service. 32: there is an HTTP status. 64: there is the length of a resource.</param>
    private static byte[] Row(byte what = 0, byte[]? start = null, byte[]? status = null, byte[]? name = null, byte[]? attributes = null, byte[]? resource = null) =>
    [
        what, .. new byte[(what & 1) != 0 ? 0 : 16], .. new byte[8], .. start ?? [0], 0, 0, 0,
        .. status ?? [], .. name ?? [0], .. new byte[(what & 16) != 0 ? 0 : 1], .. attributes ?? [0], .. resource ?? [],
    ];

    /// <summary>Each of these rows is one, but for a number that cannot be. Taken as it comes, some would be read as another number, and the row after them as a sound one.</summary>
    [Theory]
    [InlineData("a start of eleven bytes")]
    [InlineData("an HTTP status past two bytes")]
    [InlineData("a name longer than an array")]
    [InlineData("a resource past two bytes")]
    public void A_number_that_cannot_be_one_is_refused(string which)
    {
        byte[] most = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 1];
        var (sound, wrong) = which switch
        {
            "a start of eleven bytes"       => (Row(start: most),                              Row(start: [.. most.AsSpan(0, 9), 0x81, 0])),
            "an HTTP status past two bytes" => (Row(32, status: [0xFE, 0xFF, 3]),              Row(32, status: [0x80, 0x80, 4])),                        // 32,767 and one more
            "a name longer than an array"   => (Row(name: [1, (byte)'x']),                     Row(name: [0x81, 0x80, 0x80, 0x80, 0x10, (byte)'x'])),    // 1 and 2^32 more
            _                               => (Row(64, resource: [0xFF, 0xFF, 3]),            Row(64, resource: [0x80, 0x80, 4])),                      // 65,535 and one more
        };
        Assert.Single(Read(sound, 1));
        Assert.Throws<InvalidDataException>(() => Read(wrong, 1));
    }

    /// <summary>What a row has in common with the one before is bytes of its own and of that one's: no more than either has, the head of the map not counted.</summary>
    [Fact]
    public void A_row_has_no_more_in_common_than_there_is()
    {
        byte[] first = Row(attributes: [5, 0 << 2 | 1, 0x81, 11, 12, 13, 14]);
        byte[] Then(byte length, byte common, params byte[] own) => [.. first, .. Row(1 | 16, attributes: [length, (byte)(common << 2 | 1), 0x82, .. own])];

        Assert.Equal([0x82, 11, 12, 13, 14, 99], Read(Then(6, 4, 99), 2)[1].AttributesBytes);
        Assert.Throws<InvalidDataException>(() => Read(Then(6, 5), 2));      // the one before has four
        Assert.Throws<InvalidDataException>(() => Read(Then(4, 4), 2));      // it has three itself
        Assert.Throws<InvalidDataException>(() => Read(Row(attributes: [6, 5 << 2 | 1, 0x82]), 1));
        Assert.Throws<InvalidDataException>(() => Read(Row(attributes: [2, 3, 0xDF, 0, 0, 0, 1]), 1)); // nor a head that is longer than all of it
    }

    [Fact]
    public void A_row_says_what_it_has_in_common_and_not_more()
    {
        SpanIngestItem Of(TraceId trace, ulong id, ulong parent, string service, byte[] attributes) => new()
        {
            TraceId = trace, SpanId = new SpanId(id), ParentSpanId = parent == 0 ? default : new SpanId(parent), Name = "n", ServiceName = service, AttributesBytes = attributes,
        };
        byte[] rows = RowsOf([
            Of(new TraceId(1, 1), 10, 0,  "s", [0x81, 1, 2]),
            Of(new TraceId(1, 1), 11, 10, "s", [0x81, 1, 2]),    // the one before is its parent
            Of(new TraceId(1, 1), 12, 10, "s", [0x82, 1, 2, 3]), // the parent of the one before is its own
        ]);
        // what, trace 16, id 8, start 1, duration 1, kind 1, status 1, name 2, service 2, length 1, common and head 1, head 1, own 2
        const int First = 1 + 16 + 8 + 1 + 1 + 1 + 1 + 2 + 2 + 1 + 1 + 1 + 2;
        const int Second = 1 + 8 + 1 + 1 + 1 + 1 + 2 + 1 + 1 + 1, Third = Second + 1;
        Assert.Equal(First + Second + Third, rows.Length);
        Assert.Equal(1 | 8 | 16, rows[First]);
        Assert.Equal(1 | 4 | 16, rows[First + Second]);
        Assert.Equal((2 << 2) | 1, rows[First + Second - 2]);
    }
}
