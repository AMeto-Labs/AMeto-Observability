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
        // 1 500 spans a millisecond apart; one in a hundred matches. The pages hand over four
        // matching spans each, so the 15 matches take four of them — and each page waits 800 ms, so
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
        host.Engine.Shrink(service, 125);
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
                Assert.Matches(@"\nmore: call again with the same arguments and cursor=\S+\n$", page);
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
    public async Task ACallThatGoesOnInsideACrowdedInstant_DoesNotReadAgainTheTracesSentThere_AndMovesOn()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(125));
        // 45 one-span traces at one instant, 20 a call. Once the first call has sent 20, a read of
        // any of those 20 by id takes 2 s of the 3 s a call has: a call that went on from the
        // cursor by reading them again would run out of time before it sent a row, hand on no
        // cursor, and the call after it the same. The page gives them first, at or above the
        // cursor: none is read again, and each call reads the traces of the instant still to send.
        McpTraceTesting.Span[] spans = [.. Enumerable.Range(0, 45).Select(_ => One(service, "crowd", t0 + Ms / 2))];
        McpTraceTesting.Write(host, spans);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a crowd sent in part", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"crowd\" }"), ("limit", 20));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        var shown = Refs(first);
        Assert.Equal(20, shown.Count);
        foreach (var span in spans.Where(s => shown.Contains(s.Trace.ToString())))
            host.Engine.SlowRead(span.Trace, TimeSpan.FromSeconds(2));

        string? cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n").Groups[1].Value;
        Assert.NotEmpty(cursor);
        var reads = new List<int>();
        for (int call = 0; call < 3 && cursor is not null; call++)
        {
            int before = host.Engine.Reads;
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
            Assert.False(error, page);
            Assert.DoesNotContain("note:", page);
            reads.Add(host.Engine.Reads - before);
            shown.AddRange(Refs(page));
            var more = Regex.Match(page, @"\nmore: call again with the same arguments and cursor=(\S+)\n");
            cursor = more.Success ? more.Groups[1].Value : null;
            if (cursor is null) Assert.EndsWith("\nend of results\n", page);
        }
        Assert.Null(cursor);
        Assert.Equal(spans.Select(static s => s.Trace.ToString()).OrderDescending(StringComparer.Ordinal), shown);
        // The 25 not sent, then the 5 still not sent.
        Assert.Equal([25, 5], reads);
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
        string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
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
            "Narrow the window or the filter; traces_get reads that trace alone.\n", stuck);

        // traces_get reads it with a call's whole budget, and nothing else: here the read still
        // stalls past it, and the answer shows what was read and says so.
        var (alone, aloneError) = await McpTraceTesting.Call(client, "traces_get", [("trace", trace.ToString())]);
        Assert.False(aloneError, alone);
        Assert.StartsWith($"trace {trace} · {McpTraceTesting.Stamp(t0)} UTC · ", alone);
        Assert.Contains(" · 1 span · services: ", alone);
        Assert.EndsWith("\nnote: the call ran out of its time budget; the trace above may be incomplete.\n", alone);

        host.Engine.SlowRead(trace, TimeSpan.Zero);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Equal([trace.ToString()], Refs(next));
        Assert.Matches($@"(?m)^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0))}\s+10 ms\s+{service}\s+match\s+ok\s+2\s+{service}$", next);
        Assert.EndsWith("\nend of results\n", next);
    }

    [Fact]
    public async Task ATraceWhoseReadTheBudgetCuts_AfterAnotherOfItsInstantWasRead_LeavesBothUnsent_AndIsNamed()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(110));
        // Two traces at one instant. The page gives the one of the higher id first; it is read
        // whole and waits — a trace of its instant still to come might go before it. The other's
        // read stalls past the 3 s the call has: the call moved nowhere, sends neither, and names
        // the trace whose read was cut, not the one read before it.
        var one = One(service, "match", t0);
        var two = One(service, "match", t0);
        var (high, low) = string.CompareOrdinal(one.Trace.ToString(), two.Trace.ToString()) > 0 ? (one, two) : (two, one);
        McpTraceTesting.Write(host, high, low);
        host.Engine.SlowRead(low.Trace, TimeSpan.FromSeconds(30));
        bool highRead = false;
        host.Engine.OnRead(high.Trace, () => highRead = true);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cut after one of its instant", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"));
        var (cut, cutError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(cutError, cut);
        Assert.True(highRead, "the trace of the higher id was not read before the cut one");
        Assert.Empty(Refs(cut));
        Assert.DoesNotContain("cursor=", cut);
        Assert.EndsWith(
            $"\nThe search did not get far enough to go on from: the time budget ran out while trace {low.Trace} was read whole. " +
            "Narrow the window or the filter; traces_get reads that trace alone.\n", cut);

        host.Engine.SlowRead(low.Trace, TimeSpan.Zero);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(nextError, next);
        Assert.Equal([high.Trace.ToString(), low.Trace.ToString()], Refs(next));
        Assert.EndsWith("\nend of results\n", next);
    }

    [Theory]
    [InlineData(false, 135)]
    [InlineData(true, 137)]
    public async Task ATraceWhoseReadIsShortInTheCallAfterOneThatRanOutOfTime_IsNamed_NotTakenAsSent(bool matchAbove, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));
        // T's root at 600.5 ms past t0 and its child at 530; a row a call. A stored file the first
        // page cannot read just then holds its floor at 600.2, and its scan gives the spans under
        // the floor as well: the page meets T at its child, under the floor, and leaves it for the
        // page whose window reaches its place. That page, the file read again, waits past the 3 s
        // the call has: the call hands on the floor, 600.2, under T's root, as its cursor.
        //   The next call's page meets T by both spans, and T's read now leaves the child out: one
        // match of the two the page met, at the root, above the cursor. Taken by its read, T was
        // sent; it never was. The read is short, and T is named — as one an earlier answer may
        // have sent: T stands at or above the cursor.
        //   With a match of T at 700, above the cursor, the read returns two matches, as many as the
        // page met: the one at 700 lies above the page's top, which the page did not read, and is
        // not counted. T is named all the same.
        var t    = McpTraceTesting.NewTraceId();
        var root = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(t, root, service, "match", t0 + 600 * Ms + Ms / 2),
            new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", t0 + 530 * Ms) { Parent = root });
        if (matchAbove)
            McpTraceTesting.Write(host,
                new McpTraceTesting.Span(t, McpTraceTesting.NewSpanId(), service, "match", t0 + 700 * Ms) { Parent = root });
        host.Engine.Fault(service, t0 + 600 * Ms + Ms / 5, permanent: false);
        host.Engine.Before(service, page: 1, _ =>
        {
            host.Engine.Fault(service, long.MinValue, permanent: false);
            host.Engine.Slow(service, TimeSpan.FromSeconds(5));
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "short after a cut", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var args = Around(t0, ("filter", "{ name = \"match\" }"), ("limit", 1));
        var (first, firstError) = await McpTraceTesting.Call(client, "traces_search", args);
        Assert.False(firstError, first);
        Assert.Empty(Refs(first));
        Assert.Contains("note: the search ran out of its time budget", first);
        string cursor = Regex.Match(first, @"\nmore: call again with the same arguments and cursor=(\S+)\n$").Groups[1].Value;
        Assert.StartsWith($"t1.{t0 + 600 * Ms + Ms / 5}.", cursor);

        host.Engine.Slow(service, TimeSpan.Zero);
        host.Engine.LeaveOut(t, t0 + 530 * Ms);
        var (next, nextError) = await McpTraceTesting.Call(client, "traces_search", [.. args, ("cursor", cursor)]);
        Assert.False(nextError, next);
        Assert.Empty(Refs(next));
        Assert.Contains(NamedAboveNote(t), next);
        Assert.EndsWith("\nend of results\n", next);
    }

    [Fact]
    public async Task AnOverviewWhoseTimeRunsOutInTheReadOfTheWindow_SaysItsSpansWereNotCounted_NotThatThereAreNone()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(145));
        McpTraceTesting.Write(host, One(service, "a", t0), One(service, "b", t0 + Ms));
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "an overview out of time", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        const string Budget = "\nnote: the overview ran out of its time budget; what is missing below was not counted. Narrow the window.\n";
        const string NotCounted = "\nThe spans were not counted: the time ran out before the trace store had read the window.\n";
        try
        {
            // The read of the window outlasts the 3 s a call has: no span was counted, and the answer
            // says so — no count in its head, and not "no spans", which nothing read can tell.
            host.Stats.After = static ct => Task.Delay(TimeSpan.FromSeconds(30), ct);
            var (cut, cutError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0));
            Assert.False(cutError, cut);
            string head = cut[..cut.IndexOf('\n')];
            Assert.StartsWith("traces ", head);
            Assert.DoesNotContain(" span", head);
            Assert.DoesNotContain("with an error", head);
            Assert.Contains(Budget, cut);
            Assert.DoesNotContain("No spans", cut);
            Assert.EndsWith(NotCounted, cut);

            // A read that comes back after the time has run out counts all the same: the head has its
            // count and the service its row, beside the note that the time ran out.
            host.Stats.After = static _ => Task.Delay(TimeSpan.FromSeconds(4));
            var (late, lateError) = await McpTraceTesting.Call(client, "traces_overview", Around(t0));
            Assert.False(lateError, late);
            Assert.Contains(" · 2 spans · 0 with an error\n", late);
            Assert.Matches($@"(?m)^{service}\s+2\s+0\s+0%\s", late);
            Assert.Contains(Budget, late);
            Assert.DoesNotContain(NotCounted, late);
        }
        finally
        {
            host.Stats.After = null;
        }

        // Both are recorded as calls that ran out of time.
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        Assert.Equal(2, activity.GetProperty("calls").EnumerateArray().Count(static c => c.GetProperty("status").GetString() == "Timed out"));
    }
}
