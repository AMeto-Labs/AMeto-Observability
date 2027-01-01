using System.Globalization;
using System.Text;
using MessagePack;
using Microsoft.Extensions.Logging;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;

namespace Ameto.Storage.Tests;

/// <summary>
/// A SPAN THAT STARTS MORE THAN AN HOUR AFTER IT CAME is stored as much earlier as the clock of its sender is ahead, with the start it was sent
/// with in an attribute of its own (<see cref="SpanIngestionEndpoint.SentStart"/>). Of any other nothing changes.
/// </summary>
public sealed class SpanStartAheadTests
{
    private static readonly DateTimeOffset Came = new(2027, 3, 4, 5, 6, 7, 89, TimeSpan.Zero);
    private static readonly long           CameAt = Came.ToUnixTimeMilliseconds() * 1_000_000;

    private const long Hour = SpanIngestionEndpoint.MostAheadNanos, Minute = Hour / 60, Second = Minute / 60;

    /// <summary>How long a span takes here, if the test says nothing else.</summary>
    private const long Took = 5;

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

        public bool Send(long start, byte[]? attributes = null, int resourceBytes = 0, byte[]? more = null, byte[]? service = null, long took = Took) =>
            _door.TryIngestRaw(new TraceId(1, 2), new SpanId(3), new SpanId(4), start, took, "GET /x"u8, _door.InternService(service ?? Orders), service ?? Orders,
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

    /// <summary>However long it says it took: that may be wrong where the start is right.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 5 * Hour)]
    [InlineData(-3 * Hour, Took)]
    [InlineData(-3 * Hour, 9 * Hour)]
    [InlineData(Second, 5 * Hour)]
    [InlineData(Hour, 0)]
    [InlineData(Hour, Took)]
    [InlineData(Hour, 5 * Hour)]
    public void A_start_within_an_hour_of_the_clock_is_kept_as_it_was_sent(long ahead, long took)
    {
        using var intake = new Intake();
        byte[] attributes = Map(2);
        Assert.True(intake.Send(CameAt + ahead, attributes, took: took));
        intake.EndRequest();

        var span = Assert.Single(intake.Take());
        Assert.Equal((CameAt + ahead, took), (span.Fields.StartTimeUnixNano, span.Fields.DurationNanos));
        Assert.Equal(attributes, span.Attributes);
        Assert.Empty(intake.Log.Lines);
    }

    /// <summary>
    /// The first span of such a clock is stored as one that ended when it came. Where the clock may be ahead by whole quarters of an hour, as the span was on its way for five minutes at the most, or the two
    /// clocks differ by one at the most, it is moved by those.
    /// </summary>
    [Theory]
    [InlineData(Hour + Minute - Took + 1, Hour + Minute + 1, "2027-03-04T06:07:07.088999996Z")]
    [InlineData(Hour + 7 * Minute + 30 * Second, Hour + 7 * Minute + 30 * Second + Took, "2027-03-04T06:13:37.089000000Z")]
    [InlineData(Hour + 10 * Minute - Took - 1, Hour + 10 * Minute - 1, "2027-03-04T06:16:07.088999994Z")]
    [InlineData(Hour + 10 * Minute - Took, Hour + 15 * Minute, "2027-03-04T06:16:07.088999995Z")]
    [InlineData(Hour + 16 * Minute - Took, Hour + 15 * Minute, "2027-03-04T06:22:07.088999995Z")]
    [InlineData(Hour + 16 * Minute - Took + 1, Hour + 16 * Minute + 1, "2027-03-04T06:22:07.088999996Z")]
    [InlineData(2 * Hour + 123_456_789, 2 * Hour, "2027-03-04T07:06:07.212456789Z")]
    [InlineData(400 * 24 * Hour, 400 * 24 * Hour, "2028-04-07T05:06:07.089000000Z")]
    public void A_start_further_ahead_is_moved_back_by_as_much_as_the_clock_is_ahead(long ahead, long by, string sent)
    {
        using var intake = new Intake();
        byte[] more = [0x91, 0xa1, (byte)'t'];
        Assert.True(intake.Send(CameAt + ahead, Map(3), resourceBytes: 8, more));
        intake.EndRequest();

        var (fields, name, service, attributes, besides) = Assert.Single(intake.Take());
        Assert.Equal(CameAt + ahead - by, fields.StartTimeUnixNano);
        Assert.Equal(["k0=0", "k1=1", "k2=2", "ameto.start_clamped=" + sent], Pairs(attributes));
        // And the rest of it is what came.
        Assert.Equal((new TraceId(1, 2), new SpanId(3), new SpanId(4), Took, SpanKind.Server, SpanStatusCode.Ok, (short)200),
                     (fields.TraceId, fields.SpanId, fields.ParentSpanId, fields.DurationNanos, fields.Kind, fields.Status, fields.HttpStatusCode));
        Assert.Equal(("GET /x", "orders", SpanHeader.ResourceLength(8)), (name, service, fields.ResourceByteLength));
        Assert.Equal(more, besides);
    }

    /// <summary>
    /// A SENDER THAT GIVES ITS LOCAL TIME FOR UTC: its spans are stored under the time they were at, whatever they took, up to ten minutes on their way, and up to a minute before they say they ended, as its
    /// clock is a little off as well. So a trace across such services is the trace it was. Each that starts far enough ahead shows it by itself, whatever came before it, if it was on its way for five minutes
    /// at the most: after a restart, the spans that could not be sent meanwhile are the first to come. Any other is known when the last one that was moved was of that clock, in whichever request.
    /// </summary>
    [Theory]
    [InlineData(5 * 60)]
    [InlineData(5 * 60 + 30)]
    [InlineData(12 * 60 + 45)]
    [InlineData(2 * 60)]
    public void A_local_time_sent_for_UTC_comes_out_as_the_true_one(int zoneMinutes)
    {
        long zone = zoneMinutes * Minute;
        (long Age, long Took)[] spans =
        [
            (1, 0), (3 * Second, Second), (59 * Second, 5 * Second), (40 * Minute, 40 * Minute - 1), (90 * Minute, 90 * Minute - Second), (7 * Hour, 7 * Hour - 2 * Second),
            (24 * Hour, 24 * Hour), (2 * Second, 2 * Second), (4 * Minute, 1), (10 * Minute, 0), (-20_000_000, 10_000_000), (Took - Minute, Took), (0, Minute),
        ];
        foreach (bool together in new[] { true, false })
        {
            using var intake = new Intake();
            foreach (var (age, took) in spans)
            {
                Assert.True(intake.Send(CameAt - age + zone, took: took));
                if (!together) intake.EndRequest();
            }
            intake.EndRequest();
            Assert.Equal(spans.Select(s => (CameAt - s.Age, s.Took)), intake.Take().Select(s => (s.Fields.StartTimeUnixNano, s.Fields.DurationNanos)));
        }

        // Before it nothing, or a span of a clock that is no zone's and so much less ahead that this one is not taken for it, or a little more, or of another zone.
        foreach (long before in new[] { 0, zone - 5 * Minute - 1, zone + Minute + 1, 8 * Hour })
            foreach (var (age, took) in spans.Where(s => zone - s.Age > Hour && s.Age - s.Took <= 5 * Minute))
            {
                using var intake = new Intake();
                Assert.True(intake.Send(CameAt + before, took: 0, service: Billing));
                intake.EndRequest();
                Assert.True(intake.Send(CameAt - age + zone, took: took));
                intake.EndRequest();
                Assert.Equal([CameAt, CameAt - age], intake.Take().Select(static s => s.Fields.StartTimeUnixNano));
            }
    }

    /// <summary>
    /// ANY OTHER CLOCK is ahead by what its first span shows, for every request from then on, and for the one that had begun before: whoever sends the spans of a trace, they lie to each
    /// other as they were sent. It is measured anew behind another clock, and behind a span that no longer fits it; and one that was on its way until it fits a zone goes by that.
    /// </summary>
    [Fact]
    public void A_clock_that_is_ahead_is_known_to_every_request()
    {
        const long Ahead = 5 * Hour + 18 * Minute + 3 * Second;
        (long End, long Lies)[] elsewhere =
        [
            (Ahead,                             4 * Second),
            (Ahead - 2 * Minute,                4 * Second - 2 * Minute),
            (Ahead - 4 * Second + Minute,       Minute),                          // the last that is taken for one of it
            (Ahead - 4 * Second - 10 * Minute,  -10 * Minute),                    // and the first
            (Ahead - 4 * Second + Minute + 1,   0),                               // a nanosecond more
            (Ahead - 4 * Second + Minute,       -1),
            (Ahead - 4 * Second - 9 * Minute,   0),                               // and a nanosecond less
            (Ahead,                             0),
            (4 * Hour - Second,                 -Second),                         // a zone
            (Ahead - 2 * Second,                0),
            (2 * Hour + 3 * Minute,             0),                               // another clock
            (Ahead - 3 * Second,                0),
            (Ahead,                             3 * Second),
            (Hour + Took + 1,                   Hour + Took + 1),                 // one that is an hour ahead is believed, and not remembered
            (Ahead - 6 * Second,                -3 * Second),
            (Ahead - 4 * Minute,                3 * Second - Minute),             // where a clock three minutes less ahead would be a zone's
            (Ahead,                             0),
        ];
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt - Second));
        ElsewhereAt(Ahead - 4 * Second);                                              // four seconds on its way
        Assert.True(intake.Send(CameAt + Ahead - Took, service: Billing));
        intake.EndRequest();
        foreach (var (end, _) in elsewhere) ElsewhereAt(end);
        Assert.Equal([-Second + Took, 0, 4 * Second, ..elsewhere.Select(static e => e.Lies)], intake.Take().Select(static s => s.Fields.StartTimeUnixNano + Took - CameAt));

        // A request of its own on another thread, with one span that ends then.
        void ElsewhereAt(long end)
        {
            var thread = new Thread(() =>
            {
                intake.Send(CameAt + end - Took);
                intake.EndRequest();
            });
            thread.Start();
            thread.Join();
        }
    }

    /// <summary>
    /// ONE OF THE SENDERS THAT GIVE THEIR LOCAL TIME has a clock that is three minutes ahead as well. That is no reason to store the spans of the others three minutes before they were.
    /// </summary>
    [Fact]
    public void A_zone_stays_one_beside_a_clock_that_is_a_little_further_ahead()
    {
        const long Zone = 5 * Hour;
        (long Age, long Took)[] spans = [(Second, 0), (3 * Minute, Second), (7 * Hour, 7 * Hour - Second), (5 * Minute, 0)];
        using var intake = new Intake();
        foreach (var (age, took) in spans)
        {
            Assert.True(intake.Send(CameAt + Zone + 3 * Minute, took: 0, service: Billing));
            intake.EndRequest();
            Assert.True(intake.Send(CameAt - age + Zone, took: took));
            intake.EndRequest();
        }
        Assert.Equal(spans.SelectMany(static s => new[] { 0, -s.Age }), intake.Take().Select(static s => s.Fields.StartTimeUnixNano - CameAt));
    }

    /// <summary>The hour is one of the start, not of the end: a span of two minutes that starts an hour ahead is believed, and one that starts a nanosecond later is not.</summary>
    [Theory]
    [InlineData(Hour, 0)]
    [InlineData(Hour + 1, Hour + 2 * Minute + 1)]
    public void The_hour_is_one_of_the_start(long ahead, long by)
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + ahead, took: 2 * Minute));
        intake.EndRequest();
        Assert.Equal(CameAt + ahead - by, Assert.Single(intake.Take()).Fields.StartTimeUnixNano);
    }

    /// <summary>The span of a long job may have begun before all others, and ended from ten minutes before the time they give to a minute after it.</summary>
    [Theory]
    [InlineData(50 * Minute - 1, false)]
    [InlineData(50 * Minute, true)]
    [InlineData(61 * Minute, true)]
    [InlineData(61 * Minute + 1, false)]
    public void A_span_that_starts_no_more_than_an_hour_ahead_is_known_by_the_one_before_it(long took, bool moved)
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + Hour, took: took));
        Assert.True(intake.Send(CameAt + 2 * Hour - Took));
        intake.EndRequest();
        Assert.True(intake.Send(CameAt + Hour, took: took));
        intake.EndRequest();
        Assert.Equal([CameAt + Hour, CameAt - Took, moved ? CameAt - Hour : CameAt + Hour], intake.Take().Select(static s => s.Fields.StartTimeUnixNano));
    }

    /// <summary>
    /// A zone that is an hour ahead is believed, also where its clock is a little off and a span of it starts later still: each of its spans that was on its way for five minutes at the most stays where the
    /// others are, whichever clocks came before.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5 * Hour)]
    [InlineData(Hour + Minute + 1)]
    public void A_clock_an_hour_ahead_is_believed(long other)
    {
        (long Ahead, long Took)[] spans = [(0, Took), (-1, 0), (-3 * Second, Second), (-5 * Minute, 0), (1, Took), (5_000_000, 10_000_000), (-85_000_000, 100_000_000), (Minute - Took, Took), (Minute, 0), (1, Minute - 1)];
        using var intake = new Intake();
        foreach (var (ahead, took) in spans)
        {
            Assert.True(intake.Send(CameAt + other, took: 0, service: Billing));
            intake.EndRequest();
            Assert.True(intake.Send(CameAt + Hour + ahead, took: took));
            intake.EndRequest();
        }
        var stored = intake.Take().Where(static s => s.Service == "orders").ToList();
        Assert.Equal(spans, stored.Select(static s => (s.Fields.StartTimeUnixNano - CameAt - Hour, s.Fields.DurationNanos)));
        Assert.All(stored, static s => Assert.Empty(s.Attributes));
    }

    /// <summary>What says it took longer than a day says nothing about when it ended.</summary>
    [Theory]
    [InlineData(24 * Hour, 26 * 60)]
    [InlineData(24 * Hour + 1, 2 * 60)]
    [InlineData(long.MaxValue, 2 * 60)]
    [InlineData(0, 2 * 60)]
    [InlineData(-Hour, 2 * 60)]
    public void A_span_is_measured_by_its_end_when_it_took_a_day_at_the_most(long took, long minutes)
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 2 * Hour, took: took));
        intake.EndRequest();
        var span = Assert.Single(intake.Take());
        Assert.Equal((CameAt + 2 * Hour - minutes * Minute, took), (span.Fields.StartTimeUnixNano, span.Fields.DurationNanos));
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

    /// <summary>One span may have megabytes of attributes: they stay with the thread no longer than the request.</summary>
    [Fact]
    public void A_large_buffer_is_given_back_at_the_end_of_the_request()
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 2 * Hour, Map(30_000)));
        Assert.InRange(SpanIngestionEndpoint.KeptForSentStartsForTest, 200_000, int.MaxValue);
        intake.EndRequest();
        Assert.Equal(0, SpanIngestionEndpoint.KeptForSentStartsForTest);
        Assert.Equal(30_001, Pairs(Assert.Single(intake.Take()).Attributes).Count);

        Assert.True(intake.Send(CameAt + 2 * Hour, Map(3)));
        intake.EndRequest();
        Assert.InRange(SpanIngestionEndpoint.KeptForSentStartsForTest, 1, 64 * 1024);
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
        Assert.True(intake.Send(CameAt + 2 * Hour - Took, Map(1)));
        intake.Clock.Now += TimeSpan.FromMinutes(10);
        Assert.True(intake.Send(CameAt + 9 * Hour - Took, Map(2)));
        Assert.True(intake.Send(CameAt + 5, Map(1)));
        intake.EndRequest();
        Assert.True(intake.Send(CameAt + 10 * Minute + Hour, Map(1)));
        Assert.True(intake.Send(CameAt + 10 * Minute + 4 * Hour - Took, Map(1)));
        intake.EndRequest();

        var spans = intake.Take();
        Assert.Equal([CameAt - 5, CameAt - Took, CameAt - Took, CameAt + 5, CameAt + 10 * Minute + Hour, CameAt + 10 * Minute - Took], spans.Select(s => s.Fields.StartTimeUnixNano));
        Assert.Equal([1, 2, 3, 1, 1, 2], spans.Select(s => Pairs(s.Attributes).Count));
    }

    /// <summary>
    /// The spans of a zone lie to each other as they were sent, whatever lies between them in the request. That holds where a span that has just been sent may have ended: from ten minutes before, and, as the
    /// clocks are a little off, to a minute after. One that ended anywhere else is of another clock, and is the first of it.
    /// </summary>
    [Fact]
    public void The_spans_of_a_clock_lie_to_each_other_as_they_were_sent()
    {
        (long Ahead, long Lies)[] ends =
        [
            (5 * Hour - 20 * Second,      -20 * Second),
            (5 * Hour - 23 * Second,      -23 * Second),
            (5 * Hour + 40_000_000,       40_000_000),
            (5 * Hour + Minute,           Minute),                 // the last that is taken for one of them
            (5 * Hour - 5 * Minute,       -5 * Minute),            // the first that shows it by itself
            (5 * Hour - 5 * Minute - 1,   -5 * Minute - 1),        // and one that is known by the others
            (5 * Hour - 10 * Minute,      -10 * Minute),           // and the first of those
            (5 * Hour - 10 * Minute - 1,  0),                      // ten minutes less, and a nanosecond: another clock
            (5 * Hour - 9 * Minute - 1,   Minute),
            (5 * Hour - 9 * Minute,       0),
            (5 * Hour - 3 * Second,       -3 * Second),
            (48 * Hour,                   0),
            (48 * Hour - 7,               -7),
            (5 * Hour - 4 * Minute,       -4 * Minute),
            (Hour + Minute + 1,           0),
            (55 * Minute - 1,             -6 * Minute - 2),        // no more than an hour, but of that clock
            (51 * Minute + 1,             -10 * Minute),
            (2 * Hour,                    0),
        ];
        using var intake = new Intake();
        foreach (var (ahead, _) in ends) Assert.True(intake.Send(CameAt + ahead - Took));
        intake.EndRequest();

        var spans = intake.Take();
        Assert.Equal(ends.Select(static e => e.Lies), spans.Select(s => s.Fields.StartTimeUnixNano + Took - CameAt));
        Assert.Equal(ends.Select(static e => "ameto.start_clamped=" + Written(CameAt + e.Ahead - Took)), spans.Select(s => Pairs(s.Attributes).Single()));

        static string Written(long start) =>
            DateTime.UnixEpoch.AddTicks(start / 100).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + (start % 100).ToString("D2", CultureInfo.InvariantCulture) + "Z";
    }

    /// <summary>A collector sends the spans of many at once: whoever's clock is right is not taken for one whose is not, and a duration of more than a day does not make them so.</summary>
    [Fact]
    public void The_spans_of_others_in_the_same_request_stay_where_they_are()
    {
        (long Start, long Took)[] sent =
        [
            (CameAt - Second, Took), (CameAt, Took), (CameAt + Hour, Took), (CameAt - 2 * Hour, 2 * Hour), (0, Took), (-1, Took), (long.MinValue, Took), (long.MinValue, long.MaxValue),
            (CameAt + Hour, 50 * Minute - 1), (CameAt + Hour, 61 * Minute + 1),          // ten minutes less and a minute more than the others are ahead, and a nanosecond
            (CameAt - 23 * Hour, 25 * Hour),                                             // what took longer than a day says nothing by its end
        ];
        using var intake = new Intake();
        foreach (var (start, took) in sent)
        {
            Assert.True(intake.Send(CameAt + 2 * Hour - Took, service: Billing));
            Assert.True(intake.Send(start, took: took));
        }
        intake.EndRequest();

        var others = intake.Take().Where(s => s.Service == "orders").ToList();
        Assert.Equal(sent, others.Select(s => (s.Fields.StartTimeUnixNano, s.Fields.DurationNanos)));
        Assert.All(others, s => Assert.Empty(s.Attributes));
        Assert.Contains("Warning 11 span(s) ", Assert.Single(intake.Log.Lines));
        Assert.Contains(" those of billing by 02:00:00: ", intake.Log.Lines[0]);
    }

    /// <summary>A sender whose numbers are no times at all: the first beyond what a long holds, and the next one beyond it the other way.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_start_before_1970_is_never_ahead(long took)
    {
        using var intake = new Intake();
        Assert.True(intake.Send(long.MaxValue, took: took));
        Assert.True(intake.Send(long.MinValue, took: 0));
        intake.EndRequest();
        var spans = intake.Take();
        Assert.Equal([1, 0], spans.Select(s => s.Attributes.Length > 0 ? 1 : 0));
        Assert.Equal(long.MinValue, spans[1].Fields.StartTimeUnixNano);
    }

    /// <summary>It is said once a minute, with how many there were; and not of a span that was not taken.</summary>
    [Fact]
    public void They_are_said_in_the_log_once_a_minute()
    {
        using var intake = new Intake(capacity: 4);
        for (int i = 0; i < 4; i++) Assert.True(intake.Send(CameAt + 26 * Hour - Took, service: Billing));
        Assert.False(intake.Send(CameAt + 26 * Hour - Took, service: Billing));               // the ring is full
        Assert.DoesNotContain(intake.Log.Lines, line => line.Contains("ameto.start_clamped"));
        intake.EndRequest();
        Assert.Equal(4, intake.Take().Count);
        string first = Assert.Single(intake.Log.Lines, line => line.Contains("ameto.start_clamped"));
        Assert.StartsWith("Warning 4 span(s) since the last such warning came with a time more than an hour ahead, those of billing by 1.02:00:00: ", first);

        intake.Log.Lines.Clear();
        intake.Clock.Now += TimeSpan.FromSeconds(59.999);
        Assert.True(intake.Send(CameAt + 30 * Hour));
        Assert.True(intake.Send(CameAt + 30 * Hour));
        intake.EndRequest();
        Assert.Empty(intake.Log.Lines);
        intake.Clock.Now += TimeSpan.FromSeconds(0.001);
        Assert.True(intake.Send(CameAt + 31 * Hour - Took, service: Billing));
        Assert.True(intake.Send(CameAt + 29 * Hour));
        intake.EndRequest();
        Assert.StartsWith("Warning 4 span(s) since the last such warning came with a time more than an hour ahead, those of billing by 1.07:00:00: ", Assert.Single(intake.Log.Lines));
    }

    [Fact]
    public void The_log_says_by_how_many_seconds_a_clock_is_ahead()
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 5 * Hour + 7 * Minute + 4 * Second - 1, took: 0));
        intake.EndRequest();
        Assert.Contains(" those of orders by 05:07:03: ", Assert.Single(intake.Log.Lines));
    }

    /// <summary>A name may be as long as its sender likes: the line has its beginning.</summary>
    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(70_000)]
    public void A_service_is_named_in_the_log_by_its_first_two_hundred_bytes(int length)
    {
        using var intake = new Intake();
        Assert.True(intake.Send(CameAt + 2 * Hour, service: Encoding.ASCII.GetBytes(new string('s', length))));
        intake.EndRequest();
        Assert.Contains($" those of {new string('s', 200)} by 02:00:00: ", Assert.Single(intake.Log.Lines));
        Assert.Equal(length, Assert.Single(intake.Take()).Service.Length);
    }

    /// <summary>One that found no room is not said, neither with this request nor with the next.</summary>
    [Fact]
    public void A_span_that_was_not_taken_is_not_said()
    {
        using var intake = new Intake(capacity: 4);
        for (int i = 0; i < 4; i++) Assert.True(intake.Send(CameAt));
        Assert.False(intake.Send(CameAt + 2 * Hour));
        intake.EndRequest();
        Assert.Equal(4, intake.Take().Count);
        Assert.DoesNotContain(intake.Log.Lines, line => line.Contains("ameto.start_clamped"));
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
        var spans = intake.Take();
        Assert.Equal([CameAt, SpanIngestionEndpoint.WrittenAt * 1_000_000_000 - Took], spans.Select(static s => s.Fields.StartTimeUnixNano));
        Assert.Equal([1, 2], spans.Select(s => Pairs(s.Attributes).Count));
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
