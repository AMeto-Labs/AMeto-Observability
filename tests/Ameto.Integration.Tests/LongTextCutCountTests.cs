using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using MessagePack;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Storage;
using Ameto.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// The texts an endpoint cuts as it stages their events (<c>Ingestion.MaxEventMessageBytes</c>,
/// <c>Ingestion.MaxEventExceptionBytes</c>): what is counted and named once their batch is written,
/// held on an engine of its own with limits a test can tell apart — 4 KB for a template, 8 KB for
/// an exception — and a store that takes as many events as a test says.
///
/// <para>A template is held to its own limit, and cut once: what the endpoint cut is within the
/// limit as the engine stores it, whatever bytes it arrived as. A cut is counted for an event the
/// store came to, and the line names the last of those — with the size its template had.</para>
/// </summary>
public sealed partial class LongTextCutCountTests : IDisposable
{
    private static readonly byte[] NoProperties = [0x80];   // an empty map

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-cut-count-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_dir);

    [GeneratedRegex(@"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit Ingestion\.MaxEventMessageBytes\]$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkAtTheEnd();

    private ServerOptions Options()
    {
        Directory.CreateDirectory(_dir);
        return new ServerOptions
        {
            DataDirectory = _dir,
            Ingestion     = new IngestionOptions
            {
                MaxEventMessageBytes   = 4096,
                MaxEventExceptionBytes = 8192,
                BackPressureWait       = TimeSpan.FromMilliseconds(100),
            },
        };
    }

    private static StorageEngine Engine(ServerOptions opts, ILogger<StorageEngine>? log = null) => new(
        Microsoft.Extensions.Options.Options.Create(opts),
        new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
        log ?? NullLogger<StorageEngine>.Instance);

    /// <summary>The templates of the events the store writes, in the order it writes them.</summary>
    private static List<string> CaptureWrites(StorageEngine storage)
    {
        var written = new List<string>();
        storage.EventWritten = (_, template) => { lock (written) written.Add(template); };
        return written;
    }

    /// <summary>The store takes <paramref name="events"/> events, then fails every write — retried until the wait runs out.</summary>
    private static void TakeOnly(StorageEngine storage, int events)
    {
        int writes = 0;
        storage._afterWriteGate = () =>
        {
            if (Interlocked.Increment(ref writes) > events) throw new OutOfMemoryException("test: no room");
        };
    }

    private static byte[] Letters(char letter, int count) => Encoding.UTF8.GetBytes(new string(letter, count));

    /// <summary>
    /// A template of 9 000 bytes — past its own limit of 4 KB, and past the exception's of 8 KB — is
    /// cut to 4 KB by the endpoint and is not a text the engine cuts again: it is stored as the
    /// engine's own door would have cut it, counted once, and the line that names it says the 9 000
    /// bytes it had and the service it came from.
    /// </summary>
    [Fact]
    public async Task A_template_is_cut_to_its_own_limit_once_and_the_line_says_what_it_was()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var written  = CaptureWrites(storage);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        string template = new('t', 9000);

        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestRaw(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Information, Encoding.UTF8.GetBytes(template),
                                           NoProperties, 0, 0, 0, "cut.svc"u8));
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(1, storage.IngestTruncated);
        Assert.Equal([EventTextCut.CutMessage(template, 4096)], written);
        string line = Assert.Single(lines.Snapshot(), l => l.Contains("cut to the limit"));
        Assert.StartsWith("1 log event(s) had a message template or an exception longer than its limit", line);
        Assert.Contains("from service 'cut.svc'", line);
        Assert.Contains("message template 9000 B (Ingestion.MaxEventMessageBytes admits 4096)", line);
    }

    /// <summary>
    /// A template of four hundred thousand bytes is cut as BYTES, before a string is made of it: the
    /// batch that stages it holds a few kilobytes more for it, not the 800 KB a string of the whole is.
    /// </summary>
    [Fact]
    public async Task A_long_template_is_cut_before_a_string_is_made_of_it()
    {
        var opts = Options();
        await using var storage = Engine(opts);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);

        using var batch = endpoint.BeginBatch();
        long before = batch.ChargedBytes;
        Assert.True(batch.TryIngestRaw(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Information, Letters('a', 400_000),
                                       NoProperties, 0, 0, 0, "cut.svc"u8));
        Assert.InRange(batch.ChargedBytes - before, 0, 100_000);

        Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        Assert.Equal(1, storage.IngestTruncated);
    }

    /// <summary>
    /// A cut is counted for an event the store CAME TO. Of a batch of two events with a long template
    /// and an ordinary one, a store with room for one event takes the first: one cut is counted, and
    /// the line names the first event's service and size — not those of the second, which was cut as
    /// it was staged and never written. A store with room for none counts none and says nothing; a
    /// store with room for all counts both, and names the second.
    /// </summary>
    [Theory]
    [InlineData(0, 0, null, 0)]
    [InlineData(1, 1, "first.svc", 5000)]
    [InlineData(3, 2, "second.svc", 7000)]
    public async Task A_cut_is_counted_for_an_event_the_store_came_to(int room, int counted, string? service, int bytes)
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        TakeOnly(storage, room);
        try
        {
            long ts = DateTimeOffset.UtcNow.UtcTicks;
            using var batch = endpoint.BeginBatch();
            Assert.True(batch.TryIngestRaw(ts, (byte)Ameto.Core.LogLevel.Information, Letters('a', 5000), NoProperties, 0, 0, 0, "first.svc"u8));
            Assert.True(batch.TryIngestRaw(ts + 1, (byte)Ameto.Core.LogLevel.Information, Letters('b', 7000), NoProperties, 0, 0, 0, "second.svc"u8));
            Assert.True(batch.TryIngestRaw(ts + 2, (byte)Ameto.Core.LogLevel.Information, "an ordinary one"u8, NoProperties, 0, 0, 0, "third.svc"u8));

            var result = await batch.CommitAsync();

            Assert.Equal(room, result.Ingested);
            Assert.Equal(counted, storage.IngestTruncated);
            var said = lines.Snapshot().Where(l => l.Contains("cut to the limit")).ToList();
            if (counted == 0)
                Assert.Empty(said);
            else
            {
                string line = Assert.Single(said);
                Assert.StartsWith($"{counted} log event(s) had a message template or an exception longer than its limit", line);
                Assert.Contains($"from service '{service}'", line);
                Assert.Contains($"message template {bytes} B (Ingestion.MaxEventMessageBytes admits 4096)", line);
            }
        }
        finally { storage._afterWriteGate = null; }
    }

    /// <summary>
    /// A template that arrives as bytes that are not UTF-8 is stored as UTF-8, each run that is no
    /// character as U+FFFD — three bytes for one. Cut as it arrived, four kilobytes of it would be
    /// stored as more than four and be cut a second time by the engine, and counted twice. It is cut
    /// as the text it is stored as: once, within the limit, with one mark that counts the bytes of
    /// that text — and it is the text the engine's door makes of the same template.
    /// </summary>
    [Fact]
    public async Task A_template_that_is_not_utf8_is_cut_once_as_the_text_it_is_stored_as()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var written  = CaptureWrites(storage);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        byte[] sent = Letters('a', 5000);
        for (int i = 7; i < sent.Length; i += 10) sent[i] = 0xFF;   // five hundred bytes that are no character
        string read = Encoding.UTF8.GetString(sent);
        Assert.Equal(6000, Encoding.UTF8.GetByteCount(read));

        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestRaw(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Information, sent, NoProperties, 0, 0, 0, "cut.svc"u8));
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(1, storage.IngestTruncated);
        string stored = Assert.Single(written);
        Assert.Equal(EventTextCut.CutMessage(read, 4096), stored);
        Assert.InRange(Encoding.UTF8.GetByteCount(stored), 4096 - 8, 4096);
        Match mark = MarkAtTheEnd().Match(stored);
        Assert.True(mark.Success, "the stored template does not end with the mark");
        Assert.Equal("6000", mark.Groups[2].Value);
        Assert.Equal(1, stored.Split("[truncated by Ameto server").Length - 1);
        // The line gives the template the size its mark gives it.
        Assert.Contains("message template 6000 B (Ingestion.MaxEventMessageBytes admits 4096)", Assert.Single(lines.Snapshot(), l => l.Contains("cut to the limit")));
    }

    /// <summary>
    /// A CLEF event with a template past its limit and an exception within its own has the template
    /// cut by the endpoint, as bytes — the batch holds a few kilobytes more for it, not the 800 KB a
    /// string of the whole is: it is stored as the engine's door would have cut it, counted once,
    /// and named with the service it came from.
    /// </summary>
    [Fact]
    public async Task A_clef_template_is_cut_by_the_endpoint_and_named_with_its_service()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var written  = CaptureWrites(storage);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        string template = new('t', 400_000);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("type"); w.Write("Sample.ShortException");
        w.Write("msg");  w.Write("said");
        w.Flush();

        using (var batch = endpoint.BeginBatch())
        {
            long charged = batch.ChargedBytes;
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, Encoding.UTF8.GetBytes(template),
                                            buf.WrittenSpan, NoProperties, 0, 0, 0, "clef.svc"u8));
            Assert.InRange(batch.ChargedBytes - charged, 0, 100_000);
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(1, storage.IngestTruncated);
        Assert.Equal([EventTextCut.CutMessage(template, 4096)], written);
        string line = Assert.Single(lines.Snapshot(), l => l.Contains("cut to the limit"));
        Assert.StartsWith("1 log event(s) had a message template or an exception longer than its limit", line);
        Assert.Contains("from service 'clef.svc'", line);
        Assert.Contains("message template 400000 B (Ingestion.MaxEventMessageBytes admits 4096)", line);
    }

    /// <summary>
    /// A CLEF event with BOTH texts past their limits is counted once, whatever its exception is past
    /// its limit by: by its stack — cut and marked — or only by what no reader reads of it, which is
    /// left out with no mark and is no cut of its own. Either way the template is cut to its limit,
    /// the event is the one cut that is counted, and the line names the sizes of the texts that were
    /// cut: 0 B for an exception that was not.
    /// </summary>
    [Theory]
    [InlineData("stk", true)]
    [InlineData("data", false)]
    public async Task An_event_with_both_texts_past_their_limits_is_counted_once_whatever_its_exception_is_past_by(string longKey, bool marked)
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        string template = new('t', 9000);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type");  w.Write("Sample.BothException");
        w.Write("msg");   w.Write("said");
        w.Write(longKey); w.Write(new string('x', 12_000));
        w.Flush();

        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, Encoding.UTF8.GetBytes(template),
                                            buf.WrittenSpan, NoProperties, 0, 0, 0, "cut.svc"u8));
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(1, storage.IngestTruncated);
        await storage.FlushHotTierAsync();
        using var source = MergingSegmentEventSource.Open([Assert.Single(storage.ListSegments()).FilePath]);
        Assert.True(source.TryReadNext(out var ev));
        Assert.Equal(EventTextCut.CutMessage(template, 4096), ev.MessageTemplate);
        byte[] stored = ev.ExceptionPayload.ToArray();
        Assert.InRange(stored.Length, 1, 8192);
        Assert.Equal(marked ? 1 : 0, Encoding.UTF8.GetString(stored).Split("[truncated by Ameto server").Length - 1);
        Assert.Contains("Sample.BothException", Encoding.UTF8.GetString(stored));

        string line = Assert.Single(lines.Snapshot(), l => l.Contains("cut to the limit"));
        Assert.StartsWith("1 log event(s) had a message template or an exception longer than its limit", line);
        Assert.Contains("message template 9000 B (Ingestion.MaxEventMessageBytes admits 4096)", line);
        Assert.Contains($"exception {(marked ? buf.WrittenCount : 0)} B (Ingestion.MaxEventExceptionBytes admits 8192)", line);
    }

    /// <summary>
    /// A CLEF event with an exception past its limit and a template within its own has the exception
    /// cut by the endpoint, from the bytes it arrived in — the batch holds the limit's worth for it,
    /// not the 400 KB it came as: it is stored as the engine's door would have cut it, counted once,
    /// and named with its service and the size it had.
    /// </summary>
    [Fact]
    public async Task A_clef_exception_is_cut_by_the_endpoint_and_named_with_its_service()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type"); w.Write("Sample.LongException");
        w.Write("msg");  w.Write("said");
        w.Write("stk");  w.Write(new string('s', 400_000));
        w.Flush();

        using (var batch = endpoint.BeginBatch())
        {
            long charged = batch.ChargedBytes;
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, "a short template"u8,
                                            buf.WrittenSpan, NoProperties, 0, 0, 0, "clef.svc"u8));
            Assert.InRange(batch.ChargedBytes - charged, 0, 100_000);
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(1, storage.IngestTruncated);
        await storage.FlushHotTierAsync();
        using var source = MergingSegmentEventSource.Open([Assert.Single(storage.ListSegments()).FilePath]);
        Assert.True(source.TryReadNext(out var ev));
        Assert.Equal("a short template", ev.MessageTemplate);
        byte[] expected = EventTextCut.CutException(buf.WrittenSpan, 8192, out int length, out bool marked);
        try
        {
            Assert.True(marked);
            Assert.Equal(expected.AsSpan(0, length).ToArray(), ev.ExceptionPayload.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(expected);
        }

        string line = Assert.Single(lines.Snapshot(), l => l.Contains("cut to the limit"));
        Assert.StartsWith("1 log event(s) had a message template or an exception longer than its limit", line);
        Assert.Contains("from service 'clef.svc'", line);
        Assert.Contains("message template 0 B (Ingestion.MaxEventMessageBytes admits 4096)", line);
        Assert.Contains($"exception {buf.WrittenCount} B (Ingestion.MaxEventExceptionBytes admits 8192)", line);
    }

    /// <summary>
    /// An exception past its limit only by what no reader reads of it is stored without that — every
    /// text it shows whole, no mark — and is no cut: nothing is counted and nothing said.
    /// </summary>
    [Fact]
    public async Task An_exception_past_its_limit_only_by_what_is_not_read_is_stored_without_it_and_not_counted()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type"); w.Write("Sample.WideException");
        w.Write("msg");  w.Write("said");
        w.Write("data"); w.Write(new string('d', 400_000));
        w.Flush();

        using (var batch = endpoint.BeginBatch())
        {
            long charged = batch.ChargedBytes;
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, "a short template"u8,
                                            buf.WrittenSpan, NoProperties, 0, 0, 0, "clef.svc"u8));
            Assert.InRange(batch.ChargedBytes - charged, 0, 100_000);
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(0, storage.IngestTruncated);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Contains("cut to the limit"));
        await storage.FlushHotTierAsync();
        using var source = MergingSegmentEventSource.Open([Assert.Single(storage.ListSegments()).FilePath]);
        Assert.True(source.TryReadNext(out var ev));
        string stored = Encoding.UTF8.GetString(ev.ExceptionPayload.ToArray());
        Assert.InRange(stored.Length, 1, 200);
        Assert.Contains("Sample.WideException", stored);
        Assert.DoesNotContain("[truncated by Ameto server", stored);
    }

    /// <summary>
    /// The limit is the longest exception that is stored as it came: one of exactly that many bytes is
    /// not taken through the cut — which keeps only what a reader reads of it — so it is stored byte
    /// for byte, a key no reader reads included, and nothing is counted for it. Its event's template
    /// is cut and counted as any other's.
    /// </summary>
    [Theory]
    [InlineData(16, 0)]
    [InlineData(9000, 1)]
    public async Task An_exception_of_exactly_its_limit_is_stored_as_it_came(int templateChars, int counted)
    {
        var opts = Options();
        await using var storage = Engine(opts);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);

        static byte[] Payload(int dataChars)
        {
            var buf = new ArrayBufferWriter<byte>();
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(3);
            w.Write("type"); w.Write("Sample.ExactException");
            w.Write("msg");  w.Write("said");
            w.Write("data"); w.Write(new string('d', dataChars));
            w.Flush();
            return buf.WrittenSpan.ToArray();
        }
        byte[] exception = Payload(1000 + 8192 - Payload(1000).Length);
        Assert.Equal(8192, exception.Length);

        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, Encoding.UTF8.GetBytes(new string('t', templateChars)),
                                            exception, NoProperties, 0, 0, 0, "clef.svc"u8));
            Assert.Equal(new LogIngestResult(Ingested: 1, Dropped: 0, Busy: false), await batch.CommitAsync());
        }

        Assert.Equal(counted, storage.IngestTruncated);
        await storage.FlushHotTierAsync();
        using var source = MergingSegmentEventSource.Open([Assert.Single(storage.ListSegments()).FilePath]);
        Assert.True(source.TryReadNext(out var ev));
        Assert.Equal(exception, ev.ExceptionPayload.ToArray());
        Assert.Equal(Math.Min(templateChars, 4096), Encoding.UTF8.GetByteCount(ev.MessageTemplate));
    }

    /// <summary>
    /// An event the store refuses is not counted as cut, though its template was: bytes past the
    /// exception's limit that no cut can read as an exception are handed on as they came, the engine
    /// refuses their event, and nothing of it is stored.
    /// </summary>
    [Fact]
    public async Task An_event_refused_for_bytes_no_cut_can_read_is_not_counted_though_its_template_was_cut()
    {
        var opts  = Options();
        var lines = new Lines();
        await using var storage = Engine(opts, lines);
        var endpoint = new IngestionEndpoint(storage, storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
        byte[] noException = new byte[9000];
        Array.Fill(noException, (byte)0xC1);   // a byte msgpack never uses

        LogIngestResult result;
        using (var batch = endpoint.BeginBatch())
        {
            Assert.True(batch.TryIngestClef(DateTimeOffset.UtcNow.UtcTicks, (byte)Ameto.Core.LogLevel.Error, Encoding.UTF8.GetBytes(new string('t', 9000)),
                                            noException, NoProperties, 0, 0, 0, "clef.svc"u8));
            result = await batch.CommitAsync();
        }

        Assert.Equal(0, result.Ingested);
        Assert.Equal(0, storage.IngestTruncated);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Contains("cut to the limit"));
    }

    /// <summary>The lines an engine logs.</summary>
    private sealed class Lines : ILogger<StorageEngine>
    {
        private readonly List<string> _lines = [];

        public List<string> Snapshot() { lock (_lines) return [.. _lines]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, error));
        }
    }
}
