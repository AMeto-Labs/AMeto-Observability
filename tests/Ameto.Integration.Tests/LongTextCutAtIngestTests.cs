using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// An event whose message template or exception is longer than its limit
/// (<c>Ingestion.MaxEventMessageBytes</c>, <c>Ingestion.MaxEventExceptionBytes</c>: a megabyte each
/// as they ship) is STORED, with that text cut to the limit and a mark at its end
/// (<see cref="EventTextCut"/>). Held here from the outside in: the request is answered as one
/// whose events were all taken, the event is read back with its text cut and marked, and it is
/// counted once in <c>ingestTruncated</c> — whether the endpoint cut its template as it staged it,
/// the engine's door cut its exception, or both.
/// </summary>
public sealed partial class LongTextCutAtIngestTests : IClassFixture<AmetoWebAppFactory>
{
    private const int Megabyte = 1 << 20;

    private readonly AmetoWebAppFactory _factory;
    public LongTextCutAtIngestTests(AmetoWebAppFactory factory) => _factory = factory;

    [GeneratedRegex(@"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit (Ingestion\.MaxEvent(?:Message|Exception)Bytes)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkAtTheEnd();

    /// <summary>A text of lines, <paramref name="bytes"/> long.</summary>
    private static string Lines(int bytes, string line)
    {
        var sb = new StringBuilder(bytes + line.Length + 16);
        for (int i = 0; sb.Length < bytes; i++) sb.Append(line).Append(' ').Append(i).Append('\n');
        sb.Length = bytes;
        return sb.ToString();
    }

    /// <summary>Properties of one text, by which a test finds its own events.</summary>
    private static byte[] Probe(string value)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("Probe");
        w.Write(value);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Over HTTP, as a client sends it: an event with a stack trace of two and a half megabytes is
    /// answered "ingested", and is read back with its type and its message whole and its stack cut
    /// on a whole line, the mark after it.
    /// </summary>
    [Fact]
    public async Task An_event_with_an_exception_over_its_limit_is_ingested_with_the_exception_cut_and_marked()
    {
        var    client  = _factory.CreateClient();
        var    storage = _factory.Services.GetRequiredService<StorageEngine>();
        long   before  = storage.IngestTruncated;
        string probe   = "cut-x-" + Guid.NewGuid().ToString("N");
        string stack   = Lines(5 * Megabyte / 2, "   at Sample.Pipeline.Stage.Run(Context context) in /src/Sample/Pipeline.cs:line");

        var ev = new LogEvent
        {
            Id              = new Ameto.Core.EventId(0, 0),
            Timestamp       = DateTimeOffset.UtcNow,
            Level           = Ameto.Core.LogLevel.Error,
            MessageTemplate = "The stage failed",
            Properties      = new Dictionary<string, object?> { ["Probe"] = probe },
            Exception       = new ExceptionInfo
            {
                Type       = "System.InvalidOperationException",
                Message    = "The stage did not finish",
                StackTrace = stack,
            },
        };
        var answer = await TestHelpers.IngestAsync(client, ev);
        Assert.Equal(1, answer.GetProperty("ingested").GetInt32());
        Assert.Equal(0, answer.GetProperty("dropped").GetInt32());
        Assert.Equal(before + 1, storage.IngestTruncated);

        var read = Assert.Single(await TestHelpers.WaitForEventsAsync(client, expectedCount: 1, filter: $"Probe = '{probe}'"));
        Assert.Equal("The stage failed", read.GetProperty("@mt").GetString());
        string x = Texts(read.GetProperty("@x"));
        Assert.Contains("System.InvalidOperationException", x);
        Assert.Contains("The stage did not finish", x);
        Match mark = Assert.Single(Regex.Matches(x, @"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit Ingestion\.MaxEventExceptionBytes\]"));
        Assert.InRange(int.Parse(mark.Groups[1].Value), Megabyte - 1024, Megabyte);
        Assert.InRange(int.Parse(mark.Groups[2].Value), stack.Length, stack.Length + 256);
        Assert.Equal('\n', x[mark.Index - 1]);
        Assert.InRange(x.Length, Megabyte - 1024, Megabyte + 1024);
    }

    /// <summary>Every text of a JSON value, one after another: the exception however the stream shapes it.</summary>
    private static string Texts(JsonElement value)
    {
        var sb = new StringBuilder();
        Walk(value);
        return sb.ToString();

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.String: sb.Append(e.GetString()).Append('\u0001'); break;
                case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
                case JsonValueKind.Array:  foreach (var i in e.EnumerateArray()) Walk(i); break;
            }
        }
    }

    /// <summary>
    /// The two roads a template comes by — an OTLP record's body, a CLEF event's <c>@mt</c> — cut
    /// one that is over its limit as they stage it, as bytes, before it is interned: three megabytes
    /// are never made a string of. Each event is stored with the text the engine's own door would
    /// have given it, and each is counted once, when its batch is written.
    /// </summary>
    [Fact]
    public async Task A_template_over_its_limit_is_cut_as_its_event_is_staged_and_counted_once()
    {
        var client   = _factory.CreateClient();
        var sp       = _factory.Services;
        var storage  = sp.GetRequiredService<StorageEngine>();
        var endpoint = new IngestionEndpoint(storage, sp.GetRequiredService<StringInternPool>(), sp.GetRequiredService<ServerOptions>(),
                                             NullLogger<IngestionEndpoint>.Instance);
        Assert.Equal(Megabyte, storage.MessageLimitBytes);

        string probe  = "cut-mt-" + Guid.NewGuid().ToString("N");
        byte[] props  = Probe(probe);
        string body   = Lines(3 * Megabyte, "a line of a long message — длинное сообщение");
        string clef   = Lines(Megabyte + 1, "the template of a CLEF event");
        long   ts     = DateTimeOffset.UtcNow.UtcTicks;
        long   before = storage.IngestTruncated;

        LogIngestResult result;
        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestRaw(ts, (byte)Ameto.Core.LogLevel.Information, Encoding.UTF8.GetBytes(body), props, 0, 0, 0, "cut-probe-svc"u8));
            Assert.True(batch.TryIngestClef(ts + 1, (byte)Ameto.Core.LogLevel.Warning, Encoding.UTF8.GetBytes(clef), default, props, 0, 0, 0, "cut-probe-svc"u8));
            Assert.True(batch.TryIngestRaw(ts + 2, (byte)Ameto.Core.LogLevel.Information, "an ordinary one"u8, props, 0, 0, 0, "cut-probe-svc"u8));
            Assert.Equal(before, storage.IngestTruncated);   // nothing is counted before it is written
            result = await batch.CommitAsync();
        }

        Assert.Equal(new LogIngestResult(Ingested: 3, Dropped: 0, Busy: false), result);
        Assert.Equal(before + 2, storage.IngestTruncated);

        var read = await TestHelpers.WaitForEventsAsync(client, expectedCount: 3, filter: $"Probe = '{probe}'");
        var templates = read.Select(e => e.GetProperty("@mt").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, templates.Count);
        Assert.Contains("an ordinary one", templates);
        Assert.Contains(EventTextCut.CutMessage(body, Megabyte), templates);
        Assert.Contains(EventTextCut.CutMessage(clef, Megabyte), templates);
        foreach (string template in templates.Where(t => t.Length > 100))
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(template), Megabyte - 600, Megabyte);
            Assert.Matches(MarkAtTheEnd(), template);
            Assert.Equal(1, template.Split("[truncated by Ameto server").Length - 1);
        }
    }

    /// <summary>
    /// One event with both texts over their limits — its template cut by the endpoint, its exception
    /// by the engine's door — is one event in the count.
    /// </summary>
    [Fact]
    public async Task An_event_with_both_texts_over_their_limits_is_counted_once()
    {
        var client   = _factory.CreateClient();
        var sp       = _factory.Services;
        var storage  = sp.GetRequiredService<StorageEngine>();
        var endpoint = new IngestionEndpoint(storage, sp.GetRequiredService<StringInternPool>(), sp.GetRequiredService<ServerOptions>(),
                                             NullLogger<IngestionEndpoint>.Instance);

        string probe    = "cut-both-" + Guid.NewGuid().ToString("N");
        string template = Lines(2 * Megabyte, "both texts are long");
        var    buf      = new ArrayBufferWriter<byte>();
        var    w        = new MessagePackWriter(buf);
        new ExceptionInfo { Type = "Sample.BothException", Message = "said", StackTrace = Lines(2 * Megabyte, "   at Sample.Both.Run()") }.Write(ref w);
        w.Flush();
        long before = storage.IngestTruncated;

        LogIngestResult result;
        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, Encoding.UTF8.GetBytes(template),
                                            buf.WrittenSpan, Probe(probe), 0, 0, 0, "cut-probe-svc"u8));
            result = await batch.CommitAsync();
        }

        Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), result);
        Assert.Equal(before + 1, storage.IngestTruncated);

        var read = Assert.Single(await TestHelpers.WaitForEventsAsync(client, expectedCount: 1, filter: $"Probe = '{probe}'"));
        Assert.Equal(EventTextCut.CutMessage(template, Megabyte), read.GetProperty("@mt").GetString());
        string x = Texts(read.GetProperty("@x"));
        Assert.Contains("Sample.BothException", x);
        Assert.Single(Regex.Matches(x, @"\u2026 \[truncated by Ameto server: kept \d+ of \d+ B; limit Ingestion\.MaxEventExceptionBytes\]"));
    }
}
