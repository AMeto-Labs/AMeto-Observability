using System.Text;
using MessagePack;
using Microsoft.Extensions.Logging;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;

namespace Ameto.Storage.Tests;

/// <summary>
/// A SPAN THAT STARTS MORE THAN AN HOUR AFTER IT CAME is stored under the time it came, with the start it was sent with
/// in an attribute of its own (<see cref="SpanIngestionEndpoint.SentStart"/>). Of any other nothing changes.
/// </summary>
public sealed class SpanStartAheadTests
{
    private static readonly DateTimeOffset Came = new(2027, 3, 4, 5, 6, 7, 89, TimeSpan.Zero);
    private static readonly long           CameAt = Came.ToUnixTimeMilliseconds() * 1_000_000;

    private const long Hour = SpanIngestionEndpoint.MostAheadNanos;

    private static readonly byte[] Orders = "orders"u8.ToArray(), Billing = "billing"u8.ToArray();

    /// <summary>A clock that moves only when told to, and tells the time of day by itself.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Came;
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => Now.ToUnixTimeMilliseconds();
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Said : ILogger<SpanIngestionEndpoint>
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> words) => Lines.Add($"{level} {words(state, ex)}");
    }

    private sealed class Intake : IDisposable
    {
        public readonly Clock Clock = new();
        public readonly Said  Log   = new();
        private readonly SpanRingBuffer        _ring;
        private readonly SpanIngestionEndpoint _door;

        public Intake(int capacity = 64)
        {
            _ring = new SpanRingBuffer(capacity, maxBytes: 8 * 1024 * 1024);
            _door = new SpanIngestionEndpoint(_ring, Log, Clock);
        }

        public bool Send(long start, byte[]? attributes = null, int resourceBytes = 0, byte[]? more = null, byte[]? service = null) =>
            _door.TryIngestRaw(new TraceId(1, 2), new SpanId(3), new SpanId(4), start, 5, "GET /x"u8, _door.InternService(service ?? Orders), service ?? Orders,
                               SpanKind.Server, SpanStatusCode.Ok, 200, attributes ?? [], resourceBytes, more ?? []);

        public void EndRequest() => _door.EndBatch();

        /// <summary>What has come out on the other side of the ring.</summary>
        public List<(SpanHeader Fields, string Name, string Service, byte[] Attributes, byte[] More)> Take()
        {
            var headers = new SpanHeader[64];
            var apart   = new byte[]?[64];
            int n       = _ring.TryDequeueMany(headers, apart);
            var batch   = _ring.Drained(headers.AsSpan(0, n), apart.AsSpan(0, n), new ServiceIndexCache());
            var spans   = new List<(SpanHeader, string, string, byte[], byte[])>();
            for (int i = 0; i < n; i++)
                spans.Add((batch.Header(i), Encoding.UTF8.GetString(batch.NameUtf8(i)), Encoding.UTF8.GetString(batch.ServiceUtf8(i)), batch.Attributes(i).ToArray(), batch.More(i).ToArray()));
            _ring.Release(headers.AsSpan(0, n));
            return spans;
        }

        public void Dispose() => _ring.Dispose();
    }

    private static byte[] Map(int pairs)
    {
        using var map = new PooledBytes();
        MsgPackCanon.WriteMapHeader(map, pairs);
        for (int i = 0; i < pairs; i++)
        {
            MsgPackCanon.WriteString(map, Encoding.UTF8.GetBytes("k" + i));
            MsgPackCanon.WriteInt(map, i);
        }
        return map.Written.ToArray();
    }

    /// <summary>The pairs of a map in their order, as text.</summary>
    private static List<string> Pairs(byte[] map)
    {
        var reader = new MessagePackReader(map);
        var pairs  = new List<string>();
        for (int n = reader.ReadMapHeader(); n > 0; n--)
            pairs.Add(reader.ReadString() + "=" + (reader.NextMessagePackType == MessagePackType.String ? reader.ReadString() : reader.ReadInt64().ToString()));
        Assert.True(reader.End);
        return pairs;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3 * Hour)]
    [InlineData(Hour)]
    public void A_start_within_an_hour_of_the_clock_is_kept_as_it_was_sent(long ahead)
    {
        using var intake = new Intake();
        byte[] attributes = Map(2);
        Assert.True(intake.Send(CameAt + ahead, attributes));
        intake.EndRequest();

        var span = Assert.Single(intake.Take());
        Assert.Equal(CameAt + ahead, span.Fields.StartTimeUnixNano);
        Assert.Equal(attributes, span.Attributes);
        Assert.Empty(intake.Log.Lines);
    }

    [Theory]
    [InlineData(1, "2027-03-04T06:06:07.089000001Z")]
    [InlineData(123_456_789, "2027-03-04T06:06:07.212456789Z")]
    [InlineData(400 * 24 * Hour, "2028-04-07T06:06:07.089000000Z")]
    public void A_start_further_ahead_becomes_the_time_the_span_came(long further, string sent)
    {
        using var intake = new Intake();
        byte[] more = [0x91, 0xa1, (byte)'t'];
        Assert.True(intake.Send(CameAt + Hour + further, Map(3), resourceBytes: 8, more));
        intake.EndRequest();

        var (fields, name, service, attributes, besides) = Assert.Single(intake.Take());
        Assert.Equal(CameAt, fields.StartTimeUnixNano);
        Assert.Equal(["k0=0", "k1=1", "k2=2", "ameto.start_clamped=" + sent], Pairs(attributes));
        // And the rest of it is what came.
        Assert.Equal((new TraceId(1, 2), new SpanId(3), new SpanId(4), 5L, SpanKind.Server, SpanStatusCode.Ok, (short)200),
                     (fields.TraceId, fields.SpanId, fields.ParentSpanId, fields.DurationNanos, fields.Kind, fields.Status, fields.HttpStatusCode));
        Assert.Equal(("GET /x", "orders", SpanHeader.ResourceLength(8)), (name, service, fields.ResourceByteLength));
        Assert.Equal(more, besides);
    }

    /// <summary>The last start there is, and a head of each of the three lengths a map may have, the next one longer by the pair that comes to it.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(14, 1)]
    [InlineData(15, 3)]
    [InlineData(65_534, 3)]
    [InlineData(65_535, 5)]
    public void The_pairs_before_the_new_one_stay_byte_for_byte(int pairs, int head)
    {
        using var intake = new Intake();
        byte[] before = Map(pairs);
        Assert.True(intake.Send(long.MaxValue, before));
        intake.EndRequest();

        byte[] after = Assert.Single(intake.Take()).Attributes;
        int    old   = pairs <= 15 ? 1 : 3;
        Assert.Equal(before[old..], after[head..(head + before.Length - old)]);
        Assert.Equal(pairs + 1, Pairs(after).Count);
        Assert.Equal("ameto.start_clamped=2262-04-11T23:47:16.854775807Z", Pairs(after)[^1]);
    }

    [Fact]
    public void A_span_without_attributes_has_this_one_alone()
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 2 * Hour));
        intake.EndRequest();
        Assert.Equal(["ameto.start_clamped=2027-03-04T07:06:07.089000000Z"], Pairs(Assert.Single(intake.Take()).Attributes));
    }

    /// <summary>What is no map cannot take a pair more. No parser writes such a thing, and the span is taken all the same.</summary>
    [Fact]
    public void Attributes_that_are_no_map_stay_what_they_are()
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 2 * Hour, [0xc1, 7]));
        intake.EndRequest();
        var span = Assert.Single(intake.Take());
        Assert.Equal(CameAt, span.Fields.StartTimeUnixNano);
        Assert.Equal([0xc1, 7], span.Attributes);
    }

    /// <summary>The spans of a request came together: the clock is asked once, and those before and after one of these are not changed by it.</summary>
    [Fact]
    public void The_spans_of_a_request_have_one_time_and_the_next_request_its_own()
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt - 5, Map(1)));
        Assert.True(intake.Send(CameAt + 2 * Hour, Map(1)));
        intake.Clock.Now += TimeSpan.FromSeconds(30);
        Assert.True(intake.Send(CameAt + 9 * Hour, Map(2)));
        Assert.True(intake.Send(CameAt + 5, Map(1)));
        intake.EndRequest();
        Assert.True(intake.Send(CameAt + 9 * Hour + 1, Map(1)));
        intake.EndRequest();

        var spans = intake.Take();
        Assert.Equal([CameAt - 5, CameAt, CameAt, CameAt + 5, CameAt + 30_000_000_000], spans.Select(s => s.Fields.StartTimeUnixNano));
        Assert.Equal([1, 2, 3, 1, 2], spans.Select(s => Pairs(s.Attributes).Count));
    }

    /// <summary>
    /// The first of a sender's spans is put at the time its request came, and the others lie to it as they were sent, before it and after it: a trace whose spans all
    /// began at once would show nothing of what waited for what. That holds within an hour of the request, and a sender with another clock begins anew.
    /// </summary>
    [Fact]
    public void The_spans_of_a_request_lie_to_each_other_as_they_were_sent()
    {
        long[] ahead = [5 * Hour, 5 * Hour - 3_000_000_000, 5 * Hour + 40_000_000, 4 * Hour, 6 * Hour, 48 * Hour, 48 * Hour - 7, 5 * Hour, 5 * Hour + 1, 4 * Hour - 1, 4 * Hour + 1];
        long[] from  = [0,        -3_000_000_000,           40_000_000,            -Hour,    Hour,     0,         -7,            0,        1,            0,            2];
        using var intake = new Intake();
        foreach (long a in ahead) Assert.True(intake.Send(CameAt + a));
        intake.EndRequest();

        var spans = intake.Take();
        Assert.Equal(from, spans.Select(s => s.Fields.StartTimeUnixNano - CameAt));
        Assert.Equal(ahead.Select(a => $"ameto.start_clamped={Came.AddHours(a / Hour).AddTicks(a % Hour / 100):yyyy-MM-ddTHH:mm:ss.fffffff}{a % 100:D2}Z"),
                     spans.Select(s => Pairs(s.Attributes).Single()));
    }

    /// <summary>It is said once a minute, with how many there were; and not of a span that was not taken.</summary>
    [Fact]
    public void They_are_said_in_the_log_once_a_minute()
    {
        using var intake = new Intake(capacity: 4);
        for (int i = 0; i < 4; i++) Assert.True(intake.Send(CameAt + 26 * Hour, service: Billing));
        Assert.False(intake.Send(CameAt + 26 * Hour, service: Billing));                      // the ring is full
        intake.EndRequest();
        Assert.Equal(4, intake.Take().Count);
        string first = Assert.Single(intake.Log.Lines, line => line.Contains("ameto.start_clamped"));
        Assert.StartsWith("Warning 1 span(s) since the last such warning say they start more than an hour after they came, this one of billing by 1.02:00:00: ", first);

        intake.Log.Lines.Clear();
        intake.Clock.Now += TimeSpan.FromSeconds(59.999);
        Assert.True(intake.Send(CameAt + 30 * Hour));
        intake.EndRequest();
        Assert.Empty(intake.Log.Lines);
        intake.Clock.Now += TimeSpan.FromSeconds(0.001);
        Assert.True(intake.Send(CameAt + 30 * Hour));
        intake.EndRequest();
        Assert.StartsWith("Warning 5 span(s) ", Assert.Single(intake.Log.Lines));
    }

    /// <summary>
    /// A machine that has just started may think it is 1970, until it has asked for the time. By such a clock every span would be from the future, and stored in 1970, where its term is long over.
    /// </summary>
    [Fact]
    public void Nothing_is_measured_by_a_clock_that_is_not_set()
    {
        using var intake = new Intake();
        intake.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(SpanIngestionEndpoint.WrittenAt).AddTicks(-1);
        Assert.True(intake.Send(CameAt, Map(1)));
        intake.EndRequest();
        intake.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(SpanIngestionEndpoint.WrittenAt);
        Assert.True(intake.Send(CameAt, Map(1)));
        intake.EndRequest();
        Assert.Equal([CameAt, SpanIngestionEndpoint.WrittenAt * 1_000_000_000], intake.Take().Select(s => s.Fields.StartTimeUnixNano));
    }

    /// <summary>One sender with a wrong clock may send all the spans there are: they cost no more objects than others.</summary>
    [Fact]
    public void They_allocate_nothing()
    {
        using var intake = new Intake(capacity: 4096);
        byte[] attributes = Map(20);
        for (int i = 0; i < 8; i++) Assert.True(intake.Send(CameAt + 2 * Hour, attributes));
        bool taken = true;
        var allocated = AllocationWindows.Measure(below: 1, _ =>
        {
            for (int i = 0; i < 200; i++) taken &= intake.Send(CameAt + 2 * Hour, attributes);
        });
        intake.EndRequest();
        Assert.True(taken);
        Assert.Equal(0, allocated.Fewest);
    }
}
