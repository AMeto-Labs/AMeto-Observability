using System.Buffers;
using System.Text;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Core;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// A write-ahead log and a spill file hold events as they were admitted, under the limits of their
/// day: an older release bounded neither a message template nor, at first, an exception, and an
/// operator may have lowered a limit since. The next start writes them to segments under the
/// limits it has.
///
/// <para>A message template or an exception past its limit is CUT to it, as the door cuts one
/// (<c>StorageEngine.CutToLimits</c>): the event is written, the text ends with the mark, and the
/// log says once how many it had. A text that was cut when it was logged is within the limit and
/// is written as it is — a mark is not followed by a second one.</para>
///
/// <para>Properties are not cut: an event whose properties are past the limits in force is written
/// WHOLE, as its log promised.</para>
/// </summary>
public sealed class EventsOfOtherLimitsTests : IDisposable
{
    private const ulong Block = 9_000;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(120);
    private static readonly byte[] NoProperties = [0x80];   // an empty map

    /// <summary>An hour back: inside every retention, whatever the day the test runs on.</summary>
    private readonly long _base = DateTime.UtcNow.Ticks - TimeSpan.TicksPerHour;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-otherlimits-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private long At(int i) => _base + i * TimeSpan.TicksPerMillisecond;

    /// <summary>An exception as it is stored — a map of its type and its stack — of exactly <paramref name="bytes"/>.</summary>
    private static byte[] ExceptionOf(int bytes)
    {
        var buf = new ArrayBufferWriter<byte>(bytes);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("stk");
        w.Flush();
        w = new MessagePackWriter(buf);
        w.Write(new string('s', bytes - buf.WrittenCount - 5));   // the stack's own header is five bytes past 65 535
        w.Flush();
        Assert.Equal(bytes, buf.WrittenCount);
        return buf.WrittenSpan.ToArray();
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

    /// <summary>An exception cut to <paramref name="limit"/> as the engine cuts one.</summary>
    private static byte[] CutTo(byte[] exception, int limit)
    {
        byte[] rented = EventTextCut.CutException(exception, limit, out int length, out _);
        try { return rented.AsSpan(0, length).ToArray(); }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>The engine that reads <paramref name="log"/> as it starts, and the events its segments hold once the log is written to them.</summary>
    private async Task<SortedDictionary<long, (string Template, byte[] Exception, int Properties)>> WrittenToSegmentsAsync(
        StorageEngine engine, string log)
    {
        await engine.CatalogLoaded;
        Assert.True(SpinWait.SpinUntil(() => engine.SpillFilesPending == 0 && !File.Exists(log), HangGuard),
                    "timed out waiting for the log to be written to segments");

        var read = new SortedDictionary<long, (string Template, byte[] Exception, int Properties)>();
        foreach (var seg in engine.ListSegments())
        {
            using var source = MergingSegmentEventSource.Open([seg.FilePath]);
            while (source.TryReadNext(out var ev))
                read.Add((ev.TimestampUtcTicks - _base) / TimeSpan.TicksPerMillisecond,
                         (ev.MessageTemplate, ev.ExceptionPayload.ToArray(), ev.Properties.Length));
        }
        return read;
    }

    /// <summary>
    /// A log of eleven events, read by a node whose limits are the ones that ship (a megabyte for a
    /// template, a megabyte for an exception), as an older release with no such limits may have
    /// left it. Six are ordinary. Three have a template past its limit — of a megabyte and a half,
    /// of 3 MB, and of 29.4 million bytes — and one an exception of 3 MB. One has properties of
    /// 3 MB, with nothing in it to cut.
    ///
    /// <para>Every event is in the segments. The four long texts are cut to a megabyte, each as the
    /// door would have cut it, and the log says once that it had four such events. The event with
    /// the long properties is whole. Nothing was refused, and nothing is said to have found no
    /// room.</para>
    /// </summary>
    /// <param name="spilled">The log is a spill file, written to segments by the despill; else a write-ahead log, replayed as the engine starts.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALogWrittenUnderHigherLimitsIsCutToTheLimitsInForce_AndSaysSo(bool spilled)
    {
        const int Limit = 1 << 20;
        var    opts   = new ServerOptions { DataDirectory = _dir };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{(spilled ? StorageEngine.SpillExtension : ".wal")}");

        string longTemplate   = "T:" + new string('t', 3 << 20);
        byte[] longException  = ExceptionOf(3 << 20);
        string overItsLimit   = "M:" + new string('m', 3 << 19);
        string pastTheMost      = new('語', 9_800_000);   // three bytes a letter: 29 400 000 bytes as it is stored
        byte[] longProperties = PropertiesOf(3 << 20);

        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 64 << 20))
        {
            for (int i = 0; i < 5; i++) Assert.True(wal.Append(At(i), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(5), LogLevel.Information, -1, longTemplate, NoProperties));
            Assert.True(wal.Append(At(6), LogLevel.Information, 0, "event {n}", NoProperties, longException));
            Assert.True(wal.Append(At(7), LogLevel.Information, -1, pastTheMost, NoProperties));
            Assert.True(wal.Append(At(8), LogLevel.Information, -1, overItsLimit, NoProperties));
            Assert.True(wal.Append(At(9), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(10), LogLevel.Information, 0, "event {n}", longProperties));
        }

        var lines = new Lines();
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            lines);
        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, read.Keys);
        Assert.True(read[5].Template == EventTextCut.CutMessage(longTemplate, Limit), "the template of 3 MB was not cut as the door cuts one");
        Assert.True(read[7].Template == EventTextCut.CutMessage(pastTheMost, Limit), "the template of 29.4 MB was not cut as the door cuts one");
        Assert.True(read[8].Template == EventTextCut.CutMessage(overItsLimit, Limit), "the template of 1.5 MB was not cut as the door cuts one");
        Assert.EndsWith(" of 29400000 B; limit Ingestion.MaxEventMessageBytes]", read[7].Template);
        Assert.True(read[6].Exception.AsSpan().SequenceEqual(CutTo(longException, Limit)), "the exception of 3 MB was not cut as the door cuts one");
        Assert.InRange(read[6].Exception.Length, Limit - 128, Limit);
        Assert.Equal("event {n}", read[6].Template);
        Assert.Equal(longProperties.Length, read[10].Properties);
        foreach (long ordinary in (long[])[0, 1, 2, 3, 4, 9])
            Assert.Equal(("event {n}", 0, NoProperties.Length), (read[ordinary].Template, read[ordinary].Exception.Length, read[ordinary].Properties));
        Assert.Equal(4, engine.IngestTruncated);

        var said = lines.Snapshot();
        var (cutLevel, cut) = Assert.Single(said, l => l.Message.Contains("longer than this node admits now"));
        Assert.Equal(MsLogLevel.Warning, cutLevel);
        Assert.Contains($"Log {log}: 4 event(s) had a message template or an exception longer than this node admits now", cut);
        Assert.Contains("(Ingestion.MaxEventMessageBytes 1048576 B, Ingestion.MaxEventExceptionBytes 1048576 B)", cut);
        Assert.Contains("cut to its limit, a mark at its end", cut);

        Assert.DoesNotContain(said, l => l.Message.Contains("did not fit"));
        Assert.Equal(0, engine.IngestRefusedTooLarge);
    }

    /// <summary>
    /// A text that was cut when its event was logged is within its limit, mark and all: the start
    /// after writes it to segments as it is, with the one mark it has, and counts no cut. So a
    /// replay, a despill and a replay of what a despill left do not add marks.
    /// </summary>
    /// <param name="spilled">The log is a spill file, written to segments by the despill; else a write-ahead log, replayed as the engine starts.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATextCutWhenItWasLoggedIsWrittenAsItIs_WithItsOneMark(bool spilled)
    {
        const int Limit = 1 << 20;
        var    opts   = new ServerOptions { DataDirectory = _dir };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{(spilled ? StorageEngine.SpillExtension : ".wal")}");

        string cutTemplate  = EventTextCut.CutMessage(string.Concat(Enumerable.Repeat("a line of the message\n", 100_000)), Limit);
        byte[] cutException = CutTo(ExceptionOf(3 << 20), Limit);
        Assert.InRange(Encoding.UTF8.GetByteCount(cutTemplate), Limit - 600, Limit);
        Assert.InRange(cutException.Length, Limit - 128, Limit);

        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 16 << 20))
        {
            Assert.True(wal.Append(At(0), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(1), LogLevel.Error, -1, cutTemplate, NoProperties, cutException));
            Assert.True(wal.Append(At(2), LogLevel.Error, -1, cutTemplate, NoProperties));
            Assert.True(wal.Append(At(3), LogLevel.Error, 0, "event {n}", NoProperties, cutException));
        }

        var lines = new Lines();
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            lines);
        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.Equal(new long[] { 0, 1, 2, 3 }, read.Keys);
        Assert.True(read[1].Template == cutTemplate && read[2].Template == cutTemplate, "a template that was within its limit was changed");
        Assert.True(read[1].Exception.AsSpan().SequenceEqual(cutException) && read[3].Exception.AsSpan().SequenceEqual(cutException),
                    "an exception that was within its limit was changed");
        Assert.Equal(1, read[1].Template.Split("[truncated by Ameto server").Length - 1);
        Assert.Equal(0, engine.IngestTruncated);
        Assert.DoesNotContain(lines.Snapshot(), l => l.Message.Contains("longer than this node admits now"));
    }

    /// <summary>
    /// A log's cut events are counted and named ONCE, however often the log is read. Here the start
    /// reads a write-ahead log and the first write of its segment fails: the log is handed to the
    /// despill, which reads it again and writes it. The log had two events past the limits in force:
    /// two are counted, and one line names them.
    /// </summary>
    [Fact]
    public async Task ALogReadAgainCountsItsCutEventsOnce()
    {
        var opts = new ServerOptions
        {
            DataDirectory = _dir,
            Ingestion     = new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 4096 },
        };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}.wal");
        string longTemplate  = new('t', 6000);
        byte[] longException = ExceptionOf(70_000);
        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 16 << 20))
        {
            Assert.True(wal.Append(At(0), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(1), LogLevel.Information, -1, longTemplate, NoProperties));
            Assert.True(wal.Append(At(2), LogLevel.Error, 0, "event {n}", NoProperties, longException));
        }

        var lines  = new Lines();
        int writes = 0;
        StorageEngine? started;
        // The replay's flush runs as the engine is made: the seam is one the constructor's thread carries.
        StorageEngine.LevelWriteStartingForTest.Value = _ =>
        {
            if (Interlocked.Increment(ref writes) == 1) throw new IOException("test: the first write of the log's segment fails");
        };
        try
        {
            started = new StorageEngine(
                Microsoft.Extensions.Options.Options.Create(opts),
                new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
                lines);
        }
        finally { StorageEngine.LevelWriteStartingForTest.Value = null; }
        await using var engine = started;

        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.True(Volatile.Read(ref writes) >= 2, "the log's segment was not written a second time");
        Assert.Contains(lines.Snapshot(), l => l.Message.Contains("WAL recovery failed for") && l.Message.Contains("read again in the background"));
        Assert.Equal(new long[] { 0, 1, 2 }, read.Keys);
        Assert.Equal(EventTextCut.CutMessage(longTemplate, 4096), read[1].Template);
        Assert.True(read[2].Exception.AsSpan().SequenceEqual(CutTo(longException, 4096)));
        Assert.Equal(2, engine.IngestTruncated);
        string said = Assert.Single(lines.Snapshot(), l => l.Message.Contains("longer than this node admits now")).Message;
        Assert.Contains($"Log {log}: 2 event(s) had a message template or an exception longer than this node admits now", said);
    }

    /// <summary>
    /// The events of one pool row share the row's text, and share its cut: a block of two hundred
    /// events of one template past the limit in force is written with ONE cut string, not two
    /// hundred — and an entry that carries its own text has its own. Every one of them is cut the
    /// same, and counted.
    /// </summary>
    [Fact]
    public async Task TheEventsOfOnePoolRowShareOneCutOfIt()
    {
        const int Events = 200;
        var opts = new ServerOptions { DataDirectory = _dir, Ingestion = new IngestionOptions { MaxEventMessageBytes = 4096 } };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{StorageEngine.SpillExtension}");
        string ofARow = "row " + new string('r', 6000), itsOwn = "own " + new string('o', 6000);
        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 16 << 20))
        {
            for (int i = 0; i < Events; i++) Assert.True(wal.Append(At(i), LogLevel.Information, 1, ofARow, NoProperties));
            Assert.True(wal.Append(At(Events), LogLevel.Information, -1, itsOwn, NoProperties));
            Assert.True(wal.Append(At(Events + 1), LogLevel.Information, -1, itsOwn, NoProperties));
        }

        var given = new List<string>();
        var hold  = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        StorageEngine.HoldDespillForTest.Value = null;
        engine.EventWritten = (_, template) => { lock (given) given.Add(template); };
        hold.SetResult();

        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.Equal(Events + 2, read.Count);
        Assert.All(read.Values.Take(Events), ev => Assert.True(ev.Template == EventTextCut.CutMessage(ofARow, 4096)));
        Assert.Equal(Events + 2, engine.IngestTruncated);
        string[] seen;
        lock (given) seen = [.. given];
        Assert.Equal(Events + 2, seen.Length);
        Assert.All(seen.AsSpan(0, Events).ToArray(), template => Assert.Same(seen[0], template));
        Assert.Equal(seen[Events], seen[Events + 1]);
        Assert.NotSame(seen[Events], seen[Events + 1]);
    }

    /// <summary>
    /// A template past its limit is cut whatever its event's exception is. Beside bytes longer than
    /// the exception's limit that are no exception at all — which a log may hold from a writer that
    /// did not check them — the template is cut; the log's reader gives the event no exception for
    /// such bytes, and none is stored. Beside an exception past its limit only by what no reader
    /// reads, the template is cut and the exception is written without that, unmarked. Each event is
    /// counted once, by its template.
    /// </summary>
    /// <param name="spilled">The log is a spill file, written to segments by the despill; else a write-ahead log, replayed as the engine starts.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATemplateIsCutWhateverItsEventsExceptionIs(bool spilled)
    {
        var opts = new ServerOptions
        {
            DataDirectory = _dir,
            Ingestion     = new IngestionOptions { MaxEventMessageBytes = 4096, MaxEventExceptionBytes = 4096 },
        };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{(spilled ? StorageEngine.SpillExtension : ".wal")}");
        string longTemplate = new('t', 6000);
        byte[] numbers = new byte[5000];
        numbers.AsSpan().Fill(0x01);
        (numbers[0], numbers[1], numbers[2]) = (0xDC, 0x13, 0x85);   // an array of 4 997 ones
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("data"); w.Write(new string('d', 6000));
        w.Write("msg");  w.Write("The stage did not finish");
        w.Flush();
        byte[] unreadOnly = buf.WrittenSpan.ToArray();
        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 16 << 20))
        {
            Assert.True(wal.Append(At(0), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(1), LogLevel.Error, -1, longTemplate, NoProperties, numbers));
            Assert.True(wal.Append(At(2), LogLevel.Error, -1, longTemplate, NoProperties, unreadOnly));
        }

        var lines = new Lines();
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            lines);
        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.Equal(new long[] { 0, 1, 2 }, read.Keys);
        Assert.Equal(EventTextCut.CutMessage(longTemplate, 4096), read[1].Template);
        Assert.Empty(read[1].Exception);
        Assert.Equal(EventTextCut.CutMessage(longTemplate, 4096), read[2].Template);
        Assert.InRange(read[2].Exception.Length, 1, 200);
        Assert.DoesNotContain("truncated by Ameto server", Encoding.UTF8.GetString(read[2].Exception));
        Assert.Equal(2, engine.IngestTruncated);
        Assert.Contains(lines.Snapshot(), l => l.Message.Contains($"Log {log}: 2 event(s) had a message template or an exception longer than this node admits now"));
    }

    /// <summary>
    /// The same at a replay, held by what the start allocates: a write-ahead log of twenty thousand
    /// events of one row, replayed and written to segments under a limit the row is past, and the
    /// same log under a limit it is within. A cut of its own for every event is 160 MB of strings
    /// (20 000 of 4 KB, two bytes a letter); with one cut for the row the two starts allocate
    /// within 40 MB of each other. Counted over the whole process, which runs one test at a time
    /// (the assembly's DisableTestParallelization).
    /// </summary>
    [Fact]
    public async Task AReplayMakesOneCutOfARowsTemplate_NotOneForEachEvent()
    {
        const int Events = 20_000;
        string ofARow = "row " + new string('r', 6000);

        async Task<long> ReplayAsync(string name, int limit)
        {
            var opts = new ServerOptions { DataDirectory = Path.Combine(_dir, name), Ingestion = new IngestionOptions { MaxEventMessageBytes = limit } };
            string walDir = Path.Combine(opts.DataDirectory, "wal");
            Directory.CreateDirectory(walDir);
            string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}.wal");
            using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 16 << 20))
                for (int i = 0; i < Events; i++) Assert.True(wal.Append(At(i), LogLevel.Information, 1, ofARow, NoProperties));

            long before = GC.GetTotalAllocatedBytes(precise: true);
            await using var engine = new StorageEngine(
                Microsoft.Extensions.Options.Options.Create(opts),
                new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance);
            await engine.CatalogLoaded;
            Assert.True(SpinWait.SpinUntil(() => engine.SpillFilesPending == 0 && !File.Exists(log), HangGuard),
                        "timed out waiting for the log to be written to segments");
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            Assert.Equal(limit < 6000 ? Events : 0, engine.IngestTruncated);
            Assert.Equal((long)Events, engine.ListSegments().Sum(s => (long)s.EventCount));
            return allocated;
        }

        long whole = await ReplayAsync("whole", 1 << 20);
        long cut   = await ReplayAsync("cut", 4096);

        Assert.True(cut - whole < 40L << 20,
                    $"the start that cut the row's template allocated {cut >> 20} MB, and the one that did not {whole >> 20} MB");
    }

    /// <summary>
    /// An event is counted as cut when a text of it was cut and marked. One whose exception was past
    /// its limit only by what no reader reads is not: it is written without that, every text whole
    /// and no mark. One whose template was past its limit is.
    /// </summary>
    /// <param name="spilled">The log is a spill file, written to segments by the despill; else a write-ahead log, replayed as the engine starts.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExceptionPastItsLimitOnlyByWhatIsNotReadIsNotCountedAsCut(bool spilled)
    {
        var    opts   = new ServerOptions { DataDirectory = _dir };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{(spilled ? StorageEngine.SpillExtension : ".wal")}");
        string overItsLimit = new('m', 3 << 19);
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("data"); w.Write(new string('d', 5 << 18));
        w.Write("msg");  w.Write("The stage did not finish");
        w.Flush();
        byte[] unreadOnly = buf.WrittenSpan.ToArray();
        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 64 << 20))
        {
            Assert.True(wal.Append(At(0), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(2), LogLevel.Information, -1, overItsLimit, NoProperties));
            Assert.True(wal.Append(At(3), LogLevel.Error, 0, "event {n}", NoProperties, unreadOnly));
        }

        var lines = new Lines();
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            lines);
        var read = await WrittenToSegmentsAsync(engine, log);

        Assert.Equal(new long[] { 0, 2, 3 }, read.Keys);
        Assert.Equal(1, engine.IngestTruncated);
        Assert.Equal(EventTextCut.CutMessage(overItsLimit, 1 << 20), read[2].Template);
        Assert.InRange(read[3].Exception.Length, 1, 200);
        Assert.DoesNotContain("truncated by Ameto server", Encoding.UTF8.GetString(read[3].Exception));
        Assert.Contains(lines.Snapshot(), l => l.Message.Contains($"Log {log}: 1 event(s) had a message template or an exception longer than this node admits now"));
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
