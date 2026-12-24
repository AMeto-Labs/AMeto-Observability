using Ameto.Core;

namespace Ameto.Storage.Tests;

/// <summary>
/// <see cref="HotTierAdmission"/> is a copy of <see cref="HotTierSegment"/>'s admission rules, and a
/// spilled block is only as safe as that copy is exact: a spill admits what this says a tier would
/// take, and the despill replays the block into one tier, so a single answer that differs is an event
/// a despill would refuse — lost. These drive a real tier and the copy side by side, over sizes that
/// reach every rule: the event limit, the payload limit checked at a chunk's allocation and met hard
/// by an exception, and the per-chunk fit that refuses an event and then takes a smaller one.
/// </summary>
public sealed class HotTierAdmissionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void It_answers_every_event_exactly_as_a_tier_does(int seed)
    {
        // Three chunks' worth of payload, so the payload limit is met at a chunk boundary, and an
        // event cap that the count can reach too.
        long maxPayload = 2 * HotTierSegment.ChunkPayloadBytes + 123;
        int  maxEvents  = HotTierSegment.EventCapacityFor(maxPayload);
        using var tier  = new HotTierSegment(maxEvents, maxPayload);
        var admission   = new HotTierAdmission(maxEvents, maxPayload);

        var rng     = new Random(seed);
        var payload = new byte[2 * 1024 * 1024];
        int refusedThenTaken = 0;
        bool lastRefused = false;
        for (int i = 0; i < 120_000; i++)
        {
            // Small events first, enough to fill a chunk's slots and cross into the next; then a mix
            // with events large enough to leave a chunk's tail too short for the one after.
            int len = i < 20_000 ? rng.Next(0, 300) : rng.Next(100) switch
            {
                < 2 => rng.Next(256 * 1024, payload.Length),
                < 5 => rng.Next(8 * 1024, 64 * 1024),
                _   => rng.Next(0, 900),
            };
            bool byTier      = tier.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, payload.AsSpan(0, len));
            bool byAdmission = admission.TryAdmit(len);
            Assert.True(byTier == byAdmission, $"event {i} of {len} B: tier {byTier}, admission {byAdmission}");

            if (byTier && lastRefused) refusedThenTaken++;
            lastRefused = !byTier;
        }

        Assert.Equal(tier.Count, admission.Count);
        Assert.Equal(tier.IsFull, admission.PayloadBytes >= maxPayload || admission.Count >= maxEvents);
        Assert.True(refusedThenTaken > 0, "setup: the run never reached a refusal followed by an admission");
        Assert.True(tier.Count > HotTierSegment.ChunkEventCapacity, "setup: the run never crossed into a second chunk");
    }

    /// <summary>
    /// Round-5 review H-D: the text an event brings of its own (an unpooled template or service, an
    /// exception) counts against a tier's size, and a spilled block's admission counts it the same way —
    /// the despill's tier counts none, so the block is what holds it to a tier's worth. Every answer equal,
    /// over events with and without such text, and both refuse past the limit what an empty tier takes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void It_answers_every_event_with_text_of_its_own_exactly_as_a_tier_does(int seed)
    {
        long maxPayload = 2 * HotTierSegment.ChunkPayloadBytes + 123;
        int  maxEvents  = HotTierSegment.EventCapacityFor(maxPayload);
        using var tier  = new HotTierSegment(maxEvents, maxPayload);
        var admission   = new HotTierAdmission(maxEvents, maxPayload);

        var rng     = new Random(seed);
        var payload = new byte[64 * 1024];
        int refusedForText = 0;
        for (int i = 0; i < 40_000; i++)
        {
            int  len = rng.Next(0, 600);
            long own = rng.Next(100) switch
            {
                0      => maxPayload + rng.Next(1, 1_000),   // larger than a tier
                < 8    => rng.Next(64 * 1024, 2 * 1024 * 1024),
                < 30   => rng.Next(24, 4 * 1024),
                _      => 0,
            };
            bool fitsText    = own == 0 || admission.Count == 0 || admission.ManagedBytes + own <= maxPayload;
            bool byTier      = tier.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, payload.AsSpan(0, len), ownManagedBytes: own);
            bool byAdmission = admission.TryAdmit(len, own);
            Assert.True(byTier == byAdmission, $"event {i} of {len} B and {own} B of its own text: tier {byTier}, admission {byAdmission}");
            if (!byTier && !fitsText) refusedForText++;
        }

        Assert.Equal(tier.Count, admission.Count);
        Assert.Equal(tier.ManagedBytes, admission.ManagedBytes);
        Assert.True(refusedForText > 0, "setup: the run never refused an event for its text");
        Assert.True(admission.ManagedBytes <= maxPayload + 1_000, $"{admission.ManagedBytes} B of text admitted at a limit of {maxPayload}");
    }

    /// <summary>
    /// A bound for the text of its events' own that is less than the payload limit — what the engine
    /// gives a tier where the heap is small — is the one both go by: every answer equal, the text
    /// held never past the bound but by the one event an empty tier took, a tier at the bound full
    /// while its payload has room, and an empty one taking an event with more text than the bound.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void It_answers_by_a_bound_for_the_text_under_the_payload_limit_exactly_as_a_tier_does(int seed)
    {
        long maxPayload = 2 * HotTierSegment.ChunkPayloadBytes + 123;
        const long Text = 512 * 1024;
        int  maxEvents  = HotTierSegment.EventCapacityFor(maxPayload);
        using var tier  = new HotTierSegment(maxEvents, maxPayload, Text);
        var admission   = new HotTierAdmission(maxEvents, maxPayload, Text);

        var rng     = new Random(seed);
        var payload = new byte[4 * 1024];
        int refusedForText = 0;
        for (int i = 0; i < 2_000; i++)
        {
            int  len = rng.Next(0, 600);
            long own = rng.Next(100) < 40 ? rng.Next(24, 48 * 1024) : 0;
            bool fitsText    = own == 0 || admission.Count == 0 || admission.ManagedBytes + own <= Text;
            bool byTier      = tier.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, payload.AsSpan(0, len), ownManagedBytes: own);
            bool byAdmission = admission.TryAdmit(len, own);
            Assert.True(byTier == byAdmission, $"event {i} of {len} B and {own} B of its own text: tier {byTier}, admission {byAdmission}");
            Assert.True(byTier == fitsText, $"event {i} with {own} B of its own text at {admission.ManagedBytes} B held: taken {byTier}");
            if (!byTier) refusedForText++;
        }

        Assert.Equal(tier.Count, admission.Count);
        Assert.Equal(tier.ManagedBytes, admission.ManagedBytes);
        Assert.True(refusedForText > 0, "setup: the run never refused an event for its text");
        Assert.InRange(tier.ManagedBytes, Text - 48 * 1024, Text);
        Assert.True(admission.PayloadBytes < maxPayload / 4, "setup: the payload came near its own limit");

        // At the bound exactly the tier is full, with room in its payload.
        long rest = Text - tier.ManagedBytes;
        if (rest > 0)
        {
            Assert.False(tier.IsFull, "a tier under its bound for text, and its other limits, is full");
            Assert.True(tier.TryWrite(new LogEventHeader { TimestampUtcTicks = 5_000 }, default, ownManagedBytes: rest));
            Assert.True(admission.TryAdmit(0, rest));
        }
        Assert.True(tier.IsFull, "a tier at its bound for text is not full");

        // An empty one takes an event with more text of its own than the bound — and is full with it.
        using var empty    = new HotTierSegment(maxEvents, maxPayload, Text);
        var emptyAdmission = new HotTierAdmission(maxEvents, maxPayload, Text);
        Assert.True(empty.TryWrite(new LogEventHeader(), default, ownManagedBytes: 4 * Text), "an empty tier refused an event for its text");
        Assert.True(emptyAdmission.TryAdmit(0, 4 * Text), "the admission refused what an empty tier takes");
        Assert.True(empty.IsFull);
        Assert.False(empty.TryWrite(new LogEventHeader { TimestampUtcTicks = 1 }, default, ownManagedBytes: 24));
        Assert.False(emptyAdmission.TryAdmit(0, 24));

        // No bound given, or none above zero, is the payload limit.
        using var unbounded = new HotTierSegment(maxEvents, maxPayload, 0);
        var unboundedAdmission = new HotTierAdmission(maxEvents, maxPayload, -1);
        Assert.True(unbounded.TryWrite(new LogEventHeader(), default, ownManagedBytes: Text));
        Assert.True(unbounded.TryWrite(new LogEventHeader { TimestampUtcTicks = 1 }, default, ownManagedBytes: Text));
        Assert.True(unboundedAdmission.TryAdmit(0, Text) && unboundedAdmission.TryAdmit(0, Text));
        Assert.False(unbounded.IsFull);
    }

    /// <summary>
    /// The exception's bytes: counted against the payload limit with the properties — hard, so past the
    /// limit an exception-bearing event is refused where one without runs on into the chunk — never
    /// against the chunk's payload area, and one longer than a block taken in a block of its own while
    /// the tier has room for it. Every answer equal to a tier's, with the limit met by exceptions alone
    /// and by the two together.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void It_answers_every_event_with_an_exception_exactly_as_a_tier_does(int seed)
    {
        long maxPayload = 2 * HotTierSegment.ChunkPayloadBytes + 123;
        int  maxEvents  = HotTierSegment.EventCapacityFor(maxPayload);
        using var tier  = new HotTierSegment(maxEvents, maxPayload);
        var admission   = new HotTierAdmission(maxEvents, maxPayload);

        var rng     = new Random(seed);
        var payload = new byte[HotTierSegment.ExceptionBlockBytes + 64];
        int withException = 0, refused = 0, overBlock = 0, refusedThenTaken = 0;
        bool lastRefused = false;
        for (int i = 0; i < 40_000; i++)
        {
            int len = rng.Next(0, 600);
            // Event 10 brings an exception longer than a block while the tier has room: a block of its own.
            int exc = i == 10 ? HotTierSegment.ExceptionBlockBytes + rng.Next(1, 64) : rng.Next(100) switch
            {
                < 2  => rng.Next(16 * 1024, 64 * 1024),
                < 40 => rng.Next(100, 4 * 1024),
                _    => 0,
            };
            bool byTier      = tier.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, payload.AsSpan(0, len), null, payload.AsSpan(0, exc));
            bool byAdmission = admission.TryAdmit(len, 0, exc);
            Assert.True(byTier == byAdmission, $"event {i} of {len} B with a {exc} B exception: tier {byTier}, admission {byAdmission}");
            if (byTier && exc > 0) withException++;
            if (!byTier) refused++;
            if (byTier && exc > HotTierSegment.ExceptionBlockBytes) overBlock++;
            if (byTier && lastRefused) refusedThenTaken++;
            lastRefused = !byTier;
            if (byTier)
            {
                var stored = tier.GetExceptionPayload(tier.Count - 1);
                Assert.True(stored.SequenceEqual(payload.AsSpan(0, exc)), $"event {i}: the exception read back differs");
            }
        }

        Assert.Equal(tier.Count, admission.Count);
        Assert.Equal(tier.IsFull, admission.PayloadBytes >= maxPayload || admission.Count >= maxEvents);
        Assert.True(withException > 1_000 && refused > 0 && overBlock == 1 && refusedThenTaken > 0,
                    $"setup: {withException} with an exception, {refused} refused, {overBlock} over a block, {refusedThenTaken} taken after a refusal");
        Assert.True(tier.ExceptionBytes > HotTierSegment.ExceptionBlockBytes, "setup: the arena never grew past one block");
        Assert.True(tier.ExceptionBytes + tier.ManagedBytes <= maxPayload, $"the arena holds {tier.ExceptionBytes} B against a limit of {maxPayload} B");
        Assert.True(tier.AllocatedBytes >= tier.ExceptionBytes, "the exception blocks are not counted in the native bytes");
    }

    /// <summary>
    /// The limit is HARD for exception bytes, in both: past it an exception-bearing event is refused where
    /// one without an exception still runs on into the chunk's slack — and an empty tier takes any size,
    /// a block's worth and more.
    /// </summary>
    [Fact]
    public void An_exception_bearing_event_past_the_limit_is_refused_by_both()
    {
        const long Limit = 1024 * 1024;
        int maxEvents  = HotTierSegment.EventCapacityFor(Limit);
        using var tier = new HotTierSegment(maxEvents, Limit);
        var admission  = new HotTierAdmission(maxEvents, Limit);
        var exc = new byte[64 * 1024];

        for (int i = 0; i < 16; i++)
        {
            Assert.True(tier.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, default, null, exc), $"the tier refused event {i}");
            Assert.True(admission.TryAdmit(0, 0, exc.Length), $"the admission refused event {i}");
        }
        Assert.False(tier.TryWrite(new LogEventHeader { TimestampUtcTicks = 16 }, default, null, exc), "the tier took an exception past its limit");
        Assert.False(admission.TryAdmit(0, 0, exc.Length), "the admission took an exception past the limit");
        Assert.True(tier.TryWrite(new LogEventHeader { TimestampUtcTicks = 17 }, new byte[100], null, default), "the tier refused an event without an exception");
        Assert.True(admission.TryAdmit(100), "the admission refused an event without an exception");
        Assert.Equal(tier.Count, admission.Count);
        Assert.True(tier.IsFull && admission.PayloadBytes >= Limit);

        using var emptyTier = new HotTierSegment(maxEvents, Limit);
        var emptyAdmission  = new HotTierAdmission(maxEvents, Limit);
        var large = new byte[HotTierSegment.ExceptionBlockBytes + 1];
        Assert.True(emptyTier.TryWrite(new LogEventHeader(), default, null, large), "an empty tier refused an exception larger than itself");
        Assert.True(emptyAdmission.TryAdmit(0, 0, large.Length), "the admission refused what an empty tier takes");
        Assert.True(emptyTier.GetExceptionPayload(0).Length == large.Length);
    }

    /// <summary>
    /// What a despill and a WAL replay rely on to size their tier from the block rather than from
    /// today's configuration: a sequence a tier of some limits takes whole, a tier of larger limits
    /// takes whole too.
    /// </summary>
    [Fact]
    public void A_sequence_a_tier_takes_whole_a_larger_tier_takes_whole()
    {
        long smallPayload = HotTierSegment.ChunkPayloadBytes;   // one chunk
        var  small        = new HotTierAdmission(HotTierSegment.EventCapacityFor(smallPayload), smallPayload);

        var rng     = new Random(7);
        var lengths = new List<int>();
        while (true)
        {
            int len = rng.Next(100) < 3 ? rng.Next(16 * 1024, 128 * 1024) : rng.Next(0, 600);
            if (!small.TryAdmit(len)) break;   // a spill closes its block at the first refusal
            lengths.Add(len);
        }
        Assert.True(lengths.Count > 1_000, "setup: the small tier took too little to mean anything");

        long total = lengths.Sum(static l => (long)l);
        using var larger = new HotTierSegment(Math.Max(lengths.Count, 3 * HotTierSegment.ChunkEventCapacity),
                                              Math.Max(4 * HotTierSegment.ChunkPayloadBytes, total + 1));
        var payload = new byte[128 * 1024];
        for (int i = 0; i < lengths.Count; i++)
            Assert.True(larger.TryWrite(new LogEventHeader { TimestampUtcTicks = i }, payload.AsSpan(0, lengths[i])),
                        $"event {i} of {lengths[i]} B was refused by the larger tier");
    }
}
