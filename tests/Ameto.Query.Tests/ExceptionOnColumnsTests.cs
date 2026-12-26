using System.Buffers;
using System.Globalization;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using static Ameto.Testing.ExceptionShapes;

namespace Ameto.Query.Tests;

/// <summary>
/// A field of an event's exception — its type, its message, its stack trace, the type and the
/// message of its inner one, whether there is one at all — is read off the bytes a page keeps the
/// exception in, with no row built: by a filter (<c>PageFilter.ExceptionLeaf</c>) and by an
/// aggregation that groups or counts by it (<c>AggregationExecutor.ColumnRows</c>). Free text,
/// which reads the type and the message, is turned down off the same bytes
/// (<c>PageFilter.FreeTextLeaf</c>). Through the real executor, over real flushed segments.
///
/// <para>ANSWERS: the rows of a filter are the ones a read of everything, filtered in memory by the
/// evaluator, gives; the table of an aggregation is the one an executor that has nothing but the
/// stream of events gives. The store holds an exception as everything the wire accepts
/// (<see cref="ExceptionShapes"/>: keys out of order, repeated, nil, a legacy string, text that is
/// not UTF-8, the shapes that are no exception at all) and a level none of whose rows has one.</para>
///
/// <para>COUNTS, off <see cref="SegmentReader.RowsMaterialised"/> and
/// <see cref="SegmentReader.RowsTakenOffColumns"/>: no row is built to be asked about its
/// exception. Process-wide counters, so this depends on the assembly's
/// <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class ExceptionOnColumnsTests(ExceptionOnColumnsTests.Store store) : IClassFixture<ExceptionOnColumnsTests.Store>
{
    internal const int Rows = 2_400;

    private static readonly LogLevel[] Levels = [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Debug];

    private static readonly long BaseTicks = new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>What a row may hold for an exception, by name: every shape, texts that read as numbers, and nothing.</summary>
    private static readonly (string Name, byte[]? Payload)[] Slots = BuildSlots();

    private static (string, byte[]?)[] BuildSlots()
    {
        var slots = new List<(string, byte[]?)>();
        foreach (var (name, bytes) in Payloads) slots.Add((name, bytes));
        slots.Add(("message a number",        MapBytes(("type", "N"), ("msg", "42"))));
        slots.Add(("message a fraction",      MapBytes(("type", "N"), ("msg", "2.5"), ("inner", MapBytes(("type", "N"), ("msg", "7"))))));
        slots.Add(("message nearly a number", MapBytes(("type", "n"), ("msg", " 5"))));
        slots.Add(("message no number",       MapBytes(("type", "N"), ("msg", "NaN"))));
        slots.Add(("upper type",              MapBytes(("type", "SYSTEM.TIMEOUTEXCEPTION"), ("msg", "Boom"))));
        slots.Add(("none", null));
        slots.Add(("none again", null));
        return [.. slots];
    }

    /// <summary>Row <paramref name="i"/>'s exception: none for a Debug row, else the slots in turn, so that every level but Debug has each.</summary>
    private static (string Name, byte[]? Payload) SlotOf(int i) =>
        Levels[i % Levels.Length] == LogLevel.Debug ? ("none", null) : Slots[i / Levels.Length % Slots.Length];

    /// <summary>The store the tests read: <see cref="Rows"/> rows, written and flushed once. No test writes to it.</summary>
    public sealed class Store : IAsyncLifetime
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-xcolumns-" + Guid.NewGuid().ToString("N"));

        private static readonly string Pad = new('p', 200);

        internal StorageEngine Engine = null!;
        internal QueryExecutor Query  = null!;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_dir);
            var options = new ServerOptions { DataDirectory = _dir };
            Engine = new StorageEngine(
                Options.Create(options),
                new RetentionStore(options, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance);
            Engine.IndexSinkFactory = static () => new PageIndexBuilder();
            Query = new QueryExecutor(Engine, NullLogger<QueryExecutor>.Instance);

            int   template = Engine.TemplatePool.Intern("settle {Row}");
            int[] services = [Engine.TemplatePool.Intern("Svc.A"), Engine.TemplatePool.Intern("Svc.B")];
            var   buf      = new ArrayBufferWriter<byte>(512);

            for (int i = 0; i < Rows; i++)
            {
                var (kind, exception) = SlotOf(i);

                buf.ResetWrittenCount();
                var w = new MessagePackWriter(buf);
                w.WriteMapHeader(3);
                w.Write("Row");  w.Write(i);
                w.Write("Kind"); w.Write(kind);
                // Weight, so that the rows of a level are several pages and not one.
                w.Write("pad");  w.Write(Pad);
                w.Flush();

                Assert.True(Engine.TryWrite(new LogEventHeader
                {
                    Id                       = new EventId(0u, (uint)i).RawValue,
                    TimestampUtcTicks        = BaseTicks + i * TimeSpan.TicksPerSecond,
                    Level                    = Levels[i % Levels.Length],
                    MessageTemplatePoolIndex = template,
                    ServiceNamePoolIndex     = services[i % 5 < 2 ? 0 : 1],
                }, buf.WrittenSpan, exception: exception));
            }

            // A flush writes a file for each level.
            await Engine.FlushHotTierAsync();
            Assert.Equal(Levels.Length, Engine.ListSegments().Count);
        }

        public async Task DisposeAsync()
        {
            await Engine.DisposeAsync();
            TestDataDirectory.Delete(_dir);
        }
    }

    private Task<List<LogEvent>> RunAsync(string? filter, bool forward) =>
        QuerySegmentFixtures.RunAsync(store.Query, filter, int.MaxValue, forward: forward);

    private static ulong[] Ids(IEnumerable<LogEvent> events) => events.Select(static e => e.Id.RawValue).ToArray();

    /// <summary>
    /// The premise of everything below: the rows are in pages, a page holds rows with an exception
    /// and rows without, every shape is in the store as it was written, and the Debug rows — a
    /// file of their own — have none.
    /// </summary>
    [Fact]
    public async Task TheStoreHoldsEveryShape()
    {
        var everything = await RunAsync(null, forward: true);
        Assert.Equal(Rows, everything.Count);

        for (int i = 0; i < Rows; i++)
        {
            byte[]? written = SlotOf(i).Payload;
            Assert.True(everything[i].RawException.Span.SequenceEqual(written), $"row {i}, {SlotOf(i).Name}");
        }

        Assert.All(everything.Where(static e => e.Level == LogLevel.Debug), static e => Assert.False(e.HasException));
        int with = everything.Count(static e => e.HasException);
        Assert.InRange(with, Rows / 2, Rows * 3 / 4);

        long opened = SegmentReader.PagesOpened;
        await RunAsync("Row >= 0", forward: true);
        long pages = SegmentReader.PagesOpened - opened;
        Assert.True(pages >= 2 * Levels.Length, $"{pages} pages for {Levels.Length} levels: the rows of a level are in one page");
    }

    // ── A filter ─────────────────────────────────────────────────────────────

    /// <summary>Filters every part of which a page answers for every row of this store: fields of the exception, and two properties.</summary>
    internal static readonly string[] AnsweredWhole =
    [
        // ── The type: equal without regard to case, ordered, in a list, by its text; absent or nil it is "Exception".
        "@x.type = 'System.TimeoutException'", "@x.type = 'system.timeoutexception'", "@x.type != 'T'", "@x.type = 'Exception'",
        "@x.type = ''", "@x.type != ''", "@x = 'T'", "Exception.Type = 'L1'", "@x.type in ['T', 'L1', 'none']",
        "not (@x.type in ['T', 'Exception'])", "startsWith(@x.type, 'System.')", "ci_startsWith(@x.type, 'system.')",
        "contains(@x.type, 'Timeout')", "ci_contains(@x.type, 'TIMEOUT')", "endsWith(@x.type, 'Exception')", "@x.type like 'System.%'",
        "@x.type like '_'", "@x.type > 'M'", "@x.type <= 'I'", "has(@x.type)", "not has(@x.type)", "isDefined(@x.type)",
        "contains(@x.type, 'Ошибка')", "contains(@x.type, 'bad')", "@x.type = 5", "@x.type != 5", "@x.type = true",

        // ── The message: there or not, empty, a text that reads as a number, text past ASCII, text that is not UTF-8.
        "@x.message = 'm'", "@x.message = 'M'", "@x.message != 'm'", "@x.message = ''", "@x.message != ''", "@x.message = 42",
        "@x.message > 40", "@x.message = 2.5", "@x.message < 3", "@x.message in ['m', 'last', 'disk', 42]",
        "contains(@x.message, 'boom')", "ci_contains(@x.message, 'BOOM')", "startsWith(@x.message, 'typed')",
        "endsWith(@x.message, 'message')", "@x.message like '%first%'", "@x.message like 'only%'", "has(@x.message)",
        "not has(@x.message)", "contains(@x.message, 'bad')", "contains(@x.message, '😀')", "ci_contains(@x.message, 'КЛЮЧ')",
        "@x.message > 'm'", "Exception.Message = 'last'", "contains(@x.message, 'plain text')", "not (@x.message != 'm')",

        // ── The stack trace.
        "has(@x.stack)", "not has(@x.stack)", "@x.stack = ''", "@x.stack = 's'", "contains(@x.stack, 'at A.B()')",
        "startsWith(@x.stack, '   at')", "endsWith(@x.stack, 'line 1')", "@x.stack like '%C.D()'", "contains(@x.stack, 'X.Y')",
        "Exception.StackTrace = 's'", "@x.stack != 's'",

        // ── The inner exception's type and message: no inner, an inner that is a plain string, one with no type.
        "@x.inner.type = 'I'", "@x.inner.type = 'i2'", "@x.inner.type = 'Exception'", "@x.inner.type != 'I'", "has(@x.inner.type)",
        "not has(@x.inner.type)", "@x.inner.type in ['I2', 'System.IO.IOException', 'L2']", "startsWith(@x.inner.type, 'System.')",
        "@x.inner.type like 'I_'", "@x.inner.type = ''", "contains(@x.inner.type, 'bad')", "Exception.Inner.Type = 'L2'",
        "@x.inner.message = 'disk'", "@x.inner.message != 'disk'", "contains(@x.inner.message, 'inner')", "has(@x.inner.message)",
        "not has(@x.inner.message)", "@x.inner.message like '%string%'", "startsWith(@x.inner.message, 'legacy')",
        "@x.inner.message in ['disk', 'inner first']", "@x.inner.message = 7",

        // ── Whether there is one: a bool on every row.
        "@x.exists = true", "@x.exists = false", "@x.exists != true", "@x.exists = 'TRUE'", "@x.exists in [false]",
        "@x.exists in [true, 'x']", "has(@x.exists)", "not has(@x.exists)", "@x.exists = 1", "@x.exists like 'tr%'",
        "contains(@x.exists, 'als')", "@x.exists = 'yes'", "Exception.Exists = false", "has(@x)", "not has(@x)", "isDefined(@x)",

        // ── Together, and beside what a column holds.
        "@x.type = 'T' and @x.message = 'm'", "@x.type = 'T' and not has(@x.message)", "@x.type = 'T' or @x.inner.type = 'I'",
        "not (@x.type = 'T' or @x.message = 'm')", "@x.type = 'T' and @l = 'Error'", "@x.type = 'T' and Row > 1000",
        "@x.message = 'm' or not has(@x)", "has(@x) and not has(@x.inner.type) and @l != 'Warning'",
        "@x.exists = true and Kind = 'canonical'", "@x.type = 'T' and Kind in ['nil fields', 'out of order']",
        "has(@x.message) and @service = 'Svc.A'", "@x.exists = false or @x.inner.message = 'disk'",

        // ── The query language's spellings.
        "from events where @x.type is null", "from events where @x.message is not null",
        "from events where @x.inner.type is null and @x.exists = true",
    ];

    /// <summary>The same beside free text, which a page reads only for where it does NOT hold: rows are built for it.</summary>
    internal static readonly string[] BesideFreeText =
    [
        "boom", "@x.type = 'System.InvalidOperationException' and boom", "@x.type = 'T' or boom", "not boom and has(@x.message)",
    ];

    /// <summary>
    /// Free text alone. It reads an exception's type and its message and no other part of it, and
    /// a page turns down the rows whose exception lacks a term by the evaluator's own search of
    /// the bytes — over every shape: a type that is absent or nil and reads as <c>Exception</c>,
    /// a repeated key, a legacy string, text that is not UTF-8.
    /// </summary>
    internal static readonly string[] FreeText =
    [
        "TimeoutException", "timeout", "InvalidOperation", "Exception", "'System.Exception'", "'only a message'", "'typed nil'", "'typed empty'",
        "last", "first", "'plain text'", "bad", "'\uFFFD'", "'bad\uFFFD'", "Ошибка", "'ключ 😀'", "42", "'2.5'", "NaN", "L1",
        // Not read: an inner exception, a stack trace, the value of a key that is none of an exception's.
        "disk", "I2", "'at A.B()'", "'inner as a plain string'", "ignored", "'value of a nil key'", "'not an inner'",
        // More terms than one, each where it is: both in the exception, or one there and one in a value.
        "boom quoted", "boom InvalidOperation", "boom TimeoutException", "InvalidOperation canonical", "boom 'type only'", "Timeout 'upper type'",
        "Exception legacy", "last boom", "not TimeoutException", "not Exception and has(@x)", "boom or 'typed nil'", "last and @l = 'Error'",
        "not (boom or timeout) and Row < 600",
    ];

    public static TheoryData<string> Filters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in AnsweredWhole) data.Add(filter);
        foreach (string filter in BesideFreeText) data.Add(filter);
        foreach (string filter in FreeText) data.Add(filter);
        return data;
    }

    public static TheoryData<string> FiltersAnsweredWhole()
    {
        var data = new TheoryData<string>();
        foreach (string filter in AnsweredWhole) data.Add(filter);
        return data;
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatches_InBothDirections(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);
        ulong[] owed   = Ids(everything.Where(compiled.Matches));

        Assert.Equal(owed, Ids(await RunAsync(filter, forward: true)));
        Array.Reverse(owed);
        Assert.Equal(owed, Ids(await RunAsync(filter, forward: false)));
    }

    /// <summary>
    /// The premise of the theory above: its filters do split the store. One that matched every
    /// row, or none, would pass whatever a page did — a few are meant to, and no more than a few.
    /// </summary>
    [Fact]
    public async Task TheFiltersSplitTheStore()
    {
        var everything = await RunAsync(null, forward: true);
        var flat = new List<string>();
        foreach (string filter in AnsweredWhole)
        {
            int matched = everything.Count(CompiledFilter.Compile(filter).Matches);
            if (matched == 0 || matched == Rows) flat.Add(filter);
        }
        Assert.True(flat.Count <= 8, $"{flat.Count} filters match every row or none: {string.Join(" | ", flat)}");
    }

    /// <summary>Takes every row it is offered, and remembers when each was logged.</summary>
    private sealed class Taking : PageRowSink
    {
        public readonly List<long> Ticks = [];

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            var ticks = page.Timestamps;
            for (int r = 0; r < page.RowCount; r++)
            {
                ulong bit = 1UL << (r & 63);
                if ((rows[r >> 6] & bit) == 0) continue;
                Ticks.Add(ticks[r]);
                rows[r >> 6] &= ~bit;
            }
        }
    }

    private async Task<List<LogEvent>> StreamAsync(string? filter, PageRowSink sink)
    {
        var events = new List<LogEvent>();
        await foreach (var ev in store.Query.ExecuteAsync(new QueryRequest { Filter = filter, Count = int.MaxValue }, sink)) events.Add(ev);
        return events;
    }

    private static long[] Sorted(IEnumerable<long> ticks)
    {
        long[] sorted = ticks.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    /// <summary>
    /// Every row a sink is handed is a match, and the stream holds the matches it was not handed:
    /// each row once, by one of the two ways. (A row's time is its own in the store.)
    /// </summary>
    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAPageVouchesForAreTheEvaluatorsToo(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);
        long[] owed    = Sorted(everything.Where(compiled.Matches).Select(static e => e.Timestamp.UtcTicks));

        var sink   = new Taking();
        var stream = await StreamAsync(filter, sink);
        Assert.Equal(owed, Sorted(sink.Ticks.Concat(stream.Select(static e => e.Timestamp.UtcTicks))));
    }

    /// <summary>
    /// A page answers for every row, so a reader that wants the matching rows counted and not
    /// built gets every one of them as columns: no row is built, matching or not.
    /// </summary>
    [Theory]
    [MemberData(nameof(FiltersAnsweredWhole))]
    public async Task NoRowIsBuiltToBeAskedAboutItsException(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        var compiled   = CompiledFilter.Compile(filter);
        int owed       = everything.Count(compiled.Matches);
        Assert.NotNull(compiled.PageVouch);

        long made = SegmentReader.RowsMaterialised;
        var sink  = new Taking();
        Assert.Empty(await StreamAsync(filter, sink));

        Assert.Equal(owed, sink.Ticks.Count);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>A reader that wants the rows gets the matching ones built, and no other.</summary>
    [Theory]
    [InlineData("@x.type = 'T'")]
    [InlineData("not has(@x.message)")]
    [InlineData("@x.inner.type = 'I' or @x.exists = false")]
    [InlineData("contains(@x.stack, 'at A.B()') and @x.message != 'm'")]
    public async Task OnlyTheMatchingRowsAreBuilt(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        int owed       = everything.Count(CompiledFilter.Compile(filter).Matches);
        Assert.InRange(owed, 1, Rows - 1);

        long made = SegmentReader.RowsMaterialised;
        Assert.Equal(owed, (await RunAsync(filter, forward: false)).Count);
        Assert.Equal(owed, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>
    /// Free text builds the rows that may hold every term, and no other. Here a term is one only
    /// an exception holds — or, the second of two, a value a column has the text of — so those
    /// rows are the matches: a row whose exception lacks the term is not built to be asked.
    /// </summary>
    [Theory]
    [InlineData("TimeoutException")]
    [InlineData("boom")]
    [InlineData("'only a message'")]
    [InlineData("Exception")]
    [InlineData("'plain text'")]
    [InlineData("'\uFFFD'")]
    [InlineData("Ошибка")]
    [InlineData("42")]
    [InlineData("boom quoted")]
    [InlineData("InvalidOperation canonical")]
    [InlineData("Timeout 'upper type'")]
    public async Task FreeTextBuildsTheRowsWhoseExceptionHoldsTheTerm(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        int owed       = everything.Count(CompiledFilter.Compile(filter).Matches);
        Assert.InRange(owed, 1, Rows - 1);

        long made = SegmentReader.RowsMaterialised;
        Assert.Equal(owed, (await RunAsync(filter, forward: true)).Count);
        Assert.Equal(owed, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>Two terms that are each in the pages and in no one row together: pages are opened, and no row is built.</summary>
    [Theory]
    [InlineData("boom 'type only'")]
    [InlineData("'only a message' canonical")]
    [InlineData("last boom")]
    public async Task FreeTextBuildsNoRowWhereNoneHoldsEveryTerm(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        Assert.Equal(0, everything.Count(CompiledFilter.Compile(filter).Matches));

        long made = SegmentReader.RowsMaterialised, opened = SegmentReader.PagesOpened;
        Assert.Empty(await RunAsync(filter, forward: true));
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.True(SegmentReader.PagesOpened > opened, "no page was opened: the index answered, and the rows were never asked");
    }

    // ── An aggregation ───────────────────────────────────────────────────────

    private AggregationExecutor Columns => new(store.Query);
    private AggregationExecutor Events  => new(new AggregationColumnsTests.EventsOnly(store.Query));

    internal static readonly string[] Queries =
    [
        // ── Counted under a filter on the exception.
        "select count(*) where @x.type = 'T'",
        "select count(*) where not has(@x.message)",
        "select count(*) where @x.exists = true group by @l",
        "select count(*) where @x.inner.type = 'I' or @x.message = 'm' group by @service",

        // ── A field of the exception as a key.
        "select count(*) group by @x.type",
        "select count(*) group by @x",
        "select count(*) group by @x.message",
        "select count(*) group by @x.stack",
        "select count(*) group by @x.inner.type",
        "select count(*) group by @x.inner.message",
        "select count(*) group by @x.exists",
        "select count(*) group by @x.type, @l",
        "select count(*) group by @x.exists, @x.inner.type, @service",
        "select count(*) group by @x.type, @x.message, @x.type",
        "select count(*) where @x.type != 'T' group by @x.type",
        "select count(*) where Row > 500 group by @x.message",
        "select count(*) group by @x.type limit 3",
        "select count(*) group by Kind, @x.type limit 1000",

        // ── A field of the exception as a value: counted, and — a text that reads as a number — summed.
        "select count(@x), count(@x.message), count(@x.stack), count(@x.inner.type), count(@x.inner.message), count(@x.exists)",
        "select count(@x.message), sum(@x.message), min(@x.message), max(@x.message), avg(@x.message) group by @l",
        "select sum(@x.inner.message), count(@x.inner.message) group by @x.type",
        "select sum(@x.exists), avg(@x.exists), min(@x.exists), max(@x.exists) group by @x.type",
        "select count(@x.type), max(Row), sum(@x.type) group by Kind limit 1000",
        "select count(@x.message), sum(@x.message) where @x.type = 'N' group by @x.message",
    ];

    /// <summary>The same store as tables of groups that take values of their events, and as events put in order.</summary>
    [Theory]
    [InlineData("select @x.type, first(@x.message), last(@x.message), min(@x.message), max(@x.stack), p90(@x.message) from events group by @x.type")]
    [InlineData("select Kind, list(@x.inner.message), count(* where @x.exists = true), max(@x.exists), min(Row) from events group by Kind limit 1000")]
    [InlineData("select first(@x), last(@x.inner.type where @x.type = 'T'), count(* where not has(@x.message)) from events group by @l")]
    [InlineData("select Row, @x.type, @x.message from events order by @x.message limit 40")]
    [InlineData("select Row, @x from events order by @x.exists desc, @x.type, Row limit 700")]
    public async Task ATableOfGroupsOrOfEventsIsTheOneEventsGive(string text)
    {
        var statement = AggregationParser.ParseStatement(text);
        var fromEvents = await new StatementExecutor(new AggregationColumnsTests.EventsOnly(store.Query)).ExecuteAsync(statement, null, null);
        long offColumns = SegmentReader.RowsTakenOffColumns;
        AggregationColumnsTests.AssertSame(fromEvents, await new StatementExecutor(store.Query).ExecuteAsync(statement, null, null));
        Assert.True(SegmentReader.RowsTakenOffColumns > offColumns, "no row was taken off columns");
        Assert.NotEmpty(fromEvents.Rows);
    }

    public static TheoryData<string> AllQueries()
    {
        var data = new TheoryData<string>();
        foreach (string query in Queries) data.Add(query);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllQueries))]
    public async Task TheTableIsTheOneEventsGive(string text)
    {
        var query = AggregationParser.Parse(text);

        var fromEvents  = await Events.ExecuteAsync(query, null, null);
        var fromColumns = await Columns.ExecuteAsync(query, null, null);
        AggregationColumnsTests.AssertSame(fromEvents, fromColumns);
        Assert.False(fromEvents.Partial);
        Assert.NotEmpty(fromEvents.Rows);

        // A window: the read's own bound, which no filter and no page knows of.
        var from = new DateTimeOffset(BaseTicks + 300 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(BaseTicks + 1900 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        AggregationColumnsTests.AssertSame(await Events.ExecuteAsync(query, from, to), await Columns.ExecuteAsync(query, from, to));
    }

    /// <summary>The premise of the theory above: the tables have more in them than one group of nothing.</summary>
    [Fact]
    public async Task TheTablesHoldGroupsAndNumbers()
    {
        var byType = await Columns.ExecuteAsync(AggregationParser.Parse("select count(*) group by @x.type limit 1000"), null, null);
        Assert.True(byType.Rows.Count >= 12, $"{byType.Rows.Count} types");
        Assert.Contains(byType.Rows, static r => r.Key[0] is null);                 // the rows with no exception
        Assert.Contains(byType.Rows, static r => r.Key[0] == "Exception");          // a type that is not there
        Assert.Contains(byType.Rows, static r => r.Key[0] == "Платежи.Ошибка");
        Assert.Equal((double)Rows, byType.Rows.Sum(static r => r.Values[0]!.Value));

        var sums = await Columns.ExecuteAsync(AggregationParser.Parse("select sum(@x.message), count(@x.message), sum(@x.exists)"), null, null);
        double perSlot = Rows / Levels.Length / Slots.Length * 3;       // each slot, in each level but Debug
        Assert.Equal((42 + 2.5 + 5) * perSlot, sums.Rows[0].Values[0]!.Value);
        Assert.True(sums.Rows[0].Values[1] >= 15 * perSlot, $"{sums.Rows[0].Values[1]} messages");
        Assert.InRange(sums.Rows[0].Values[2]!.Value, Rows / 2, Rows * 3 / 4);
    }

    /// <summary>Nothing is built for a table of the exception's fields: every row is counted off the page.</summary>
    [Theory]
    [InlineData("select count(*) group by @x.type")]
    [InlineData("select count(*), count(@x.message) group by @x.exists, @x.inner.type")]
    [InlineData("select count(@x.stack), sum(@x.message), max(@x.inner.message) group by @x.message, @l")]
    [InlineData("select count(*) where @x.type = 'T'")]
    [InlineData("select count(*) where has(@x.message) and not (@x.inner.type = 'I') group by @x.type")]
    public async Task NoRowIsBuiltForATableOfTheExceptionsFields(string text)
    {
        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        var result = await Columns.ExecuteAsync(AggregationParser.Parse(text), null, null);

        Assert.InRange(result.Scanned, 1, Rows);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(result.Scanned, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>
    /// <see cref="AggregationQuery.Admits"/> is asked of the same values, as the same objects,
    /// whichever way the row came: a field of the exception as a string, whether there is one as
    /// a bool — and never of a field that is not there, or for a count.
    /// </summary>
    [Fact]
    public async Task TheSameValuesAreAskedAbout()
    {
        var parsed = AggregationParser.Parse("select sum(@x.message), max(@x.type), avg(@x.exists), count(@x.inner.type), min(@x.inner.message) group by @l");

        async Task<(AggregationResult Result, Dictionary<string, int> Asked)> AskAsync(AggregationExecutor executor)
        {
            var asked = new Dictionary<string, int>(StringComparer.Ordinal);
            var query = new AggregationQuery
            {
                Aggregates = parsed.Aggregates,
                Keys       = parsed.Keys,
                FilterText = parsed.FilterText,
                Limit      = parsed.Limit,
                Admits     = (aggregate, value) =>
                {
                    string what = $"{aggregate.Alias}: {value.GetType().Name} {Convert.ToString(value, CultureInfo.InvariantCulture)}";
                    asked[what] = asked.GetValueOrDefault(what) + 1;
                    // A text is let through unless it is "7", so that the answer is seen to matter.
                    return value is not "7";
                },
            };
            return (await executor.ExecuteAsync(query, null, null), asked);
        }

        var (fromEvents, askedOfEvents)   = await AskAsync(Events);
        var (fromColumns, askedOfColumns) = await AskAsync(Columns);

        AggregationColumnsTests.AssertSame(fromEvents, fromColumns);
        Assert.Equal(askedOfEvents.OrderBy(static p => p.Key, StringComparer.Ordinal), askedOfColumns.OrderBy(static p => p.Key, StringComparer.Ordinal));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": String 42"));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": String 7"));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": Boolean True"));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": Boolean False"));
        Assert.DoesNotContain(askedOfEvents.Keys, static k => k.StartsWith("count(", StringComparison.Ordinal));
    }
}

/// <summary>
/// The same over stores written for one question each: a payload that does not read, and texts
/// longer than any a reader has met.
/// </summary>
public sealed class ExceptionOnColumnsOddStoresTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-xcolumns-odd-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) await engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private static readonly long BaseTicks = new DateTimeOffset(2026, 9, 15, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>
    /// A store of Error rows, row <c>i</c> with the exception <paramref name="exceptionOf"/> gives it, flushed;
    /// each row with <paramref name="pad"/> characters of weight, where a test wants few rows to a page.
    /// </summary>
    private async Task<QueryExecutor> StoreAsync(string name, int rows, Func<int, byte[]?> exceptionOf, int pad = 0)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir };
        var engine  = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        engine.IndexSinkFactory = static () => new PageIndexBuilder();

        int template = engine.TemplatePool.Intern("settle {Row}");
        int service  = engine.TemplatePool.Intern("Svc.A");
        var buf      = new ArrayBufferWriter<byte>(64);
        string weight = new('p', pad);
        for (int i = 0; i < rows; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(pad > 0 ? 2 : 1);
            w.Write("Row"); w.Write(i);
            if (pad > 0) { w.Write("pad"); w.Write(weight); }
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = BaseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = template,
                ServiceNamePoolIndex     = service,
            }, buf.WrittenSpan, exception: exceptionOf(i)));
        }
        await engine.FlushHotTierAsync();
        return new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance);
    }

    private static Task<List<LogEvent>> RunAsync(QueryExecutor query, string? filter) =>
        QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);

    /// <summary>Every fortieth row has a message that is no string: its type reads, its message does not.</summary>
    private static byte[]? AMessageThatIsNoString(int i) => (i % 40) switch
    {
        7       => MapBytes(("type", "T"), ("msg", true)),
        < 20    => MapBytes(("type", i % 2 == 0 ? "T" : "U"), ("msg", "m" + i % 3)),
        _       => null,
    };

    /// <summary>
    /// A field that reads is answered off the page, whatever else of the payload does not; the row
    /// is neither built nor left out.
    /// </summary>
    [Fact]
    public async Task AFieldThatReadsIsAnsweredBesideOneThatDoesNot()
    {
        const int rows = 400;
        var query = await StoreAsync("no-string-message", rows, AMessageThatIsNoString);
        var everything = await RunAsync(query, null);
        int faulty = everything.Count(static e => e.RawException.Span.SequenceEqual(MapBytes(("type", "T"), ("msg", true))));
        Assert.Equal(rows / 40, faulty);

        foreach (string filter in new[] { "@x.type = 'T'", "@x.type != 'T'", "has(@x)", "@x.exists = false", "not (@x.type = 'U')" })
        {
            var compiled = CompiledFilter.Compile(filter);
            ulong[] owed = everything.Where(compiled.Matches).Select(static e => e.Id.RawValue).ToArray();

            long made = SegmentReader.RowsMaterialised;
            var rowsOut = await RunAsync(query, filter);
            Assert.Equal(owed, rowsOut.Select(static e => e.Id.RawValue).ToArray());
            Assert.Equal(owed.Length, SegmentReader.RowsMaterialised - made);
        }

        var columns = new AggregationExecutor(query);
        var events  = new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query));
        foreach (string text in new[] { "select count(*) group by @x.type", "select count(@x), count(@x.exists) where @x.type = 'T' group by @x.exists" })
        {
            var parsed = AggregationParser.Parse(text);
            long made = SegmentReader.RowsMaterialised;
            var fromColumns = await columns.ExecuteAsync(parsed, null, null);
            Assert.Equal(0, SegmentReader.RowsMaterialised - made);
            AggregationColumnsTests.AssertSame(await events.ExecuteAsync(parsed, null, null), fromColumns);
        }
    }

    /// <summary>
    /// A field that does not read is the event's to answer for — which is a fault, raised as it
    /// was when every row was built to be asked: the page neither answers for the row nor hides it.
    /// </summary>
    [Fact]
    public async Task AFieldThatDoesNotReadIsLeftToTheEvent()
    {
        const int rows = 400;
        var query = await StoreAsync("no-string-message-asked", rows, AMessageThatIsNoString);
        var everything = await RunAsync(query, null);

        // What the evaluator does with such a row, asked about its message.
        var matcher = CompiledFilter.Compile("@x.message = 'm1'");
        var fault   = Record.Exception(() => everything.Count(matcher.Matches));
        Assert.NotNull(fault);

        var fromRows = await Record.ExceptionAsync(() => RunAsync(query, "@x.message = 'm1'"));
        Assert.NotNull(fromRows);
        Assert.Equal(fault.GetType(), fromRows.GetType());

        // As a key, and under a filter that a page would vouch for: the row is neither counted as a
        // match nor ruled out, whichever way the filter is turned.
        foreach (string text in new[]
                 {
                     "select count(*) group by @x.message",
                     "select count(*) where @x.message = 'm1'",
                     "select count(*) where not (@x.message = 'm1')",
                     "select count(*) where @x.message != 'm1' group by @x.type",
                 })
        {
            var parsed      = AggregationParser.Parse(text);
            var fromEvents  = await Record.ExceptionAsync(() => new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query)).ExecuteAsync(parsed, null, null));
            var fromColumns = await Record.ExceptionAsync(() => new AggregationExecutor(query).ExecuteAsync(parsed, null, null));
            Assert.True(fromEvents is not null, $"{text}: no fault from events");
            Assert.True(fromColumns is not null, $"{text}: no fault from columns");
            Assert.Equal(fromEvents.GetType(), fromColumns.GetType());
        }

        // Where the filter keeps such rows out, the rest are counted off the page and none is built.
        var apart = AggregationParser.Parse("select count(*) where @x.type = 'U' group by @x.message");
        long made = SegmentReader.RowsMaterialised;
        var table = await new AggregationExecutor(query).ExecuteAsync(apart, null, null);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(3, table.Rows.Count);
        AggregationColumnsTests.AssertSame(await new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query)).ExecuteAsync(apart, null, null), table);
    }

    /// <summary>
    /// Free text over an exception that does not read. The evaluator searches the type, then the
    /// message, and throws at the one that is no string — so a term the type holds is found with
    /// no fault, and any other term is the fault. A page does the same by not answering for such
    /// a row: it is neither turned down nor let through unasked.
    /// </summary>
    [Fact]
    public async Task FreeTextOverAnExceptionThatDoesNotReadIsTheEvents()
    {
        const int rows = 400;
        static byte[]? Of(int i) => (i % 40) switch
        {
            7    => MapBytes(("type", "Quux"), ("msg", true)),
            < 20 => MapBytes(("type", i % 2 == 0 ? "Quux" : "Zed"), ("msg", "m" + i % 3)),
            _    => null,
        };
        var query = await StoreAsync("free-text-no-string-message", rows, Of);
        var everything = await RunAsync(query, null);

        // Found before the message is looked at: the rows are the evaluator's, the faulty ones among them, and no other is built.
        foreach (string filter in new[] { "quux", "settle quux" })
        {
            var compiled = CompiledFilter.Compile(filter);
            ulong[] owed = everything.Where(compiled.Matches).Select(static e => e.Id.RawValue).ToArray();
            Assert.Equal(rows / 40 * 11, owed.Length);

            long made = SegmentReader.RowsMaterialised;
            Assert.Equal(owed, (await RunAsync(query, filter)).Select(static e => e.Id.RawValue).ToArray());
            Assert.Equal(owed.Length, SegmentReader.RowsMaterialised - made);
        }

        // Not found in the type: the message is looked at, and the fault is the one it was.
        foreach (string filter in new[] { "zed", "m1", "quux m1", "not zed" })
        {
            var matcher = CompiledFilter.Compile(filter);
            var fault   = Record.Exception(() => everything.Count(matcher.Matches));
            Assert.True(fault is not null, $"{filter}: the evaluator does not fault");

            var fromRows = await Record.ExceptionAsync(() => RunAsync(query, filter));
            Assert.True(fromRows is not null, $"{filter}: no fault from the rows");
            Assert.Equal(fault.GetType(), fromRows.GetType());

            var parsed      = AggregationParser.Parse($"select count(*) where {filter}");
            var fromEvents  = await Record.ExceptionAsync(() => new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query)).ExecuteAsync(parsed, null, null));
            var fromColumns = await Record.ExceptionAsync(() => new AggregationExecutor(query).ExecuteAsync(parsed, null, null));
            Assert.True(fromEvents is not null, $"{filter}: no fault from events");
            Assert.True(fromColumns is not null, $"{filter}: no fault from columns");
            Assert.Equal(fromEvents.GetType(), fromColumns.GetType());
        }
    }

    /// <summary>
    /// A field is read for the row of the page that is open. Here a page is one row, so every page
    /// is asked about its row of the same number, and each is another row.
    /// </summary>
    [Fact]
    public async Task ARowOfTheSameNumberOnTheNextPageIsReadAfresh()
    {
        const int rows = 6;
        var query = await StoreAsync("a-row-a-page", rows, static i => MapBytes(("type", "T" + i), ("msg", "m" + i % 2)), pad: 70_000);

        long opened = SegmentReader.PagesOpened;
        Assert.Equal(rows, (await RunAsync(query, "Row >= 0")).Count);
        Assert.Equal(rows, SegmentReader.PagesOpened - opened);

        var parsed = AggregationParser.Parse("select count(*), count(@x.message) group by @x.type, @x.message");
        long made  = SegmentReader.RowsMaterialised;
        var table  = await new AggregationExecutor(query).ExecuteAsync(parsed, null, null);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(rows, table.Rows.Count);
        AggregationColumnsTests.AssertSame(await new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query)).ExecuteAsync(parsed, null, null), table);
    }

    /// <summary>
    /// A text of any length, each its own, as a key and as a value: a longer one than any met
    /// before it, a shorter one after it, an empty one, one that is not UTF-8.
    /// </summary>
    [Fact]
    public async Task TextsOfEveryLengthAreKeysAndValues()
    {
        const int rows = 900;
        // (No exception twice as often as an empty message: two groups of one size whose keys are
        // nothing and the empty text come out in the order they were met, which is the read's.)
        static byte[]? Exception(int i) => (i % 10) switch
        {
            0 or 1 => null,
            2 => MapBytes(("type", "T"), ("msg", "")),
            3 => MapBytes(("type", "T"), ("msg", InvalidUtf8String()), ("stk", new string('s', 5 + i % 7))),
            4 => MapBytes(("type", "T"), ("msg", new string((char)('a' + i % 26), 300 + i * 7 % 2900)), ("stk", "at " + i)),
            5 => MapBytes(("type", "Long" + new string('L', i % 400)), ("msg", (i * 3).ToString(CultureInfo.InvariantCulture))),
            6 => MapBytes(("type", "T"), ("msg", "ключ-" + new string('ж', i % 300) + "😀")),
            _ => MapBytes(("type", "T" + i % 5), ("msg", "m" + i % 11), ("stk", new string('x', i % 2 == 0 ? 4000 : 3))),
        };

        var query   = await StoreAsync("texts", rows, Exception);
        var columns = new AggregationExecutor(query);
        var events  = new AggregationExecutor(new AggregationColumnsTests.EventsOnly(query));

        foreach (string text in new[]
                 {
                     "select count(*) group by @x.message limit 5000",
                     "select count(*) group by @x.type limit 5000",
                     "select count(*), count(@x.stack) group by @x.stack limit 5000",
                     "select sum(@x.message), min(@x.message), max(@x.message), count(@x.message) group by @x.type limit 5000",
                     "select count(*) group by @x.type, @x.message, @x.stack limit 5000",
                 })
        {
            var parsed = AggregationParser.Parse(text);
            long made = SegmentReader.RowsMaterialised;
            var fromColumns = await columns.ExecuteAsync(parsed, null, null);
            Assert.Equal(0, SegmentReader.RowsMaterialised - made);

            var fromEvents = await events.ExecuteAsync(parsed, null, null);
            AggregationColumnsTests.AssertSame(fromEvents, fromColumns);
            Assert.True(fromEvents.Rows.Count > 20, $"{text}: {fromEvents.Rows.Count} groups");
        }

        var everything = await RunAsync(query, null);
        foreach (string filter in new[] { "contains(@x.message, 'жж😀')", "@x.message like 'a%a'", "endsWith(@x.stack, 'xxxx')", "@x.message > 1500", "contains(@x.message, 'bad')" })
        {
            var compiled = CompiledFilter.Compile(filter);
            ulong[] owed = everything.Where(compiled.Matches).Select(static e => e.Id.RawValue).ToArray();
            Assert.InRange(owed.Length, 1, rows - 1);

            long made = SegmentReader.RowsMaterialised;
            Assert.Equal(owed, (await RunAsync(query, filter)).Select(static e => e.Id.RawValue).ToArray());
            Assert.Equal(owed.Length, SegmentReader.RowsMaterialised - made);
        }
    }
}
