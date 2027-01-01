using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;
using Event = Ameto.Testing.SpanMoreSample.Event;

namespace Ameto.Storage.Tests;

/// <summary>
/// A TRACEQL CONDITION ON A SPAN'S EVENTS AND ON THE TEXT OF ITS STATUS (<see cref="SpanMorePredicate"/>): how it is written, and of which spans it is
/// true. That a store finds the same spans by it wherever they lie is held where its other answers are: <see cref="TraceEngineTests"/> asks the
/// questions of <see cref="SpanQuestions"/>, and <see cref="SpanColumnFilterTests"/> a page.
/// </summary>
public sealed class SpanMoreFilterTests
{
    // ── How it is written ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("statusMessage = \"x\"",                       SpanMoreField.StatusText,     "statusMessage")]
    [InlineData("STATUSmessage = \"x\"",                       SpanMoreField.StatusText,     "statusMessage")]
    [InlineData("event:name = \"x\"",                          SpanMoreField.EventName,      "event:name")]
    [InlineData("event.name = \"x\"",                          SpanMoreField.EventName,      "event:name")]
    [InlineData("Event:Name=\"x\"",                            SpanMoreField.EventName,      "event:name")]
    [InlineData("event.exception.type = \"x\"",                SpanMoreField.EventAttribute, "exception.type")]
    [InlineData("EVENT.Exception.Type = \"x\"",                SpanMoreField.EventAttribute, "Exception.Type")]       // a key has a case of its own
    [InlineData("event.retry-after > 5",                       SpanMoreField.EventAttribute, "retry-after")]
    [InlineData("event.name.first = x",                        SpanMoreField.EventAttribute, "name.first")]
    [InlineData("event.0 = 1",                                 SpanMoreField.EventAttribute, "0")]
    [InlineData("event._ = 1",                                 SpanMoreField.EventAttribute, "_")]
    [InlineData("event._retry-after = 1",                      SpanMoreField.EventAttribute, "_retry-after")]
    [InlineData("event.-x = 1",                                SpanMoreField.EventAttribute, "-x")]
    public void It_names_what_it_asks_about(string condition, SpanMoreField field, string key)
    {
        var asked = Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {condition} }}"));
        Assert.Equal((field, key), (asked.Field, Assert.IsType<AttributePredicate>(asked.Asked).Key));
        Assert.Equal(field == SpanMoreField.EventAttribute ? "event." + key : key, asked.Name);

        // And the value behind it is read as an attribute's.
        string name = condition[..condition.IndexOfAny([' ', '='])];
        Assert.True(Assert.IsType<AttributePresencePredicate>(Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {name} != nil }}")).Asked).Present);
        Assert.False(Assert.IsType<AttributePresencePredicate>(Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {name} = NIL }}")).Asked).Present);
        Assert.True(Assert.IsType<RegexPredicate>(Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {name} !~ \"a.*\" }}")).Asked).Negated);
        Assert.Equal(TraceQLOp.Neq, Assert.IsType<AttributePredicate>(Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {name} !~ \"a\" }}")).Asked).Op);
        Assert.Equal("nil", Assert.IsType<AttributePredicate>(Assert.IsType<SpanMorePredicate>(TraceQLParser.Parse($"{{ {name} = \"nil\" }}")).Asked).Value.StringVal);
    }

    /// <summary>A leading dot is an attribute of the span whatever the key is, and so is any other word.</summary>
    [Theory]
    [InlineData("event = 1",           "event")]
    [InlineData("events.x = 1",        "events.x")]
    [InlineData("my_event.x = 1",      "my_event.x")]
    [InlineData("event_x = 1",         "event_x")]
    [InlineData("status.message = 1",  "status.message")]
    [InlineData(".event.x = 1",        "event.x")]
    [InlineData(".event.name = 1",     "event.name")]
    [InlineData(".statusMessage = 1",  "statusMessage")]
    public void An_attribute_of_the_span_stays_one(string condition, string key) =>
        Assert.Equal(key, Assert.IsType<AttributePredicate>(TraceQLParser.Parse($"{{ {condition} }}")).Key);

    [Theory]
    [InlineData("event:timeSinceStart > 1s",        "'event:timeSinceStart' cannot be asked of an event: event:name is its name, and an attribute of it is written with a dot, as in event.exception.type")]
    [InlineData("event:name.x = 1",                 "'event:name.x' cannot be asked of an event")]
    [InlineData("event.exception.type > nil",       "ask 'event.exception.type = nil' for absent")]
    [InlineData("statusMessage < nil",              "ask 'statusMessage = nil' for absent")]
    [InlineData("event.exception.type =~ \"\\b\"",  "backspace")]
    [InlineData("event:name =~ \"(\"",              "(")]
    [InlineData("event: = 1",                       "':'")]
    [InlineData("event. = 1",                       "")]
    [InlineData("event . x = 1",                    "")]
    [InlineData("event : name = 1",                 "':'")]
    [InlineData("service:name = 1",                 "':'")]                                                         // no other word has a colon
    [InlineData("event.x",                          "")]
    public void What_it_cannot_be_is_refused_in_words(string condition, string says) =>
        Assert.Contains(says, Assert.Throws<TraceQLException>(() => TraceQLParser.Parse($"{{ {condition} }}")).Message);

    /// <summary>An event is no one value of a span: there may be many.</summary>
    [Theory]
    [InlineData("event:name")]
    [InlineData("event.exception.type")]
    [InlineData("statusMessage")]
    public void Spans_are_not_grouped_by_it(string key)
    {
        Assert.Contains($"Spans are not grouped by '{key}'", Assert.Throws<TraceQLException>(() => SpanGroupKey.Parse(key)).Message);
        Assert.Equal(key.Replace(':', '.'), SpanGroupKey.Parse("." + key.Replace(':', '.')).Attribute);                     // an attribute of that name is
    }

    // ── Of which spans it is true ─────────────────────────────────────────────

    private static readonly SpanMoreSample Failed = new()
    {
        Status = "The bank did not answer",
        Events =
        [
            new(10, "exception", ("exception.type", "System.TimeoutException"), ("exception.message", "No answer in 280 ms"), ("attempt", 2)),
            new(20, "retry", ("attempt", 3), ("wait", 0.5), ("last", false), ("of", null), ("hosts", new object?[] { "a", "b" })),
            new(null, "exception", ("exception.type", "System.IO.IOException"), ("attempt", "4")),
        ],
    };

    private static SpanRecord Span(byte[] more, bool attributes = true) => new()
    {
        TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "pay", ServiceName = "payments", Status = SpanStatusCode.Error, MoreBytes = more,
        AttributesBytes = attributes ? new byte[] { 0x81, 0xA1, (byte)'x', 0xA3, (byte)'y', (byte)'e', (byte)'s' } : default,
    };

    /// <summary>The answer, asked as a store asks it and of the condition alone.</summary>
    private static bool? Ask(string filter, byte[] more)
    {
        var predicate = TraceQLParser.Parse($"{{ {filter} }}");
        bool? answer  = predicate.Evaluate(Span(more));
        Assert.Equal(answer, new SpanPredicateEvaluator(predicate).Evaluate(Span(more)));
        Assert.Equal(answer is null ? null : !answer, new SpanPredicateEvaluator(new NotPredicate(predicate)).Evaluate(Span(more)));
        if (!filter.StartsWith(".x ")) Assert.Equal(answer, new SpanPredicateEvaluator(predicate).Evaluate(Span(more, attributes: false)));
        return answer;
    }

    [Theory]
    // One event is enough; of which, nobody asks.
    [InlineData("event.exception.type = \"System.TimeoutException\"",  true)]
    [InlineData("event.exception.type = \"system.timeoutEXCEPTION\"",  true)]                                       // as an attribute is compared
    [InlineData("event.exception.type = \"System.IO.IOException\"",    true)]
    [InlineData("event.exception.type = \"System.Exception\"",         false)]
    [InlineData("event.exception.type =~ \".*timeout.*\"",             true)]
    [InlineData("event.exception.type =~ \"timeout\"",                 false)]                                      // the whole of it
    [InlineData("event.exception.type =~ \".*Argument.*\"",            false)]
    // != and !~ are true when no event has it.
    [InlineData("event.exception.type != \"System.TimeoutException\"", false)]
    [InlineData("event.exception.type != \"System.IO.IOException\"",   false)]
    [InlineData("event.exception.type != \"System.Exception\"",        true)]
    [InlineData("event.exception.type !~ \".*Timeout.*\"",             false)]
    [InlineData("event.exception.type !~ \".*IO.*\"",                  false)]
    [InlineData("event.exception.type !~ \".*Argument.*\"",            true)]
    // Numbers, with a text that reads as one; the events without the key have no say.
    [InlineData("event.attempt > 3",       true)]
    [InlineData("event.attempt > 4",       false)]
    [InlineData("event.attempt < 3",       true)]
    [InlineData("event.attempt = 3",       true)]
    [InlineData("event.attempt != 3",      false)]
    [InlineData("event.attempt != 9",      true)]
    [InlineData("event.attempt = \"2\"",   true)]
    [InlineData("event.wait >= 0.5",       true)]
    [InlineData("event.last = false",      true)]
    // What has no value to compare cannot answer, and an absent key no more.
    [InlineData("event.of = 1",            null)]
    [InlineData("event.hosts = \"a\"",     null)]
    [InlineData("event.hosts =~ \"a.*\"",  null)]
    [InlineData("event.nobody = 1",        null)]
    [InlineData("event.nobody != 1",       null)]
    [InlineData("event.nobody !~ \"a.*\"", null)]
    [InlineData("event.Attempt = 3",       null)]
    // Only nil asks for that.
    [InlineData("event.of = nil",          true)]
    [InlineData("event.hosts != nil",      false)]
    [InlineData("event.nobody = nil",      true)]
    [InlineData("event.nobody != nil",     false)]
    [InlineData("event.wait != nil",       true)]
    [InlineData("event.wait = nil",        false)]
    // The names of the events, and the text of the status.
    [InlineData("event:name = \"Exception\"",                 true)]
    [InlineData("event.name = \"retry\"",                     true)]
    [InlineData("event:name = \"log\"",                       false)]
    [InlineData("event:name != \"retry\"",                    false)]
    [InlineData("event:name != \"log\"",                      true)]
    [InlineData("event:name =~ \"re.*\"",                     true)]
    [InlineData("event:name = nil",                           false)]
    [InlineData("event:name != nil",                          true)]
    [InlineData("statusMessage = \"the bank did not answer\"", true)]
    [InlineData("statusMessage != \"the bank did not answer\"", false)]
    [InlineData("statusMessage = \"the bank\"",               false)]
    [InlineData("statusMessage =~ \"The bank.*\"",            true)]
    [InlineData("statusMessage !~ \"The bank.*\"",            false)]
    [InlineData("statusMessage > \"The a\"",                  true)]
    [InlineData("statusMessage != nil",                       true)]
    [InlineData("statusMessage = nil",                        false)]
    // Each condition is asked by itself: no one event was the second attempt and the third.
    [InlineData("event.exception.type = \"System.TimeoutException\" && event.attempt = 3", true)]
    [InlineData("event.exception.type = \"System.Exception\" || event.attempt = 3",        true)]
    [InlineData("event.nobody = 1 && event.attempt = 9",                                   false)]
    [InlineData("event.nobody = 1 && status = error",                                      null)]
    [InlineData(".x = yes && event.attempt = 3 && service = payments",                     true)]
    [InlineData(".x = no && event.attempt = 3",                                            false)]
    public void One_event_is_enough_and_to_have_none_takes_all(string filter, bool? expected) => Assert.Equal(expected, Ask(filter, Failed.Bytes()));

    /// <summary>A span with none of it, with a part of it, or with bytes nobody can read.</summary>
    [Fact]
    public void What_is_not_there_answers_nothing_but_the_test_for_nil()
    {
        byte[][] nothing = [[], [0xC1], [0x91, 0xC0], [0x93, 0xC0, 0x90, 0x90], Failed.Bytes()[..40], new SpanMoreSample { Links = { new(new TraceId(1, 1), new SpanId(1)) }, LeftOutEvents = 4 }.Bytes()];
        foreach (byte[] more in nothing)
            foreach (string name in new[] { "event.attempt", "event:name", "statusMessage" })
            {
                foreach (string comparison in new[] { "= 2", "!= 2", "> 1", "= \"exception\"", "=~ \".*\"", "!~ \"a.*\"" }) Assert.Null(Ask($"{name} {comparison}", more));
                Assert.True(Ask($"{name} = nil", more));
                Assert.False(Ask($"{name} != nil", more));
            }

        byte[] status = new SpanMoreSample { Status = "no answer" }.Bytes();
        Assert.True(Ask("statusMessage = \"no answer\" && event:name = nil", status));
        Assert.Null(Ask("event.attempt != 2", status));

        // An event is there without a name or an attribute as well.
        byte[] bare = new SpanMoreSample { Events = { new Event(5, "") } }.Bytes();
        Assert.True(Ask("event:name != nil && event:name = \"\" && event.attempt = nil && statusMessage = nil", bare));
        Assert.Null(Ask("statusMessage = \"\"", bare));
    }

    /// <summary>The last of two values under one key is the one a filter finds, in an event as in a span, and a list hides nothing beside it.</summary>
    [Fact]
    public void An_event_is_read_as_a_span_is()
    {
        byte[] more = new SpanMoreSample { Events = { new Event(1, "a", ("n", 1), ("list", new object?[] { 1 }), ("n", 2)), new Event(1, "b", ("n", 7), ("n", null)) } }.Bytes();
        Assert.True(Ask("event.n = 2", more));
        Assert.False(Ask("event.n = 1", more));
        Assert.False(Ask("event.n = 7", more));
    }

    // ── What a store is told of it ────────────────────────────────────────────

    [Theory]
    [InlineData("event.a = 1",                                     true,  false)]
    [InlineData("statusMessage != nil",                            true,  false)]
    [InlineData("duration > 1s && (status = error || !(event:name = a))", true, false)]
    [InlineData(".a = 1 && event.a = 1",                           true,  true)]
    [InlineData(".a = 1 || name = b",                              false, true)]
    [InlineData("name = b",                                        false, false)]
    public void A_store_hands_over_what_a_filter_looks_at_and_no_more(string filter, bool more, bool attributes)
    {
        var evaluator = new SpanPredicateEvaluator(TraceQLParser.Parse($"{{ {filter} }}"));
        Assert.Equal((more, attributes), (evaluator.LooksAtMore, evaluator.LooksAtAttributes));
    }

    /// <summary>A pattern over events has the clock every other has: all the matches of a query are timed together.</summary>
    [Fact]
    public void The_matches_over_events_are_timed()
    {
        var predicate = TraceQLParser.Parse("{ status = error && !(event.exception.type =~ \".*Argument.*\") }");
        var budget    = new TraceQLMatchBudget(TimeSpan.FromMinutes(1), TimeProvider.System);
        Assert.True(new SpanPredicateEvaluator(predicate, budget).Evaluate(Span(Failed.Bytes())));
        Assert.Equal(2, budget.MatchesForTest);
        Assert.Throws<TraceQLException>(() => new SpanPredicateEvaluator(predicate, new TraceQLMatchBudget(TimeSpan.Zero, TimeProvider.System)).Evaluate(Span(Failed.Bytes())));
        Assert.Null(new SpanPredicateEvaluator(TraceQLParser.Parse("{ event.a = 1 }")).Budget);
    }

    [Fact]
    public void Asking_allocates_nothing()
    {
        var evaluator = new SpanPredicateEvaluator(TraceQLParser.Parse("{ event.exception.type = \"System.Exception\" || event.attempt > 9 || event:name = log || statusMessage = other || event.of != nil }"));
        var span      = Span(Failed.Bytes());
        Assert.False(evaluator.Evaluate(span));
        long fewest = AllocationWindows.Measure(below: 1, _ =>
        {
            for (int i = 0; i < 200; i++) evaluator.Evaluate(span);
        }).Fewest;
        Assert.Equal(0, fewest);
    }
}
