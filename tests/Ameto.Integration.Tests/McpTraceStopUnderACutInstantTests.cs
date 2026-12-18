using System.Text.RegularExpressions;
using static Ameto.Integration.Tests.McpTraceScanTests;

namespace Ameto.Integration.Tests;

/// <summary>
/// A STOP OF THE FILTER UNDER AN INSTANT THE LARGEST PAGE CUT (<see cref="Ameto.Tracing.TraceQL.TraceQLMatchBudget"/>),
/// in a host of its own. Its limit is a count of matches on pages that hand over a part of what they read
/// (<see cref="McpTraceScanTests.RecordingTraces.Shrink"/>), and how many spans such a page asks its filter about depends on where the hot
/// tier's blocks of 128 spans, in the order they came, begin and end: spans another test wrote before move
/// them. Here no other test writes.
/// </summary>
public sealed class McpTraceStopUnderACutInstantTests(McpTraceScanTests.Host host) : IClassFixture<McpTraceScanTests.Host>
{
    /// <summary>
    /// A STOP OF THE FILTER AFTER THE CALL WENT ON UNDER AN INSTANT THE LARGEST PAGE CUT HANDS ON A CURSOR
    /// THAT SAYS SO: the call that goes on asks no page above it, so it neither meets the instant again nor
    /// names it again, and says that an earlier answer did. Three traces above the instant, one of 300 spans
    /// at it — pages that hand over a hundredth of what the executor asks for, so the largest cuts it —, and
    /// ten under it, two in its millisecond. Every match costs a millisecond (<see cref="MatchBudgetForTest"/>),
    /// and the call's matches reach 1 216 to 1 226 on the page asked under the instant, after its trace was
    /// sent: a limit of 1 221 stops the call there. A cursor without the cut would have the next call ask the
    /// instant's millisecond again, cut it again, and say so.
    /// </summary>
    [Fact]
    public async Task AStopOfTheFilterAfterTheCallWentOnUnderACutInstant_HandsOnACursorThatSaysSo_AndTheNextCallAsksNoPageAboveIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(490));
        long at = t0 + 600_000L;
        var (spans, traces) = Crowd(service, at, traces: 1, each: 300);
        McpTraceTesting.Span[] over  = [.. Enumerable.Range(1, 3).Select(k => One(service, "crowd", t0 + (10 + k) * Ms))];
        var just = One(service, "crowd", at - 1);
        var inMs = One(service, "crowd", at - Ms / 2);
        McpTraceTesting.Span[] under = [.. Enumerable.Range(0, 8).Select(k => One(service, "crowd", t0 - (10 + k) * Ms))];
        McpTraceTesting.Write(host, [.. spans, .. over, just, inMs, .. under]);
        host.Engine.Shrink(service, 100);
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "a stop under a cut instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name =~ \"crowd.*\" }"), ("limit", 50));

        (string Text, bool IsError) first, next;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(1_221), TimeSpan.FromMilliseconds(1)))
        {
            first = await McpTraceTesting.Call(client, "traces_search", args);
            next  = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", Regex.Match(first.Text, @"cursor=(\S+)").Groups[1].Value)]);
        }

        Assert.False(first.IsError, first.Text);
        Assert.Equal([.. over.Reverse().Select(static s => s.Trace.ToString()), traces[0].ToString()], Refs(first.Text));
        Assert.Contains(McpTraceMatchBudgetTests.PartNote + "The regular expressions of this query ran longer than 1221 ms in all, over 1222 matches",
                        first.Text);
        Assert.Contains(CutNote(at), first.Text);
        Assert.False(next.IsError, next.Text);
        Assert.Equal([just.Trace.ToString(), inMs.Trace.ToString(), .. under.Select(static s => s.Trace.ToString())], Refs(next.Text));
        Assert.Contains(CutBefore, next.Text);
        Assert.DoesNotContain(CutNote(at), next.Text);
        Assert.EndsWith("\nend of results\n", next.Text);
        var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString());
        Assert.Equal(["OK", "Trimmed"], statuses.Order(StringComparer.Ordinal));
    }
}
