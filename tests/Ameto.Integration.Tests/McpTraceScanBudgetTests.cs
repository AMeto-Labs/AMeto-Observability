using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Ameto.Integration.Tests.McpTraceScanTests;

namespace Ameto.Integration.Tests;

/// <summary>
/// traces_search when the time budget cuts the call — between two pages, and in the read of one
/// trace — on a host whose calls have 3 s: the cursor handed on loses no row and repeats none,
/// and no row is made of a part of a trace. Every other test of the scan runs on a host with the
/// server's own budget (<see cref="McpTraceScanTests"/>), so that a busy machine does not cut a
/// call whose test is not about being cut.
/// </summary>
public sealed class McpTraceScanBudgetTests(ShortBudgetHost host) : IClassFixture<ShortBudgetHost>
{
    [Fact]
    public async Task ACallWhoseTimeRunsOutBetweenPages_HandsOnACursor_AndTheNextCallLosesNoRow()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(50));
        // 1 500 spans a millisecond apart; one in a hundred matches. The pages of the default limit
        // read 500 spans each, so the window takes four of them — and each page waits 800 ms, so
        // the first call, with 3 s, runs out of time before its fourth.
        var spans   = new List<McpTraceTesting.Span>(1500);
        var needles = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 1500; i++)
        {
            bool needle = i % 100 == 50;
            var span = One(service, needle ? "needle" : "noise", t0 + i * Ms);
            if (needle) needles.Add(span.Trace.ToString());
            spans.Add(span);
        }
        McpTraceTesting.Write(host, [.. spans]);
        host.Engine.Slow(service, TimeSpan.FromMilliseconds(800));

        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow pages", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var shown = new List<string>();
        string? cursor = null;
        bool ranOut = false, ended = false;
        for (int call = 0; call < 10 && !ended; call++)
        {
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null
                ? Around(t0, ("filter", "{ name = \"needle\" }"))
                : Around(t0, ("filter", "{ name = \"needle\" }"), ("cursor", cursor)));
            Assert.False(error, page);
            shown.AddRange(Refs(page));
            if (page.Contains("note: the search ran out of its time budget", StringComparison.Ordinal))
            {
                ranOut = true;
                Assert.Matches(@"\nmore: call again with cursor=\S+\n$", page);
            }
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (more.Success) cursor = more.Groups[1].Value;
            else ended = page.EndsWith("\nend of results\n", StringComparison.Ordinal);
        }

        Assert.True(ranOut, "no call ran out of its time");
        Assert.True(ended, "the calls never came to the end of the results");
        // Each match once: none lost where a call stopped, none sent twice where the next began.
        Assert.Equal(needles.Count, shown.Count);
        Assert.Equal(needles, shown.ToHashSet());

        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        Assert.Contains(activity.GetProperty("calls").EnumerateArray(), static c => c.GetProperty("status").GetString() == "Timed out");
    }

    [Fact]
    public async Task ATraceWhoseReadTheBudgetCuts_IsNotSentInPart_AndTheNextCallSendsItWhole()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(100));
        // A one-span match, and under it a trace of two matching spans whose read by id stalls
        // after its first span, past the 3 s the call has.
        var above = One(service, "match", t0 + 20 * Ms);
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, above,
            new McpTraceTesting.Span(trace, root, service, "match", t0),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "match", t0 + 10 * Ms) { Parent = root });
        host.Engine.SlowRead(trace, TimeSpan.FromSeconds(30));

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cut read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        // The row sent before the read began, and a cursor after it; of the trace, nothing.
        Assert.Contains("note: the search ran out of its time budget", first);
        Assert.Equal([above.Trace.ToString()], Refs(first));
        Assert.DoesNotContain(trace.ToString(), first);
        string cursor = Regex.Match(first, @"\nmore: call again with cursor=(\S+)\n$").Groups[1].Value;
        Assert.NotEmpty(cursor);

        // Going on from there, the call meets the trace first and its read takes the rest of the
        // time: the call moves nowhere — no cursor, which would be offered for ever — and says
        // which trace's read it was.
        var (stuck, stuckError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(stuckError, stuck);
        Assert.Empty(Refs(stuck));
        Assert.DoesNotContain("cursor=", stuck);
        Assert.EndsWith(
            $"\nThe search did not get far enough to go on from: the time budget ran out while trace {trace} was read whole. " +
            "Narrow the window or the filter; traces_get shows that trace.\n", stuck);

        host.Engine.SlowRead(trace, TimeSpan.Zero);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Equal([trace.ToString()], Refs(next));
        Assert.Matches($@"(?m)^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", next);
        Assert.EndsWith("\nend of results\n", next);
    }
}
