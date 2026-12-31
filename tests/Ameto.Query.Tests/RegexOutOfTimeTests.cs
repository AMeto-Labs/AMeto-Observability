using System.Buffers;
using Ameto.Core;
using Ameto.Query.Filtering;
using MessagePack;

namespace Ameto.Query.Tests;

/// <summary>
/// A pattern the linear engine does not run has a clock, and a value it runs out on is one nothing was learned of: the
/// event is not shown, by <c>regexMatch</c> or by its <c>not</c>, unless the rest of the filter decides without it, and
/// the filter says that its answer is a part. Here the value <c>slow</c> runs out by order and not by the clock
/// (<see cref="RegexTries.RunsOutForTest"/>), so nothing depends on the machine.
/// </summary>
public sealed class RegexOutOfTimeTests
{
    /// <summary>Of the backtracking engine, for its lookahead; it matches what has an x.</summary>
    private const string P = "regexMatch(W, '(?=x)x')";

    private delegate void WriteProps(ref MessagePackWriter w);

    private static LogEvent Event(WriteProps write)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var w = new MessagePackWriter(buffer);
        write(ref w);
        w.Flush();
        return new LogEvent
        {
            Id = new EventId(0u, 1u), Timestamp = DateTimeOffset.UnixEpoch, Level = LogLevel.Information,
            MessageTemplate = "m", RawProperties = buffer.WrittenMemory,
        };
    }

    /// <summary>An event with the word, and K = 1.</summary>
    private static LogEvent Word(string word) => Event((ref MessagePackWriter w) =>
    {
        w.WriteMapHeader(2);
        w.Write("W"); w.Write(word);
        w.Write("K"); w.Write(1);
    });

    /// <summary>An event with the words in a list, W, and each in an object of a list, L.</summary>
    private static LogEvent Words(params string[] words) => Event((ref MessagePackWriter w) =>
    {
        w.WriteMapHeader(2);
        w.Write("W"); w.WriteArrayHeader(words.Length);
        foreach (string word in words) w.Write(word);
        w.Write("L"); w.WriteArrayHeader(words.Length);
        foreach (string word in words) { w.WriteMapHeader(1); w.Write("W"); w.Write(word); }
    });

    /// <summary>The filter, with every reading of <c>slow</c> run out of time.</summary>
    private static CompiledFilter Filter(string text)
    {
        var filter = CompiledFilter.Compile(text);
        filter.Tries!.RunsOutForTest = static (value, _) => value == "slow";
        return filter;
    }

    /// <summary>What a filter comes to for an event whose word ran out of time: null, undecided.</summary>
    [Theory]
    [InlineData(P, null)]
    [InlineData("not " + P, null)]
    [InlineData("not (not " + P + ")", null)]
    [InlineData(P + " and K = 1", null)]
    [InlineData("K = 1 and " + P, null)]
    [InlineData(P + " and K = 2", false)]
    [InlineData("K = 2 and " + P, false)]
    [InlineData(P + " or K = 1", true)]
    [InlineData("K = 1 or " + P, true)]
    [InlineData(P + " or K = 2", null)]
    [InlineData("K = 2 or " + P, null)]
    [InlineData("not (" + P + " and K = 2)", true)]
    [InlineData("not (" + P + " or K = 1)", false)]
    [InlineData("not (" + P + " and K = 1)", null)]
    [InlineData(P + " and not " + P, null)]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) = 'x'", null)]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) <> 'x'", null)]
    [InlineData("not regexExtract(W, '(?=x)(x)', 1) = 'x'", null)]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) = 'x' or K = 1", true)]
    public void An_event_is_undecided_only_where_the_rest_of_the_filter_does_not_decide(string text, bool? expected)
    {
        var filter = Filter(text);

        Assert.Equal(expected == true, filter.Matches(Word("slow")));
        Assert.Equal(expected is null ? 1 : 0, filter.Tries!.Undecided);
        Assert.Equal(expected is null ? "a pattern ran out of time on some values" : null, filter.PartialReason);
    }

    /// <summary>Where no value runs out, the filter answers as it did, both ways, and its answer is whole.</summary>
    [Theory]
    [InlineData(P, true, false)]
    [InlineData("not " + P, false, true)]
    [InlineData(P + " and K = 1", true, false)]
    [InlineData(P + " or K = 2", true, false)]
    [InlineData("not (" + P + " and K = 1)", false, true)]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) = 'x'", true, false)]
    [InlineData("regexExtract(W, '(?=x)(x)', 2) = 'x'", false, false)]   // no such group
    public void A_filter_that_did_not_run_out_answers_whole(string text, bool ofX, bool ofY)
    {
        var filter = Filter(text);

        Assert.Equal(ofX, filter.Matches(Word("x")));
        Assert.Equal(ofY, filter.Matches(Word("y")));
        Assert.Null(filter.PartialReason);
    }

    /// <summary>Of several values one that matches decides, whichever ran out before it or after; with none, it is undecided.</summary>
    [Theory]
    [InlineData("regexMatch(W, '(?=x)x')")]
    [InlineData("regexMatch(L[%].W, '(?=x)x')")]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) = 'x'")]
    public void Any_of_a_list_decides_where_one_matches(string text)
    {
        foreach (string[] words in new[] { new[] { "slow", "x" }, ["x", "slow"], ["y", "slow", "x"] })
        {
            var decided = Filter(text);
            Assert.True(decided.Matches(Words(words)));
            Assert.Null(decided.PartialReason);
        }
        foreach (string[] words in new[] { new[] { "slow", "y" }, ["y", "slow"] })
        {
            var undecided = Filter(text);
            Assert.False(undecided.Matches(Words(words)));
            Assert.Equal(1, undecided.Tries!.Undecided);
        }
        var none = Filter(text);
        Assert.False(none.Matches(Words("y", "z")));
        Assert.False(none.Matches(Words()));
        Assert.Null(none.PartialReason);
    }

    [Theory]
    [InlineData(1, true, 2)]     // the second reading answers
    [InlineData(2, true, 3)]     // the third
    [InlineData(3, false, 3)]    // and there is no fourth
    public void A_value_is_read_three_times(int runsOut, bool matches, int readings)
    {
        foreach (string text in new[] { P, "regexExtract(W, '(?=x)(x)', 1) = 'x'" })
        {
            var filter = CompiledFilter.Compile(text);
            int read = 0;
            filter.Tries!.RunsOutForTest = (_, attempt) => { read++; return attempt <= runsOut; };

            Assert.Equal(matches, filter.Matches(Word("x")));
            Assert.Equal(readings, read);
            Assert.Equal(matches ? 0 : 1, filter.Tries.Undecided);
        }
    }

    [Theory]
    [InlineData(65_536, 3)]
    [InlineData(65_537, 1)]
    public void A_long_value_is_read_once(int length, int readings)
    {
        var filter = CompiledFilter.Compile(P);
        int read = 0;
        filter.Tries!.RunsOutForTest = (_, _) => { read++; return true; };

        Assert.False(filter.Matches(Word(new string('x', length))));
        Assert.Equal(readings, read);
        Assert.Equal(1, filter.Tries.Undecided);
    }

    /// <summary>Sixteen repeats for the whole read: eight values take them, and from the ninth on a value is read once.</summary>
    [Fact]
    public void A_read_repeats_sixteen_times_and_then_reads_each_value_once()
    {
        var filter = CompiledFilter.Compile(P);
        int read = 0;
        filter.Tries!.RunsOutForTest = (_, _) => { read++; return true; };

        for (int i = 0; i < 8; i++) Assert.False(filter.Matches(Word("x")));
        Assert.Equal(24, read);

        for (int i = 0; i < 5; i++) Assert.False(filter.Matches(Word("x")));
        Assert.Equal(29, read);
        Assert.Equal(13, filter.Tries.Undecided);
    }

    /// <summary>Two queries by one pattern run one regex, and neither the repeats nor the mark of the one are the other's.</summary>
    [Fact]
    public void Two_reads_of_one_pattern_count_apart()
    {
        var first  = Filter(P);
        var second = Filter(P);
        for (int i = 0; i < 20; i++) first.Matches(Word("slow"));
        Assert.NotNull(first.PartialReason);
        Assert.Null(second.PartialReason);

        // And so for a filter kept by its caller, taken once for each read.
        var next = first.ForOneRead();
        Assert.NotSame(first, next);
        Assert.Equal(first.Expression, next.Expression);
        Assert.Null(next.PartialReason);
        int read = 0;
        next.Tries!.RunsOutForTest = (_, _) => { read++; return true; };
        Assert.False(next.Matches(Word("x")));
        Assert.Equal(3, read);
        Assert.Equal(20, first.Tries!.Undecided);
    }

    /// <summary>An index flattened less deep is asked by a copy of the filter: what the copy left undecided is the read's.</summary>
    [Fact]
    public void The_copy_for_a_shallower_index_is_of_the_same_read()
    {
        var filter = Filter("A.B.C.D = 1 or " + P);
        var kept   = filter.ForIndexDepth(1);
        Assert.NotSame(filter, kept);
        kept.Matches(Word("slow"));
        Assert.NotNull(filter.PartialReason);

        var next = filter.ForOneRead();
        next.ForIndexDepth(1).Tries!.RunsOutForTest = static (_, _) => true;
        next.ForIndexDepth(1).Matches(Word("x"));
        Assert.NotNull(next.PartialReason);
        Assert.Equal(1, filter.Tries!.Undecided);
    }

    [Theory]
    [InlineData("regexMatch(W, 'x')", false)]
    [InlineData("regexMatch(W, '^(a+)+$')", false)]
    [InlineData("regexExtract(W, '(x)', 1) = 'x'", false)]
    [InlineData("W = 'x'", false)]
    [InlineData(null, false)]
    [InlineData("regexMatch(W, '(?!x)y')", true)]
    [InlineData("regexMatch(W, '(x)\\\\1')", true)]
    [InlineData("regexExtract(W, '(?=x)(x)', 1) = 'x'", true)]
    [InlineData("K = 1 and (K = 2 or not " + P + ")", true)]
    public void Only_a_pattern_of_the_backtracking_engine_may_run_out(string? text, bool mayRunOut)
    {
        var filter = CompiledFilter.Compile(text);
        Assert.Equal(mayRunOut, filter.MayRunOutOfTime);
        if (!mayRunOut) Assert.Same(filter, filter.ForOneRead());
    }

    /// <summary>
    /// A deletion begun before such a filter was refused is asked for its veil again after a restart, and gets it: the
    /// refusal is the endpoint's.
    /// </summary>
    [Fact]
    public void A_deletion_already_begun_gets_its_veil_again()
    {
        var veil = new FilterVeilCompiler().Compile(P, DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks);
        Assert.True(veil.Hides(Word("x")));
        Assert.False(veil.Hides(Word("y")));
    }

    /// <summary>
    /// By the clock itself: a pattern that takes 2^40 steps to turn a value down is stopped, and the value is not taken for
    /// one that does not match.
    /// </summary>
    [Fact]
    public void A_pattern_stopped_by_its_clock_leaves_the_event_undecided()
    {
        string hard = new string('a', 40) + "!";
        foreach (string text in new[] { "regexMatch(W, '^(?=a)(a+)+$')", "not regexMatch(W, '^(?=a)(a+)+$')" })
        {
            var filter = CompiledFilter.Compile(text);
            Assert.False(filter.Matches(Word(hard)));
            Assert.NotNull(filter.PartialReason);
        }
    }
}
