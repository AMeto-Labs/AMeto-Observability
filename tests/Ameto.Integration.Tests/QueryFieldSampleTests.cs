using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Server;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>The fields the Query page lists: each is written so that a query reads it back as the same field.</summary>
public sealed class QueryFieldSampleTests
{
    private static LogEvent Event(params (string Key, object? Value)[] props) => new()
    {
        Id              = new EventId(0u, 1u),
        Timestamp       = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero),
        Level           = LogLevel.Information,
        MessageTemplate = "evt",
        Properties      = props.ToDictionary(p => p.Key, p => p.Value),
    };

    private static List<QueryField> Fields(params LogEvent[] events)
    {
        var sample = new QueryFieldSample();
        foreach (var ev in events) sample.Add(ev);
        return sample.ToList();
    }

    private static Dictionary<string, object?> Map(string key, object? value) => new() { [key] = value };

    [Theory]
    [InlineData("Elapsed", "Elapsed")]
    [InlineData("1", "@Properties['1']")]
    [InlineData("user-id", "@Properties['user-id']")]
    [InlineData("http.request.method", "@Properties['http.request.method']")]
    [InlineData("it's a \\ path", "@Properties['it''s a \\\\ path']")]
    [InlineData("$type", "@Properties['$type']")]
    [InlineData("Имя", "@Properties['Имя']")]
    [InlineData("@Properties", "@Properties['@Properties']")]
    [InlineData("contains", "@Properties['contains']")]
    [InlineData("select", null)]
    [InlineData("from", null)]
    [InlineData("where", null)]
    [InlineData("first", null)]
    [InlineData("limit", null)]
    [InlineData("null", null)]
    [InlineData("is", null)]
    [InlineData("not", null)]
    public void A_name_is_read_back_as_itself(string name, string? spelled)
    {
        var top    = Assert.Single(Fields(Event((name, "v-top"))));
        var nested = Assert.Single(Fields(Event(("Order", Map(name, "v-nested")))));
        if (spelled is not null) Assert.Equal(spelled, top.Path);

        foreach (var (path, value, ev) in new[] { (top.Path, "v-top", Event((name, "v-top"))), (nested.Path, "v-nested", Event(("Order", Map(name, "v-nested")))) })
        {
            // As a column, and as a condition.
            var column = AggregationParser.ParseStatement($"select {path}, @t from events").Rows!.Columns[0];
            Assert.Equal(SelectColumnKind.Property, column.Kind);
            Assert.True(CompiledFilter.Compile($"{path} = '{value}'").Matches(ev), path);
        }
    }

    [Fact]
    public void A_property_a_query_cannot_ask_for_is_not_offered() =>
        Assert.Equal(["Order.Message", "Region"], Fields(Event(
            ("Message", "x"), ("Id", 5), ("Level", "x"), ("service.name", "x"), ("Region", "eu"), ("Order", Map("Message", "y")))).Select(f => f.Path).Order());

    [Fact]
    public void The_share_is_of_events_and_the_type_is_what_most_of_them_have()
    {
        var fields = Fields(
            Event(("N", 1), ("Items", new object[] { 1, 2 }), ("At", DateTimeOffset.UnixEpoch), ("Ok", true)),
            Event(("N", 2.5), ("Items", new object[] { 1 })),
            Event(("N", "none")),
            Event(("Gone", null)));

        Assert.Equal(["N", "Items", "At", "Ok"], fields.Select(f => f.Path));
        Assert.Equal(["number", "list", "time", "bool"], fields.Select(f => f.Type));
        Assert.Equal([0.75, 0.5, 0.25, 0.25], fields.Select(f => f.Share));
    }

    [Fact]
    public void A_text_that_holds_documents_says_so_with_a_few_that_differ()
    {
        var fields = Fields(
            Event(("Body", "<Inquiry Type='Account'><A>1</A></Inquiry>"), ("Payload", """{"id":1}"""), ("Note", "a < b")),
            Event(("Body", "<Inquiry Type='Account'><A>2</A></Inquiry>"), ("Payload", """[{"id":1}]"""), ("Note", "[urgent] call")),
            Event(("Body", "<Reply><Code>00</Code></Reply>"), ("Payload", """{"id":2}"""), ("Note", "{0} of {1}")));

        var body = Assert.Single(fields, f => f.Path == "Body");
        Assert.Equal("xml", body.Document);
        Assert.Equal(["<Inquiry Type='Account'><A>1</A></Inquiry>", "<Reply><Code>00</Code></Reply>"], body.Samples);
        Assert.Equal("json", Assert.Single(fields, f => f.Path == "Payload").Document);
        var note = Assert.Single(fields, f => f.Path == "Note");
        Assert.Null(note.Document);
        Assert.Null(note.Samples);
    }

    [Fact]
    public void The_samples_have_a_bound_however_many_fields_hold_documents()
    {
        var sample = new QueryFieldSample();
        for (int e = 0; e < 40; e++)
            sample.Add(Event([.. Enumerable.Range(0, 50).Select(f => ($"F{f}", (object?)$"<D{e}x{f}>{new string('x', 15_000)}</D{e}x{f}>"))]));

        long total = sample.ToList().Sum(f => f.Samples?.Sum(s => (long)s.Length) ?? 0);
        Assert.InRange(total, 512 * 1024, 1024 * 1024);
    }
}
