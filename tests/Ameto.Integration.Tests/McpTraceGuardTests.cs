using System.Reflection;
using Ameto.Mcp;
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
}
