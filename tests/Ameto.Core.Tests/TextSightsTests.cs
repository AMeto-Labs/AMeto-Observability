using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Core.Tests;

/// <summary>#138: the texts a pool turned away once are remembered by their hash, one a slot, the latest over the one before.</summary>
public sealed class TextSightsTests
{
    [Fact]
    public void A_text_is_seen_again_at_its_second_sight_and_at_every_later_one()
    {
        var sights = new TextSights(1_024);
        Assert.False(sights.Again("order 1 paid", out _));
        Assert.True(sights.Again("order 1 paid", out _));
        Assert.True(sights.Again("order 1 paid", out _));
        Assert.False(sights.Again("order 2 paid", out _));
    }

    /// <summary>Bounded by its slots: past them a text goes over another, which is then a first sight again. Few of many texts are still there.</summary>
    [Fact]
    public void Only_as_many_texts_as_there_are_slots_are_remembered()
    {
        const int Slots = 64, Texts = 10_000;
        var sights = new TextSights(Slots);
        for (int i = 0; i < Texts; i++) sights.Again("text " + i, out _);
        int again = 0;
        for (int i = Texts - 1; i >= 0; i--) if (sights.Again("text " + i, out _)) again++;
        Assert.InRange(again, 1, Slots);
    }

    /// <summary>
    /// Texts that each come once are not taken for one another: a table whose slot and kept hash were cut from the same 32
    /// bits took eight of these two million for texts it had seen, and each was a place of the pool.
    /// </summary>
    [Fact]
    public void Texts_that_never_come_again_are_not_taken_for_ones_that_did()
    {
        var sights = new TextSights(16 * 1024);
        int again  = 0;
        Span<char> text = stackalloc char[40];
        for (int i = 0; i < 2_000_000; i++)
        {
            Assert.True(text.TryWrite($"order {i} paid by card", out int written));
            if (sights.Again(text[..written], out _)) again++;
        }
        Assert.InRange(again, 0, 1);                                                // one in two thousand runs, by the hash's 2^32
    }

    /// <summary>Every unit of a text counts, whatever its length: no two of these, each one unit off the next, are one text.</summary>
    [Fact]
    public void Texts_of_every_length_and_one_unit_apart_are_told_apart()
    {
        for (int length = 1; length <= 24; length++)
            for (int at = 0; at < length; at++)
            {
                var sights = new TextSights(1);                                     // one slot: the kept hash alone tells them apart
                char[] text = [.. Enumerable.Repeat('a', length)];
                Assert.False(sights.Again(text, out _));
                text[at] = 'b';
                Assert.False(sights.Again(text, out _), $"unit {at} of {length}");
                Assert.True(sights.Again(text, out _));
            }
    }

    /// <summary>With a time apart a sight too soon is no second one, and leaves the first where it was.</summary>
    [Fact]
    public void With_a_time_apart_the_second_sight_counts_from_the_first()
    {
        var clock  = new ManualTimeProvider();
        var sights = new TextSights(64, TimeSpan.FromSeconds(10), clock);
        Assert.False(sights.Again("svc", out _));
        for (int s = 0; s < 9; s++) { clock.Advance(TimeSpan.FromSeconds(1)); Assert.False(sights.Again("svc", out _)); }
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(sights.Again("svc", out _));
    }

    /// <summary>With a time apart a slot is its text's until that time is out: another waits, and is not called new while it does.</summary>
    [Fact]
    public void A_slot_is_its_texts_until_the_time_apart_is_out()
    {
        var clock  = new ManualTimeProvider();
        var sights = new TextSights(1, TimeSpan.FromSeconds(10), clock);
        Assert.False(sights.Again("first", out bool isNew));
        Assert.True(isNew);
        for (int s = 0; s < 10; s++)
        {
            Assert.False(sights.Again("second", out isNew));
            Assert.False(isNew, $"second {s}: a text that waits for the slot is not a first sight");
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.True(sights.Again("first", out _));                                  // what the other asked for in between took nothing from it

        Assert.False(sights.Again("second", out isNew));
        Assert.True(isNew);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(sights.Again("second", out _));
    }

    /// <summary>A slot another thread wrote a second later than this one read its clock is not four billion seconds old.</summary>
    [Fact]
    public void A_sight_a_second_ahead_of_the_clock_is_no_time_ago()
    {
        var clock  = new SteppedClock { Seconds = 3 };                    // seconds into the machine's uptime: an empty slot is free all the same
        var sights = new TextSights(1, TimeSpan.FromSeconds(10), clock);
        Assert.False(sights.Again("name", out bool isNew));
        Assert.True(isNew);
        clock.Seconds = 2;
        Assert.False(sights.Again("name", out _));
        Assert.False(sights.Again("other", out isNew));
        Assert.False(isNew);                                                        // nor is the slot free for another
        clock.Seconds = 13;
        Assert.True(sights.Again("name", out _));
    }

    /// <summary>A clock a test may set back, as a thread that read it before another did sees it.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Theory]
    [InlineData(65_536, 16_384, 16_384)]
    [InlineData(4_096, 16_384, 4_096)]
    [InlineData(3, 16_384, 4)]
    [InlineData(1, 16_384, 1)]
    public void It_has_a_slot_for_each_place_of_the_pool_up_to_its_most(int texts, int most, int slots) =>
        Assert.Equal(slots, TextSights.SlotsFor(texts, most));
}
