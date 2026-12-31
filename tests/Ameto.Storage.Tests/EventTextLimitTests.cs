using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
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
/// gives every flush memory for the largest event it stores (<c>StorageEngine.FlushBuildBytes</c>),
/// so what it stores has to be within what the limits say.
///
/// <para>Held here at the engine's own door, which every live event passes: the limit is in
/// bytes as the text is stored; a text at its limit is stored as it is, and one a byte over is
/// CUT to the limit — its start, and a mark that says how much was kept
/// (<see cref="EventTextCut"/>) — while its event is stored, counted and named; no limit can be
/// set past 8 MB, at which the largest event the door admits is still one a segment holds and
/// gives back, or under 4 KB. What the door still refuses is what no cut helps: properties no
/// tier holds, a row no page holds, and bytes past the exception's limit that are no exception.</para>
/// </summary>
public sealed partial class EventTextLimitTests : IDisposable
{
    private static readonly byte[] NoProperties = [0x80];   // an empty map

    /// <summary>An hour back: inside every retention, whatever the day the test runs on.</summary>
    private readonly long _base = DateTime.UtcNow.Ticks - TimeSpan.TicksPerHour;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-textlimit-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_dir);

    [GeneratedRegex(@"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit (Ingestion\.MaxEvent(?:Message|Exception)Bytes)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkAtTheEnd();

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
    private LogEventHeader Header(StorageEngine engine, int i) => new()
    {
        TimestampUtcTicks        = _base + i * TimeSpan.TicksPerMillisecond,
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

    /// <summary>The events of the engine as its segments give them back, the hot tier flushed first; by their number in the test.</summary>
    private async Task<SortedDictionary<long, (string Template, byte[] Exception)>> StoredAsync(StorageEngine engine)
    {
        await engine.FlushHotTierAsync();
        var stored = new SortedDictionary<long, (string Template, byte[] Exception)>();
        foreach (var segment in engine.ListSegments())
        {
            using var source = MergingSegmentEventSource.Open([segment.FilePath]);
            while (source.TryReadNext(out var ev))
                stored.Add((ev.TimestampUtcTicks - _base) / TimeSpan.TicksPerMillisecond, (ev.MessageTemplate, ev.ExceptionPayload.ToArray()));
        }
        return stored;
    }

    /// <summary>
    /// A template that was cut: within the limit as it is stored, the start of what it was, and at its
    /// end the mark with the bytes kept, the bytes it had and the setting.
    /// </summary>
    private static void AssertCutTemplate(string was, string stored, int limit)
    {
        int bytes = Encoding.UTF8.GetByteCount(stored);
        Assert.InRange(bytes, 1, limit);
        Match mark = MarkAtTheEnd().Match(stored);
        Assert.True(mark.Success, "the stored template does not end with the mark");
        Assert.Equal(bytes - Encoding.UTF8.GetByteCount(mark.Value), int.Parse(mark.Groups[1].Value));
        Assert.Equal(Encoding.UTF8.GetByteCount(was), int.Parse(mark.Groups[2].Value));
        Assert.Equal("Ingestion.MaxEventMessageBytes", mark.Groups[3].Value);
        Assert.Equal(mark.Index, stored.IndexOf('\u2026'));
        // Both as UTF-8 writes them: half of a surrogate pair by itself is stored as U+FFFD.
        Assert.True(Encoding.UTF8.GetBytes(was).AsSpan().StartsWith(Encoding.UTF8.GetBytes(stored[..mark.Index])), "the kept part is not the start of the template");
    }

    /// <summary>An exception that was cut: within the limit, read as one, its type whole and its stack the start of what it was with the mark.</summary>
    private static void AssertCutException(byte[] was, byte[] stored, int limit)
    {
        Assert.InRange(stored.Length, 1, limit);
        Assert.True(ExceptionInfo.Validate(stored));
        var reader = new MessagePackReader(stored);
        var read   = ExceptionInfo.Read(ref reader)!;
        Assert.Equal("System.InvalidOperationException", read.Type);
        Match mark = MarkAtTheEnd().Match(read.StackTrace!);
        Assert.True(mark.Success, "the stored stack does not end with the mark");
        Assert.Equal(stored.Length - Encoding.UTF8.GetByteCount(mark.Value), int.Parse(mark.Groups[1].Value));
        Assert.Equal(was.Length, int.Parse(mark.Groups[2].Value));
        Assert.Equal("Ingestion.MaxEventExceptionBytes", mark.Groups[3].Value);
        Assert.Equal(new string('s', mark.Index), read.StackTrace![..mark.Index]);
        // Room is kept for a mark on each of the two texts, and one of them needed none.
        Assert.InRange(stored.Length, limit - 128, limit);
    }

    /// <summary>
    /// The template's limit is in BYTES as the text is stored, UTF-8, whatever its letters: 4 096
    /// Latin letters fit a limit of 4 096 and 4 097 are cut to it; 2 048 Cyrillic ones fit and
    /// 2 049 are cut; 1 365 of three bytes each fit, and 1 366 are cut. A template the intern pool
    /// was offered is held to it as an event's own is. Every event is stored.
    /// </summary>
    [Fact]
    public async Task AMessageTemplateIsHeldToItsLimitInBytesAsItIsStored()
    {
        await using var engine = NewEngine("message", new IngestionOptions { MaxEventMessageBytes = 4096 });
        Assert.Equal(4096, engine.MessageLimitBytes);

        string[] sent =
        [
            new('a', 4096), new('a', 4097),
            new('я', 2048), new('я', 2049),
            new('語', 1365), new('語', 1366),
            // Under a third of the limit in characters: it fits whatever they are, and is not counted.
            new('語', 1000),
        ];
        for (int i = 0; i < sent.Length; i++)
            Assert.True(engine.TryWrite(Header(engine, i), NoProperties, sent[i]), $"the event {i} was not written");

        string offered = new('p', 5000);
        var    pooled  = Header(engine, 7) with { MessageTemplatePoolIndex = engine.TemplatePool.Intern(offered) };
        Assert.True(engine.TryWrite(pooled, NoProperties, offered));

        // No template at all, and an empty one: nothing to hold to a limit.
        Assert.True(engine.TryWrite(Header(engine, 8), NoProperties, template: null));
        Assert.True(engine.TryWrite(Header(engine, 9), NoProperties, ""));

        // A write of one event counts its cut as a batch's does: four were cut here, and none refused.
        Assert.Equal(4, engine.IngestTruncated);
        Assert.Equal(0, engine.IngestRefusedTooLarge);

        var stored = await StoredAsync(engine);
        Assert.Equal(10, stored.Count);
        foreach (int whole in (int[])[0, 2, 4, 6])
            Assert.True(stored[whole].Template == sent[whole], $"the template {whole}, within the limit, was not stored as it was");
        foreach (int cut in (int[])[1, 3, 5])
        {
            AssertCutTemplate(sent[cut], stored[cut].Template, 4096);
            Assert.Equal(EventTextCut.CutMessage(sent[cut], 4096), stored[cut].Template);
        }
        AssertCutTemplate(offered, stored[7].Template, 4096);
        Assert.True(string.IsNullOrEmpty(stored[8].Template));
        Assert.True(string.IsNullOrEmpty(stored[9].Template));
    }

    /// <summary>
    /// A character outside the basic plane is two UTF-16 units and four bytes as it is stored: 1 024
    /// of them are the 4 096 bytes the limit admits, and with a letter more the text is cut — between
    /// two characters, never inside one. Half of such a pair by itself is stored as U+FFFD, three
    /// bytes, and is counted as that: 1 365 of them fit (and are not counted at all, a third of the
    /// limit in units), 1 366 are cut.
    /// </summary>
    [Fact]
    public async Task ATemplateOfSurrogatesIsCountedAndCutAsItIsStored()
    {
        await using var engine = NewEngine("surrogates", new IngestionOptions { MaxEventMessageBytes = 4096 });
        string pairs = string.Concat(Enumerable.Repeat("\U0001F600", 1024));
        string halves = new('\uD83D', 1366);

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, pairs));
        Assert.True(engine.TryWrite(Header(engine, 1), NoProperties, pairs + "a"));
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, new string('\uD83D', 1365)));
        Assert.True(engine.TryWrite(Header(engine, 3), NoProperties, halves));
        Assert.Equal(2, engine.IngestTruncated);

        var stored = await StoredAsync(engine);
        Assert.True(stored[0].Template == pairs);
        AssertCutTemplate(pairs + "a", stored[1].Template, 4096);
        Assert.DoesNotContain('\uFFFD', stored[1].Template);
        Assert.Equal(0, MarkAtTheEnd().Match(stored[1].Template).Index % 2);   // whole pairs
        Assert.True(stored[2].Template == new string('\uFFFD', 1365));
        AssertCutTemplate(halves, stored[3].Template, 4096);
    }

    /// <summary>
    /// The exception's limit is in bytes as it is stored: one of 4 096 fits a limit of 4 096, and
    /// one of 4 097 is cut to it — its type whole, its stack with the mark. The template's limit is
    /// its own.
    /// </summary>
    [Fact]
    public async Task AnExceptionIsHeldToItsLimit()
    {
        await using var engine = NewEngine("exception", new IngestionOptions { MaxEventExceptionBytes = 4096 });
        byte[] atTheLimit = ExceptionOf(4096), over = ExceptionOf(4097), far = ExceptionOf(3 << 20);

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, "failed", atTheLimit));
        Assert.True(engine.TryWrite(Header(engine, 1), NoProperties, "failed", over));
        // The template's limit is its own: a megabyte, as it ships.
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, new string('a', 100_000), atTheLimit));
        Assert.True(engine.TryWrite(Header(engine, 3), NoProperties, "failed", far));
        Assert.Equal(2, engine.IngestTruncated);
        Assert.Equal(0, engine.IngestRefusedTooLarge);

        var stored = await StoredAsync(engine);
        Assert.True(stored[0].Exception.AsSpan().SequenceEqual(atTheLimit));
        AssertCutException(over, stored[1].Exception, 4096);
        Assert.Equal(100_000, stored[2].Template.Length);
        Assert.True(stored[2].Exception.AsSpan().SequenceEqual(atTheLimit));
        AssertCutException(far, stored[3].Exception, 4096);
        Assert.Equal("failed", stored[3].Template);
    }

    /// <summary>
    /// An event with a text over its limit is written with the rest of its batch, cut, and counted
    /// (<c>ingestTruncated</c> in the diagnostics). One event with both texts over is one event.
    /// </summary>
    [Fact]
    public async Task ABatchWithLongTextsIsWrittenWhole_TheLongOnesCutAndCounted()
    {
        await using var engine = NewEngine("batch", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 4096 });
        string longTemplate  = new('a', 5000);
        byte[] longException = ExceptionOf(5000);

        using var batch = new LogWriteBatch();
        batch.Add(Header(engine, 0), NoProperties, "the first", exception: default);
        batch.Add(Header(engine, 1), NoProperties, longTemplate, exception: default);
        batch.Add(Header(engine, 2), NoProperties, "the third", longException);
        batch.Add(Header(engine, 3), NoProperties, "the fourth", ExceptionOf(4096));
        batch.Add(Header(engine, 4), NoProperties, longTemplate, longException);

        var result = await engine.WriteBatchAsync(batch, TimeSpan.FromSeconds(30));

        Assert.Equal(new LogBatchWriteResult(Written: 5, Refused: 0, NotWritten: 0), result);
        Assert.Equal(3, engine.IngestTruncated);
        Assert.Equal(0, engine.IngestRefusedTooLarge);

        var stored = await StoredAsync(engine);
        Assert.Equal(5, stored.Count);
        Assert.Equal("the first", stored[0].Template);
        AssertCutTemplate(longTemplate, stored[1].Template, 4096);
        Assert.Equal("the third", stored[2].Template);
        AssertCutException(longException, stored[2].Exception, 4096);
        Assert.Equal(4096, stored[3].Exception.Length);
        AssertCutTemplate(longTemplate, stored[4].Template, 4096);
        AssertCutException(longException, stored[4].Exception, 4096);
    }

    /// <summary>
    /// A template of a pool row that is past its limit is written as the event's OWN text: its header
    /// names no row from there on — the write-ahead log and every subscriber are given the cut text,
    /// not the row's. A template within its limit keeps its row.
    /// </summary>
    [Fact]
    public async Task ACutTemplateOfAPoolRowIsTheEventsOwnText()
    {
        await using var engine = NewEngine("pooled", new IngestionOptions { MaxEventMessageBytes = 4096 });
        var written = new List<(int Row, string Template)>();
        engine.EventWritten = (h, template) => written.Add((h.MessageTemplatePoolIndex, template));
        string offered = new('p', 5000);
        int    row     = engine.TemplatePool.Intern(offered), shortRow = engine.TemplatePool.Intern("short {n}");
        Assert.True(row >= 0 && shortRow >= 0);

        Assert.True(engine.TryWrite(Header(engine, 0) with { MessageTemplatePoolIndex = row }, NoProperties, offered));
        Assert.True(engine.TryWrite(Header(engine, 1) with { MessageTemplatePoolIndex = shortRow }, NoProperties, "short {n}"));

        Assert.Equal(2, written.Count);
        Assert.Equal((-1, EventTextCut.CutMessage(offered, 4096)), written[0]);
        Assert.Equal((shortRow, "short {n}"), written[1]);
        Assert.Equal(1, engine.IngestTruncated);
    }

    /// <summary>A template named by its pool row alone is held to its limit as well; one within it is written by the row.</summary>
    [Fact]
    public async Task ATemplateNamedByItsRowAloneIsCutAsWell()
    {
        await using var engine = NewEngine("rowalone", new IngestionOptions { MaxEventMessageBytes = 4096 });
        string offered = new('p', 5000);
        int    row     = engine.TemplatePool.Intern(offered), shortRow = engine.TemplatePool.Intern("short {n}");

        Assert.True(engine.TryWrite(Header(engine, 0) with { MessageTemplatePoolIndex = row }, NoProperties, null));
        Assert.True(engine.TryWrite(Header(engine, 1) with { MessageTemplatePoolIndex = shortRow }, NoProperties, null));

        Assert.Equal(1, engine.IngestTruncated);
        var stored = await StoredAsync(engine);
        AssertCutTemplate(offered, stored[0].Template, 4096);
        Assert.Equal("short {n}", stored[1].Template);
    }

    /// <summary>
    /// A template cut at the door is the event's own text in the log too: a start over what a kill left reads it as it was cut,
    /// and neither cuts it again nor counts it again. By its pool row it would be the whole text once more.
    /// </summary>
    [Fact]
    public async Task ATemplateCutAtTheDoorComesBackFromTheLogAsItWasCut()
    {
        var    ingestion = new IngestionOptions { MaxEventMessageBytes = 4096 };
        string offered   = new('p', 5000), left = Path.Combine(_dir, "replayed", "wal");
        await using var engine = NewEngine("killed", ingestion);
        int row = engine.TemplatePool.Intern(offered);
        Assert.True(engine.TryWrite(Header(engine, 0) with { MessageTemplatePoolIndex = row }, NoProperties, offered));
        Assert.True(engine.TryWrite(Header(engine, 1) with { MessageTemplatePoolIndex = row }, NoProperties, null));
        Directory.CreateDirectory(left);
        foreach (string file in Directory.GetFiles(Path.Combine(_dir, "killed", "wal")))
            File.Copy(file, Path.Combine(left, Path.GetFileName(file)));

        await using var next = NewEngine("replayed", ingestion);
        await next.CatalogLoaded;

        var stored = await StoredAsync(next);
        Assert.Equal(2, stored.Count);
        Assert.All(stored.Values, e => Assert.Equal(EventTextCut.CutMessage(offered, 4096), e.Template));
        Assert.Equal(0, next.IngestTruncated);
    }

    /// <summary>
    /// An exception that is over its limit only by what no reader reads — here a key that is none of
    /// the four an exception has — is stored without that, every text of it whole and no mark in it:
    /// nothing a reader sees was cut, and the event is not counted or named as cut.
    /// </summary>
    [Fact]
    public async Task AnExceptionOverItsLimitOnlyByWhatNoReaderReadsIsNoCut()
    {
        var lines = new Lines();
        await using var engine = NewEngine("unread", new IngestionOptions { MaxEventExceptionBytes = 4096 }, lines);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("data"); w.Write(new string('d', 6000));
        w.Write("msg");  w.Write("The stage did not finish");
        w.Flush();
        byte[] sent = buf.WrittenSpan.ToArray();
        Assert.True(sent.Length > 4096);

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, "failed", sent));

        Assert.Equal(0, engine.IngestTruncated);
        Assert.Equal(0, engine.IngestRefusedTooLarge);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Message.Contains("cut to the limit"));
        byte[] stored = (await StoredAsync(engine))[0].Exception;
        Assert.InRange(stored.Length, 1, 200);
        var reader = new MessagePackReader(stored);
        var read   = ExceptionInfo.Read(ref reader)!;
        Assert.Equal(("System.InvalidOperationException", "The stage did not finish", null), (read.Type, read.Message, read.StackTrace));
        Assert.DoesNotContain("truncated by Ameto server", Encoding.UTF8.GetString(stored));
    }

    /// <summary>
    /// A cut does not make room where there is none. With every limit at its most, an event whose
    /// exception is past its limit and whose row — properties of a whole chunk, a template of 8 MB,
    /// the exception cut to 8 MB, and the name of its service — is still more than a page of a
    /// segment holds, is refused and counted as refused, not as cut. The same event with a service
    /// of the pool is a row a page holds: written, and counted as cut.
    /// </summary>
    [Fact]
    public async Task AnEventWhoseRowFitsNoPageEvenCutIsRefused()
    {
        var ingestion = new IngestionOptions { MaxEventMessageBytes = int.MaxValue, MaxEventExceptionBytes = int.MaxValue };
        await using var engine = NewEngine("no-page", ingestion);
        byte[] whole    = PropertiesOf((int)HotTierSegment.ChunkPayloadBytes);
        string template = new('m', 8 << 20);
        byte[] over     = ExceptionOf((8 << 20) + 4096);
        var    named    = Header(engine, 0) with { ServiceNamePoolIndex = -1 };

        Assert.False(engine.TryWrite(named, whole, template, over, service: new string('s', (4 << 20) + 4096)));
        Assert.Equal((1L, 0L), (engine.IngestRefusedTooLarge, engine.IngestTruncated));

        Assert.True(engine.TryWrite(Header(engine, 1), whole, template, over), "the event whose cut row a page holds was refused");
        Assert.Equal((1L, 1L), (engine.IngestRefusedTooLarge, engine.IngestTruncated));
    }

    /// <summary>
    /// Events of which an endpoint cut a text before it staged them are counted and named with the
    /// engine's own, once their batch is written: by their number, with the service and the sizes of
    /// the last. None is nothing counted and nothing said.
    /// </summary>
    [Fact]
    public async Task EventsCutBeforeTheEngineAreCountedAndNamedWithItsOwn()
    {
        var lines = new Lines();
        await using var engine = NewEngine("upstream", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 8192 }, lines);

        engine.NoteCutUpstream(0, "upstream.svc", 5000, 9000);
        Assert.Equal(0, engine.IngestTruncated);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Message.Contains("cut to the limit"));

        engine.NoteCutUpstream(3, "upstream.svc", 5000, 9000);
        Assert.Equal(3, engine.IngestTruncated);
        var (level, line) = Assert.Single(lines.Snapshot(), l => l.Message.Contains("cut to the limit"));
        Assert.Equal(MsLogLevel.Warning, level);
        Assert.StartsWith("3 log event(s) had a message template or an exception longer than its limit", line);
        Assert.Contains("from service 'upstream.svc'", line);
        Assert.Contains("message template 5000 B (Ingestion.MaxEventMessageBytes admits 4096)", line);
        Assert.Contains("exception 9000 B (Ingestion.MaxEventExceptionBytes admits 8192)", line);
        Assert.Contains("0 B is a text that was not cut", line);
    }

    /// <summary>Each of the two limits is said with its own bound: one set under the least is applied as 4 KB, the other, set over the most, as 8 MB.</summary>
    [Fact]
    public async Task EachLimitNotAsSetIsSaidWithItsOwnBound()
    {
        var lines = new Lines();
        await using var engine = NewEngine("bounds", new IngestionOptions { MaxEventMessageBytes = 100, MaxEventExceptionBytes = 9 << 20 }, lines);

        Assert.Equal((4096, 8 << 20), (engine.MessageLimitBytes, engine.ExceptionLimitBytes));
        var said = lines.Snapshot().Where(l => l.Message.Contains("and is applied as")).Select(l => l.Message).ToList();
        Assert.Equal(2, said.Count);
        Assert.Contains(said, m => m.StartsWith("Ingestion.MaxEventMessageBytes is set to 100 B and is applied as 4096 B", StringComparison.Ordinal));
        Assert.Contains(said, m => m.StartsWith("Ingestion.MaxEventExceptionBytes is set to 9437184 B and is applied as 8388608 B", StringComparison.Ordinal));
    }

    /// <summary>
    /// A cut is NAMED, in a Warning: the event is stored, and the text itself says it was cut, but
    /// nothing else tells the operator that a sender is past a limit. At most one line in the time
    /// the engine keeps between two (a minute; set here, not waited out), with the count since the last one and
    /// the service and the sizes of the latest: three cuts at once are one line, of the first; the
    /// next, after that time, is a line that counts the two between with itself.
    /// </summary>
    [Fact]
    public async Task ACutIsNamedOnceInAWhile_WithTheCountSinceTheLastLine()
    {
        var lines = new Lines();
        await using var engine = NewEngine("named", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 4096 }, lines);
        engine._cutLogEveryMs = int.MaxValue;

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, new string('я', 2500)));
        Assert.True(engine.TryWrite(Header(engine, 1), NoProperties, "failed", ExceptionOf(5000)));
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, "failed", ExceptionOf(5000)));

        var (level, first) = Assert.Single(lines.Snapshot(), l => l.Message.Contains("cut to the limit"));
        Assert.Equal(MsLogLevel.Warning, level);
        Assert.StartsWith("1 log event(s) had a message template or an exception longer than its limit", first);
        Assert.Contains("from service 'limits.svc'", first);
        Assert.Contains("message template 5000 B (Ingestion.MaxEventMessageBytes admits 4096)", first);
        Assert.Contains("exception 0 B (Ingestion.MaxEventExceptionBytes admits 4096)", first);
        Assert.Contains("Counted in ingestTruncated", first);

        engine._cutLogEveryMs = 0;   // the time between two lines is up
        var own = Header(engine, 3) with { ServiceNamePoolIndex = -1 };
        Assert.True(engine.TryWrite(own, NoProperties, "failed", ExceptionOf(5000), service: "its.own"));

        var said = lines.Snapshot().Where(l => l.Message.Contains("cut to the limit")).ToList();
        Assert.Equal(2, said.Count);
        Assert.StartsWith("3 log event(s) had a message template or an exception longer than its limit", said[1].Message);
        Assert.Contains("from service 'its.own'", said[1].Message);
        Assert.Contains("message template 0 B", said[1].Message);
        Assert.Contains("exception 5000 B (Ingestion.MaxEventExceptionBytes admits 4096)", said[1].Message);
        Assert.Equal(4, engine.IngestTruncated);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Message.Contains("refused as too large"));
    }

    /// <summary>
    /// As they ship the two limits are a megabyte each. Neither can be set past what a block of
    /// a tier's exception arena holds, 8 MB, and a limit that is not set (zero or below) is that;
    /// neither can be set under 4 KB, the least a text and its mark have room in.
    /// </summary>
    [Theory]
    [InlineData(null, 1 << 20)]
    [InlineData(int.MaxValue, 8 << 20)]
    [InlineData(0, 8 << 20)]
    [InlineData(100, 4096)]
    public async Task TheLimitsAreAMegabyteEachAsTheyShip_NeverPastEightNorUnderFourKilobytes(int? configured, int limit)
    {
        var ingestion = configured is { } bytes
            ? new IngestionOptions { MaxEventMessageBytes = bytes, MaxEventExceptionBytes = bytes }
            : new IngestionOptions();
        Assert.Equal(limit, StorageEngine.MaxMessageBytes(ingestion));
        Assert.Equal(limit, StorageEngine.MaxExceptionBytes(ingestion));
        var lines = new Lines();
        await using var engine = NewEngine("limit-" + configured, ingestion, lines);

        // A limit applied as another value than the one set is said as the engine starts, once for each
        // of the two; one that is not set, or is set to what is applied, has nothing said of it.
        var notAsSet = lines.Snapshot().Where(l => l.Message.Contains("and is applied as")).ToList();
        if (configured is > 0)
        {
            Assert.Equal(2, notAsSet.Count);
            Assert.All(notAsSet, l => Assert.Equal(MsLogLevel.Warning, l.Level));
            Assert.Contains(notAsSet, l => l.Message.StartsWith($"Ingestion.MaxEventMessageBytes is set to {configured} B and is applied as {limit} B", StringComparison.Ordinal));
            Assert.Contains(notAsSet, l => l.Message.StartsWith($"Ingestion.MaxEventExceptionBytes is set to {configured} B and is applied as {limit} B", StringComparison.Ordinal));
            Assert.All(notAsSet, l => Assert.Contains("never under 4096 B", l.Message));
            Assert.All(notAsSet, l => Assert.Contains("nor over 8388608 B", l.Message));
        }
        else
            Assert.Empty(notAsSet);
        string atTheLimit = new('a', limit), over = new('a', limit + 1);
        byte[] exception  = ExceptionOf(limit), exceptionOver = ExceptionOf(limit + 1);

        Assert.True(engine.TryWrite(Header(engine, 0), NoProperties, atTheLimit));
        Assert.True(engine.TryWrite(Header(engine, 1), NoProperties, over));
        Assert.True(engine.TryWrite(Header(engine, 2), NoProperties, "failed", exception));
        Assert.True(engine.TryWrite(Header(engine, 3), NoProperties, "failed", exceptionOver));
        Assert.Equal(2, engine.IngestTruncated);

        var stored = await StoredAsync(engine);
        Assert.True(stored[0].Template == atTheLimit, "the template at the limit was not stored as it was");
        AssertCutTemplate(over, stored[1].Template, limit);
        Assert.True(stored[2].Exception.AsSpan().SequenceEqual(exception), "the exception at the limit was not stored as it was");
        AssertCutException(exceptionOver, stored[3].Exception, limit);
    }

    /// <summary>
    /// Past its limit, bytes that are no exception — a value that is neither a map nor a string, or
    /// MessagePack that ends part way — have no text to keep and no mark to carry: the event is
    /// refused and counted, as one whose properties no tier holds, and the rest of its batch is
    /// written. (An event from the endpoint never has such: its exception was read there.) A
    /// single write of one is refused as well.
    /// </summary>
    [Fact]
    public async Task PastItsLimit_BytesThatAreNoExceptionAreRefused()
    {
        await using var engine = NewEngine("no-exception", new IngestionOptions { MaxEventExceptionBytes = 4096 });
        byte[] numbers = new byte[5000];
        numbers.AsSpan().Fill(0x01);
        (numbers[0], numbers[1], numbers[2]) = (0xDC, 0x13, 0x85);   // an array of 4 997 ones
        byte[] torn = ExceptionOf(6000)[..5000];

        using var batch = new LogWriteBatch();
        batch.Add(Header(engine, 0), NoProperties, "failed", numbers);
        batch.Add(Header(engine, 1), NoProperties, "failed", torn);
        batch.Add(Header(engine, 2), NoProperties, "failed", ExceptionOf(5000));
        var result = await engine.WriteBatchAsync(batch, TimeSpan.FromSeconds(30));

        Assert.Equal(new LogBatchWriteResult(Written: 1, Refused: 2, NotWritten: 0), result);
        Assert.Equal(2, engine.IngestRefusedTooLarge);
        Assert.Equal(1, engine.IngestTruncated);
        Assert.False(engine.TryWrite(Header(engine, 3), NoProperties, "failed", numbers));
        Assert.Equal(1, engine.IngestTruncated);

        var stored = await StoredAsync(engine);
        Assert.Equal([2L], stored.Keys);
        AssertCutException(ExceptionOf(5000), stored[2].Exception, 4096);
    }

    /// <summary>
    /// A refusal is NAMED, in a Warning: nothing else says where the event went — its request is
    /// answered for what was written. At most one line a second, with the count since the last one
    /// and the service and the sizes of the latest: three refusals at once are one line, of the
    /// first; the next, more than a second on, is a line that counts the two between with itself.
    /// </summary>
    [Fact]
    public async Task ARefusalIsNamedAtMostOnceASecond_WithTheCountSinceTheLastLine()
    {
        var lines = new Lines();
        await using var engine = NewEngine("refused", new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 4096 }, lines);
        byte[] noTierHoldsThem = PropertiesOf((int)HotTierSegment.ChunkPayloadBytes + 1);

        Assert.False(engine.TryWrite(Header(engine, 0), noTierHoldsThem, "failed"));
        Assert.False(engine.TryWrite(Header(engine, 1), noTierHoldsThem, "failed"));
        Assert.False(engine.TryWrite(Header(engine, 2), noTierHoldsThem, "failed"));

        var (level, first) = Assert.Single(lines.Snapshot(), l => l.Message.Contains("refused as too large"));
        Assert.Equal(MsLogLevel.Warning, level);
        Assert.Contains("1 log event(s) were refused as too large", first);
        Assert.Contains("from service 'limits.svc'", first);
        Assert.Contains($"properties {HotTierSegment.ChunkPayloadBytes + 1} B (a hot-tier chunk holds {HotTierSegment.ChunkPayloadBytes})", first);
        Assert.Contains("message template 6 B (Ingestion.MaxEventMessageBytes admits 4096)", first);
        Assert.Contains("exception 0 B (Ingestion.MaxEventExceptionBytes admits 4096)", first);

        await Task.Delay(1_100);
        var own = Header(engine, 3) with { ServiceNamePoolIndex = -1 };
        Assert.False(engine.TryWrite(own, noTierHoldsThem, "failed", service: "its.own"));

        var said = lines.Snapshot().Where(l => l.Message.Contains("refused as too large")).ToList();
        Assert.Equal(2, said.Count);
        Assert.Contains("3 log event(s) were refused as too large", said[1].Message);
        Assert.Contains("from service 'its.own'", said[1].Message);
        Assert.Equal(4, engine.IngestRefusedTooLarge);
        Assert.Equal(0, engine.IngestTruncated);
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
            Assert.Equal(0, engine.IngestTruncated);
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
