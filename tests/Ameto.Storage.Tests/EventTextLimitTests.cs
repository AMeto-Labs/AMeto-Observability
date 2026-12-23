using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// An event's message template and its exception have limits of their own
/// (<c>Ingestion.MaxEventMessageBytes</c>, <c>Ingestion.MaxEventExceptionBytes</c>). The engine
/// gives every flush memory for the largest event it admits (<c>StorageEngine.FlushBuildBytes</c>),
/// so what it admits has to be what the limits say: a template was bounded by nothing but the
/// size of the request that brought it, and an exception by a block of a tier's arena, 8 MB.
///
/// <para>Held here at the engine's own door, which every live event passes: the limit is in
/// bytes as the text is stored, an event at the limit is taken and one a byte over is refused,
/// counted and named while the rest of its batch is written, and no limit can be set past 8 MB
/// — at which the largest event the door admits is still one a segment holds and gives back.</para>
/// </summary>
public sealed class EventTextLimitTests : IDisposable
{
    private static readonly long T0 = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly byte[] NoProperties = [0x80];   // an empty map

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-textlimit-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private StorageEngine NewEngine(string name, IngestionOptions ingestion, ILogger<StorageEngine>? log = null)
    {
        var options = new ServerOptions { DataDirectory = Path.Combine(_dir, name), Ingestion = ingestion };
        Directory.CreateDirectory(options.DataDirectory);
        return new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            log ?? NullLogger<StorageEngine>.Instance,
            MemoryBudgets.Derive(managedLimitBytes: 64L << 30, physicalLimitBytes: 64L << 30),
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>An event with a template of its own (no pool index), the <paramref name="i"/>-th of its test.</summary>
    private static LogEventHeader Header(StorageEngine engine, int i) => new()
    {
        TimestampUtcTicks        = T0 + i * TimeSpan.TicksPerMillisecond,
        Level                    = LogLevel.Error,
        MessageTemplatePoolIndex = -1,
        ServiceNamePoolIndex     = engine.TemplatePool.Intern("limits.svc"),
    };

    /// <summary>An exception as it is stored — a map of its type and its stack — of exactly <paramref name="bytes"/>.</summary>
    private static byte[] ExceptionOf(int bytes)
    {
        var buf = new ArrayBufferWriter<byte>(bytes);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("stk");
        w.Flush();
        // The stack's own header is three bytes up to 65 535 and five from there on.
        int head = bytes - buf.WrittenCount > 65_535 + 3 ? 5 : 3;
        w = new MessagePackWriter(buf);
        w.Write(new string('s', bytes - buf.WrittenCount - head));
        w.Flush();
        Assert.Equal(bytes, buf.WrittenCount);
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The template's limit is in BYTES as the text is stored, UTF-8, whatever its letters: 4 096
    /// Latin letters fit a limit of 4 096 and 4 097 do not; 2 048 Cyrillic ones fit and 2 049 do
    /// not; 1 365 of three bytes each fit, and 1 366 do not. A template the intern pool was
    /// offered is held to it as an event's own is.
    /// </summary>
    [Fact]
    public async Task AMessageTemplateIsHeldToItsLimitInBytesAsItIsStored()
    {
        await using var engine = NewEngine("message", new IngestionOptions { MaxEventMessageBytes = 4096 });

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, new string('a', 4096)));
        Assert.False(engine.TryWrite(Header(engine, 1), NoProperties, new string('a', 4097)));

        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, new string('я', 2048)));
        Assert.False(engine.TryWrite(Header(engine, 3), NoProperties, new string('я', 2049)));

        Assert.True(engine.TryWrite(Header(engine, 4), NoProperties, new string('語', 1365)));
        Assert.False(engine.TryWrite(Header(engine, 5), NoProperties, new string('語', 1366)));

        // Under a third of the limit in characters: it fits whatever they are, and is not counted.
        Assert.True(engine.TryWrite(Header(engine, 6), NoProperties, new string('語', 1000)));

        string offered = new('p', 5000);
        var    pooled  = Header(engine, 7) with { MessageTemplatePoolIndex = engine.TemplatePool.Intern(offered) };
        Assert.False(engine.TryWrite(pooled, NoProperties, offered));

        // No template at all, and an empty one: nothing to hold to a limit.
        Assert.True(engine.TryWrite(Header(engine, 8), NoProperties, template: null));
        Assert.True(engine.TryWrite(Header(engine, 9), NoProperties, ""));

        // A write of one event counts its refusal as a batch's does: four were refused here.
        Assert.Equal(4, engine.IngestRefusedTooLarge);
    }

    /// <summary>
    /// A character outside the basic plane is two UTF-16 units and four bytes as it is stored: 1 024
    /// of them are the 4 096 bytes the limit admits, and a letter more is not. Half of such a
    /// pair by itself is stored as U+FFFD, three bytes, and is counted as that: 1 365 of them fit
    /// (and are not counted at all, a third of the limit in units), 1 366 do not.
    /// </summary>
    [Fact]
    public async Task ATemplateOfSurrogatesIsCountedAsItIsStored()
    {
        await using var engine = NewEngine("surrogates", new IngestionOptions { MaxEventMessageBytes = 4096 });
        string pairs = string.Concat(Enumerable.Repeat("\U0001F600", 1024));

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, pairs));
        Assert.False(engine.TryWrite(Header(engine, 1), NoProperties, pairs + "a"));

        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, new string('\uD83D', 1365)));
        Assert.False(engine.TryWrite(Header(engine, 3), NoProperties, new string('\uD83D', 1366)));

        Assert.Equal(2, engine.IngestRefusedTooLarge);
    }

    /// <summary>The exception's limit is in bytes as it is stored: one of 2 048 fits a limit of 2 048, one of 2 049 does not.</summary>
    [Fact]
    public async Task AnExceptionIsHeldToItsLimit()
    {
        await using var engine = NewEngine("exception", new IngestionOptions { MaxEventExceptionBytes = 2048 });

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, "failed", ExceptionOf(2048)));
        Assert.False(engine.TryWrite(Header(engine, 1), NoProperties, "failed", ExceptionOf(2049)));
        // The template's limit is its own: a megabyte, as it ships.
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, new string('a', 100_000), ExceptionOf(2048)));
    }

    /// <summary>
    /// An event refused for its template or its exception is counted
    /// (<c>ingestRefusedTooLarge</c> in the diagnostics) and the rest of its batch is written, as
    /// with one whose properties no tier can hold.
    /// </summary>
    [Fact]
    public async Task ARefusedEventIsCountedAndTheRestOfItsBatchIsWritten()
    {
        await using var engine = NewEngine("batch", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 2048 });

        using var batch = new LogWriteBatch();
        batch.Add(Header(engine, 0), NoProperties, "the first", exception: default);
        batch.Add(Header(engine, 1), NoProperties, new string('a', 5000), exception: default);
        batch.Add(Header(engine, 2), NoProperties, "the third", ExceptionOf(3000));
        batch.Add(Header(engine, 3), NoProperties, "the fourth", ExceptionOf(2048));

        var result = await engine.WriteBatchAsync(batch, TimeSpan.FromSeconds(30));

        Assert.Equal(new LogBatchWriteResult(Written: 2, Refused: 2, NotWritten: 0), result);
        Assert.Equal(2, engine.IngestRefusedTooLarge);
    }

    /// <summary>
    /// A refusal is NAMED, in a Warning: nothing else says where the event went — its request is
    /// answered for what was written — and before these limits an event of this size was taken.
    /// At most one line a second, with the count since the last one and the service and the sizes
    /// of the latest: three refusals at once are one line, of the first; the next, more than a
    /// second on, is a line that counts the two between with itself.
    /// </summary>
    [Fact]
    public async Task ARefusalIsNamedAtMostOnceASecond_WithTheCountSinceTheLastLine()
    {
        var lines = new Lines();
        await using var engine = NewEngine("named", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 2048 }, lines);

        Assert.False(engine.TryWrite(Header(engine, 0), NoProperties, new string('я', 2500)));
        Assert.False(engine.TryWrite(Header(engine, 1), NoProperties, "failed", ExceptionOf(3000)));
        Assert.False(engine.TryWrite(Header(engine, 2), NoProperties, "failed", ExceptionOf(3000)));

        var (level, first) = Assert.Single(lines.Snapshot(), l => l.Message.Contains("refused as too large"));
        Assert.Equal(MsLogLevel.Warning, level);
        Assert.Contains("1 log event(s) were refused as too large", first);
        Assert.Contains("from service 'limits.svc'", first);
        Assert.Contains("properties 1 B", first);
        Assert.Contains("message template 5000 B (Ingestion.MaxEventMessageBytes admits 4096)", first);
        Assert.Contains("exception 0 B (Ingestion.MaxEventExceptionBytes admits 2048)", first);

        await Task.Delay(1_100);
        var own = Header(engine, 3) with { ServiceNamePoolIndex = -1 };
        Assert.False(engine.TryWrite(own, NoProperties, "failed", ExceptionOf(3000), service: "its.own"));

        var said = lines.Snapshot().Where(l => l.Message.Contains("refused as too large")).ToList();
        Assert.Equal(2, said.Count);
        Assert.Contains("3 log event(s) were refused as too large", said[1].Message);
        Assert.Contains("from service 'its.own'", said[1].Message);
        Assert.Contains("message template 6 B", said[1].Message);
        Assert.Contains("exception 3000 B (Ingestion.MaxEventExceptionBytes admits 2048)", said[1].Message);
        Assert.Equal(4, engine.IngestRefusedTooLarge);
    }

    /// <summary>
    /// As they ship the two limits are a megabyte each. Neither can be set past what a block of
    /// a tier's exception arena holds, 8 MB, and a limit that is not set (zero or below) is that.
    /// </summary>
    [Theory]
    [InlineData(null, 1 << 20)]
    [InlineData(int.MaxValue, 8 << 20)]
    [InlineData(0, 8 << 20)]
    public async Task TheLimitsAreAMegabyteEachAsTheyShip_AndNeverPastEight(int? configured, int limit)
    {
        var ingestion = configured is { } bytes
            ? new IngestionOptions { MaxEventMessageBytes = bytes, MaxEventExceptionBytes = bytes }
            : new IngestionOptions();
        await using var engine = NewEngine("limit-" + configured, ingestion);

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, new string('a', limit)));
        Assert.False(engine.TryWrite(Header(engine, 1), NoProperties, new string('a', limit + 1)));
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, "failed", ExceptionOf(limit)));
        Assert.False(engine.TryWrite(Header(engine, 3), NoProperties, "failed", ExceptionOf(limit + 1)));
    }

    /// <summary>Properties of exactly <paramref name="bytes"/> as they are stored: a map of one long text.</summary>
    private static byte[] PropertiesOf(int bytes)
    {
        var buf = new ArrayBufferWriter<byte>(bytes);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("body");
        w.Flush();
        w = new MessagePackWriter(buf);
        w.Write(new string('p', bytes - buf.WrittenCount - 5));   // a text's own header is five bytes past 65 535
        w.Flush();
        Assert.Equal(bytes, buf.WrittenCount);
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The largest event the door admits with every limit at its most: properties of a whole
    /// hot-tier chunk, a template of 8 MB and an exception of 8 MB — a row of 24 MB, which is a page
    /// of its own in its segment. (Such an event is its tier's only one: the events of a chunk
    /// share its payload area, and it has left none. The second file's is a byte short of it, with
    /// a small event beside it.) Both are flushed; the next start, which reads the frame of every
    /// page and sets aside a file with one it does not accept, keeps both files; every row is read
    /// back as it was written; and the two files merge into one that gives the same rows.
    ///
    /// <para>A reader held a page's frame to 20 MB — a page's worth and two chunks, which counted
    /// the properties and one more part of that size, where a row has two. Such a row was written,
    /// and no read opened its page again: the file went aside at the next start with every other
    /// event in it.</para>
    /// </summary>
    [Fact]
    public async Task TheLargestEventTheLimitsAdmitIsFlushedReadAndMerged()
    {
        var    ingestion = new IngestionOptions { MaxEventMessageBytes = int.MaxValue, MaxEventExceptionBytes = int.MaxValue };
        byte[] whole     = PropertiesOf((int)HotTierSegment.ChunkPayloadBytes);
        byte[] nearly    = PropertiesOf((int)HotTierSegment.ChunkPayloadBytes - 1);
        string template  = new('m', 8 << 20);
        byte[] exception = ExceptionOf(8 << 20);
        long   now       = DateTime.UtcNow.Ticks - TimeSpan.TicksPerMinute;   // inside every retention

        await using (var engine = NewEngine("largest", ingestion))
        {
            engine.IndexSinkFactory = static () => new PageIndexBuilder();
            LogEventHeader At(int i) => Header(engine, 0) with { TimestampUtcTicks = now + i * TimeSpan.TicksPerMillisecond };

            // The one part of a row nothing else bounds is the name of its service. Every other part at its
            // most leaves it 4 MB of what a page may hold, and with a name of that the door says no.
            var named = At(0) with { ServiceNamePoolIndex = -1 };
            Assert.False(engine.TryWrite(named, whole, template, exception, service: new string('s', 4 << 20)));
            Assert.Equal(1, engine.IngestRefusedTooLarge);

            Assert.True(engine.TryWrite(At(0), whole, template, exception), "the largest event the limits admit was refused");
            await engine.FlushHotTierAsync();
            Assert.True(engine.TryWrite(At(1), nearly, template, exception));
            Assert.True(engine.TryWrite(At(2), NoProperties, "a small one"));
            await engine.FlushHotTierAsync();
            Assert.Equal(1, engine.IngestRefusedTooLarge);
            Assert.Equal(2, engine.ListSegments().Count);
        }

        await using (var engine = NewEngine("largest", ingestion))
        {
            await engine.CatalogLoaded;
            string[] files = engine.ListSegments().OrderBy(s => s.MinTimestamp).Select(s => s.FilePath).ToArray();
            Assert.Equal(2, files.Length);
            Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "largest"), "*.corrupt", SearchOption.AllDirectories));
            AssertRows(files[0], small: false, whole);
            AssertRows(files[1], small: true, nearly);

            string merged = Path.Combine(_dir, "merged.seg");
            using (var source = MergingSegmentEventSource.Open(files))
            using (var writer = new SegmentWriter(merged, SegmentWriter.DefaultGroupPayloadBudgetBytes, SegmentCompression.High))
            {
                writer.WriteEvents(source, static () => new PageIndexBuilder());
                writer.Finalise(new NodeId(0), new SegmentId(99));
            }
            AssertRows(merged, small: true, whole, nearly);
        }

        // Every row of the file, by both readers: the large ones as they were written, and the small one last.
        void AssertRows(string file, bool small, params byte[][] large)
        {
            using (var reader = SegmentReader.Open(file))
                Assert.Equal(large.Length + (small ? 1 : 0), reader.ReadAllRaw(new Dictionary<string, string>(StringComparer.Ordinal)).Count());

            using var source = MergingSegmentEventSource.Open([file]);
            foreach (byte[] props in large)
            {
                Assert.True(source.TryReadNext(out var ev));
                Assert.True(ev.Properties.SequenceEqual(props), $"the properties of {props.Length} bytes were read back as {ev.Properties.Length}");
                Assert.True(ev.MessageTemplate == template, $"the template of {template.Length} characters was read back as one of {ev.MessageTemplate.Length}");
                Assert.True(ev.ExceptionPayload.SequenceEqual(exception), $"the exception of {exception.Length} bytes was read back as {ev.ExceptionPayload.Length}");
            }
            if (small)
            {
                Assert.True(source.TryReadNext(out var last));
                Assert.Equal("a small one", last.MessageTemplate);
            }
            Assert.False(source.TryReadNext(out _));
        }
    }

    /// <summary>The lines an engine logs, with their level.</summary>
    private sealed class Lines : ILogger<StorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public List<(MsLogLevel Level, string Message)> Snapshot() { lock (_lines) return [.. _lines]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }
}
