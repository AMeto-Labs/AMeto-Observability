using System.Text;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query.Filtering;

namespace Ameto.Integration.Tests;

/// <summary>
/// The text of a query the AI keeps for people (<see cref="KeptQuery"/>): that nothing but a condition of it is changed, that it
/// says what was judged, and that the AI reads no value in it an answer would hide. None needs a host.
/// </summary>
public sealed class McpKeptQueryTests
{
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("a secret for tests, thirty-two b.");

    private const string Card = "4111111111111111";

    private static McpMaskRule Rule(string field, MaskAction action = MaskAction.Hash, params string[] services) =>
        new() { Id = Guid.NewGuid().ToString("N"), Field = field, Action = action, Services = services };

    private readonly TokenVault _vault = new();

    private MaskingPolicy Policy(params McpMaskRule[] rules) => new(McpMaskingMode.Standard, rules, MaskDetectors.All, Secret, _vault);

    private MaskingPolicy Strict(params McpMaskRule[] rules) => new(McpMaskingMode.Strict, rules, MaskDetectors.All, Secret, _vault);

    private static McpProfile Profile(params string[] services) => new() { Id = "a", Name = "a", KeyHash = "", Services = services };

    private string Keep(string query, MaskingPolicy logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var kept = KeptQuery.Keep(query, logs, traces, _vault, profile);
        Assert.True(kept.Error is null, $"{query}\n{kept.Error}");
        return kept.Text!;
    }

    private (string Error, RefusalKind Kind) Refusal(string query, MaskingPolicy logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var kept = KeptQuery.Keep(query, logs, traces, _vault, profile);
        Assert.True(kept.Error is not null, $"kept as: {kept.Text}");
        Assert.Null(kept.Text);
        return (kept.Error!, kept.Kind);
    }

    private static string Show(string kept, MaskingPolicy logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var (text, why) = KeptQuery.Show(kept, logs, traces, profile, new MaskStats());
        Assert.True(why is null, why);
        return text!;
    }

    // ── As it was written ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("select @t, @l, @mt from events where @l = 'Error' limit 20")]
    [InlineData("select count(*)\nwhere   @l in ['Error','Fatal']   and StatusCode>=500\ngroup by @service\nlimit 7")]
    [InlineData("select @tr,\n       first(Body where has(Url)) as 'the request',\n       p95(Elapsed) as ms\nfrom events\nwhere UserId is not null and Tenant is null\ngroup by @tr\norder by ms desc, @tr")]
    [InlineData("select count(where @l = 'Error') as errors, count(*) from stream group by @service order by count(where @l = 'Error') desc")]
    [InlineData("select fromJson(Body).order.id as orderId, fromXml(Body, '/Reply/Code') from events where fromJson(Body).items[0].sku in ['A-1'] order by orderId")]
    [InlineData("select @t, ['1'].ServiceId, Where['x'] from events where @tr in (select @tr where ['1'].ServiceId = 9) and not (A = 1 or B like 'x%')")]
    [InlineData("select sum(Elapsed), count(*)")]
    public void AQueryWithNothingToChange_IsKeptLetterForLetter(string query) =>
        Assert.Equal(query, Keep("  " + query + "\n", Policy(Rule("CardNumber")), Profile()));

    [Fact]
    public void PlainWords_BecomeTheConditionTheSearchRan()
    {
        string kept = Keep("select @t, @mt from events where timeout limit 5", Policy(), Profile());
        Assert.Equal("select @t, @mt from events where ci_contains(@mt, 'timeout') or ci_contains(@x.message, 'timeout') or ci_contains(@x.type, 'timeout') limit 5", kept);
        Assert.Equal(kept, Keep(kept, Policy(), Profile()));
    }

    // ── The services a profile reads ──────────────────────────────────────────

    [Theory]
    [InlineData("select count(*)", "select count(*) where @service in ['pay', 'orders']")]
    [InlineData("select count(*) from events group by @l limit 5", "select count(*) from events where @service in ['pay', 'orders'] group by @l limit 5")]
    [InlineData("select count(*)\nfrom events\ngroup by @l", "select count(*)\nfrom events\nwhere @service in ['pay', 'orders']\ngroup by @l")]
    [InlineData("select count(*)\nfrom events", "select count(*)\nfrom events\nwhere @service in ['pay', 'orders']")]
    [InlineData("select @t from events where A = 1 or B = 2", "select @t from events where (A = 1 or B = 2) and @service in ['pay', 'orders']")]
    [InlineData("select @t from events where @service = 'pay' or B = 2", "select @t from events where (@service = 'pay' or B = 2) and @service in ['pay', 'orders']")]
    [InlineData("select @t from events where not @service = 'pay'", "select @t from events where not @service = 'pay' and @service in ['pay', 'orders']")]
    [InlineData("select @t from events where @service != 'pay'", "select @t from events where @service != 'pay' and @service in ['pay', 'orders']")]
    [InlineData("select @t from events where @tr in (select @tr where A = 1) and @service = 'pay'",
                "select @t from events where @tr in (select @tr from events where A = 1 and @service in ['pay', 'orders']) and @service = 'pay'")]
    public void AProfileLimitedToServices_KeepsAQueryOfThose(string query, string kept)
    {
        var profile = Profile("pay", "orders");
        Assert.Equal(kept, Keep(query, Policy(), profile));
        // Kept once more it is not limited once more.
        Assert.Equal(kept, Keep(kept, Policy(), profile));
    }

    [Theory]
    [InlineData("select @t from events where @service = 'pay' and A = 1")]
    [InlineData("select @t from events where A = 1 and @service in ['orders', 'PAY'] limit 3")]
    [InlineData("select @t from events where @service = 'pay' or @service = 'orders' and A = 1")]
    public void AQueryThatNamesThemItself_IsLeftAsItIs(string query) =>
        Assert.Equal(query, Keep(query, Policy(), Profile("pay", "orders")));

    [Theory]
    [InlineData("select @t from events where @service = 'gateway'")]
    [InlineData("select @t from events where service.name = 'gateway' and A = 1")]
    [InlineData("select @t from events where A = 1 or @service in ['pay', 'gateway']")]
    [InlineData("select count(where @service = 'gateway') from events")]
    [InlineData("select @t from events where @tr in (select @tr where @service = 'gateway')")]
    public void AServiceTheProfileDoesNotSee_IsSaidToBeOne(string query)
    {
        var (error, kind) = Refusal(query, Policy(), Profile("pay", "orders"));
        Assert.Equal(RefusalKind.Scope, kind);
        Assert.Equal("This profile reads pay and orders, and the query asks for @service = 'gateway'. Ask for one of those, or leave @service out.", error);
        Assert.Equal(query, Keep(query, Policy(), Profile()));
    }

    // ── Values that are hidden ────────────────────────────────────────────────

    [Theory]
    [InlineData("select @t from events where CardNumber = 'TOKEN' limit 5")]
    [InlineData("select @t from events where A = 1 and CardNumber in ['TOKEN']")]
    [InlineData("select count(where CardNumber != 'TOKEN') as n, count(*) from events where @l = 'Error' group by @service order by n")]
    [InlineData("select count(where CardNumber = 'TOKEN'), count(*) from events group by @service order by count(where CardNumber = 'TOKEN') desc")]
    [InlineData("select @t from events where @tr in (select @tr from events where CardNumber = 'TOKEN')")]
    public void AToken_IsKeptAsItsValue_AndReadBackAsTheToken(string query)
    {
        var    policy = Policy(Rule("CardNumber"));
        string asked  = query.Replace("TOKEN", policy.TokenOfText(Card, isNumber: false));
        string kept   = Keep(asked, policy, Profile());
        Assert.Equal(query.Replace("TOKEN", Card), kept);
        Assert.Equal(asked, Show(kept, policy, Profile()));
    }

    [Fact]
    public void ANumberBehindAToken_IsANumberAgain()
    {
        var    policy = Policy(Rule("MerchantId"));
        string token  = policy.TokenOfText("6456116363", isNumber: true);
        string kept   = Keep($"select @t from events where MerchantId = '{token}'", policy, Profile());
        Assert.Equal("select @t from events where MerchantId = 6456116363", kept);
        Assert.Equal($"select @t from events where MerchantId = '{token}'", Show(kept, policy, Profile()));
    }

    /// <summary>A value is put into the tree and not into the text: whatever is in it, it stays one value.</summary>
    [Theory]
    [InlineData("x' or has(@t) or 'a' = '")]
    [InlineData("x\\")]
    [InlineData("x') group by @service limit 1 --")]
    [InlineData("line\nbreak 'and' \\' more")]
    public void AValueWithTheLanguageInIt_StaysAValue(string value)
    {
        var    policy = Policy(Rule("Secret"));
        string token  = policy.TokenOfText(value, isNumber: false);
        string kept   = Keep($"select @t from events where Secret = '{token}' limit 9", policy, Profile("pay"));

        var query = AggregationParser.ParseStatement(kept);
        Assert.Equal(9, query.Rows!.Limit);
        var and = Assert.IsType<AndNode>(FilterParser.Parse(query.FilterText));
        Assert.Equal(("Secret", value), (Assert.IsType<CompareNode>(and.Left).Property, Assert.IsType<CompareNode>(and.Left).Value));
        Assert.Equal(("@service", "pay"), (Assert.IsType<CompareNode>(and.Right).Property, Assert.IsType<CompareNode>(and.Right).Value));
        Assert.DoesNotContain("group", Show(kept, policy, Profile("pay")));
    }

    /// <summary>What <c>logs_query</c> would not run is not kept, and it is said why in the same words.</summary>
    [Theory]
    [InlineData("select @t from events where CardNumber like '4111%'")]
    [InlineData("select @t from events where CardNumber > 'TOKEN'")]
    [InlineData("select @t from events where Elapsed = 'TOKEN'")]
    [InlineData("select @t from events where @mt = 'TOKEN'")]
    [InlineData("select @t from events where CardNumber = 'h:000000a00000'")]
    [InlineData("select max(CardNumber) from events")]
    [InlineData("select @t, CardNumber from events order by CardNumber")]
    [InlineData("select count(where CardNumber like '4%') from events")]
    [InlineData("select * from events")]
    [InlineData("from events")]
    [InlineData("select @name from spans")]
    [InlineData("select @t from events where @tr in (select @tr from spans)")]
    [InlineData("select @t from metrics")]
    [InlineData("select @t from events where")]
    [InlineData("@l = 'Error'")]
    [InlineData("")]
    public void WhatASearchRefuses_IsNotKept(string query)
    {
        var policy = Policy(Rule("CardNumber"));
        query = query.Replace("TOKEN", policy.TokenOfText("somebody", isNumber: false));
        var (error, kind) = Refusal(query, policy, Profile());
        var ran = QueryGuard.Prepare(query, policy, _vault, Profile(), 100);
        Assert.Equal((ran.Error, ran.Kind), (error, kind));
    }

    [Fact]
    public void AValueTypedIn_IsHiddenFromTheAIAsAnAnswerHidesIt()
    {
        var logs = Policy(Rule("CardNumber"), Rule("Pan", MaskAction.KeepLast4), Rule("Pin"), Rule("Note", MaskAction.Keep), Rule("Iin", MaskAction.Hash, "pay"));
        string kept = Keep(
            $"select @t, count(where Email = 'somebody@example.com') as 'for somebody@example.com' from events where CardNumber = '{Card}' and Pan = 5500005555555559 " +
            $"and Other = '{Card}' and Note = '{Card}' and fromJson(Body).Pin = '7788' and fromXml(Body, '/a/Pin') != '7789' and Iin = '123' and Elapsed > 2000 and @service = 'pay' group by @t",
            logs, Profile());

        string shown = Show(kept, logs, Profile());
        foreach (string value in new[] { "somebody", "5500005555555559", "'7788'", "'7789'", "'123'" }) Assert.DoesNotContain(value, shown);
        Assert.Equal(1, shown.Split(Card).Length - 1);   // the field a rule keeps as stored
        Assert.Contains($"Note = '{Card}'", shown);
        Assert.Contains("Elapsed > 2000 and @service = 'pay'", shown);
        // To a profile that reads only where the rule does not hide it, it is shown.
        Assert.Contains("'123'", Show(Keep("select @t from events where Iin = '123'", logs, Profile("orders")), logs, Profile("orders")));
    }

    [Fact]
    public void ARuleNewerThanTheQuery_HidesInItToo()
    {
        string kept  = Keep("select @t from events where Customer like 'Ann%' and regexMatch(City, 'Al[a-z]+')", Policy(), Profile());
        string shown = Show(kept, Policy(Rule("Customer"), Rule("City")), Profile());
        Assert.DoesNotContain("Ann", shown);
        Assert.DoesNotContain("Al[", shown);
        Assert.DoesNotContain("Ann", Show(kept, Strict(), Profile()));
    }

    [Fact]
    public void AProfileThatSeesLessThanItDid_IsNotShownTheText()
    {
        var policy = Policy();
        string gateway = Keep("select @t from events where @service = 'gateway'", policy, Profile());
        Assert.Equal((null, "it asks for a service this profile does not see"), KeptQuery.Show(gateway, policy, null, Profile("pay"), new MaskStats()));

        string spans = Keep("select @name from spans", policy, Profile(), traces: policy);
        Assert.Equal("select @name from spans", Show(spans, policy, Profile(), traces: policy));
        Assert.Equal((null, "it reads spans, and this profile does not"), KeptQuery.Show(spans, policy, null, Profile(), new MaskStats()));
        Assert.Equal((null, "it cannot be read any more"), KeptQuery.Show("select nothing of this(", policy, null, Profile(), new MaskStats()));
    }

    [Fact]
    public void OfSpansAndOfBoth_ByTheRulesOfEach()
    {
        MaskingPolicy logs = Policy(Rule("InLogs")), traces = new(McpMaskingMode.Standard, [Rule("InSpans")], MaskDetectors.All, Secret, _vault, McpSignals.Traces);
        string kept = Keep(
            "select @t, @service from events, spans where InLogs = 'a-secret' and InSpans = 'b-secret' and Shown = 'c' and @tr in (select @tr from spans where InSpans = 'd-secret' and InLogs = 'e')",
            logs, Profile("pay"), traces);
        Assert.Contains("@service = 'pay'", kept);
        string shown = Show(kept, logs, Profile("pay"), traces);
        Assert.DoesNotContain("secret", shown);
        Assert.Contains("Shown = 'c'", shown);
        Assert.Contains("InLogs = 'e'", shown);
    }

    [Fact]
    public void AQueryTooLongForThePage_IsNotKept()
    {
        var profile = Profile([.. Enumerable.Range(0, 100).Select(static n => $"{n}-{new string('s', 100)}")]);
        var (error, kind) = Refusal("select count(*)", Policy(), profile);
        Assert.Equal(RefusalKind.Input, kind);
        Assert.Contains("at most 8000", error);
    }
}
