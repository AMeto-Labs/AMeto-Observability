using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// HOW OFTEN THE HOT TIER BECOMES A SEGMENT (<c>TraceStorageEngine.FlushIfDue</c>).
///
/// <para>Production at ~100 spans/s logged <c>Flushed 3460 spans</c>, <c>Flushed 3120 spans</c>… every
/// 30 seconds: the due check wrote any tier of 500 spans on every tick, 120 segments an hour, and the
/// tier never came near its 20 MB budget. The check now also waits for the tier to be
/// <see cref="TracesOptions.HotTierFlushAge"/> old (five minutes by default); the byte budget, the
/// 50 000-span cap and the one-hour bound flush exactly as they did.</para>
/// </summary>
public sealed class TraceFlushCadenceTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-tcadence-" + Guid.NewGuid().ToString("N"));

    public TraceFlushCadenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private TraceStorageEngine Engine(TracesOptions? options = null) =>
        new(_dir, NullLogger<TraceStorageEngine>.Instance, options: options);

    private static SpanIngestItem Span(int i, TimeSpan from = default) => new()
    {
        TraceId = new TraceId(0xCADE, (ulong)(i / 5 + 1)), SpanId = new SpanId((ulong)(i + 1)),
        StartTimeUnixNano = (DateTimeOffset.UtcNow + from).ToUnixTimeMilliseconds() * Ms + i * Ms,
        DurationNanos = Ms, Name = "GET /orders", ServiceName = "billing", Kind = SpanKind.Server,
    };

    private int Segments() => Directory.GetFiles(_dir, "*.trc").Length;

    [Fact]
    public void A_tier_of_thousands_of_spans_waits_for_the_flush_age_before_a_due_check_writes_it()
    {
        using var e = Engine();
        var now = DateTime.UtcNow;
        e._flushClockForTest = () => now;
        for (int i = 0; i < 3_000; i++) e.WriteSpan(Span(i));   // half a minute of a busy install

        for (int tick = 0; tick < 9; tick++)                     // nine 30-second ticks: 4.5 minutes
        {
            now = now.AddSeconds(30);
            e.FlushIfDue();
        }
        e.WaitForFlushForTest();
        Assert.Equal(0, Segments());
        Assert.Equal(3_000, e.HotSpansForTest.Count);

        now = now.AddSeconds(31);                                 // past five minutes
        e.FlushIfDue();
        e.WaitForFlushForTest();
        Assert.Equal(1, Segments());
        Assert.Empty(e.HotSpansForTest);
    }

    [Fact]
    public void Zero_is_the_old_cadence_a_tier_of_500_spans_on_the_next_check()
    {
        using var e = Engine(new TracesOptions { HotTierFlushAge = TimeSpan.Zero });
        for (int i = 0; i < 600; i++) e.WriteSpan(Span(i));
        e.FlushIfDue();
        e.WaitForFlushForTest();
        Assert.Equal(1, Segments());
    }

    [Fact]
    public void A_trickle_still_waits_for_the_hour_and_then_is_written()
    {
        using var e = Engine();
        var now = DateTime.UtcNow;
        e._flushClockForTest = () => now;
        for (int i = 0; i < 40; i++) e.WriteSpan(Span(i));

        now = now.AddMinutes(30);
        e.FlushIfDue();
        e.WaitForFlushForTest();
        Assert.Equal(0, Segments());                              // old enough, not big enough

        now = now.AddMinutes(31);
        e.FlushIfDue();
        e.WaitForFlushForTest();
        Assert.Equal(1, Segments());                              // the hour bound, whatever the size
    }

    /// <summary>However many come after it: with one every few seconds the tier would be young for good.</summary>
    [Fact]
    public void A_tier_is_as_old_as_the_first_of_its_spans()
    {
        using var e = Engine();
        e.WriteSpan(Span(0));
        var hour = DateTime.UtcNow.AddHours(1);
        Thread.Sleep(30);
        e.WriteSpan(Span(1));
        e._flushClockForTest = () => hour;
        e.FlushIfDue();
        e.WaitForFlushForTest();
        Assert.Equal(1, Segments());
    }

    /// <summary>
    /// Spans that come back from the log are as old as they say, not as the start: a server that is started again and again would keep them in memory and in the log for good. What a clock that runs
    /// ahead has sent is not from the future, though: it would wait for that.
    /// </summary>
    [Theory]
    [InlineData(-6, true)]
    [InlineData(+60, false)]
    public void Spans_out_of_the_log_have_the_age_they_say(int minutes, bool isDueAtOnce)
    {
        using var e = Engine();
        for (int i = 0; i < 600; i++) e.WriteSpan(Span(i, TimeSpan.FromMinutes(minutes)));
        string killed = Path.Combine(_dir, "killed");
        SpanLogFiles.Copy(_dir, killed);

        using var next = new TraceStorageEngine(killed, NullLogger<TraceStorageEngine>.Instance);
        Assert.Equal(isDueAtOnce ? 1 : 0, SegmentsAfter(TimeSpan.Zero));
        Assert.Equal(1, SegmentsAfter(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)));

        int SegmentsAfter(TimeSpan time)
        {
            next._flushClockForTest = () => DateTime.UtcNow + time;
            next.FlushIfDue();
            next.WaitForFlushForTest();
            return Directory.GetFiles(killed, "*.trc").Length;
        }
    }

    /// <summary>
    /// Two ask for a flush while one is under way, as the drainer and the engine do at a stop. One of them writes what was in memory then, and the other waits for it and ends as well. What has come in since
    /// is not what it was asked for: while spans keep coming it would never end.
    /// </summary>
    [Fact]
    public void Who_waited_for_a_flush_does_not_write_what_came_in_after_it()
    {
        var bound = TimeSpan.FromSeconds(30);                    // only a hang reaches it
        using var e = Engine();
        using var begun = new SemaphoreSlim(0);
        using var goOn  = new SemaphoreSlim(0);
        e._beforeSegmentWrite = () => { begun.Release(); goOn.Wait(bound); };
        Thread Flush()
        {
            var thread = new Thread(e.FlushHotTier) { IsBackground = true };
            thread.Start();
            return thread;
        }

        for (int i = 0; i < 10; i++) e.WriteSpan(Span(i));
        var first = Flush();
        Assert.True(begun.Wait(bound));
        for (int i = 10; i < 20; i++) e.WriteSpan(Span(i));
        Thread[] both = [Flush(), Flush()];
        Assert.True(SpinWait.SpinUntil(() => e.HeavyPhasesInFlight == 3 && Array.TrueForAll(both, static t => (t.ThreadState & ThreadState.WaitSleepJoin) != 0), bound), "they do not wait");
        goOn.Release();
        Assert.True(begun.Wait(bound));                          // one of them has the second tier
        for (int i = 20; i < 30; i++) e.WriteSpan(Span(i));
        goOn.Release(2);
        Assert.True(first.Join(bound) && both[0].Join(bound) && both[1].Join(bound), "a flush does not end");

        Assert.Equal(2, Segments());
        Assert.Equal(10, e.HotSpansForTest.Count);
    }

    [Fact]
    public void A_tier_at_its_byte_budget_is_written_without_waiting_for_the_age()
    {
        // The write path flushes on the budget; the age bar only holds the PERIODIC check back.
        using var e = Engine(new TracesOptions { HotTierMaxBytes = 100_000 });
        for (int i = 0; i < 2_000; i++) e.WriteSpan(Span(i));   // 2 000 × ≥80 B: past the budget
        e.WaitForFlushForTest();
        Assert.True(Segments() >= 1, "a tier past its byte budget waited for the flush age");
    }

    [Fact]
    public void The_flush_age_defaults_to_five_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), new TracesOptions().EffectiveHotTierFlushAge);
        Assert.Equal(TimeSpan.Zero, new TracesOptions { HotTierFlushAge = TimeSpan.Zero }.EffectiveHotTierFlushAge);
        Assert.Equal(TimeSpan.FromMinutes(5), new TracesOptions { HotTierFlushAge = TimeSpan.FromSeconds(-1) }.EffectiveHotTierFlushAge);
    }
}
