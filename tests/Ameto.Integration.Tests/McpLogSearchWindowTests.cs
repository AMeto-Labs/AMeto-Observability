using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// A log search that goes on from a cursor reads the window of its first call, and is the search
/// of its first call. The cursor holds the window and the instant its relative times were resolved
/// against, so a call that goes on later — its now moved on — reads the same window: newest first,
/// the events near the window's start still come, which a window resolved again would leave below
/// its start; oldest first, so do those a start that rose past the cursor would skip; and events
/// after the window's end do not come. It holds a print of the filter, the service, the levels and
/// the order too: a call that goes on with others is refused, where before it read another search
/// past the cursor and ended over it without a word. A published tool goes on the same way. A
/// cursor of two parts, as the releases before this one gave it, is read as they read it.
/// </summary>
public sealed class McpLogSearchWindowTests(McpLogSearchWindowTests.Host host) : IClassFixture<McpLogSearchWindowTests.Host>
{
    /// <summary>A host whose AI calls take their now from <see cref="Clock"/>.</summary>
    public sealed class Host : AmetoWebAppFactory
    {
        public CallClock Clock { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddKeyedSingleton<TimeProvider>(McpToolHost.ClockKey, Clock));
        }
    }

    /// <summary>The system's clock, or the instant a test fixes it at (<see cref="Fixed"/>).</summary>
    public sealed class CallClock : TimeProvider
    {
        private long _fixedTicks;   // 0: not fixed

        public DateTimeOffset? Fixed
        {
            get => Interlocked.Read(ref _fixedTicks) is var ticks && ticks != 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
            set => Interlocked.Exchange(ref _fixedTicks, value?.UtcTicks ?? 0);
        }

        public override DateTimeOffset GetUtcNow() => Fixed ?? base.GetUtcNow();
    }

    /// <summary>The refusal of a cursor another search handed on, passed to <c>logs_search</c>.</summary>
    private const string OtherSearch =
        "'cursor' was handed on by a search with another filter, service, levels or order. " +
        "Pass them as the call that handed it on did, or leave the cursor out to start this search from its top.";

    /// <summary>The same, passed to published tool <paramref name="tool"/>, which takes values: never a filter or an order.</summary>
    private static string OtherValues(string tool) =>
        $"'cursor' was handed on by another search: a call of {tool} with other values, a call of {tool} before it was changed, " +
        "or a call of another tool. Pass the values the call that handed it on did, or leave the cursor out to start this search from its top.";

    /// <summary>The same, passed to published tool <paramref name="tool"/>, which takes no values at all.</summary>
    private static string ToolChanged(string tool) =>
        $"'cursor' was handed on by another search: a call of {tool} before it was changed, or a call of another tool. " +
        "Leave the cursor out to start this search from its top.";

    private static Task<(string Text, bool IsError)> Call(McpClient client, string tool, params (string Key, object? Value)[] args) =>
        McpTesting.CallAsync(client, tool, args.ToDictionary(static a => a.Key, static a => a.Value));

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>An instant as a note writes it: to the millisecond, what is under it cut off.</summary>
    private static string Ms(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>An instant rounded up to its millisecond, and written so.</summary>
    private static string MsUp(DateTimeOffset at) =>
        Ms(new DateTimeOffset((at.UtcTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, TimeSpan.Zero));

    private static DateTimeOffset WholeSecond(DateTimeOffset at) =>
        new(at.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>Three hours ago, 734.5678 ms past a second: an instant that a window in whole seconds, or whole milliseconds, misses.</summary>
    private static DateTimeOffset OddInstant() => WholeSecond(DateTimeOffset.UtcNow).AddHours(-3).AddTicks(7_345_678);

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The window an answer's header names.</summary>
    private static string Window(string answer) =>
        Regex.Match(answer, @" · (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d … \d{4}-\d\d-\d\d \d\d:\d\d:\d\d) UTC · ").Groups[1].Value;

    private static string? Cursor(string answer) => Regex.Match(answer, @"cursor=(\S+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>A cursor's parts with some put in others' place.</summary>
    private static string With(string[] parts, params (int Index, string Value)[] swaps)
    {
        string[] copy = [.. parts];
        foreach (var (index, value) in swaps) copy[index] = value;
        return string.Join('.', copy);
    }

    /// <summary>The marks of the events an answer shows (<c>ev01</c> …), in its order.</summary>
    private static List<string> Marks(string answer) => [.. Regex.Matches(answer, @"\bev\d\d\b").Select(static m => m.Value)];

    private static McpTesting.Event At(string service, string mark, DateTimeOffset at) =>
        new(service, "Window step {Mark}") { Properties = { ["Mark"] = mark }, At = at };

    /// <summary>The note of a call that goes on from a cursor in another window, and leaves nothing of this one out.</summary>
    private static string NothingLeftOut(DateTimeOffset from, DateTimeOffset to, DateTimeOffset handedFrom, DateTimeOffset handedTo) =>
        $"note: this window, {Ms(from)} … {Ms(to)} UTC, is not the one the cursor was handed on in, {Ms(handedFrom)} … {Ms(handedTo)} UTC; " +
        "the search goes on from the cursor in this one.\n";

    /// <summary>The note of a call that goes on from a cursor in another window, and leaves <paramref name="part"/> of this one out.</summary>
    private static string LeftOut(DateTimeOffset from, DateTimeOffset to, DateTimeOffset handedFrom, DateTimeOffset handedTo, string part) =>
        $"note: this window, {Ms(from)} … {Ms(to)} UTC, is not the one the cursor was handed on in, {Ms(handedFrom)} … {Ms(handedTo)} UTC: " +
        $"the search goes on from the cursor in this one, and its events {part} UTC, which no call before read, are not in these results. " +
        "Pass from and to as the call that handed it on did, to go on in that window, or leave the cursor out to search this one afresh.\n";

    /// <summary>
    /// A search read out: its first call at <paramref name="first"/>, each call after it with the
    /// cursor the one before handed on, the same arguments, and a clock <paramref name="step"/> later.
    /// </summary>
    private async Task<List<string>> ReadOutAsync(McpClient client, string tool, DateTimeOffset first, TimeSpan step, params (string Key, object? Value)[] args)
    {
        var answers = new List<string>();
        string? cursor = null;
        try
        {
            for (int i = 0; ; i++)
            {
                Assert.True(i < 10, "the cursor does not advance");
                host.Clock.Fixed = first + step * i;
                var (text, isError) = await Call(client, tool, cursor is null ? args : [.. args, ("cursor", cursor)]);
                Assert.False(isError, text);
                answers.Add(text);
                if ((cursor = Cursor(text)) is null) return answers;
            }
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    /// <summary>A published tool over <paramref name="service"/>'s events, one event an answer, granted to <paramref name="profile"/>.</summary>
    private static async Task<string> PublishAsync(HttpClient admin, string service, string profile, string order)
    {
        string name = "window_" + Guid.NewGuid().ToString("N")[..8];
        using var saved = await admin.PostAsJsonAsync("/api/mcp/tools", new
        {
            name,
            description          = "The events of one service, one an answer.",
            filter               = $"@service = '{service}'",
            defaultWindowMinutes = 60,
            maxEvents            = 1,
            order,
            published            = true,
            profiles             = new[] { profile },
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return name;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewestFirst_ACallThatGoesOnLater_ReadsTheWindowOfTheFirst_ToItsStart(bool published)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        // The first call's default window is the hour up to t. ev01 lies 5 min under its end, ev02
        // 30 min, ev03 10 s above its start; ev09 5 min past its end. One event a call, each call 20
        // min after the one before: a window resolved again would start 40 min under t by the third
        // call, and ev03 would never come.
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-60).AddSeconds(10)),
            At(service, "ev09", t.AddMinutes(5)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = $"newest later, published: {published}", services = new[] { service } });
        string tool = published ? await PublishAsync(admin, service, profile, "newest") : "logs_search";
        await using var client = await McpTesting.ConnectAsync(host, key);

        var answers = await ReadOutAsync(client, tool, t, TimeSpan.FromMinutes(20), published ? [] : [("limit", 1)]);
        Assert.Equal(["ev01", "ev02", "ev03"], answers.SelectMany(Marks));
        Assert.All(answers, answer => Assert.Equal($"{Stamp(t.AddHours(-1))} … {Stamp(t)}", Window(answer)));
        Assert.All(answers, static answer => Assert.DoesNotContain("note:", answer));
        Assert.All(answers[..^1], static answer => Assert.Contains("\nmore: call again with the same arguments and cursor=", answer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldestFirst_ACallThatGoesOnLater_ReadsTheWindowOfTheFirst_AndNothingPastItsEnd(bool published)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        // ev01 10 s above the start of the hour up to t, ev02 50 min under t, ev03 40 min; ev09 5
        // min past t. One event a call, each call 20 min after the one before: a window resolved
        // again would start at 40 min under t by the second call — past ev02 — and reach past t to
        // ev09, which is not in the window of the first.
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-60).AddSeconds(10)),
            At(service, "ev02", t.AddMinutes(-50)),
            At(service, "ev03", t.AddMinutes(-40)),
            At(service, "ev09", t.AddMinutes(5)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = $"oldest later, published: {published}", services = new[] { service } });
        string tool = published ? await PublishAsync(admin, service, profile, "oldest") : "logs_search";
        await using var client = await McpTesting.ConnectAsync(host, key);

        var answers = await ReadOutAsync(client, tool, t, TimeSpan.FromMinutes(20), published ? [] : [("limit", 1), ("order", "oldest")]);
        Assert.Equal(["ev01", "ev02", "ev03"], answers.SelectMany(Marks));
        Assert.All(answers, answer => Assert.Equal($"{Stamp(t.AddHours(-1))} … {Stamp(t)}", Window(answer)));
        Assert.All(answers, static answer => Assert.DoesNotContain("note:", answer));
    }

    [Fact]
    public async Task ACallThatGoesOn_WithTheFirstCallsRelativeTimesOrNone_ReadsTheWindowOfTheFirst()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        // The first call names its window relative to its now: the two hours up to a minute before
        // t. ev08 lies past its end, ev09 under its start. The calls after it come half an hour
        // apart: the next two with the same relative times, which mean the first call's window
        // only if they are resolved against its now; the last with none, the cursor's window.
        await McpTesting.IngestAsync(admin,
            At(service, "ev08", t.AddSeconds(-30)),
            At(service, "ev01", t.AddMinutes(-10)),
            At(service, "ev02", t.AddMinutes(-100)),
            At(service, "ev03", t.AddMinutes(-110)),
            At(service, "ev04", t.AddMinutes(-115)),
            At(service, "ev09", t.AddMinutes(-125)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "relative times", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = new List<string>();
        string? cursor = null;
        try
        {
            foreach (var (minutes, relative) in ((int, bool)[])[(0, true), (30, true), (60, true), (90, false)])
            {
                host.Clock.Fixed = t.AddMinutes(minutes);
                (string Key, object? Value)[] args = relative ? [("limit", 1), ("from", "-2h"), ("to", "-1m")] : [("limit", 1)];
                var (text, isError) = await Call(client, "logs_search", cursor is null ? args : [.. args, ("cursor", cursor)]);
                Assert.False(isError, text);
                answers.Add(text);
                cursor = Cursor(text);
            }
        }
        finally
        {
            host.Clock.Fixed = null;
        }
        Assert.Equal(["ev01", "ev02", "ev03", "ev04"], answers.SelectMany(Marks));
        Assert.All(answers, answer => Assert.Equal($"{Stamp(t.AddHours(-2))} … {Stamp(t.AddMinutes(-1))}", Window(answer)));
        Assert.All(answers, static answer => Assert.DoesNotContain("note:", answer));
    }

    [Fact]
    public async Task ACursorOfTwoParts_AsTheReleasesBeforeGaveIt_IsReadAsTheyReadIt()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-40)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "a cursor of two parts", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("limit", 1));
            Assert.False(firstError, first);
            Assert.Equal(["ev01"], Marks(first));
            string[] parts = Cursor(first)!.Split('.');
            Assert.Equal(6, parts.Length);
            string place = string.Join('.', parts[..2]);

            // The place alone, as an earlier release handed it on: the call resolves its window
            // against its own now, and goes on after the place.
            host.Clock.Fixed = t.AddMinutes(10);
            var (next, nextError) = await Call(client, "logs_search", ("limit", 1), ("cursor", place));
            Assert.False(nextError, next);
            Assert.Equal($"{Stamp(t.AddMinutes(-50))} … {Stamp(t.AddMinutes(10))}", Window(next));
            Assert.Equal(["ev02"], Marks(next));
            Assert.DoesNotContain("note:", next);

            // With a filter and levels the first call did not pass: the place carries no print of
            // a search, and the call searches with what it passes, as before.
            var (other, otherError) = await Call(client, "logs_search",
                ("limit", 1), ("filter", "Window step"), ("levels", "Information,Warning"), ("cursor", place));
            Assert.False(otherError, other);
            Assert.Equal(["ev02"], Marks(other));

            // ev02's place alone, 15 min later: the window the call resolves, 60 min to its now,
            // holds nothing under the place — ev03 fell off its bottom. The end of what the
            // answers before sent, as after any cursor; not that no events match.
            string atEv02 = string.Join('.', Cursor(next)!.Split('.')[..2]);
            host.Clock.Fixed = t.AddMinutes(25);
            var (end, endError) = await Call(client, "logs_search", ("limit", 1), ("cursor", atEv02));
            Assert.False(endError, end);
            Assert.Empty(Marks(end));
            Assert.Contains("\nend of results\n", end);
            Assert.DoesNotContain("No events match", end);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Theory]
    [InlineData("newest", false)]
    [InlineData("oldest", false)]
    [InlineData("newest", true)]
    [InlineData("oldest", true)]
    public async Task ACallThatGoesOnInAnotherWindow_SaysSoToTheMillisecond_AndNamesThePartNoCallRead(string order, bool published)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = OddInstant();
        bool newest = order == "newest";
        // Newest first, the first call sends ev01 and stops; oldest first, ev03. The next ones go
        // on from its cursor 10 min later, over another window: one end named, the other the
        // cursor window's — or both, as the header writes them.
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-55)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = $"another window {order}, published: {published}", services = new[] { service } });
        string tool = published ? await PublishAsync(admin, service, profile, order) : "logs_search";
        (string Key, object? Value)[] args = published ? [] : [("limit", 1), ("order", order)];
        await using var client = await McpTesting.ConnectAsync(host, key);
        DateTimeOffset handedFrom = t.AddHours(-1), handedTo = t;
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, tool, args);
            Assert.False(firstError, first);
            Assert.Equal([newest ? "ev01" : "ev03"], Marks(first));
            string cursor = Cursor(first)!;
            host.Clock.Fixed = t.AddMinutes(10);
            Task<(string Text, bool IsError)> GoOn(params (string Key, object? Value)[] window) =>
                Call(client, tool, [.. args, ("cursor", cursor), .. window]);

            // Within the part the calls before read: the window is another, and nothing of it is left out.
            var (inside, insideError) = await GoOn(newest ? ("to", Iso(t.AddMinutes(-1))) : ("from", Iso(t.AddMinutes(-59))));
            Assert.False(insideError, inside);
            Assert.Contains(newest
                ? NothingLeftOut(handedFrom, t.AddMinutes(-1), handedFrom, handedTo)
                : NothingLeftOut(t.AddMinutes(-59), handedTo, handedFrom, handedTo), inside);
            Assert.Equal(["ev02"], Marks(inside));

            // The end the calls before read from is the cursor window's own, the other end named:
            // nothing is left out either. And with nothing left past the cursor in this window, the
            // answer is the end of what the answers before sent — not that no events match.
            var (atEdge, atEdgeError) = await GoOn(newest ? ("from", Iso(t.AddMinutes(-10))) : ("to", Iso(t.AddMinutes(-50))));
            Assert.False(atEdgeError, atEdge);
            Assert.Contains(newest
                ? NothingLeftOut(t.AddMinutes(-10), handedTo, handedFrom, handedTo)
                : NothingLeftOut(handedFrom, t.AddMinutes(-50), handedFrom, handedTo), atEdge);
            Assert.Empty(Marks(atEdge));
            Assert.Contains("\nend of results\n", atEdge);
            Assert.DoesNotContain("No events match", atEdge);

            // Past it: a part no call read, named to the millisecond — a start rounded up, so that
            // the part named holds all of it.
            var (outside, outsideError) = await GoOn(newest ? ("to", Iso(t.AddMinutes(10))) : ("from", Iso(t.AddHours(-2))));
            Assert.False(outsideError, outside);
            Assert.Contains(newest
                ? LeftOut(handedFrom, t.AddMinutes(10), handedFrom, handedTo, "after " + Ms(handedTo))
                : LeftOut(t.AddHours(-2), handedTo, handedFrom, handedTo, "before " + MsUp(handedFrom)), outside);
            Assert.Equal(["ev02"], Marks(outside));

            // A millisecond past it, in the same second as the cursor window's end (its start,
            // oldest first): a part no call read all the same, and named.
            var (msPast, msPastError) = await GoOn(newest ? ("to", Iso(handedTo.AddMilliseconds(1))) : ("from", Iso(handedFrom.AddMilliseconds(-1))));
            Assert.False(msPastError, msPast);
            Assert.Contains(newest
                ? LeftOut(handedFrom, handedTo.AddMilliseconds(1), handedFrom, handedTo, "after " + Ms(handedTo))
                : LeftOut(handedFrom.AddMilliseconds(-1), handedTo, handedFrom, handedTo, "before " + MsUp(handedFrom)), msPast);
            Assert.Equal(["ev02"], Marks(msPast));

            // The window as the header writes it, in whole seconds: a part of a second off the
            // cursor's, which the note shows — and oldest first, a part under the cursor window's
            // start that no call read.
            var (copied, copiedError) = await GoOn(("from", Stamp(handedFrom)), ("to", Stamp(handedTo)));
            Assert.False(copiedError, copied);
            Assert.Equal($"{Stamp(handedFrom)} … {Stamp(handedTo)}", Window(copied));
            Assert.Contains(newest
                ? NothingLeftOut(WholeSecond(handedFrom), WholeSecond(handedTo), handedFrom, handedTo)
                : LeftOut(WholeSecond(handedFrom), WholeSecond(handedTo), handedFrom, handedTo, "before " + MsUp(handedFrom)), copied);
            Assert.Equal(["ev02"], Marks(copied));

            // An end that leaves the window empty against the cursor's other end: refused, saying which.
            var (empty, emptyError) = await GoOn(newest ? ("to", Iso(t.AddHours(-2))) : ("from", Iso(t.AddMinutes(30))));
            Assert.True(emptyError, empty);
            Assert.Contains(newest
                ? "'to' is earlier than the start of the window the cursor was handed on in"
                : "'from' is later than the end of the window the cursor was handed on in", empty);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task ACallThatGoesOn_WithAnotherFilterServiceLevelsOrOrder_IsRefused_AndWithOtherFieldsOrLimit_GoesOn()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService(), neighbour = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-40)),
            At(neighbour, "ev09", t.AddMinutes(-10)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = "another search", services = new[] { service, neighbour } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        (string Key, object? Value)[] search = [("filter", "Window step"), ("service", service), ("levels", new[] { "Information", "Warning" }), ("order", "newest")];
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", [.. search, ("limit", 1)]);
            Assert.False(firstError, first);
            Assert.Equal(["ev01"], Marks(first));
            string cursor = Cursor(first)!;

            // Each of the four changed, or left out: past the cursor are another search's events,
            // none of which was read.
            foreach (var (name, value) in ((string, object?)[])
                     [
                         ("filter", "Window"), ("filter", null),
                         ("service", neighbour), ("service", null),
                         ("levels", new[] { "Information" }), ("levels", null),
                         ("order", "oldest"),
                     ])
            {
                List<(string Key, object? Value)> changed = [.. search.Where(a => a.Key != name)];
                if (value is not null) changed.Add((name, value));
                var (refused, refusedError) = await Call(client, "logs_search", [.. changed, ("limit", 1), ("cursor", cursor)]);
                Assert.True(refusedError, $"{name} = {value}: {refused}");
                Assert.Contains(OtherSearch, refused);
            }

            // The same search, spelled otherwise as the server reads alike — the filter's spaces
            // trimmed, the levels in another order and by their short names, the order newest when
            // none is named —, with fields and a limit of its own: it goes on.
            var (next, nextError) = await Call(client, "logs_search",
                ("filter", "  Window step "), ("service", service), ("levels", "warn, info"), ("fields", new[] { "Mark" }), ("limit", 2), ("cursor", cursor));
            Assert.False(nextError, next);
            Assert.Equal(["ev02", "ev03"], Marks(next));

            // The seven refusals are recorded as refusals of the arguments: RefusalKind input. A
            // record is stamped when it is written, not at the call's now: it is read with the
            // clock let go.
            host.Clock.Fixed = null;
            var (_, auditorKey) = await McpTesting.CreateProfileAsync(admin, new { name = "reads the record of another search", services = new[] { "ameto-mcp" } });
            await using var auditor = await McpTesting.ConnectAsync(host, auditorKey);
            var (record, recordError) = await Call(auditor, "logs_search",
                ("filter", $"ProfileId = '{profile}' and RefusalKind = 'input'"), ("fields", new[] { "Refusal" }));
            Assert.False(recordError, record);
            Assert.Contains("×7 · ", record);
            Assert.Contains("Refusal = 'cursor' was handed on by a search with another filter", record);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task ACursorOfAnOldestFirstSearch_PassedAlone_IsRefused_NotReadNewestFirst()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-55)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "oldest first, the cursor alone", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("order", "oldest"), ("limit", 1));
            Assert.False(firstError, first);
            Assert.Equal(["ev03"], Marks(first));
            string cursor = Cursor(first)!;

            // Alone, the call is a newest-first search: it would read under the cursor, where the
            // call before sent nothing, and never above it.
            var (alone, aloneError) = await Call(client, "logs_search", ("cursor", cursor));
            Assert.True(aloneError, alone);
            Assert.Contains(OtherSearch, alone);

            var (next, nextError) = await Call(client, "logs_search", ("order", "oldest"), ("limit", 1), ("cursor", cursor));
            Assert.False(nextError, next);
            Assert.Equal(["ev02"], Marks(next));
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task APublishedToolsCursor_WithOtherValues_OrHandedOnBeforeTheToolWasChanged_IsRefused_InTheWordsOfWhatTheToolTakes()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-40)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = "a published tool's values", services = new[] { service } });
        // A tool that takes a value, and one that takes none.
        string name = "all_but_" + Guid.NewGuid().ToString("N")[..8], plain = "all_of_" + Guid.NewGuid().ToString("N")[..8];
        object Definition(string order) => new
        {
            name,
            description          = "The events of one service but one mark, one an answer.",
            parameters           = new object[] { new { name = "skip", required = true } },
            filter               = $"@service = '{service}' and Mark != {{skip}}",
            defaultWindowMinutes = 60,
            maxEvents            = 1,
            order,
            published            = true,
            profiles             = new[] { profile },
        };
        object Plain(string filter) => new
        {
            name                 = plain,
            description          = "The events of one service, one an answer.",
            filter,
            defaultWindowMinutes = 60,
            maxEvents            = 1,
            order                = "newest",
            published            = true,
            profiles             = new[] { profile },
        };
        async Task<string> SaveAsync(object definition)
        {
            using var saved = await admin.PostAsJsonAsync("/api/mcp/tools", definition);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            return (await saved.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("id").GetString()!;
        }
        string id = await SaveAsync(Definition("newest")), plainId = await SaveAsync(Plain($"@service = '{service}'"));
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, name, ("skip", "ev09"));
            Assert.False(firstError, first);
            Assert.Equal(["ev01"], Marks(first));
            string cursor = Cursor(first)!;

            // Another value is another filter: past the cursor, another search's events. The
            // refusal asks for what the tool takes — its values, never a filter or an order.
            var (refused, refusedError) = await Call(client, name, ("skip", "ev02"), ("cursor", cursor));
            Assert.True(refusedError, refused);
            Assert.Contains(OtherValues(name), refused);

            var (next, nextError) = await Call(client, name, ("skip", "ev09"), ("cursor", cursor));
            Assert.False(nextError, next);
            Assert.Equal(["ev02"], Marks(next));

            // A cursor logs_search handed on, passed to the tool, and the tool's passed to
            // logs_search: each refused in the words of the tool it was passed to.
            var (searched, searchedError) = await Call(client, "logs_search", ("limit", 1));
            Assert.False(searchedError, searched);
            var (passedIn, passedInError) = await Call(client, name, ("skip", "ev09"), ("cursor", Cursor(searched)!));
            Assert.True(passedInError, passedIn);
            Assert.Contains(OtherValues(name), passedIn);
            var (passedOut, passedOutError) = await Call(client, "logs_search", ("limit", 1), ("cursor", cursor));
            Assert.True(passedOutError, passedOut);
            Assert.Contains(OtherSearch, passedOut);

            // The tool saved again, turned to oldest first, between two calls: the same values,
            // another search.
            using (var edited = await admin.PutAsJsonAsync($"/api/mcp/tools/{id}", Definition("oldest")))
                Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
            var (turned, turnedError) = await Call(client, name, ("skip", "ev09"), ("cursor", cursor));
            Assert.True(turnedError, turned);
            Assert.Contains(OtherValues(name), turned);

            // The tool that takes no values, saved again with another filter: no value a call
            // passes sets the search right, and the refusal asks for none.
            var (plainFirst, plainFirstError) = await Call(client, plain);
            Assert.False(plainFirstError, plainFirst);
            Assert.Equal(["ev01"], Marks(plainFirst));
            using (var edited = await admin.PutAsJsonAsync($"/api/mcp/tools/{plainId}", Plain($"@service = '{service}' and Mark != 'ev09'")))
                Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
            var (changed, changedError) = await Call(client, plain, ("cursor", Cursor(plainFirst)!));
            Assert.True(changedError, changed);
            Assert.Contains(ToolChanged(plain), changed);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Theory]
    [InlineData("newest")]
    [InlineData("oldest")]
    public async Task ACursorWhoseWindowIsTheLastInstantATimestampHolds_IsAnswered_NotFailed(string order)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin, At(service, "ev01", t.AddMinutes(-5)), At(service, "ev02", t.AddMinutes(-30)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "the last instant, " + order, services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("limit", 1), ("order", order));
            Assert.False(firstError, first);
            string[] parts = Cursor(first)!.Split('.');

            // A window of the last instant a timestamp holds, forged, and a start named an hour
            // before the search began: the window is held to the day under that instant, whose
            // start lies under the cursor window's. Oldest first, the note names the part under it
            // — a start that, rounded up, would be past the last instant: the note writes that one.
            string last = Base36Of((ulong)DateTime.MaxValue.Ticks);
            var (text, isError) = await Call(client, "logs_search", ("limit", 1), ("order", order), ("from", "-1h"), ("cursor", With(parts, (3, last), (4, last))));
            Assert.False(isError, text);
            var max = new DateTimeOffset(DateTime.MaxValue.Ticks, TimeSpan.Zero);
            Assert.Contains(order == "oldest"
                ? LeftOut(max.AddDays(-1), max, max, max, "before 9999-12-31 23:59:59.999")
                : NothingLeftOut(max.AddDays(-1), max, max, max), text);
            Assert.Contains("\nend of results\n", text);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public async Task AWindowACursorHolds_IsHeldToTheWidestTheProfileMayAskFor()
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin, At(service, "ev01", t.AddMinutes(-5)), At(service, "ev02", t.AddMinutes(-30)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "a cursor's window too wide", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("limit", 1));
            Assert.False(firstError, first);
            string[] parts = Cursor(first)!.Split('.');
            Assert.Equal(6, parts.Length);

            // The cursor's window starting three days down: wider than the day a profile may ask for
            // by default. The call reads the day up to its end, and says so.
            var (held, heldError) = await Call(client, "logs_search", ("limit", 1), ("cursor", With(parts, (3, Base36Of((ulong)t.AddDays(-3).UtcTicks)))));
            Assert.False(heldError, held);
            Assert.Equal($"{Stamp(t.AddDays(-1))} … {Stamp(t)}", Window(held));
            Assert.Contains("note: window narrowed to its last 1 d, the widest this profile may ask for\n", held);
            Assert.Equal(["ev02"], Marks(held));
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACursorNoAnswerGave_IsRefused(bool published)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        await McpTesting.IngestAsync(admin, At(service, "ev01", t.AddMinutes(-5)), At(service, "ev02", t.AddMinutes(-30)));
        var (profile, key) = await McpTesting.CreateProfileAsync(admin, new { name = $"cursors refused, published: {published}", services = new[] { service } });
        string tool = published ? await PublishAsync(admin, service, profile, "newest") : "logs_search";
        (string Key, object? Value)[] args = published ? [] : [("limit", 1)];
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, tool, args);
            Assert.False(firstError, first);
            Assert.Equal(["ev01"], Marks(first));
            string[] parts = Cursor(first)!.Split('.');
            Assert.Equal(6, parts.Length);

            string beyond   = Base36Of((ulong)DateTime.MaxValue.Ticks + 1);   // past the last instant a timestamp holds
            string negative = Base36Of(ulong.MaxValue);                       // past the last a long holds: as one, below zero
            foreach (string bad in (string[])
                     [
                         string.Join('.', parts[..3]),                     // cut short
                         string.Join('.', parts[..5]),                     // five parts: a form no release gave
                         string.Join('.', parts) + "." + parts[5],         // a part too many
                         With(parts, (3, parts[4]), (4, parts[3])),        // a window that ends before it begins
                         With(parts, (0, beyond)),                         // an instant no timestamp can hold, at each place
                         With(parts, (2, beyond)),
                         With(parts, (3, negative)),
                         With(parts, (4, beyond)),
                         With(parts, (4, "not-base36")),
                         With(parts, (5, "zzzzzzzz")),                     // a print that is not hex
                         With(parts, (5, parts[5][..7])),                  // or not eight digits
                     ])
            {
                var (refused, refusedError) = await Call(client, tool, [.. args, ("cursor", bad)]);
                Assert.True(refusedError, $"{bad}: {refused}");
                Assert.Contains("'cursor' is not a cursor from an earlier answer.", refused);
            }

            // As the answer gave it; in capitals, which every part is read in; with a window of
            // one instant, ev02's; and its two first parts, as an earlier release gave them: the
            // search goes on.
            string ev02 = Base36Of((ulong)t.AddMinutes(-30).UtcTicks);
            foreach (string good in (string[])
                     [
                         string.Join('.', parts),
                         string.Join('.', parts).ToUpperInvariant(),
                         With(parts, (3, ev02), (4, ev02)),
                         string.Join('.', parts[..2]),
                     ])
            {
                var (next, nextError) = await Call(client, tool, [.. args, ("cursor", good)]);
                Assert.False(nextError, $"{good}: {next}");
                Assert.Equal(["ev02"], Marks(next));
            }
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public void ACursor_CarriesItsWindowAndPrintExactly_AndOneOfTwoPartsCarriesNeither()
    {
        var frame = new SearchCursor.Frame(639_304_068_184_544_858, 639_304_032_184_544_858, 639_304_068_184_544_858);
        string print = SearchCursor.Print("Window step", "api", null, oldestFirst: false);
        string text = SearchCursor.Format(639_304_068_000_000_123, 987_654_321, frame, print);
        Assert.True(SearchCursor.TryParse(text, out long ticks, out ulong id, out var back, out string? printBack));
        Assert.Equal((639_304_068_000_000_123, 987_654_321UL, frame, print), (ticks, id, back!.Value, printBack));
        Assert.True(SearchCursor.TryParse(text.ToUpperInvariant(), out _, out _, out _, out printBack));
        Assert.Equal(print, printBack);

        Assert.True(SearchCursor.TryParse(SearchCursor.Format(639_304_068_000_000_123, 987_654_321), out ticks, out id, out back, out printBack));
        Assert.Equal((639_304_068_000_000_123, 987_654_321UL), (ticks, id));
        Assert.Null(back);
        Assert.Null(printBack);
    }

    [Fact]
    public void APrint_IsOfTheSearchAsWritten_PartByPart_AndTheSameInEveryProcess()
    {
        HashSet<LogLevel> warnings = [LogLevel.Warning, LogLevel.Error];
        string print = SearchCursor.Print("Window step", "api", warnings, oldestFirst: false);

        // FNV-1a of the parts, not a hash a process seeds: a cursor one process of the server
        // handed on is read by the next, after a restart.
        Assert.Equal("add0d0dc", print);
        Assert.Equal("d525e99a", SearchCursor.Print(null, null, null, oldestFirst: false));
        // The search of the example answer in docs/MCP.md, whose cursor ends in this print.
        Assert.Equal("ec534399", SearchCursor.Print(null, "payments-api", null, oldestFirst: false));

        // The filter's ends trimmed, and the levels in their own order: the same search.
        Assert.Equal(print, SearchCursor.Print("  Window step ", "api", new HashSet<LogLevel> { LogLevel.Error, LogLevel.Warning }, oldestFirst: false));
        Assert.Equal(SearchCursor.Print(null, null, null, false), SearchCursor.Print(" ", null, new HashSet<LogLevel>(), false));

        // Each part as its length and its characters: a line break inside a filter or a service
        // does not move where one ends and the next begins, nor does the colon written after a
        // part's length.
        Assert.NotEqual(SearchCursor.Print("x\ny", "z", null, false), SearchCursor.Print("x", "y\nz", null, false));
        Assert.NotEqual(SearchCursor.Print("x:y", "z", null, false), SearchCursor.Print("x", "y:z", null, false));

        // The filter and the service as written: other spaces inside, or another case, are
        // another print — a refusal, though the search would find the same events.
        Assert.NotEqual(SearchCursor.Print("@l = 'Error'", null, null, false), SearchCursor.Print("@l='Error'", null, null, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", "API", warnings, false));

        // Each of the four another: another print.
        Assert.NotEqual(print, SearchCursor.Print("Window", "api", warnings, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", "web", warnings, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", null, warnings, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", "api", new HashSet<LogLevel> { LogLevel.Error }, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", "api", null, false));
        Assert.NotEqual(print, SearchCursor.Print("Window step", "api", warnings, true));
    }

    private static string Base36Of(ulong value)
    {
        Span<char> buffer = stackalloc char[16];
        int n = 0;
        do { buffer[n++] = "0123456789abcdefghijklmnopqrstuvwxyz"[(int)(value % 36)]; value /= 36; } while (value != 0);
        buffer[..n].Reverse();
        return new string(buffer[..n]);
    }
}
