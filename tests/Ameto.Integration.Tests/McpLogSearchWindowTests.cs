using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Ameto.Mcp;
using Ameto.Mcp.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// A log search that goes on from a cursor reads the window of its first call. The cursor holds
/// the window and the instant its relative times were resolved against, so a call that goes on
/// later — its now moved on — reads the same window: newest first, the events near the window's
/// start still come, which a window resolved again would leave below its start; oldest first, so
/// do those a start that rose past the cursor would skip; and events after the window's end do not
/// come. A published tool goes on the same way. A cursor of two parts, as the releases before this
/// one gave it, is read as they read it. Before this, each call resolved its window against its
/// own now, and said so only by the times in its header.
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

    private static Task<(string Text, bool IsError)> Call(McpClient client, string tool, params (string Key, object? Value)[] args) =>
        McpTesting.CallAsync(client, tool, args.ToDictionary(static a => a.Key, static a => a.Value));

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The window an answer's header names.</summary>
    private static string Window(string answer) =>
        Regex.Match(answer, @" · (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d … \d{4}-\d\d-\d\d \d\d:\d\d:\d\d) UTC · ").Groups[1].Value;

    private static string? Cursor(string answer) => Regex.Match(answer, @"cursor=(\S+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The marks of the events an answer shows (<c>ev01</c> …), in its order.</summary>
    private static List<string> Marks(string answer) => [.. Regex.Matches(answer, @"\bev\d\d\b").Select(static m => m.Value)];

    private static McpTesting.Event At(string service, string mark, DateTimeOffset at) =>
        new(service, "Window step {Mark}") { Properties = { ["Mark"] = mark }, At = at };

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
            At(service, "ev02", t.AddMinutes(-30)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "a cursor of two parts", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("limit", 1));
            Assert.False(firstError, first);
            Assert.Equal(["ev01"], Marks(first));
            string[] parts = Cursor(first)!.Split('.');
            Assert.Equal(5, parts.Length);

            // The place alone, as an earlier release handed it on: the call resolves its window
            // against its own now, and goes on after the place.
            host.Clock.Fixed = t.AddMinutes(10);
            var (next, nextError) = await Call(client, "logs_search", ("limit", 1), ("cursor", string.Join('.', parts[..2])));
            Assert.False(nextError, next);
            Assert.Equal($"{Stamp(t.AddMinutes(-50))} … {Stamp(t.AddMinutes(10))}", Window(next));
            Assert.Equal(["ev02"], Marks(next));
            Assert.DoesNotContain("note:", next);
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Theory]
    [InlineData("newest")]
    [InlineData("oldest")]
    public async Task ACallThatGoesOnInAnotherWindow_SaysSo_AndNamesThePartNoCallRead(string order)
    {
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var t = DateTimeOffset.UtcNow.AddHours(-3);
        bool newest = order == "newest";
        // Newest first, the first call sends ev01 and stops; oldest first, ev03. The next ones go
        // on from its cursor 10 min later, over another window: one end named, the other the
        // cursor window's.
        await McpTesting.IngestAsync(admin,
            At(service, "ev01", t.AddMinutes(-5)),
            At(service, "ev02", t.AddMinutes(-30)),
            At(service, "ev03", t.AddMinutes(-55)));
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "another window " + order, services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        string handed = $"{Stamp(t.AddHours(-1))} … {Stamp(t)}";
        try
        {
            host.Clock.Fixed = t;
            var (first, firstError) = await Call(client, "logs_search", ("limit", 1), ("order", order));
            Assert.False(firstError, first);
            Assert.Equal([newest ? "ev01" : "ev03"], Marks(first));
            string cursor = Cursor(first)!;
            host.Clock.Fixed = t.AddMinutes(10);

            // Within the part the first call read: the window is another, and nothing of it is left out.
            var narrower = newest ? ("to", (object?)Iso(t.AddMinutes(-1))) : ("from", (object?)Iso(t.AddMinutes(-59)));
            var (inside, insideError) = await Call(client, "logs_search", ("limit", 1), ("order", order), ("cursor", cursor), narrower);
            Assert.False(insideError, inside);
            Assert.Equal(newest ? $"{Stamp(t.AddHours(-1))} … {Stamp(t.AddMinutes(-1))}" : $"{Stamp(t.AddMinutes(-59))} … {Stamp(t)}", Window(inside));
            Assert.Contains($"note: this is not the window the cursor was handed on in, {handed} UTC; the search goes on from the cursor in this one.\n", inside);
            Assert.Equal(["ev02"], Marks(inside));

            // Past it: a part no call read, named.
            var wider = newest ? ("to", (object?)Iso(t.AddMinutes(10))) : ("from", (object?)Iso(t.AddHours(-2)));
            var (outside, outsideError) = await Call(client, "logs_search", ("limit", 1), ("order", order), ("cursor", cursor), wider);
            Assert.False(outsideError, outside);
            Assert.Equal(newest ? $"{Stamp(t.AddHours(-1))} … {Stamp(t.AddMinutes(10))}" : $"{Stamp(t.AddHours(-2))} … {Stamp(t)}", Window(outside));
            Assert.Contains(
                $"note: this is not the window the cursor was handed on in, {handed} UTC: the search goes on from the cursor in this one, " +
                $"and its events {(newest ? "after " + Stamp(t) : "before " + Stamp(t.AddHours(-1)))} UTC, which no call before read, are not in these results.",
                outside);
            Assert.Equal(["ev02"], Marks(outside));

            // An end that leaves the window empty against the cursor's other end: refused, saying which.
            var (empty, emptyError) = await Call(client, "logs_search", ("limit", 1), ("order", order), ("cursor", cursor),
                newest ? ("to", Iso(t.AddHours(-2))) : ("from", Iso(t.AddMinutes(30))));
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
            Assert.Equal(5, parts.Length);

            // The cursor's window starting three days down: wider than the day a profile may ask for
            // by default. The call reads the day up to its end, and says so.
            parts[3] = Base36Of((ulong)t.AddDays(-3).UtcTicks);
            var (held, heldError) = await Call(client, "logs_search", ("limit", 1), ("cursor", string.Join('.', parts)));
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
            Assert.Equal(5, parts.Length);

            string beyond = Base36Of((ulong)DateTime.MaxValue.Ticks + 1);
            foreach (string bad in (string[])
                     [
                         string.Join('.', parts[..3]),                     // cut short
                         string.Join('.', parts[..4]),
                         string.Join('.', parts) + "." + parts[4],         // a part too many
                         string.Join('.', parts[0], parts[1], parts[2], parts[4], parts[3]),   // a window that ends before it begins
                         string.Join('.', parts[0], parts[1], beyond, parts[3], parts[4]),     // an instant no timestamp can hold
                         string.Join('.', parts[0], parts[1], parts[2], parts[3], "not-base36"),
                     ])
            {
                var (refused, refusedError) = await Call(client, tool, [.. args, ("cursor", bad)]);
                Assert.True(refusedError, $"{bad}: {refused}");
                Assert.Contains("'cursor' is not a cursor from an earlier answer.", refused);
            }

            // As the answer gave it, and its two first parts, as an earlier release gave them: the search goes on.
            foreach (string good in (string[]) [string.Join('.', parts), string.Join('.', parts[..2])])
            {
                var (next, nextError) = await Call(client, tool, [.. args, ("cursor", good)]);
                Assert.False(nextError, next);
                Assert.Equal(["ev02"], Marks(next));
            }
        }
        finally
        {
            host.Clock.Fixed = null;
        }
    }

    [Fact]
    public void ACursor_CarriesItsWindowExactly_AndOneOfTwoPartsCarriesNone()
    {
        var frame = new SearchCursor.Frame(639_304_068_184_544_858, 639_304_032_184_544_858, 639_304_068_184_544_858);
        string text = SearchCursor.Format(639_304_068_000_000_123, 987_654_321, frame);
        Assert.True(SearchCursor.TryParse(text, out long ticks, out ulong id, out var back));
        Assert.Equal((639_304_068_000_000_123, 987_654_321UL, frame), (ticks, id, back!.Value));

        Assert.True(SearchCursor.TryParse(SearchCursor.Format(639_304_068_000_000_123, 987_654_321), out ticks, out id, out back));
        Assert.Equal((639_304_068_000_000_123, 987_654_321UL), (ticks, id));
        Assert.Null(back);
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
