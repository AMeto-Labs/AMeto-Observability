using System.Buffers;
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
/// limits it has (<c>StorageEngine.PastTheLimits</c>).
///
/// <para>Such an event is written WHOLE — its log promised it — and the log says, once, how many
/// it had and how much more than its price the build that wrote them may have held: a build is
/// priced for the largest event the limits in force admit. The one event that is left out is one
/// no page of a segment may hold (<c>SegmentWriter.MaxRowBytes</c>): its page would be one no
/// reader opens, and the file's other events would go with it at the start after.</para>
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

    /// <summary>
    /// A log of ten events, read by a node whose limits are the ones that ship (a megabyte for a
    /// template, a megabyte for an exception; the largest event they admit is a row of 2 114 KB).
    /// Seven are ordinary. One has a template of 3 MB and one an exception of 3 MB: rows larger
    /// than any the limits admit. One has a template of a megabyte and a half — over its limit,
    /// in a row within what a build is priced for. And one is a row of 29.4 million bytes, a
    /// little more than the 28 MB (29 360 128 bytes) a page may hold.
    ///
    /// <para>Every event but the last is in the segments, the long ones whole. The log says once
    /// that two were admitted under higher limits, how large the largest is and how much more a
    /// build may have held for it (8 MB of price for each megabyte of a page past the first: a
    /// page of 3 072 KB is 16 MB over a megabyte, the largest the limits admit is 8.5 MB over,
    /// and the difference rounds up to 8). It says the last was not written, as an Error. Nothing
    /// was refused, and nothing is said to have found no room.</para>
    /// </summary>
    /// <param name="spilled">The log is a spill file, written to segments by the despill; else a write-ahead log, replayed as the engine starts.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALogWrittenUnderHigherLimitsIsWrittenWhole_AndSaysSo(bool spilled)
    {
        var    opts   = new ServerOptions { DataDirectory = _dir };
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{(spilled ? StorageEngine.SpillExtension : ".wal")}");

        string longTemplate  = "T:" + new string('t', 3 << 20);
        byte[] longException = ExceptionOf(3 << 20);
        string overItsLimit  = "M:" + new string('m', 3 << 19);
        string noPageHoldsIt = new('語', 9_800_000);   // three bytes a letter: 29 400 000 bytes as it is stored

        using (var wal = WriteAheadLog.Open(log, opts.NodeId, new SegmentId(Block), 64 << 20))
        {
            for (int i = 0; i < 5; i++) Assert.True(wal.Append(At(i), LogLevel.Information, 0, "event {n}", NoProperties));
            Assert.True(wal.Append(At(5), LogLevel.Information, -1, longTemplate, NoProperties));
            Assert.True(wal.Append(At(6), LogLevel.Information, 0, "event {n}", NoProperties, longException));
            Assert.True(wal.Append(At(7), LogLevel.Information, -1, noPageHoldsIt, NoProperties));
            Assert.True(wal.Append(At(8), LogLevel.Information, -1, overItsLimit, NoProperties));
            Assert.True(wal.Append(At(9), LogLevel.Information, 0, "event {n}", NoProperties));
        }

        var lines = new Lines();
        await using var engine = new StorageEngine(
            Microsoft.Extensions.Options.Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            lines);
        await engine.CatalogLoaded;
        Assert.True(SpinWait.SpinUntil(() => engine.SpillFilesPending == 0 && !File.Exists(log), HangGuard),
                    "timed out waiting for the log to be written to segments");

        var read = new SortedDictionary<long, (string Template, int Exception)>();
        foreach (var seg in engine.ListSegments())
        {
            using var source = MergingSegmentEventSource.Open([seg.FilePath]);
            while (source.TryReadNext(out var ev))
                read.Add((ev.TimestampUtcTicks - _base) / TimeSpan.TicksPerMillisecond, (ev.MessageTemplate, ev.ExceptionPayload.Length));
        }
        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5, 6, 8, 9 }, read.Keys);
        Assert.True(read[5].Template == longTemplate, $"the template of 3 MB was read back as one of {read[5].Template.Length} characters");
        Assert.Equal(longException.Length, read[6].Exception);
        Assert.True(read[8].Template == overItsLimit, $"the template of 1.5 MB was read back as one of {read[8].Template.Length} characters");

        var said = lines.Snapshot();
        var (keptLevel, kept) = Assert.Single(said, l => l.Message.Contains("were admitted under higher limits"));
        Assert.Equal(MsLogLevel.Warning, keptLevel);
        Assert.Contains($"Log {log}: 2 event(s) were admitted under higher limits", kept);
        Assert.Contains("the largest is 3072 KB, where the limits admit 2114 KB", kept);
        Assert.Contains("They are written whole", kept);
        Assert.Contains("up to 8 MB more", kept);

        var (leftLevel, left) = Assert.Single(said, l => l.Message.Contains("are not written"));
        Assert.Equal(MsLogLevel.Error, leftLevel);
        Assert.Contains($"Log {log}: 1 event(s) are larger than a page of a segment may be (28 MB)", left);

        Assert.DoesNotContain(said, l => l.Message.Contains("did not fit"));
        Assert.Equal(0, engine.IngestRefusedTooLarge);
    }

    /// <summary>
    /// What an event counts as is its row as a whole, as a segment stages it, against two lines:
    /// the largest row the limits in force admit — at it nothing is said, a byte past it the event
    /// is kept and counted — and the most a page may hold, 28 MB — at it the event is kept, a
    /// byte past it left out. With rows of numbers alone, no megabyte of which is allocated.
    /// </summary>
    [Fact]
    public void AnEventIsCountedPastWhatTheLimitsAdmit_AndLeftOutOnlyPastWhatAPageHolds()
    {
        const long Admitted = 2 << 20;
        const int  Fixed    = 57;                                  // a row's fixed columns
        int most = (int)(SegmentWriter.MaxRowBytes - Fixed - (8 << 20));

        var tally = new StorageEngine.PastTheLimits();
        Assert.True(tally.Take(Admitted, (int)Admitted - Fixed, null, 0, null));
        var quiet = new Lines();
        tally.Report(quiet, "the.wal", Admitted);
        Assert.Empty(quiet.Snapshot());

        // The larger first: the largest is the largest of them, not the last.
        Assert.True(tally.Take(Admitted, most, null, 8 << 20, null));
        Assert.True(tally.Take(Admitted, (int)Admitted - Fixed + 1, null, 0, null));
        Assert.Equal(0, tally.LeftOut);
        Assert.False(tally.Take(Admitted, most + 1, null, 8 << 20, null));
        Assert.False(tally.Take(Admitted, most, null, 8 << 20, "s"));   // the name of its service is a part of a row
        Assert.Equal(2, tally.LeftOut);

        var lines = new Lines();
        tally.Report(lines, "the.wal", Admitted);
        var said = lines.Snapshot();
        Assert.Equal(2, said.Count);
        Assert.Equal(MsLogLevel.Error, said[0].Level);
        Assert.Contains("Log the.wal: 2 event(s) are larger than a page of a segment may be (28 MB) and are not written", said[0].Message);
        Assert.Equal(MsLogLevel.Warning, said[1].Level);
        Assert.Contains("Log the.wal: 2 event(s) were admitted under higher limits", said[1].Message);
        Assert.Contains("the largest is 28672 KB, where the limits admit 2048 KB", said[1].Message);
        // 8 bytes of price for each byte of a page past the first megabyte: 27 MB of them, less the 1 MB the limits' own page has.
        Assert.Contains("up to 208 MB more", said[1].Message);
    }

    /// <summary>
    /// A row's size is counted only where it may not fit: where three bytes for every UTF-16 unit
    /// of its texts keep it within the line it is held to, that bound is the answer (the texts of
    /// an ordinary event are never walked), and past it the texts are counted as they are stored.
    /// </summary>
    [Fact]
    public void ARowIsCountedExactlyOnlyWhereItMayNotFit()
    {
        // 57 fixed, 10 of properties, 5 of an exception; "яя" is 4 bytes in 2 units, "svc" 3 in 3.
        Assert.Equal(57 + 10 + 5 + 15, StorageEngine.RowBytes(10, "яя", 5, "svc", within: 57 + 10 + 5 + 15));
        Assert.Equal(57 + 10 + 5 + 4 + 3, StorageEngine.RowBytes(10, "яя", 5, "svc", within: 57 + 10 + 5 + 14));
        Assert.Equal(57, StorageEngine.RowBytes(0, null, 0, null, within: 0));
        Assert.Equal(57 + 3, StorageEngine.RowBytes(0, "語", 0, null, within: 0));
        Assert.Equal(57 + 2, StorageEngine.RowBytes(0, null, 0, "я", within: 0));

        int most = (int)(SegmentWriter.MaxRowBytes - 57 - (8 << 20));
        Assert.True(StorageEngine.FitsARow(most, null, 8 << 20, null));
        Assert.False(StorageEngine.FitsARow(most + 1, null, 8 << 20, null));
        Assert.True(StorageEngine.FitsARow(most - 2, "я", 8 << 20, null));     // counted: two bytes, not three
        Assert.False(StorageEngine.FitsARow(most - 2, "я", 8 << 20, "s"));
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
