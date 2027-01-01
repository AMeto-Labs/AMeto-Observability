using System.Reflection;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;

namespace Ameto.Integration.Tests;

/// <summary>
/// The trace guard against the engine it guards: every kind of predicate the parser can build is
/// one the guard has judged, the span has no part the trace tools do not know they show, and a
/// profile's scope stays shallow however many services it lists.
/// </summary>
public sealed class McpTraceGuardTests
{
    [Fact]
    public void EveryKindOfSpanPredicate_IsOneTheGuardJudges()
    {
        // One the store keeps for itself, inside its own class, is of no filter; nor is the one that says what a
        // statement of the query language cannot do without: that language's guard has judged the statement, and the
        // adapter puts it beside the filter afterwards. No text of TraceQL gives it, and the test below has it refused.
        // And one is known to the guard and refused by it: no answer has what it asks about.
        var kinds = typeof(SpanPredicate).Assembly.GetTypes()
            .Where(static t => t.IsSubclassOf(typeof(SpanPredicate)) && !t.IsAbstract && t.DeclaringType != typeof(Ameto.Tracing.Storage.TraceStorageEngine)
                            && t != typeof(SoughtAttributePredicate) && t != typeof(SpanMorePredicate))
            .ToHashSet();

        // A kind added to the engine is refused by the guard until someone decides what part of a
        // span it reads, and so what a rule must hide of it: this test says so the day it is added.
        Assert.True(kinds.SetEquals(TraceGuard.Judged),
            "Judged by the guard but gone: " + string.Join(", ", TraceGuard.Judged.Except(kinds).Select(static t => t.Name)) +
            "; in the engine and not judged: " + string.Join(", ", kinds.Except(TraceGuard.Judged).Select(static t => t.Name)));
    }

    /// <summary>A kind of condition the guard has not judged: one the engine learns after it.</summary>
    private sealed class NotYetJudged : SpanPredicate
    {
        public override bool? Evaluate(SpanRecord span) => true;
    }

    [Fact]
    public void AKindOfConditionTheGuardHasNotJudged_IsRefusedByName_WhereverItStands()
    {
        // The test above says so the day such a kind is added; this one, that until then the
        // guard refuses it rather than let it run — alone, or under &&, || or ! with kinds it knows.
        var vault   = new TokenVault();
        var policy  = new MaskingPolicy(McpMaskingMode.Standard, [], MaskDetectors.All, new byte[32], vault, McpSignals.Traces);
        var profile = new McpProfile { Id = "p", Name = "all", KeyHash = "k" };
        var known   = new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error);
        var unknown = new NotYetJudged();
        SpanPredicate[] trees =
        [
            unknown,
            new AndPredicate(known, unknown),
            new OrPredicate(unknown, known),
            new NotPredicate(unknown),
            new AndPredicate(TruePredicate.Instance, new OrPredicate(known, new NotPredicate(unknown))),
        ];
        foreach (var tree in trees)
        {
            var prepared = TraceGuard.PrepareParsed(tree, policy, vault, profile, service: null);
            Assert.Null(prepared.Predicate);
            Assert.Equal(RefusalKind.Input, prepared.Kind);
            Assert.StartsWith("NotYetJudged is not available here.", prepared.Error);
        }

        // Of the query language's own, which says nothing of a span and reads the index of a hidden value all the same.
        var sought = TraceGuard.PrepareParsed(new AndPredicate(known, new SoughtAttributePredicate { Key = "password" }), policy, vault, profile, service: null);
        Assert.Null(sought.Predicate);
        Assert.Equal(RefusalKind.Input, sought.Kind);
        Assert.StartsWith("SoughtAttributePredicate is not available here.", sought.Error);

        // The same trees without it are judged and run.
        Assert.NotNull(TraceGuard.PrepareParsed(new OrPredicate(known, new NotPredicate(known)), policy, vault, profile, null).Predicate);
    }

    /// <summary>
    /// Of a span's events and the text of its status no answer says anything yet, so a filter on them is refused in words, wherever it stands and whatever the rules are: it would tell
    /// of a value what a rule on answers does not hide.
    /// </summary>
    [Theory]
    [InlineData("event.exception.type = \"System.TimeoutException\"", "event.exception.type")]
    [InlineData("event:name = exception",                              "event:name")]
    [InlineData("event.name =~ \"ex.*\"",                              "event:name")]
    [InlineData("statusMessage != nil",                                "statusMessage")]
    public void AFilterOnEventsOrTheStatusText_IsRefusedInWords_WhereverItStands(string condition, string name)
    {
        var vault = new TokenVault();
        foreach (var mode in new[] { McpMaskingMode.Standard, McpMaskingMode.Strict })
            foreach (string filter in (string[])["{ " + condition + " }", "{ status = error && " + condition + " }", "{ " + condition + " || status = error }", "{ status = error && !(" + condition + ") }"])
            {
                var prepared = TraceGuard.PrepareParsed(TraceQLParser.Parse(filter), new MaskingPolicy(mode, [], MaskDetectors.All, new byte[32], vault, McpSignals.Traces), vault, Every, service: null);
                Assert.Null(prepared.Predicate);
                Assert.Equal(RefusalKind.Input, prepared.Kind);
                Assert.Equal($"{name} is not available here: no tool shows a span's events or the text of its status yet. {{ status = error }} finds the spans that failed.", prepared.Error);
            }

        // An attribute of that name is one.
        Assert.NotNull(TraceGuard.PrepareParsed(TraceQLParser.Parse("{ .event.exception.type = x }"), new MaskingPolicy(McpMaskingMode.Standard, [], MaskDetectors.All, new byte[32], vault, McpSignals.Traces), vault, Every, null).Predicate);
    }

    [Fact]
    public void ASpan_HasNoPartTheTraceToolsDoNotKnowTheyShow()
    {
        // The trace tools write a span's ids, times, name (under a rule on @name), service, kind,
        // status and attributes (under the traces rules); the HTTP status is a copy of an
        // attribute and never written. A part added to the span — events, links, resource
        // attributes — is one an answer must be taught to mask before it may show it.
        string[] known =
        [
            "TraceId", "SpanId", "ParentSpanId", "StartTimeUnixNano", "DurationNanos", "Name", "ServiceName",
            "Kind", "Status", "HttpStatusCode", "AttributesBytes", "Attributes", "StartTime", "Duration",
        ];
        var parts = typeof(SpanRecord).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(static p => p.Name);
        Assert.Equal(known.Order(StringComparer.Ordinal), parts.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheScopeOfAThousandServices_IsElevenDeep_AndSeesEachOfThemAlone()
    {
        string[] services = [.. Enumerable.Range(0, 1000).Select(static i => "svc-" + i)];
        var profile = new McpProfile { Id = "p", Name = "many", KeyHash = "k", Services = services };
        var scope = TraceGuard.Scope(profile);
        Assert.True(TraceGuard.Depth(scope) <= 11, $"depth {TraceGuard.Depth(scope)}");

        foreach (string service in (string[])["svc-0", "svc-499", "svc-999", "SVC-777"])
            Assert.True(scope.Evaluate(new SpanRecord { ServiceName = service }), service);
        Assert.False(scope.Evaluate(new SpanRecord { ServiceName = "svc-1000" }));

        // A profile of every service sees everything but the AI's own audit trail.
        var all = TraceGuard.Scope(new McpProfile { Id = "a", Name = "all", KeyHash = "k" });
        Assert.True(all.Evaluate(new SpanRecord { ServiceName = "anything" }));
        Assert.False(all.Evaluate(new SpanRecord { ServiceName = FilterGuard.AuditService }));
    }

    [Fact]
    public void TheEngineIsHintedTheCallsServiceOrTheScopes_NeverOneTheFilterNames()
    {
        // The engine reads the first `service =` of the && chain through that service's index. A
        // filter asking for B ahead of the scope would have the scan read B's spans for a profile
        // that does not see B, and B's spans would decide where its pages stopped. The hint keeps
        // the scan on A's; each trace it meets is still read whole, every service's spans of it,
        // so how long a search takes is not A's spans alone (docs/MCP.md, Limits).
        var filter = TraceQLParser.Parse("{ service = \"B\" }");
        var one    = new McpProfile { Id = "p", Name = "one", KeyHash = "k", Services = ["A"] };
        Assert.Equal("A", TraceQLExecutor.ExtractHints(TraceGuard.Compose(filter, one, service: null)).ServiceName);
        Assert.Equal("A", TraceQLExecutor.ExtractHints(TraceGuard.Compose(filter, one, service: "a")).ServiceName, ignoreCase: true);
        var two = new McpProfile { Id = "q", Name = "two", KeyHash = "k", Services = ["A", "C"] };
        Assert.Equal("C", TraceQLExecutor.ExtractHints(TraceGuard.Compose(filter, two, service: "C")).ServiceName);

        // The scope of several services is an || and gives no hint: such a filter is caught before
        // the engine is asked, and so is one for the AI's own audit trail on a profile of every service.
        Assert.True(TraceGuard.AsksForAnUnseenService(TraceGuard.Compose(filter, one, null), one));
        Assert.True(TraceGuard.AsksForAnUnseenService(TraceGuard.Compose(filter, two, null), two));
        var all = new McpProfile { Id = "r", Name = "all", KeyHash = "k" };
        var audit = TraceQLParser.Parse($"{{ service = \"{FilterGuard.AuditService}\" && status = error }}");
        Assert.True(TraceGuard.AsksForAnUnseenService(TraceGuard.Compose(audit, all, null), all));

        // A service the profile sees, in any case of its letters, asks for something; and so does a
        // service under || or ! — no span of it is selected outside the scope anyway.
        foreach (string seen in (string[])["{ service = \"a\" }", "{ service = \"B\" || status = error }", "{ !(service = \"B\") }", "{ service != \"B\" }"])
            Assert.False(TraceGuard.AsksForAnUnseenService(TraceGuard.Compose(TraceQLParser.Parse(seen), two, null), two), seen);
        Assert.False(TraceGuard.AsksForAnUnseenService(TraceGuard.Compose(filter, all, null), all));
    }

    // ── Regular expressions and the root test ─────────────────────────────────

    private static readonly McpProfile Every   = new() { Id = "e", Name = "every", KeyHash = "k" };
    private static readonly McpProfile Limited = new() { Id = "l", Name = "limited", KeyHash = "k", Services = ["checkout"] };

    private static readonly McpMaskRule HideUser =
        new() { Id = "u", Field = "user.id", Action = MaskAction.Hash, Signals = McpSignals.Traces };
    private static readonly McpMaskRule HideName =
        new() { Id = "n", Field = McpMaskRule.SpanName, Action = MaskAction.Hash, Signals = McpSignals.Traces };

    /// <summary>A filter as the AI writes it, judged under <paramref name="rules"/> for <paramref name="profile"/>.</summary>
    private static TraceGuard.Prepared Judge(string filter, McpProfile profile, params McpMaskRule[] rules)
    {
        var vault  = new TokenVault();
        var policy = new MaskingPolicy(McpMaskingMode.Standard, rules, MaskDetectors.None, new byte[32], vault, McpSignals.Traces);
        return TraceGuard.Prepare(filter, policy, vault, profile, service: null);
    }

    [Fact]
    public void APattern_IsJudgedAsAComparisonOfOrderIs()
    {
        foreach (var profile in new[] { Every, Limited })
        {
            // Over a hidden value =~ and !~ find it a few questions at a time: refused where an
            // order is — on an attribute a rule hides, on the name under a rule on @name — wherever
            // in the tree the pattern stands.
            foreach (string filter in (string[])
            [
                "{ .user.id =~ \"u-1.*\" }",
                "{ .user.id !~ \"u-1.*\" }",
                "{ status = error || !(.user.id =~ \"u-[0-9]+\") }",
                "{ name =~ \"GET .*\" }",
                "{ kind = server && name !~ \"GET .*\" }",
            ])
            {
                var refused = Judge(filter, profile, HideUser, HideName);
                Assert.Null(refused.Predicate);
                Assert.Equal(RefusalKind.Masking, refused.Kind);
                Assert.Matches(@"^(\.user\.id|name) is hidden: a filter may only test it with = or !=", refused.Error);
            }

            // A value no rule hides is matched, as it may be ordered: an open attribute, the
            // service, the name with no rule on @name — and a hidden attribute still takes =.
            foreach (string filter in (string[])
            [
                "{ .http.route =~ \"/pay/.*\" }",
                "{ .http.route !~ \"/pay/.*\" && .user.id = \"u-1\" }",
                "{ service =~ \"check.*\" }",
            ])
                Assert.True(Judge(filter, profile, HideUser, HideName).Predicate is not null, filter);
            Assert.NotNull(Judge("{ name =~ \"GET .*\" }", profile, HideUser).Predicate);
        }

        // A rule that hides the attribute only in a service the profile does not read leaves it
        // open to that profile; a profile of every service reads that service too.
        var billingOnly = HideUser with { Services = ["billing"] };
        Assert.NotNull(Judge("{ .user.id =~ \"u-1.*\" }", Limited, billingOnly).Predicate);
        Assert.Equal(RefusalKind.Masking, Judge("{ .user.id =~ \"u-1.*\" }", Every, billingOnly).Kind);
    }

    [Fact]
    public void AnOrder_IsTakenWhereAPatternIs_AndRefusedWhereItIsNot()
    {
        // An order finds a hidden value by halves, as a pattern does by letters: on the name, the
        // service and an attribute it is judged alike, by the same rules and in the same words.
        string[] fields = ["name", "service", ".user.id", ".http.route"];
        string[] orders = ["<", "<=", ">", ">="];
        foreach (var profile in new[] { Every, Limited })
            foreach (McpMaskRule[] rules in new McpMaskRule[][] { [], [HideUser], [HideName], [HideUser, HideName], [HideUser with { Services = ["billing"] }] })
                foreach (string field in fields)
                {
                    var pattern = Judge($"{{ {field} =~ \"m.*\" }}", profile, rules);
                    foreach (string order in orders)
                        foreach (string filter in (string[])[$"{{ {field} {order} \"m\" }}", $"{{ status = error || !({field} {order} \"m\") }}"])
                        {
                            var judged = Judge(filter, profile, rules);
                            Assert.Equal((filter, pattern.Predicate is null, pattern.Error, pattern.Kind),
                                         (filter, judged.Predicate is null,  judged.Error,  judged.Kind));
                        }
                }

        // The service is shown in every answer and no rule hides it; what a limited profile may
        // order is its own services: one it does not see is selected by no order.
        Assert.Null(Judge("{ name > \"m\" }", Every, HideName).Predicate);
        Assert.Null(Judge("{ .user.id > \"m\" }", Every, HideUser).Predicate);
        var ordered = Judge("{ service > \"a\" }", Limited, HideName).Predicate;
        Assert.NotNull(ordered);
        Assert.True(ordered.Evaluate(new SpanRecord { ServiceName = "checkout" }));
        Assert.False(ordered.Evaluate(new SpanRecord { ServiceName = "billing" }));

        // A token never stands in an order, on any of the three.
        foreach (string field in fields)
            Assert.Equal(RefusalKind.Masking, Judge($"{{ {field} < \"h:91c0e2aa5d17\" }}", Every).Kind);

        // Nor one the server remembers, where it may stand as the value of =: ordered against the value
        // behind it, other hidden values would tell on which side of it they are.
        var vault = new TokenVault();
        vault.Remember(0x91c0e2aa5d17, "maria", isNumber: false);
        var policy = new MaskingPolicy(McpMaskingMode.Standard, [HideUser, HideName], MaskDetectors.None, new byte[32], vault, McpSignals.Traces);
        foreach (string field in (string[])["name", ".user.id"])
        {
            Assert.NotNull(TraceGuard.Prepare($"{{ {field} = \"h:91c0e2aa5d17\" }}", policy, vault, Every, service: null).Predicate);
            foreach (string order in orders)
            {
                var refused = TraceGuard.Prepare($"{{ {field} {order} \"h:91c0e2aa5d17\" }}", policy, vault, Every, service: null);
                Assert.Null(refused.Predicate);
                Assert.Equal(RefusalKind.Masking, refused.Kind);
                Assert.Contains("never in a comparison of order", refused.Error);
            }
        }
    }

    [Fact]
    public void ATokenSpelledInAPattern_IsRefused_ForThePatternWouldMatchTheTokensOwnText()
    {
        foreach (string pattern in (string[])["h:91c0e2aa5d17.*", "(H:91C0E2AA5D17)?x", ":x|h:91c0e2aa5d17", "x|h:91c0e2aa5d17"])
        {
            var refused = Judge($"{{ .http.route =~ \"{pattern}\" }}", Every);
            Assert.Null(refused.Predicate);
            Assert.Equal(RefusalKind.Masking, refused.Kind);
            Assert.StartsWith($"\"{pattern}\" holds a token for a hidden value", refused.Error);
        }

        // Not a token: eleven digits, at the end or before a dot; a letter past f; no h before the colon.
        foreach (string pattern in (string[])["x|h:91c0e2aa5d1", "h:91c0e2aa5d1.x", "h:91c0e2aa5d1g.*", "k:91c0e2aa5d17.*", "h:.*"])
            Assert.True(Judge($"{{ .http.route =~ \"{pattern}\" }}", Every).Predicate is not null, pattern);
    }

    [Fact]
    public void TheRootTest_IsForAProfileOfEveryService()
    {
        // To a profile limited to services, a span whose parent it does not see is no root either:
        // the test would tell of that caller, which traces_get and traces_overview keep from it.
        foreach (string filter in (string[])
        [
            "{ nestedSetParent < 0 }",
            "{ nestedSetParent >= 0 && status = error }",
            "{ kind = server || !(nestedSetParent < 0) }",
        ])
        {
            Assert.True(Judge(filter, Every).Predicate is not null, filter);
            var refused = Judge(filter, Limited);
            Assert.Null(refused.Predicate);
            Assert.Equal(RefusalKind.Scope, refused.Kind);
            Assert.StartsWith("nestedSetParent is not available to a profile limited to services", refused.Error);
        }
    }

    [Fact]
    public void NoScopeHoldsAPattern_SoAFilterTheEngineStoppedIsToldInTheEnginesWords()
    {
        // The engine's words for a pattern that ran too long name it, and a pattern of the scope
        // would be the profile's, not the AI's to be shown. The scope is equalities of services.
        string[] thousand = [.. Enumerable.Range(0, 1000).Select(static i => "svc-" + i)];
        foreach (var profile in new[] { Every, Limited, Limited with { Services = ["a", "b", "c"] }, Limited with { Services = thousand } })
            Assert.False(TraceGuard.ScopeHoldsPattern(profile), string.Join(", ", profile.Services.Take(3)));

        // A pattern is found wherever it stands under the connectives.
        var pattern = new RegexPredicate(RegexTarget.Name, null, "GET .*", negated: false);
        var known   = new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error);
        Assert.True(TraceGuard.HoldsPattern(pattern));
        Assert.True(TraceGuard.HoldsPattern(new OrPredicate(pattern, known)));
        Assert.True(TraceGuard.HoldsPattern(new AndPredicate(known, new OrPredicate(known, new NotPredicate(pattern)))));
        Assert.False(TraceGuard.HoldsPattern(new AndPredicate(known, new NotPredicate(new OrPredicate(known, TruePredicate.Instance)))));

        // The engine's words when every pattern that ran is the AI's; general ones, naming none,
        // should the scope ever hold one.
        const string Words = "The regular expression \"(a.{0,9}){9}\" ran longer than 250 ms on one value of 99 characters, " +
                             "and the query was stopped. Write it without them";
        var stopped = new TraceQLException(Words);
        Assert.Equal("The filter could not be run to its end: " + Words + ".", TraceTools.Stopped(stopped, scopeHoldsPattern: false));
        string general = TraceTools.Stopped(stopped, scopeHoldsPattern: true);
        Assert.StartsWith("The filter could not be run to its end: a regular expression ran longer than the server allows", general);
        Assert.DoesNotContain("(a.{0,9}){9}", general);
        Assert.DoesNotContain("99 characters", general);
    }

    // ── A string the filter never closes ──────────────────────────────────────

    [Theory]
    [InlineData("{ .a = \"x\\")]       // ends right after the backslash that begins an escape
    [InlineData(".a = \"x")]           // without the braces, which the guard adds: its own closes nothing either
    [InlineData("{ .a = \"x\\\" }")]   // the escaped quote closes nothing
    public void AStringTheFilterNeverCloses_IsRefusedAsUnreadable_InTheLexersWords(string filter)
    {
        // Before #181 the lexer stepped past the end on the first of these and threw no
        // TraceQLException: past the guard's catch, the call failed on the server.
        var refused = Judge(filter, Every);
        Assert.Null(refused.Predicate);
        Assert.Equal(RefusalKind.Input, refused.Kind);
        Assert.StartsWith(
            "The filter is not TraceQL this server reads: The string opened at position 7 is not closed: it needs a closing \"",
            refused.Error);
    }
}
