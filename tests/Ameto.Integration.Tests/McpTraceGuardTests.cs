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
        var kinds = typeof(SpanPredicate).Assembly.GetTypes()
            .Where(static t => t.IsSubclassOf(typeof(SpanPredicate)) && !t.IsAbstract)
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

        // The same trees without it are judged and run.
        Assert.NotNull(TraceGuard.PrepareParsed(new OrPredicate(known, new NotPredicate(known)), policy, vault, profile, null).Predicate);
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
}
