using System.Runtime.CompilerServices;
using Ameto.Core;

namespace Ameto.Query.Tests;

/// <summary>
/// Where a row stands among the others (<see cref="RowPlace"/>). The first and the last value of a group go by it, and rows
/// whose keys are alike: what it cannot tell apart comes as it was read.
/// </summary>
public sealed class RowPlaceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

    private static RowPlace Event(int tick, uint id) =>
        RowPlace.Of(new LogEvent { Id = new EventId(0u, id), Timestamp = Noon.AddTicks(tick), Level = LogLevel.Information, MessageTemplate = "" });

    private static RowPlace Span(int tick, ulong trace, ulong span) =>
        RowPlace.Of(new SpanEvent().Fill(0, trace, span, 0, (Noon.AddTicks(tick) - DateTimeOffset.UnixEpoch).Ticks * 100, 1, "a", "s", "Ok", "Server", default));

    /// <summary>The newest is the greatest: by the time, at one time an event before a span, and then by the ids.</summary>
    [Fact]
    public void Rows_stand_by_their_time_an_event_before_a_span()
    {
        RowPlace[] rows = [Event(2, 1), Span(2, 1, 9), Event(1, 9), Event(1, 3), Span(1, 9, 9), Event(0, 9)];
        for (int a = 0; a < rows.Length; a++)
        for (int b = 0; b < rows.Length; b++)
            Assert.Equal(b.CompareTo(a), Math.Sign(rows[a].CompareTo(rows[b])));
        Assert.All(rows, static row => Assert.True(row.CompareTo(RowPlace.None) > 0));
        Assert.Equal(Noon.UtcTicks + 2, rows[1].Ticks);
        Assert.Equal(Noon.UtcTicks + 1, rows[3].Ticks);
        Assert.Equal(rows[2], RowPlace.OfEvent(Noon.UtcTicks + 1, new EventId(0u, 9).RawValue));

        // The trace is asked only when all the rest is the same.
        for (ulong trace = 1; trace < 20; trace++) Assert.True(Span(1, trace, 6).CompareTo(Span(1, 20 - trace, 5)) > 0);
    }

    /// <summary>Two spans of two traces may have one id, and small numbers for ids are what many a test of an exporter sends.</summary>
    [Fact]
    public void No_two_spans_with_an_id_share_a_place()
    {
        var places = new HashSet<RowPlace>();
        for (ulong trace = 1; trace <= 300; trace++)
        for (ulong span = 1; span <= 300; span++)
            Assert.True(places.Add(Span(0, trace, span)), $"{trace}/{span}");
        Assert.Equal(Span(0, 7, 5), Span(0, 7, 5));
        Assert.Equal(Span(0, 7, 0), Span(0, 7, 0));
        Assert.NotEqual(Span(0, 7, 0), Span(0, 8, 0));
    }

    /// <summary>There is one beside each value that is kept, which the limits of a query leave little room for (<see cref="GroupExecutor"/>, <see cref="SelectExecutor"/>).</summary>
    [Fact]
    public void It_takes_twenty_four_bytes() => Assert.Equal(24, Unsafe.SizeOf<RowPlace>());
}
