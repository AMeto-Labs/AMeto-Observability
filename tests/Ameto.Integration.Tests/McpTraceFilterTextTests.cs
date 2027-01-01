using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Tracing.TraceQL;

namespace Ameto.Integration.Tests;

/// <summary>
/// The text of a TraceQL filter that is kept in a rule: it says what was judged and no more, whoever reads it later.
/// </summary>
public sealed class McpTraceFilterTextTests
{
    private const string Card = "4111111111111111";

    private readonly TokenVault    _vault = new();
    private readonly MaskingPolicy _policy;

    public McpTraceFilterTextTests() => _policy = new MaskingPolicy(McpMaskingMode.Standard,
        [new McpMaskRule { Id = "r1", Field = "card.number", Action = MaskAction.Hash, Signals = McpSignals.All }], MaskDetectors.All, new byte[32], _vault, McpSignals.Traces);

    private static McpProfile Profile(params string[] services) => new() { Id = "p", Name = "p", KeyHash = "k", Services = services };

    private KeptQuery.Kept Keep(string? filter, params string[] services) => TraceGuard.Keep(filter, _policy, _vault, Profile(services));

    private string Token(string value)
    {
        string shown = Convert.ToString(_policy.MaskValue(_policy.PlaceOf("card.number", []), value, new MaskStats()))!;
        Assert.True(MaskToken.TryParse(shown, out _), shown);
        return shown;
    }

    public static TheoryData<string> Filters => new(
        "{ service = \"pay\" }",
        "{ service != \"pay\" && name = \"POST /pay\" }",
        "{ name =~ \"/orders/\\\\d+\" || name !~ `GET .*` }",
        "{ status = error && kind = server }",
        "{ duration > 1.5s && duration <= 20ms && duration != 7ns }",
        "{ nestedSetParent < 0 }",
        "{ nestedSetParent >= 0 && !(status = ok) }",
        "{ .http.status_code >= 500 }",
        "{ http.status_code = 500 }",
        "{ .http.status_code = \"500\" }",
        "{ .http.status_code = nil || .db.system != nil }",
        "{ .shop.amount > 2.5 && .shop.amount < 1e21 && .shop.amount != -3 }",
        "{ .shop.open = true && .shop.state = closed }",
        "{ .note = \"a \\\"quoted\\\" \\\\ word\" }",
        "{ (status = error || status = unset) && (name = \"a\" || (name = \"b\" && kind = client)) }",
        "{ status = error || name = \"a\" || name = \"b\" }",
        "{ }");

    [Theory]
    [MemberData(nameof(Filters))]
    public void WhatIsWritten_ReadsBackAsTheSameFilter(string filter)
    {
        var tree = TraceQLParser.Parse(filter);
        string written = TraceFilterText.Write(tree)!;
        Assert.Equal(TraceFilterText.Spell(tree), TraceFilterText.Spell(TraceQLParser.Parse(written)));

        // And with a condition joined to it, whatever stands at its top.
        var scope  = new OrPredicate(new ServicePredicate(TraceQLOp.Eq, "pay"), new ServicePredicate(TraceQLOp.Eq, "ord\"ers"));
        if (tree is TruePredicate) return;
        string joined = TraceFilterText.Join(filter, tree, scope)!;
        Assert.Equal(TraceFilterText.Spell(new AndPredicate(tree, scope)), TraceFilterText.Spell(TraceQLParser.Parse(joined)));
    }

    [Fact]
    public void AFilter_KeepsItsWords_AndGetsTheServicesOfTheProfile()
    {
        Assert.Equal("{  status = error   &&   duration > 1000ms && service = \"pay\" }".Replace("{  ", "{ "), Keep("{  status = error   &&   duration > 1000ms }", "pay").Text);
        Assert.Equal("{ (status = error || kind = client) && (service = \"pay\" || service = \"orders\") }", Keep("{ status = error || kind = client }", "pay", "orders").Text);
        Assert.Equal("{ service = \"pay\" }", Keep(null, "pay").Text);
        Assert.Equal("{ service = \"pay\" }", Keep("{ }", "pay").Text);
        Assert.Equal("{ status = error && service != \"ameto-mcp\" }", Keep("{ status = error }").Text);

        // One that is of its services by itself is left alone.
        var own = Keep("{ service = \"pay\" && status = error }", "pay", "orders");
        Assert.Equal(("{ service = \"pay\" && status = error }", false), (own.Text, own.Narrowed));
        Assert.True(Keep("{ service = \"pay\" || status = error }", "pay", "orders").Narrowed);
        Assert.Equal("{ (service = \"pay\" || status = error) && service != \"ameto-mcp\" }", Keep("{ service = \"pay\" || status = error }").Text);
    }

    [Theory]
    [InlineData("{ service = \"gateway\" }")]
    [InlineData("{ status = error && (service = \"pay\" || service = \"gateway\") }")]
    public void AnotherService_IsRefusedByItsName(string filter)
    {
        var kept = Keep(filter, "pay");
        Assert.Null(kept.Text);
        Assert.Equal(RefusalKind.Scope, kept.Kind);
        Assert.Equal("This profile reads pay, and the filter asks for service = 'gateway'. Ask for that one, or leave service out.", kept.Error);
    }

    [Fact]
    public void AToken_IsItsValueInTheRule_AndATokenInWhatTheAIIsShown()
    {
        string token = Token(Card);
        var kept = Keep($"{{ .card.number = \"{token}\" && status = error }}", "pay");
        Assert.Equal($"{{ .card.number = \"{Card}\" && status = error && service = \"pay\" }}", kept.Text);
        Assert.Equal($"{{ .card.number = \"{token}\" && status = error && service = \"pay\" }}", kept.Asked);

    }

    [Fact]
    public void WhatASearchRefuses_ARuleIsNotKeptWith_InTheSameWords()
    {
        string token = Token("client-42");
        foreach (string filter in (string[])
        [
            $"{{ .note = \"{token}\" }}", "{ .card.number = \"h:000000000000\" }", "{ .card.number =~ \"4111.*\" }", "{ .card.number > 4 }", "{ status = }",
        ])
        {
            var search = TraceGuard.Prepare(filter, _policy, _vault, Profile("pay"), null);
            var kept   = Keep(filter, "pay");
            Assert.NotNull(search.Error);
            Assert.Equal((null, search.Error, search.Kind), (kept.Text, kept.Error, kept.Kind));
        }
    }

    [Theory]
    [InlineData("{ .card.number = \"4111111111111111\" && status = error }", "card.number = \"(hidden)\" && status = error")]
    [InlineData("{ .card.number =~ \"4111.*\" }", "card.number =~ \"(hidden)\"")]
    [InlineData("{ .note = \"card 4111111111111111\" || .amount > 5 }", "|| .amount > 5")]
    public void WhatAPersonTypedIn_IsHiddenAsInAnAnswer(string filter, string shown)
    {
        string text = TraceFilterText.Spell(TraceFilterText.Hide(TraceQLParser.Parse(filter), _policy, [], new MaskStats()));
        Assert.Contains(shown, text);
        Assert.DoesNotContain("4111", text);
    }
}
