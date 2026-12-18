using System.Buffers;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// What the page index files of a row's EXCEPTION, over the bytes a client really sends.
///
/// <para>THE MARKER. The <c>@x.exists</c> bucket marks "this row carries an exception", and a
/// search for exceptions — <c>has(@x)</c>, <c>@x.exists = true</c> — reads only the pages it
/// names. That is safe only if it names EVERY row the scan would match. The scan answers from
/// <see cref="ExceptionInfo.IsPresent"/>, the payload's lead byte, and so does the builder:
/// it files the marker before it reads the map, so a row whose map it cannot read is marked
/// all the same. And the bucket is one every group knows, so a group that filed nothing in it
/// holds no exception, and is not read.</para>
///
/// <para>WHAT CANNOT BE READ. A row whose exception column is not a readable exception is still
/// stored. The builder counts it and says so once a group, in a Warning; it does not throw —
/// a throw out of <c>Add</c> fails the merge that carries the row, the same rows are picked
/// again on the next pass, and compaction stands behind them for good.</para>
///
/// <para>A row a page throughout, so that "the pages a question leaves" reads as rows.</para>
/// </summary>
public sealed class PageIndexExceptionTests
{
    private static readonly byte[] Readable =
        new ExceptionInfo { Type = "System.TimeoutException", Message = "ledger did not answer" }.ToBytes();

    /// <summary>A map whose <c>type</c> is not a string: present to the scan, unreadable to the index.</summary>
    private static readonly byte[] NonStringType =
        ExceptionShapes.Pack(static (ref MessagePackWriter w) => { w.WriteMapHeader(2); w.Write("type"); w.Write(42L); w.Write("msg"); w.Write("m"); });

    // ── The marker ────────────────────────────────────────────────────────────

    /// <summary>
    /// Every shape a client sends, the shapes that decode to no exception, and the ones no
    /// decoder reads at all — a truncated map, a non-string type, counts and lengths that lie.
    /// The pages the marker names hold every row <see cref="LogEvent.HasException"/> is true
    /// for, because that property is what the scan answers <c>has(@x)</c> from; and of the rows
    /// it is false for, nearly none — a filter errs towards reading, so not strictly none.
    /// </summary>
    [Fact]
    public void The_marker_names_every_row_the_scan_counts_as_having_an_exception()
    {
        byte[][] payloads =
        [
            .. ExceptionShapes.Payloads.Values,
            [],                                                   // no exception column at all
            Readable.AsSpan(0, Readable.Length - 4).ToArray(),    // a map cut short
            NonStringType,
            [0xDF, 0x80, 0x00, 0x00, 0x00],                       // map32 announcing 2^31 entries
            [0x81, 0xA3, (byte)'s', (byte)'t', (byte)'k', 0xDD, 0x80, 0x00, 0x00, 0x00],
            [0xDB, 0x80, 0x00, 0x00, 0x00],                       // legacy str32 claiming 2^31 bytes
            [0xD9, 0x05, 0x61],                                   // str8 of five bytes carrying one
            [0xD9],                                               // string headers too short to hold
            [0xDA, 0x00],                                         // their own length: absent
            [0xDB, 0x00, 0x00, 0x00],
            [0xCC],
            [0xC0],                                               // a column holding nil
        ];

        var present    = new List<int>();
        var absent     = new List<int>();
        int unreadable = 0;
        for (int i = 0; i < payloads.Length; i++)
        {
            bool scanCountsIt = EventWith(payloads[i]).HasException;
            Assert.Equal(ExceptionInfo.IsPresent(payloads[i]), scanCountsIt);
            if (!scanCountsIt) { absent.Add(i); continue; }

            present.Add(i);
            if (!ExceptionInfo.TryReadIndexFields(payloads[i], out _, out _, out _)) unreadable++;
        }
        // The rows a marker filed after the read would leave out. Without some, this proves nothing.
        Assert.True(unreadable >= 4, $"only {unreadable} present-but-unreadable payload(s) in the set");
        Assert.True(absent.Count >= 8, $"only {absent.Count} payload(s) the scan counts as no exception");

        int[] marked = Marked(Build(payloads, out _), payloads.Length);

        Assert.Equal(present, marked.Intersect(present));          // every one of them, in order
        int[] wronglyKept = [.. marked.Except(present)];
        Assert.True(wronglyKept.Length <= 1, $"the marker names rows without an exception: [{string.Join(", ", wronglyKept)}]");
    }

    [Fact]
    public void The_marker_names_the_rows_that_carry_one_among_those_that_do_not()
    {
        byte[][] payloads = [Readable, [], NonStringType, [], Readable];
        Assert.Equal([0, 2, 4], Marked(Build(payloads, out _), payloads.Length));
    }

    /// <summary>
    /// The marker's bucket is known to a group that filed nothing in it. For any property of a
    /// client's a missing bucket is "never seen here, read the pages"; for this one it is proof
    /// — which is most of what the marker is worth to a search for exceptions, since most
    /// groups hold none. And proof from one conjunct is proof for the conjunction.
    /// </summary>
    [Fact]
    public void A_group_with_no_exception_proves_there_is_none()
    {
        byte[][] payloads = [[], [0xC0], []];
        byte[] section = Build(payloads, out long malformed);
        Assert.Equal(0, malformed);

        Assert.True(PageIndexSection.TryOpen(section, payloads.Length, out var index));
        Assert.True(index.Knows(PageIndexFormat.Bucket(System.Text.Encoding.UTF8.GetBytes(ClefFields.ExceptionExists))));

        Assert.Empty(Marked(section, payloads.Length));
        Assert.Empty(Pages(section, payloads.Length, (ClefFields.Level, "Error"), (ClefFields.ExceptionExists, "true")));
        // The premise of the line above: the level alone keeps them all.
        Assert.Equal([0, 1, 2], Pages(section, payloads.Length, (ClefFields.Level, "Error")));
    }

    /// <summary>
    /// The types are filed where they can be read, the inner one under a bucket of its own —
    /// a row is found by either, and by neither's name under the other's bucket.
    /// </summary>
    [Fact]
    public void The_type_and_the_inner_type_are_each_found_under_their_own_bucket()
    {
        byte[] nested = new ExceptionInfo
        {
            Type = "System.InvalidOperationException", Message = "settle failed",
            Inner = new ExceptionInfo { Type = "System.IO.IOException", Message = "disk" },
        }.ToBytes();
        byte[][] payloads = [Readable, [], nested];
        byte[] section = Build(payloads, out _);

        Assert.Equal([2], Pages(section, 3, (ClefFields.ExceptionInnerType, "System.IO.IOException")));
        Assert.Equal([2], Pages(section, 3, (ClefFields.ExceptionInnerType, "system.io.ioexception")));
        Assert.Equal([2], Pages(section, 3, (ClefFields.ExceptionType, "System.InvalidOperationException")));
        Assert.Equal([0], Pages(section, 3, (ClefFields.ExceptionType, "System.TimeoutException")));
        Assert.Empty(Pages(section, 3, (ClefFields.ExceptionType, "System.IO.IOException")));
        Assert.Empty(Pages(section, 3, (ClefFields.ExceptionInnerType, "System.InvalidOperationException")));
    }

    // ── What cannot be read ───────────────────────────────────────────────────

    /// <summary>
    /// Through the writer, as a merge carries them: exceptions travel as bytes, with no decoded
    /// object to have caught the bad ones earlier. Every row is written, the two that cannot be
    /// read are counted, and an operator at the production log level sees it — one Warning for
    /// the group, with its count and where the first one is; not a Debug line nobody prints,
    /// and not one a row.
    /// </summary>
    [Fact]
    public void A_payload_that_cannot_be_read_is_counted_and_the_row_is_still_written()
    {
        byte[] truncated = Readable.AsSpan(0, Readable.Length - 4).ToArray();
        var log = new ListLogger();
        PageIndexBuilder? builder = null;

        string path = Path.Combine(Path.GetTempPath(), "ameto-malformed-" + Guid.NewGuid().ToString("N") + ".seg");
        SegmentInfo info;
        try
        {
            using (var writer = new SegmentWriter(path))
            {
                writer.WriteEvents(new BytesSource([Readable, truncated, NonStringType, Readable]),
                                   (_, _) => builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null, log));
                info = writer.Finalise(new NodeId(0), new SegmentId(1));
            }
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Equal(4u, info.EventCount);                       // every row written
        Assert.Equal(2, builder!.MalformedExceptionPayloads);    // the truncated map and the non-string type

        var entry = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("2 row(s)", entry.Message);
        Assert.Contains("row 1 ", entry.Message);
    }

    [Fact]
    public void Payloads_that_read_count_nothing_and_say_nothing()
    {
        var log = new ListLogger();
        byte[] legacy = ExceptionShapes.Pack(static (ref MessagePackWriter w) => w.Write("legacy text"));
        _ = Build([new ExceptionInfo { Type = "A" }.ToBytes(), legacy], out long malformed, log);

        Assert.Equal(0, malformed);
        Assert.Empty(log.Entries);
    }

    /// <summary>
    /// nil, an empty legacy string and a non-string, non-map value are all "no exception" to
    /// <see cref="ExceptionInfo.FromBytes(ReadOnlyMemory{byte})"/>, so they are not malformed and
    /// reach neither the count nor the Warning. A malformed MAP beside them still does.
    /// </summary>
    [Fact]
    public void Payloads_that_read_as_no_exception_count_nothing_while_a_malformed_map_still_counts()
    {
        byte[] truncated   = Readable.AsSpan(0, Readable.Length - 4).ToArray();
        byte[] nil         = [0xC0];
        byte[] emptyLegacy = [0xA0];
        byte[] integer     = [0x2A];
        Assert.Null(ExceptionInfo.FromBytes(nil.AsMemory()));
        Assert.Null(ExceptionInfo.FromBytes(emptyLegacy.AsMemory()));
        Assert.Null(ExceptionInfo.FromBytes(integer.AsMemory()));

        _ = Build([nil, emptyLegacy, integer, truncated, NonStringType, Readable], out long malformed);
        Assert.Equal(2, malformed);                              // the truncated map and the non-string type only
    }

    /// <summary>
    /// <see cref="ExceptionInfo.IsPresent"/> answers from the header, so a string header too short
    /// to hold its own length (<c>D9</c>, <c>DA 00</c>, <c>DB 00 00 00</c>) and a scalar or array
    /// cut short are ABSENT to it — yet <see cref="ExceptionInfo.FromBytes(ReadOnlyMemory{byte})"/>
    /// throws on every one at delivery. They are counted and warned about like a truncated map.
    /// The readable no-exception shapes beside them, including empty str8/16/32 and a whole
    /// array, still count nothing.
    /// </summary>
    [Fact]
    public void Cut_headers_absent_to_the_probe_are_still_counted_while_readable_absences_are_not()
    {
        byte[][] readable =
        [
            [0xC0],                          // nil
            [0xD9, 0x00],                    // empty str8
            [0xDA, 0x00, 0x00],              // empty str16
            [0xDB, 0x00, 0x00, 0x00, 0x00],  // empty str32
            [0x2A],                          // positive fixint
            [0x91, 0x01],                    // a whole one-element array
        ];
        byte[][] cut =
        [
            [0xD9],                          // str8 without its length
            [0xDA, 0x00],                    // str16 with half its length
            [0xDB, 0x00, 0x00, 0x00],        // str32 one length byte short
            [0xCC],                          // uint8 without its byte
            [0xDC, 0x00, 0x01],              // array16 announcing one element, holding none
        ];

        // The premise, from the reader's side: all eleven are absent to the presence probe, and
        // delivery reads the first six as no exception and throws on the other five.
        foreach (var b in readable)
        {
            Assert.False(ExceptionInfo.IsPresent(b));
            Assert.Null(ExceptionInfo.FromBytes(b.AsMemory()));
        }
        foreach (var b in cut)
        {
            Assert.False(ExceptionInfo.IsPresent(b));
            Assert.Throws<EndOfStreamException>(() => ExceptionInfo.FromBytes(b.AsMemory()));
        }

        var log = new ListLogger();
        byte[][] payloads = [.. readable, .. cut];
        byte[] section = Build(payloads, out long malformed, log);

        Assert.Equal(cut.Length, malformed);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains($"{cut.Length} row(s)", entry.Message);
        Assert.Contains($"row {readable.Length} ", entry.Message);   // the first cut one

        // Absent to the probe, absent to the marker: the scan does not count them either.
        Assert.Empty(Marked(section, payloads.Length));
    }

    /// <summary>
    /// A count too large for an <c>int</c> is the other way a header lies, and MessagePack
    /// answers it with <see cref="OverflowException"/> — the checked uint→int conversion in
    /// <c>TrySkip</c>, <c>TryReadArrayHeader</c> and <c>TryReadMapHeader</c> — which is neither
    /// of the two exceptions a truncated payload raises. An array32 or map32 announcing 2^31
    /// entries is absent to IsPresent (it is not a map at the root) and delivery throws on it.
    /// Let out of <c>Add</c>, that failed the merge; the engine did not call it corruption, so
    /// the same batch was selected again on every pass and compaction stalled behind it. It is
    /// counted like any cut header, and the group seals.
    /// </summary>
    [Fact]
    public void Overflowing_counts_absent_to_the_probe_are_counted_not_thrown()
    {
        byte[][] overflowing =
        [
            [0xDD, 0x80, 0x00, 0x00, 0x00],        // array32 announcing 2^31 elements
            [0x91, 0xDD, 0x80, 0x00, 0x00, 0x00],  // the same, one array down
            [0x91, 0xDF, 0x80, 0x00, 0x00, 0x00],  // a map32 announcing 2^31 entries, one array down
        ];
        foreach (var b in overflowing)
        {
            Assert.False(ExceptionInfo.IsPresent(b));
            Assert.Throws<OverflowException>(() => ExceptionInfo.FromBytes(b.AsMemory()));
        }

        var log = new ListLogger();
        _ = Build([[0xC0], .. overflowing], out long malformed, log);

        Assert.Equal(overflowing.Length, malformed);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains($"{overflowing.Length} row(s)", entry.Message);
        Assert.Contains("row 1 ", entry.Message);
    }

    /// <summary>
    /// The same overflow on the PRESENT side, where <see cref="ExceptionInfo.TryReadIndexFields"/>
    /// reads the payload: a map32 root announcing 2^31 entries, a skipped <c>stk</c> holding an
    /// array32 of 2^31, an <c>inner</c> map32 of 2^31, and a legacy str32 claiming 2^31 bytes.
    /// Its contract is that malformed input returns false; these threw instead, out of the
    /// builder and out of the merge, for the same unending retry. Counted — and every one of
    /// them still marked: the scan counts each as a row with an exception.
    /// </summary>
    [Fact]
    public void Overflowing_counts_inside_a_present_payload_are_counted_not_thrown_and_the_rows_stay_marked()
    {
        byte[][] overflowing =
        [
            [0xDF, 0x80, 0x00, 0x00, 0x00],
            [0x81, 0xA3, (byte)'s', (byte)'t', (byte)'k', 0xDD, 0x80, 0x00, 0x00, 0x00],
            [0x81, 0xA5, (byte)'i', (byte)'n', (byte)'n', (byte)'e', (byte)'r', 0xDF, 0x80, 0x00, 0x00, 0x00],
            [0xDB, 0x80, 0x00, 0x00, 0x00],
        ];
        foreach (var b in overflowing)
        {
            Assert.True(ExceptionInfo.IsPresent(b));
            Assert.True(FileBounds.DescribesContent(Record.Exception(() => ExceptionInfo.FromBytes(b.AsMemory()))!));
        }

        var log = new ListLogger();
        byte[][] payloads = [Readable, .. overflowing, Readable];
        byte[] section = Build(payloads, out long malformed, log);

        Assert.Equal(overflowing.Length, malformed);
        var entry = Assert.Single(log.Entries);
        Assert.Contains($"{overflowing.Length} row(s)", entry.Message);
        Assert.Contains("row 1 ", entry.Message);

        Assert.Equal(Enumerable.Range(0, payloads.Length), Marked(section, payloads.Length));

        // And at the reader itself, whose contract the builder relies on.
        foreach (var b in overflowing)
            Assert.False(ExceptionInfo.TryReadIndexFields(b, out _, out _, out _));
    }

    /// <summary>
    /// WHAT AN OPERATOR READS IS THE PROCESS'S COUNT, NOT A BUILDER'S. A builder lives for one
    /// index group and is gone; <c>/api/diagnostics</c> reports what all of them met, which is
    /// the <see cref="IndexCounters"/> the server's wiring hands each one. Two builders given the
    /// same counters add up there, each keeps its own count for its own Warning, and a builder
    /// given none — a test's, a probe's — counts for itself alone.
    /// </summary>
    [Fact]
    public void Builders_given_the_same_counters_count_into_one_figure()
    {
        byte[] truncated = Readable.AsSpan(0, Readable.Length - 4).ToArray();
        var counters = new IndexCounters();

        Assert.Equal(1, Count([Readable, truncated], counters));
        Assert.Equal(1, counters.MalformedExceptionPayloads);

        Assert.Equal(2, Count([NonStringType, Readable, truncated], counters));
        Assert.Equal(3, counters.MalformedExceptionPayloads);

        Assert.Equal(1, Count([NonStringType], counters: null));
        Assert.Equal(3, counters.MalformedExceptionPayloads);

        static long Count(byte[][] exceptions, IndexCounters? counters)
        {
            using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null, null, counters);
            var source = new BytesSource(exceptions);
            uint row = 0;
            while (source.TryReadNext(out var ev)) builder.Add(row++, in ev);
            builder.EndPage();
            return builder.MalformedExceptionPayloads;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// One group holding a row per payload, at Error level, each row a page of its own; and how
    /// many of the payloads the builder could not read.
    /// </summary>
    private static byte[] Build(byte[][] exceptions, out long malformed, Microsoft.Extensions.Logging.ILogger? log = null)
    {
        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null, log);
        var source = new BytesSource(exceptions);
        uint row = 0;
        while (source.TryReadNext(out var ev))
        {
            builder.Add(row++, in ev);
            builder.EndPage();
        }
        byte[] section = builder.Serialise();
        malformed = builder.MalformedExceptionPayloads;
        return section;
    }

    /// <summary>The rows the marker names.</summary>
    private static int[] Marked(byte[] section, int rows) => Pages(section, rows, (ClefFields.ExceptionExists, "true"));

    /// <summary>The pages that hold every one of the values asked for, each under its bucket.</summary>
    private static int[] Pages(byte[] section, int pages, params (string Bucket, object? Value)[] equal)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index), "the section does not open");
        var question = PageIndexQuestion.Build(index.Shape, equal, false, null, null, []);
        Assert.False(question.AsksNothing, "the question asks the section nothing");

        var bits = new ulong[(pages + 63) >> 6];
        int left = index.Narrow(question, bits);
        var held = new List<int>(left);
        for (int p = 0; p < pages; p++)
            if ((bits[p >> 6] & (1UL << (p & 63))) != 0) held.Add(p);
        Assert.Equal(left, held.Count);
        return [.. held];
    }

    /// <summary>A merge-shaped source: exceptions travel as bytes, no decoded object.</summary>
    private sealed class BytesSource(byte[][] exceptions) : ISegmentEventSource
    {
        private static readonly byte[] Props = ExceptionShapes.Pack(static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("n"); w.Write(1L); });
        private static readonly long   Ticks = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero).UtcTicks;

        private int _i;
        public long RemainingEventHint => exceptions.Length - _i;
        public bool TryReadNext(out SegmentEventRef ev)
        {
            if (_i == exceptions.Length) { ev = default; return false; }
            int i = _i++;
            ev = new SegmentEventRef(new EventId(0u, (uint)i).RawValue, Ticks + i, LogLevel.Error,
                                     0, 0, 0, "settlement failed", "Billing", Props, exceptions[i]);
            return true;
        }
    }

    /// <summary>An event as a cold row hands it to the evaluator: the column's bytes, undecoded.</summary>
    private static LogEvent EventWith(byte[] exception) => new()
    {
        Id              = new EventId(0u, 1u),
        Timestamp       = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero),
        Level           = LogLevel.Error,
        MessageTemplate = "settlement failed",
        RawException    = exception,
    };

    /// <summary>Records what reaches the log at the production level (Information and up).</summary>
    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Information;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
