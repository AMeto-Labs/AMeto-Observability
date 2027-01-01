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

    /// <summary>The same as the AI is shown it: with its tokens.</summary>
    private string Asked(string query, MaskingPolicy logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var kept = KeptQuery.Keep(query, logs, traces, _vault, profile);
        Assert.True(kept.Error is null, $"{query}\n{kept.Error}");
        return kept.Asked!;
    }

    private static string Show(string asked, MaskingPolicy logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var (text, why) = KeptQuery.Show(asked, logs, traces, profile, new MaskStats());
        Assert.True(why is null, why);
        return text!;
    }

    private static string? WhyNotShown(string asked, MaskingPolicy? logs, McpProfile profile, MaskingPolicy? traces = null)
    {
        var (text, why) = KeptQuery.Show(asked, logs, traces, profile, new MaskStats());
        Assert.Null(text);
        return why;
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
        Assert.Equal(asked, Show(Asked(asked, policy, Profile()), policy, Profile()));
    }

    [Fact]
    public void ANumberBehindAToken_IsANumberAgain()
    {
        var    policy = Policy(Rule("MerchantId"));
        string token  = policy.TokenOfText("6456116363", isNumber: true);
        string kept   = Keep($"select @t from events where MerchantId = '{token}'", policy, Profile());
        Assert.Equal("select @t from events where MerchantId = 6456116363", kept);
        string asked = Asked($"select @t from events where MerchantId = '{token}'", policy, Profile());
        Assert.Equal($"select @t from events where MerchantId = '{token}'", Show(asked, policy, Profile()));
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
        string shown = Show(Asked($"select @t from events where Secret = '{token}' limit 9", policy, Profile("pay")), policy, Profile("pay"));
        Assert.Equal($"select @t from events where Secret = '{token}' and @service = 'pay' limit 9", shown);
    }

    /// <summary>
    /// A value the AI typed in is not given back as its token: a list of all there can be would come back as the key to every
    /// token of the field. What an answer gave it stays, and only that.
    /// </summary>
    [Fact]
    public void ValuesMadeUp_AreNotTurnedIntoTokens()
    {
        var    policy = Policy(Rule("Pin"));
        string token  = policy.TokenOfText("4821", isNumber: false);
        string shown  = Show(Asked($"select count(where Pin = '4821') as 'h:0123456789ab', count(*) where Pin in ['4820', '4821', '{token}', 4822]", policy, Profile()), policy, Profile());
        Assert.Equal($"select count(where Pin = '(hidden)') as 'h:0123456789ab', count(*) where Pin in ['(hidden)', '(hidden)', '{token}', '(hidden)']", shown);

        // Nor is one a detector would find, in a condition or beside it.
        shown = Show(Asked($"select count(where Other = '{Card}') as 'card {Card}' from events where Note like '{Card}%'", policy, Profile()), policy, Profile());
        Assert.DoesNotContain("h:", shown);
        Assert.DoesNotContain(Card, shown);
    }

    /// <summary>
    /// What is shown in the place of a hidden value is not one. Written back, as an assistant that changes its own query does, it
    /// would be looked for as that word, and the query with the value in it would be gone.
    /// </summary>
    [Theory]
    [InlineData("select @t, Amount from events where Pin = 'V'")]
    [InlineData("select @t from events where Pin in ['1', 'V']")]
    [InlineData("select count(where Pin = 'V') as n, count(*) from events")]
    [InlineData("select @t from events where @tr in (select @tr from events where Pin = 'V')")]
    [InlineData("select @t from events where Other = 'somebody@example.com'")]
    [InlineData("select @t from events where Note like 'by somebody@example.com%'")]
    [InlineData("select count(*) as 'for somebody@example.com' from events")]
    public void AQueryReadBack_IsNotKeptWithTheWordForAHiddenValueInIt(string query)
    {
        var    policy = Policy(Rule("Pin"));
        string shown  = Show(Asked(query, policy, Profile()), policy, Profile());
        Assert.Contains("(hidden)", shown);
        var (error, kind) = Refusal(shown, policy, Profile());
        Assert.Equal(RefusalKind.Input, kind);
        Assert.StartsWith("(hidden) is not a value", error);
    }

    [Theory]
    [InlineData("select count(hidden), max(hidden) from events where has(hidden) and length(hidden) > 5")]
    [InlineData("select @t from events where State = 'hidden'")]
    public void APropertyThatIsCalledHidden_IsAPropertyLikeAnyOther(string query) => Assert.Contains("hidden", Keep(query, Policy(), Profile()));

    /// <summary>
    /// A column with no name of its own is called by its text, and a token in that text becomes a value: the order by it would be
    /// by nothing, or by another column that was given the name it had.
    /// </summary>
    [Theory]
    [InlineData("select count(where Pin = 'TOKEN'), count(*) from events group by A order by ['count(where Pin = ''TOKEN'')']")]
    [InlineData("select count(where Pin = 'TOKEN'), count(*) as 'count(where Pin = ''TOKEN'')' from events group by A order by ['count(where Pin = ''TOKEN'')']")]
    public void AQueryThatWouldSaySomethingElse_IsNotKept(string query)
    {
        var policy = Policy(Rule("Pin"));
        foreach (var profile in new[] { Profile(), Profile("pay") })
        {
            var (error, kind) = Refusal(query.Replace("TOKEN", policy.TokenOfText("7788", isNumber: false)), policy, profile);
            Assert.Equal(RefusalKind.Input, kind);
            Assert.Contains("cannot keep exactly as it was asked", error);
        }
        Keep(query.Replace("TOKEN", "7788"), policy, Profile());   // with nothing to change it is what it is
    }

    /// <summary>Whether a query is too long is not a question about the values behind its tokens.</summary>
    [Fact]
    public void HowLongAValueIs_IsNotToldByARefusal()
    {
        var policy = Policy(Rule("Holder"));
        string[] tokens = [.. new[] { "B", new string('x', 256) }.Select(value => policy.TokenOfText(value, isNumber: false))];
        for (int n = 28; n <= 34; n++)
        {
            var kept = tokens.Select(token => KeptQuery.Keep(
                $"select @t from events where Holder in [{string.Join(", ", Enumerable.Repeat($"'{token}'", n))}]", policy, null, _vault, Profile())).ToArray();
            Assert.Equal(kept[0].Error, kept[1].Error);
            Assert.Equal(n <= 29, kept[0].Error is null);   // in an address each is 256, two quotes of three characters, a comma of three and a space of three
        }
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
        string kept = Asked(
            $"select @t, count(where Email = 'somebody@example.com') as 'for somebody@example.com' from events where CardNumber = '{Card}' and Pan = 5500005555555559 " +
            $"and Other = '{Card}' and Note = '{Card}' and fromJson(Body).Pin = '7788' and fromXml(Body, '/a/Pin') != '7789' and Iin = '123' and Elapsed > 2000 and @service = 'pay' group by @t",
            logs, Profile());

        string shown = Show(kept, logs, Profile());
        foreach (string value in new[] { "somebody", "5500005555555559", "'7788'", "'7789'", "'123'" }) Assert.DoesNotContain(value, shown);
        Assert.Equal(1, shown.Split(Card).Length - 1);   // the field a rule keeps as stored
        Assert.Contains($"Note = '{Card}'", shown);
        Assert.Contains("Elapsed > 2000 and @service = 'pay'", shown);
        // To a profile that reads only where the rule does not hide it, it is shown.
        Assert.Contains("'123'", Show(Asked("select @t from events where Iin = '123'", logs, Profile("orders")), logs, Profile("orders")));
    }

    [Fact]
    public void ARuleNewerThanTheQuery_HidesInItToo()
    {
        string kept  = Asked("select @t from events where Customer like 'Ann%' and regexMatch(City, 'Al[a-z]+')", Policy(), Profile());
        string shown = Show(kept, Policy(Rule("Customer"), Rule("City")), Profile());
        Assert.DoesNotContain("Ann", shown);
        Assert.DoesNotContain("Al[", shown);
        Assert.DoesNotContain("Ann", Show(kept, Strict(), Profile()));
    }

    [Fact]
    public void AProfileThatSeesLessThanItDid_IsNotShownTheText()
    {
        var policy = Policy();
        const string Elsewhere = "it reads services this profile does not see";
        Assert.Equal(Elsewhere, WhyNotShown(Asked("select @t from events where @service = 'gateway'", policy, Profile()), policy, Profile("pay")));

        string spans = Asked("select @name from spans", policy, Profile(), traces: policy);
        Assert.Equal("select @name from spans", Show(spans, policy, Profile(), traces: policy));
        Assert.Equal("it reads spans, and this profile does not", WhyNotShown(spans, policy, Profile()));
        string events = Asked("select @t from events", policy, Profile(), traces: policy);
        Assert.Equal("it reads log events, and this profile does not", WhyNotShown(events, null, Profile(), traces: policy));
        Assert.Equal("it cannot be read any more", WhyNotShown("select nothing of this(", policy, Profile()));

        // One of every service, saved when the profile saw every service, and one of two of which it has one left: what it
        // holds may be of a service the profile does not read now, hidden there and not here.
        Assert.Equal(Elsewhere, WhyNotShown(Asked("select count(*) where Pin = '7788'", policy, Profile()), policy, Profile("pay")));
        Assert.Equal(Elsewhere, WhyNotShown(Asked("select count(*)", policy, Profile()), policy, Profile("pay")));
        string ofTwo = Asked("select count(*) where Pin = '7788'", policy, Profile("pay", "orders"));
        Assert.Equal(Elsewhere, WhyNotShown(ofTwo, policy, Profile("pay")));
        Assert.Equal(ofTwo, Show(ofTwo, policy, Profile("pay", "orders", "gateway")));
        Assert.Equal(Elsewhere, WhyNotShown(Asked("select @t where @service = 'pay' and @tr in (select @tr where Pin = '7788')", policy, Profile()), policy, Profile("pay")));
        Assert.Equal(Elsewhere, WhyNotShown(Asked("select @t where @service = 'pay' and not @tr in (select @tr from events)", policy, Profile()), policy, Profile("pay")));
    }

    /// <summary>A subquery of all there is, and a condition with no space about it, are written as they have to be.</summary>
    [Theory]
    [InlineData("select @t, @mt from events where @tr in (select @tr from events) limit 5", "select @t, @mt from events where @tr in (select @tr from events) limit 5")]
    [InlineData("select count(*) from events where(Pin = 'TOKEN')", "select count(*) from events where Pin = '7788'")]
    [InlineData("select count(where(Pin = 'TOKEN')) as n, count(*) from events", "select count(where Pin = '7788') as n, count(*) from events")]
    [InlineData("select count(*) where(A = 1 or Pin = 'TOKEN')group by @l", "select count(*) where A = 1 or Pin = '7788' group by @l")]
    [InlineData("select count(*) where['x'] = 'TOKEN' group by @l", "select count(*) where x = '7788' group by @l")]
    public void AConditionWrittenAnew_StandsByItself(string query, string kept)
    {
        var    policy = Policy(Rule("Pin"), Rule("x"));
        string token  = policy.TokenOfText("7788", isNumber: false);
        string asked = query.Replace("TOKEN", token);
        Assert.Equal(kept, Keep(asked, policy, Profile()));
        Assert.Equal(asked, Show(Asked(asked, policy, Profile()), policy, Profile()));
        // And when a value in it is hidden.
        Assert.Equal(kept.Replace("7788", "(hidden)"), Show(Asked(query.Replace("TOKEN", "1234"), policy, Profile()), policy, Profile()));
    }

    [Fact]
    public void OfSpansAndOfBoth_ByTheRulesOfEach()
    {
        MaskingPolicy logs = Policy(Rule("InLogs")), traces = new(McpMaskingMode.Standard, [Rule("InSpans")], MaskDetectors.All, Secret, _vault, McpSignals.Traces);
        string kept = Asked(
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

    /// <summary>The filter of a rule goes in no address, and may be as long in any letters.</summary>
    [Fact]
    public void ALongFilterOfARule_IsKept()
    {
        string names = string.Join(", ", Enumerable.Range(0, 150).Select(static n => $"'Магазин {n}'"));
        Assert.Contains("too long to be kept", Refusal($"select count(*) where Merchant in [{names}]", Policy(), Profile()).Error);
        var kept = KeptQuery.KeepFilter($"Merchant in [{names}]", Policy(), null, _vault, Profile());
        Assert.Null(kept.Error);
        Assert.StartsWith($"Merchant in [{names}]", kept.Text);   // and after it, that the calls of the AI are left out
    }

    /// <summary>
    /// The page runs a query by an address, and the server takes a line of 8 192 bytes: the longest that is kept goes into one
    /// with the times it is run for, in any letters.
    /// </summary>
    [Theory]
    [InlineData("The northern branch of a bank")]
    [InlineData("Магазин")]
    [InlineData("商店")]
    [InlineData("a b'c")]
    public void TheLongestQueryKept_GoesIntoAnAddress(string name)
    {
        static string Query(string name, int names) =>
            $"select count(*) from events where Merchant in [{string.Join(", ", Enumerable.Range(0, names).Select(n => $"'{name.Replace("'", "''")} {n}'"))}]";
        int most = Enumerable.Range(1, 1_000).TakeWhile(n => KeptQuery.Keep(Query(name, n), Policy(), null, _vault, Profile()).Error is null).Last();

        string kept = Keep(Query(name, most), Policy(), Profile());
        string line = "GET /api/query?q=" + Uri.EscapeDataString(kept) +
                      "&from=" + Uri.EscapeDataString("2027-01-01T00:00:00.000+05:00") + "&to=" + Uri.EscapeDataString("2027-01-01T00:00:00.000+05:00") + " HTTP/1.1\r\n";
        Assert.True(line.Length <= 8_192, $"{line.Length}");
        // Nor is less kept than goes: a call itself carries 4 000 characters.
        Assert.True(line.Length > 7_900 || kept.Length > 3_900, $"{line.Length}, of {kept.Length} characters");
    }
}
