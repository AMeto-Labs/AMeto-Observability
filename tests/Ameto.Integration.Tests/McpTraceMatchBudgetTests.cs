using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Ameto.Integration.Tests.McpTraceScanTests;

namespace Ameto.Integration.Tests;

/// <summary>
/// ONE BUDGET OF MATCHES A CALL (<see cref="Ameto.Tracing.TraceQL.TraceQLMatchBudget"/>): a trace search's
/// regular expressions match for 5 s all together — its pages and its reads of whole traces —, as a query
/// on the Traces page does, and the preview's pages do too. A call the engine stops after it moved answers
/// what it sent, with its cursor, a note in the engine's words and the status <c>Trimmed</c>; one that did
/// not move is refused in those words, so a place the filter cannot get past is never offered again.
///
/// <para>Every match costs one step of the budget's clock (<see cref="MatchBudgetForTest"/>), 1 ms, so a
/// limit is a number of matches. The trace store is read through <see cref="SkippingTraces"/>, whose scan
/// is the engine's scan over its search: a page asks its filter about every span the search hands it, up
/// to one more than ten times the traces the page keeps — 501 for the 50 traces of a call of up to 40 —,
/// newest first, and the spans a test names <see cref="McpStoppedFilter.Unscanned"/>… are met only by a
/// read of their trace by id. A read asks it about every span of the trace in the window.</para>
/// </summary>
public sealed class McpTraceMatchBudgetTests(McpTraceStoppedFilterTests.Host host) : IClassFixture<McpTraceStoppedFilterTests.Host>
{
    private const string Filter = "{ name =~ \"GET.*\" }";

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(1);

    private static readonly Regex More = new(@"\nmore: call again with the same arguments and cursor=(\S+)\n$");

    internal const string PartNote =
        "note: the search stopped before the end of the window, so this is a part of the result. The filter could not be run to its end: ";

    /// <summary>
    /// Traces of the sizes given, a millisecond apart from <paramref name="top"/> down, one trace's spans
    /// after another — the first trace the newest —, each span's name matched by <see cref="Filter"/>, and a
    /// trace's root its earliest span; and the traces' ids, newest first.
    /// </summary>
    private static (McpTraceTesting.Span[] Spans, List<string> Traces) Stack(string service, long top, params int[] sizes)
    {
        var  spans  = new List<McpTraceTesting.Span>();
        var  traces = new List<string>(sizes.Length);
        long at     = top;
        foreach (int size in sizes)
        {
            var trace = McpTraceTesting.NewTraceId();
            var root  = McpTraceTesting.NewSpanId();
            for (int j = 1; j < size; j++, at -= Ms)
                spans.Add(new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "GET /" + j, at) { Parent = root });
            spans.Add(new McpTraceTesting.Span(trace, root, service, "GET /", at));
            at -= Ms;
            traces.Add(trace.ToString());
        }
        return ([.. spans], traces);
    }

    private static string? CursorOf(string answer) => More.Match(answer) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The cursor of an answer, the size budget's words before it or not.</summary>
    private static string? AnyCursorOf(string answer) => AnyMore.Match(answer) is { Success: true } m ? m.Groups[1].Value : null;

    private static readonly Regex AnyMore = new(@"\nmore: [^\n]*cursor=(\S+)\n$");

    private async Task<(string Service, List<string> Traces, string ProfileId, HttpClient Admin, string Key, long Top)> WriteAsync(
        string profileName, params int[] sizes)
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        long   top     = McpTraceTesting.Ago(TimeSpan.FromMinutes(10));
        var (spans, traces) = Stack(service, top, sizes);
        McpTraceTesting.Write(host, spans);
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, profileName, [service]);
        return (service, traces, profileId, admin, key, top);
    }

    /// <summary>
    /// TWO PAGES, EACH UNDER THE LIMIT, TOGETHER PAST IT: the call answers the rows of the first, with a
    /// cursor, the engine's words and <c>Trimmed</c>. Sixty traces of 25 spans, thirty a call, so a page
    /// keeps twenty of them — its scan hands over 500 spans — and the call asks a second. The first page
    /// asks its filter about 501 spans and its reads about 500, 1 001 matches under a limit of 1 200; the
    /// second's scan passes it. With a budget each, or reads outside it, the call would send thirty rows
    /// and no note.
    /// </summary>
    [Fact]
    public async Task ACallWhosePagesTogetherSpendItsBudget_AnswersTheRowsSent_WithACursorAndTheEnginesWords()
    {
        var (_, traces, profileId, admin, key, top) = await WriteAsync("pages together", [.. Enumerable.Repeat(25, 60)]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        (string Text, bool IsError) answer;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(1_200), Step))
            answer = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter), ("limit", 30)));

        Assert.False(answer.IsError, answer.Text);
        Assert.Equal(traces.Take(20), Refs(answer.Text));
        Assert.Contains(PartNote + "The regular expressions of this query ran longer than 1200 ms in all, over 1201 matches", answer.Text);
        Assert.Contains("was \"GET.*\" on a value of", answer.Text);
        // What the call that goes on meets, said by the server's own limit, not the one this test turned down.
        Assert.Contains(" The call with the cursor below goes on with 5 s of pattern matching of its own and is refused if it stops at the same place.\n", answer.Text);
        Assert.NotNull(CursorOf(answer.Text));

        var call = Assert.Single(await McpStoppedFilter.CallsAsync(admin, profileId));
        Assert.Equal("Trimmed", call.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, call.GetProperty("refusalKind").ValueKind);
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    /// <summary>
    /// A SEARCH CARRIED ON BY ITS CURSORS SENDS EVERY TRACE ONCE: each call has a budget of its own — one
    /// that outlived its call would refuse the next at once —, the first two stop after twenty rows, and
    /// the third reads the last twenty, 1 000 matches, to the end.
    /// </summary>
    [Fact]
    public async Task ASearchCarriedOnByItsCursors_SendsEveryTraceOnce_EachCallWithABudgetOfItsOwn()
    {
        var (_, traces, profileId, admin, key, top) = await WriteAsync("cursors on", [.. Enumerable.Repeat(25, 60)]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var answers = new List<string>();
        string? cursor = null;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(1_200), Step))
            for (int i = 0; i < 6; i++)
            {
                var (text, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null
                    ? Around(top, ("filter", Filter), ("limit", 30))
                    : Around(top, ("filter", Filter), ("limit", 30), ("cursor", cursor)));
                Assert.False(error, text);
                answers.Add(text);
                if ((cursor = CursorOf(text)) is null) break;
            }

        Assert.Equal(3, answers.Count);
        Assert.Equal(traces, answers.SelectMany(Refs));
        Assert.All(answers.Take(2), static a => Assert.Contains(PartNote, a));
        Assert.DoesNotContain(PartNote, answers[2]);
        Assert.EndsWith("\nend of results\n", answers[2]);

        var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString());
        Assert.Equal(["OK", "Trimmed", "Trimmed"], statuses.Order(StringComparer.Ordinal));
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    /// <summary>
    /// THE BUDGET SPENT IN THE READ OF A WHOLE TRACE, AFTER ROWS WERE SENT: the rows before it stand, the
    /// trace whose read it stopped is not sent, and the next call sends it. Ten traces of 25 spans, one
    /// page: 250 matches, then 25 a read; the seventh read passes 400. The next call asks its page about
    /// the spans under the cursor, 101, and reads the last four.
    /// </summary>
    [Fact]
    public async Task ABudgetSpentInTheReadOfAWholeTrace_AfterRowsWereSent_KeepsThem_AndTheNextCallSendsTheRest()
    {
        var (_, traces, profileId, admin, key, top) = await WriteAsync("spent in a read", [.. Enumerable.Repeat(25, 10)]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        (string Text, bool IsError) first, next;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(400), Step))
        {
            first = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter)));
            next  = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter), ("cursor", CursorOf(first.Text))));
        }

        Assert.False(first.IsError, first.Text);
        Assert.Equal(traces.Take(6), Refs(first.Text));
        Assert.Contains(PartNote + "The regular expressions of this query ran longer than 400 ms in all, over 401 matches", first.Text);
        Assert.False(next.IsError, next.Text);
        Assert.Equal(traces.Skip(6), Refs(next.Text));
        Assert.EndsWith("\nend of results\n", next.Text);
        Assert.Equal(2, (await McpStoppedFilter.CallsAsync(admin, profileId)).Count);
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    /// <summary>
    /// A CURSOR TO A PLACE THE FILTER CANNOT GET PAST IS NOT HANDED ON AGAIN. The first call sends twenty
    /// traces of 25 spans, 1 001 matches, and the scan of its second page passes 1 200: a part, and a
    /// cursor. Under it lies one trace of 1 000 spans, whose read alone passes the limit: the call that
    /// goes on from the cursor asks its page about 501 spans and stops in that read, before it moved — it
    /// is refused in the engine's words, with no cursor, and is not handed the same one back.
    /// </summary>
    [Fact]
    public async Task ACallThatCannotGetPastWhereTheLastOneStopped_IsRefusedInWords_NotHandedTheSameCursor()
    {
        var (_, traces, profileId, admin, key, top) =
            await WriteAsync("same place", [.. Enumerable.Repeat(25, 20), 1_000, .. Enumerable.Repeat(25, 5)]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        (string Text, bool IsError) first, again;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(1_200), Step))
        {
            first = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter), ("limit", 30)));
            again = await McpTraceTesting.Call(client, "traces_search",
                Around(top, ("filter", Filter), ("limit", 30), ("cursor", CursorOf(first.Text))));
        }

        Assert.False(first.IsError, first.Text);
        Assert.Equal(traces.Take(20), Refs(first.Text));
        Assert.NotNull(CursorOf(first.Text));

        Assert.True(again.IsError, again.Text);
        Assert.StartsWith(
            "The filter could not be run to its end: The regular expressions of this query ran longer than 1200 ms in all, over 1201 matches",
            again.Text);
        Assert.DoesNotContain("cursor=", again.Text);
        Assert.DoesNotContain(traces[20], again.Text);

        var calls = await McpStoppedFilter.CallsAsync(admin, profileId);
        Assert.Equal(["Refused", "Trimmed"], calls.Select(static c => c.GetProperty("status").GetString()).Order(StringComparer.Ordinal));
        Assert.Contains(calls, static c => c.GetProperty("refusalKind").GetString() == "input");
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    /// <summary>
    /// A CALL THAT READ A PAGE THROUGH AND SENT NO ROW HAS MOVED: stopped on its next page, it hands on a
    /// cursor — not "no traces match", which nothing read can tell, nor a refusal. Twenty traces of thirty
    /// spans, interleaved, so the page's 500 spans hold 25 of each and its floor lies above every trace's
    /// earliest span: it sends none, and its scan and reads come to 1 101 matches. The next page's scan
    /// passes 1 150. The call that goes on reads the last hundred spans and the twenty traces, 700 matches,
    /// and sends them all.
    /// </summary>
    [Fact]
    public async Task ACallThatReadAPageThroughWithoutARow_StoppedOnTheNext_HandsOnACursor()
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        long   top     = McpTraceTesting.Ago(TimeSpan.FromMinutes(10));
        var traces = Enumerable.Range(0, 20).Select(static _ => (Id: McpTraceTesting.NewTraceId(), Root: McpTraceTesting.NewSpanId())).ToList();
        var spans  = new List<McpTraceTesting.Span>(600);
        for (int j = 0; j < 30; j++)
            for (int k = 0; k < 20; k++)
            {
                long at = top - (j * 20 + k) * Ms;
                spans.Add(j == 29
                    ? new McpTraceTesting.Span(traces[k].Id, traces[k].Root, service, "GET /", at)
                    : new McpTraceTesting.Span(traces[k].Id, McpTraceTesting.NewSpanId(), service, "GET /" + j, at) { Parent = traces[k].Root });
            }
        McpTraceTesting.Write(host, [.. spans]);
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "no row yet", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        (string Text, bool IsError) first, next;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(1_150), Step))
        {
            first = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter)));
            next  = await McpTraceTesting.Call(client, "traces_search", Around(top, ("filter", Filter), ("cursor", CursorOf(first.Text))));
        }

        Assert.False(first.IsError, first.Text);
        Assert.StartsWith("0 traces · ", first.Text);
        Assert.Empty(Refs(first.Text));
        Assert.Contains(PartNote, first.Text);
        Assert.DoesNotContain("No traces match", first.Text);
        Assert.NotNull(CursorOf(first.Text));

        Assert.False(next.IsError, next.Text);
        Assert.Equal(traces.Select(static t => t.Id.ToString()), Refs(next.Text));
        Assert.EndsWith("\nend of results\n", next.Text);

        var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString());
        Assert.Equal(["OK", "Trimmed"], statuses.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// ONE MATCH PAST ITS CLOCK, AFTER A ROW WAS SENT, IS THE SAME STOP: the row stands, the note says the
    /// pattern's words, and the call that goes on meets the same value before it moves and is refused. The
    /// page meets both traces by their roots; the older one's read meets a span the page's scan left out,
    /// whose name the pattern is stopped on.
    /// </summary>
    [Fact]
    public async Task APatternPastItsClockAfterARowWasSent_KeepsTheRow_AndTheCallThatGoesOnIsRefused()
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        long   t0      = McpTraceTesting.Ago(TimeSpan.FromMinutes(2));
        var newer = McpTraceTesting.NewTraceId();
        var older = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(newer, McpTraceTesting.NewSpanId(), service, "scanned_okx", t0 + 10 * Ms),
            new McpTraceTesting.Span(older, root, service, "scanned_okx", t0),
            new McpTraceTesting.Span(older, McpTraceTesting.NewSpanId(), service, McpStoppedFilter.Unscanned + McpStoppedFilter.LongName,
                                     t0 + Ms) { Parent = root });
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow after a row", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        string filter = $"{{ name =~ `{McpStoppedFilter.Slow}` }}";
        var first = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", filter)));
        Assert.False(first.IsError, first.Text);
        Assert.Equal([newer.ToString()], Refs(first.Text));
        Assert.Contains(PartNote + $"The regular expression \"{McpStoppedFilter.Slow}\" ran longer than 250 ms on one value of 2009 characters",
                        first.Text);

        var again = await McpTraceTesting.Call(client, "traces_search", Around(t0, ("filter", filter), ("cursor", CursorOf(first.Text))));
        Assert.True(again.IsError, again.Text);
        Assert.StartsWith($"The filter could not be run to its end: The regular expression \"{McpStoppedFilter.Slow}\" ran longer than 250 ms",
                          again.Text);
        Assert.DoesNotContain(older.ToString(), again.Text);

        var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString());
        Assert.Equal(["Refused", "Trimmed"], statuses.Order(StringComparer.Ordinal));
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    /// <summary>
    /// A STOP IN AN ANSWER THE SIZE BUDGET CUTS TOO: the cursor stands under the last row shown, not under
    /// the last one sent, and the call that goes on sends those the budget left out. Eighty traces of ten
    /// spans, forty a call, the smallest answer budget, which holds some twenty of these rows: a page keeps
    /// fifty traces — 501 matches —, and each read is ten more, so a limit of 801 stops the call at its
    /// 31st read, with thirty rows sent and fewer shown. Both say so: the note of the stop, and the size
    /// budget's words at the cursor. Every trace comes once, in order, over the calls the cursors make.
    /// </summary>
    [Fact]
    public async Task AStopInAnAnswerTheSizeBudgetCuts_HandsOnTheCursorOfTheLastRowShown_AndTheNextCallSendsTheRest()
    {
        var (_, traces, profileId, admin, key, top) = await WriteAsync("stopped and cut", [.. Enumerable.Repeat(10, 80)]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        using (var smallest = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 }))
            Assert.Equal(HttpStatusCode.OK, smallest.StatusCode);
        try
        {
            var answers = new List<string>();
            string? cursor = null;
            using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(801), Step))
                for (int i = 0; i < 10; i++)
                {
                    var (text, error) = await McpTraceTesting.Call(client, "traces_search", cursor is null
                        ? Around(top, ("filter", Filter), ("limit", 40))
                        : Around(top, ("filter", Filter), ("limit", 40), ("cursor", cursor)));
                    Assert.False(error, text);
                    answers.Add(text);
                    if ((cursor = AnyCursorOf(text)) is null) break;
                }

            int shown = Refs(answers[0]).Count;
            Assert.InRange(shown, 1, 29);
            Assert.Equal(traces.Take(shown), Refs(answers[0]));
            Assert.Contains(PartNote + "The regular expressions of this query ran longer than 801 ms in all, over 802 matches", answers[0]);
            Assert.Contains("\nmore: the answer reached its size budget. call again with the same arguments and cursor=", answers[0]);
            Assert.Equal(traces[shown], Refs(answers[1])[0]);
            Assert.Equal(traces, answers.SelectMany(Refs));
            Assert.EndsWith("\nend of results\n", answers[^1]);

            var statuses = (await McpStoppedFilter.CallsAsync(admin, profileId)).Select(static c => c.GetProperty("status").GetString()).ToList();
            Assert.Equal(answers.Count, statuses.Count);
            Assert.Contains("Trimmed", statuses);
            Assert.Empty(host.Errors.OfAStoppedFilter());
        }
        finally
        {
            using var back = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 8_000 });
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }
    }

    /// <summary>
    /// THE PREVIEW'S PAGES SHARE ONE BUDGET: 2 601 spans no name of which the pattern matches, newest, and
    /// under them one it does. The preview's first page asks its filter about 2 001 of them and finds none;
    /// the second, about the rest and the match, 602 — under a limit of 2 500 alone, past it with the
    /// first. A 400 at the query, in the engine's words; with a budget a page it would have found the span.
    /// </summary>
    [Fact]
    public async Task ThePreviewsPagesShareOneBudget_AndOneSpentAcrossThemIsA400AtTheQuery()
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        long   top     = McpTraceTesting.Ago(TimeSpan.FromMinutes(10));
        var spans = new List<McpTraceTesting.Span>(2_602);
        for (int i = 0; i < 2_601; i++) spans.Add(One(service, "noise", top - i * Ms));
        spans.Add(One(service, "GET /found", top - 2_601 * Ms));
        McpTraceTesting.Write(host, [.. spans]);
        var admin = host.CreateClient();

        HttpResponseMessage response;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(2_500), Step))
            response = await admin.PostAsJsonAsync("/api/mcp/preview",
                new { signal = "traces", query = $"service = \"{service}\" && name =~ \"GET.*\"" });

        using (response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var refusal = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.StartsWith(
                "TraceQL error: The regular expressions of this query ran longer than 2500 ms in all, over 2501 matches",
                refusal.GetProperty("error").GetString());
            Assert.Equal("query", refusal.GetProperty("field").GetString());
        }
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }
}
