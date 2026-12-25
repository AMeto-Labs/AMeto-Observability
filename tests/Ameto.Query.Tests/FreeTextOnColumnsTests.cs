using System.Buffers;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// FREE TEXT PUT TO A PAGE'S COLUMNS (<c>PageFilter</c>'s free-text leaf).
///
/// <para>Free text holds where every term is in the event's message template, in its exception's
/// type or message, or in a text among its properties — in a list or a nested map of them too.
/// A page's columns say where a term is NOT: the template is a column, and every text of the
/// properties is in a column of bytes — a column of text, or between the other bytes of a value
/// kept as it arrived: a list, a map nested deeper than a page pulls apart. The exception is kept
/// as the bytes a row is built with, and its type and its message are searched in them as the
/// evaluator searches them. What no column shows — a row kept whole — is on rows the page names.
/// A row ruled out is not built; every other row is put to the evaluator as before.</para>
///
/// <para>The rows here are the cases that could lose a row or bring a wrong one: a term in each of
/// the places free text reads; in a place it does not read (a number, a service name, a map
/// nested past its depth, bytes that are not text, a stack trace); a term that only the END of one value and the
/// START of the next spell together; and bytes that are not UTF-8 at such a seam, which decode to
/// one character taken together and to two replacement characters apart. The segments carry NO
/// index, so every row of the page is the page filter's to judge; a second class puts the same
/// rows under the page index.</para>
/// </summary>
public class FreeTextOnColumnsTests(FreeTextOnColumnsTests.Store store) : IClassFixture<FreeTextOnColumnsTests.Store>
{
    private readonly QueryExecutor _query = store.Query;

    internal delegate void Props(ref MessagePackWriter w);

    internal sealed record Row(
        string Name, int Entries, Props? Write, byte[]? Exception = null, string Template = "request {Row} took",
        string Service = "Ledger.API", bool Whole = false);

    private static byte[] Ex(string type, string message) =>
        new ExceptionInfo { Type = type, Message = message, StackTrace = "   at Ledger.Post()" }.ToBytes();

    private static void Nest(ref MessagePackWriter w, int maps, string leafKey, string leaf)
    {
        for (int i = 0; i < maps; i++) { w.WriteMapHeader(1); w.Write("m" + i); }
        w.WriteMapHeader(1); w.Write(leafKey); w.Write(leaf);
    }

    /// <summary>
    /// Rows that hold none of the terms, a text of their own each. They make the page longer than
    /// one word of row bits, and a whole number of times <see cref="PageFilter.FreeTextWantedShare"/>
    /// rows long, so that "one row in sixteen" is a number of rows.
    /// </summary>
    private const int Fillers = 80;

    private static readonly Row[] Rows = [.. Named(), .. Enumerable.Range(0, Fillers).Select(Filler),
        // The last row of the page, in the word of row bits that is not whole.
        new("lastex", 0, null, Ex("System.Exception", "needle at the end"))];

    private static Row Filler(int i) => new("filler", 1, (ref MessagePackWriter w) => { w.Write("Note"); w.Write("filler-" + (char)('a' + i % 26) + i); });

    private static Row[] Named() =>
    [
        new("plain",     0, null),
        new("note",      1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("a needle in hay"); }),
        new("upper",     1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("A NEEDLE IN HAY"); }),
        new("nested",    1, static (ref MessagePackWriter w) => { w.Write("Order"); w.WriteMapHeader(1); w.Write("Customer"); w.WriteMapHeader(1); w.Write("Name"); w.Write("Needle & Sons"); }),
        new("list",      1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(2); w.Write("needle"); w.Write("x"); }),
        new("listmiss",  1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(1); w.Write("hay"); }),
        new("exmsg",     0, null, Ex("System.InvalidOperationException", "the needle broke")),
        new("extype",    0, null, Ex("Needle.BrokenException", "snap")),
        new("exmiss",    0, null, Ex("System.TimeoutException", "gateway timeout")),
        // The end of one value and the start of the next spell the term; neither holds it.
        new("left",      1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("xxnee"); }),
        new("right",     1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("dleyy"); }),
        // The same seam in bytes: a lead byte that ends one value, its continuation that starts the next.
        new("cut",       1, static (ref MessagePackWriter w) => { w.Write("Note"); w.WriteStringHeader(4); w.WriteRaw([(byte)'c', (byte)'a', (byte)'f', 0xC3]); }),
        new("tail",      1, static (ref MessagePackWriter w) => { w.Write("Note"); w.WriteStringHeader(5); w.WriteRaw([0xA9, (byte)'t', (byte)'a', (byte)'i', (byte)'l']); }),
        new("number",    1, static (ref MessagePackWriter w) => { w.Write("Count"); w.Write(12345); }),
        new("flat",      1, static (ref MessagePackWriter w) => { w.Write("http.method"); w.Write("GET"); }),
        // Free text reads five maps down and no further.
        new("deep",      1, static (ref MessagePackWriter w) => { w.Write("Deep"); Nest(ref w, 5, "g", "deepneedle"); }),
        new("atdepth",   1, static (ref MessagePackWriter w) => { w.Write("Deep"); Nest(ref w, 4, "g", "edgeneedle"); }),
        new("template",  0, null, Template: "needle seen by {Row}"),
        new("two",       2, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("needle"); w.Write("Other"); w.Write("thread"); }),
        new("twice",     2, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("first needle"); w.Write("Note"); w.Write("second"); }),
        new("empty",     1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write(""); }),
        new("service",   0, null, Service: "Needle.Svc"),
        new("bytes",     1, static (ref MessagePackWriter w) => { w.Write("Blob"); w.Write("needle"u8.ToArray()); }),
        new("unicode",   1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("ÜNÏCÖDÉ café"); }),
        new("both",      1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("needle and thread and hay"); }),
        new("exboth",    1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("thread"); }, Ex("System.Exception", "needle")),
        new("nil",       1, static (ref MessagePackWriter w) => { w.Write("Note"); w.WriteNil(); }),
        new("flag",      1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write(true); }),
        // A name twice, the term in the second value this time: an event keeps one of the two.
        new("ecivt",     2, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("zweite"); w.Write("Note"); w.Write("erste nadel"); }),
        // A map written the long way a page does not pull apart: the row is kept as its bytes.
        new("whole",     1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("whole needle"); }, Whole: true),
        // In a list, a text that ends in half a character: an event reads U+FFFD there, and the bytes
        // of the list read on into the next element's first byte, which completes the character.
        new("listcut",   1, static (ref MessagePackWriter w) =>
        {
            w.Write("Tags"); w.WriteArrayHeader(2);
            w.WriteStringHeader(4); w.WriteRaw([(byte)'c', (byte)'a', (byte)'f', 0xC3]);
            w.Write("x");
        }),
    ];

    /// <summary>The fixture: the rows above in one segment, read by an executor that has nothing else.</summary>
    public class Store : IAsyncLifetime
    {
        /// <summary>No index: nothing leaves a page out, and the page filter judges every row.</summary>
        private protected virtual SegmentIndexSinkFactory Sink => static () => new NoIndex();

        /// <summary>Row 0's time; a row a second after the one before it.</summary>
        internal static readonly long BaseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-freetext-" + Guid.NewGuid().ToString("N"));
        private StorageEngine _engine = null!;

        internal StorageEngine Engine => _engine;
        internal QueryExecutor Query { get; private set; } = null!;

        /// <summary>What the evaluator matched of the rows while they were hot, by filter: the answer the segment owes.</summary>
        internal Dictionary<string, string[]> Hot { get; } = new(StringComparer.Ordinal);

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_dir);
            var options = new ServerOptions { DataDirectory = _dir, HotTier = new HotTierOptions { MaxAge = TimeSpan.FromHours(6) } };
            _engine = new StorageEngine(
                Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance);
            _engine.IndexSinkFactory = Sink;
            Query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);

            for (int i = 0; i < Rows.Length; i++) Write(_engine, i, Rows[i]);

            var hot = await QuerySegmentFixtures.RunAsync(Query, null, int.MaxValue, forward: true);
            Assert.Equal(Rows.Length, hot.Count);
            foreach (string filter in AllFilters)
            {
                var compiled = CompiledFilter.Compile(filter);
                Hot[filter] = [.. hot.Where(compiled.Matches).Select(NameOf)];
            }

            await _engine.FlushHotTierAsync();
            Assert.Single(_engine.ListSegments());
        }

        public async Task DisposeAsync()
        {
            await _engine.DisposeAsync();
            TestDataDirectory.Delete(_dir);
        }

        internal static void Write(StorageEngine engine, int i, Row row)
        {
            var buf = new ArrayBufferWriter<byte>(128);
            var w   = new MessagePackWriter(buf);
            if (row.Whole) w.WriteRaw(new byte[] { 0xDE, 0x00, (byte)(1 + row.Entries) });   // map16 for a map that fits the short form
            else           w.WriteMapHeader(1 + row.Entries);
            w.Write("Row"); w.Write(i);
            row.Write?.Invoke(ref w);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = BaseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Warning,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern(row.Template),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern(row.Service),
            }, buf.WrittenSpan, row.Template, row.Exception ?? default));
        }

        /// <summary>A sink that indexes nothing: its groups have no section, and are read whole.</summary>
        internal sealed class NoIndex : ISegmentIndexSink
        {
            public void Add(uint fileOrdinal, in SegmentEventRef ev) { }

            public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset) =>
                invertedOffset = trigramOffset = bloomOffset = 0;

            public void Dispose() { }
        }
    }

    private static string NameOf(LogEvent ev) => Rows[Convert.ToInt32(ev.Properties!["Row"])].Name;

    private async Task<string[]> NamesAsync(string filter, bool forward) =>
        [.. (await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, forward: forward)).Select(NameOf)];

    internal static readonly string[] AllFilters =
    [
        // A term in each place free text reads, in either case, and in none.
        "needle", "NEEDLE", "Needle", "'needle in'", "eedl", "hay", "thread", "snap", "'gateway timeout'", "TimeoutException",
        "edgeneedle", "deepneedle", "'Needle & Sons'", "GET", "get", "took", "'seen by'", "request", "zzzznothing", "'second'", "'first needle'",
        "zweite", "'erste nadel'", "nadel", "'whole needle'", "filler", "'filler-a0'", "'filler-b79'", "'at the end'",
        // In an exception's type and in its message, alone and beside a term a value holds.
        "'the needle broke'", "BrokenException", "'System.Exception'", "System", "Exception", "InvalidOperation needle", "snap Needle",
        "'gateway timeout' TimeoutException", "gateway snap", "not snap", "not TimeoutException", "not Exception", "snap or thread",
        "'at the end' and has(@x)", "Exception and not needle",
        // Where it does not read: a number, a service's name, bytes.
        "12345", "'Needle.Svc'", "Ledger", "'Ledger.Post'",
        // What only two neighbours spell, in characters and in bytes; and the character bytes that are not text decode to.
        "xxneedleyy", "needley", "xneedle", "'é'", "'café'", "caf", "tail", "'cafétail'", "'�'", "'caf�'", "'�tail'", "'��'",
        "'ünï'", "'ÜNÏCÖDÉ CAFÉ'",
        // More terms than one: all of them, wherever each is.
        "needle thread", "thread needle", "needle hay", "needle zzzznothing", "zzzznothing needle", "thread hay needle", "needle snap", "'�' caf", "'�' needle",
        // Beside other parts of a filter, and under a not.
        "not needle", "not zzzznothing", "not xxneedleyy", "not 'é'", "not (needle thread)", "needle or GET", "needle and not hay", "not needle and not hay", "not (needle or hay)",
        "needle and Row < 10", "Row >= 10 and needle", "Row = 4 or needle", "needle or has(@x)", "needle and has(@x)", "not needle and has(Note)",
        "needle and Note = 'needle'", "contains(Note, 'nee') and not needle", "@mt = 'needle seen by {Row}' or thread",
    ];

    public static TheoryData<string> Filters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in AllFilters) data.Add(filter);
        return data;
    }

    /// <summary>The segment gives the rows the evaluator matched while they were hot, oldest first and newest first.</summary>
    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatched_InBothDirections(string filter)
    {
        string[] owed = store.Hot[filter];
        Assert.Equal(owed, await NamesAsync(filter, forward: true));

        string[] back = [.. owed];
        Array.Reverse(back);
        Assert.Equal(back, await NamesAsync(filter, forward: false));
    }

    /// <summary>
    /// The premise, said by the evaluator of the hot rows: where a term is found and where it is
    /// not. Without it every case above could pass by matching nothing anywhere.
    /// </summary>
    [Fact]
    public void TheEvaluatorFindsATermWhereFreeTextReads_AndNowhereElse()
    {
        // "twice" names Note twice, and an event keeps one of the two values: which, is not this test's to say.
        Assert.Equal(["note", "upper", "nested", "list", "exmsg", "extype", "atdepth", "template", "two", "both", "exboth", "whole", "lastex"],
                     store.Hot["needle"].Where(static n => n != "twice"));
        // Of the two rows that name Note twice, the same value is kept in both: the first or the second.
        Assert.Single(store.Hot["'first needle'"].Concat(store.Hot["'second'"]));
        Assert.Single(store.Hot["zweite"].Concat(store.Hot["'erste nadel'"]));
        Assert.NotEqual(store.Hot["'second'"].Length, store.Hot["zweite"].Length);
        Assert.Equal(Fillers, store.Hot["filler"].Length);

        Assert.Empty(store.Hot["xxneedleyy"]);
        Assert.Empty(store.Hot["deepneedle"]);
        Assert.Empty(store.Hot["12345"]);
        Assert.Empty(store.Hot["'Needle.Svc'"]);
        Assert.Empty(store.Hot["'Ledger.Post'"]);
        Assert.Empty(store.Hot["'cafétail'"]);
        Assert.Empty(store.Hot["'\uFFFD\uFFFD'"]);
        Assert.Equal(["unicode"], store.Hot["'é'"]);
        Assert.Equal(["cut", "tail", "listcut"], store.Hot["'\uFFFD'"]);
        Assert.Equal(["cut", "listcut"], store.Hot["'caf\uFFFD'"]);
        Assert.Equal(["tail"], store.Hot["'\uFFFDtail'"]);
        Assert.Equal(["atdepth"], store.Hot["edgeneedle"]);
        Assert.Equal(["flat"], store.Hot["GET"]);
        Assert.Equal(["two", "both", "exboth"], store.Hot["needle thread"]);
        Assert.Equal(["extype"], store.Hot["needle snap"]);
        Assert.Equal(["exmiss"], store.Hot["TimeoutException"]);
        Assert.Equal(["exboth", "lastex"], store.Hot["'System.Exception'"]);
        Assert.Equal(["exmsg", "extype", "exmiss", "exboth", "lastex"], store.Hot["Exception"]);
        Assert.Equal(["exmsg"], store.Hot["InvalidOperation needle"]);
        Assert.Empty(store.Hot["gateway snap"]);
    }

    /// <summary>The rows no column has the texts of, which the evaluator is left: the one kept whole.</summary>
    private static bool LeftToTheEvaluator(Row row) => row.Whole;

    /// <summary>
    /// A row the columns rule out is not built. Built are the rows the columns do not answer for
    /// — whatever the term — and beside them the <paramref name="besides"/> rows that have every
    /// term in their template or among the bytes a column holds of them:
    /// <list type="bullet">
    /// <item>a term no value has: none;</item>
    /// <item><c>needle</c>: note, upper, nested, template, two, twice, both, which have it in a
    /// column of text; and list, bytes, deep, atdepth, which have it in a value kept as its
    /// bytes — a list's element, bytes that are no text, a map nested out of free text's reach
    /// and one within it: the evaluator tells those apart, the columns do not; and exmsg, extype,
    /// exboth, lastex, which have it in their exception's message or type. The row whose list
    /// holds another word is not built, nor the row whose exception does;</item>
    /// <item>a term an exception's type has, or its message: the rows whose exception has it,
    /// and no other row with an exception; a term only a stack trace has: none;</item>
    /// <item>a term two neighbours of a column spell together, in characters (<c>xxneedleyy</c>)
    /// or in bytes (<c>cafétail</c>): none — and for <c>é</c>, which those bytes spell too, only
    /// the row that has it;</item>
    /// <item>U+FFFD, which bytes that are not UTF-8 decode to: the two rows whose text has such
    /// bytes, and the six that have a value kept as its bytes, of which nothing can be said —
    /// one of them a list with such a text in it, which the bytes of the list do not show;</item>
    /// <item>two terms: the rows that have both — the two in a value, the two in an exception,
    /// or one in each — not the rows that have one;</item>
    /// <item><c>request</c>, which the template of every row but one has: all the rows the
    /// columns answer for but that one.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("zzzznothing", 0)]
    [InlineData("needle", 15)]
    [InlineData("hay", 4)]
    [InlineData("snap", 1)]
    [InlineData("TimeoutException", 1)]
    [InlineData("'System.Exception'", 2)]
    [InlineData("System", 4)]
    [InlineData("Exception", 5)]
    [InlineData("'at the end'", 1)]
    [InlineData("'Ledger.Post'", 0)]
    [InlineData("needle snap", 1)]
    [InlineData("InvalidOperation needle", 1)]
    [InlineData("gateway snap", 0)]
    [InlineData("xxneedleyy", 0)]
    [InlineData("'cafétail'", 0)]
    [InlineData("'é'", 1)]
    [InlineData("'\uFFFD'", 8)]
    [InlineData("'\uFFFD\uFFFD'", 6)]
    [InlineData("'caf\uFFFD'", 7)]
    [InlineData("needle thread", 3)]
    [InlineData("thread needle", 3)]
    [InlineData("needle hay", 3)]
    [InlineData("12345", 0)]
    [InlineData("'Needle.Svc'", 0)]
    [InlineData("request", 110)]
    [InlineData("'erste nadel'", 1)]
    [InlineData("zweite", 1)]
    [InlineData("'second'", 1)]
    [InlineData("filler", Fillers)]
    [InlineData("'filler-b79'", 1)]
    public async Task ARowTheColumnsRuleOutIsNotBuilt(string filter, int besides)
    {
        // Under an index the pages and rows a read wants are the index's to say; the count is of a read of every row.
        if (store is PageIndexed) return;

        Assert.NotNull(CompiledFilter.Compile(filter).PageFilter);

        long made = SegmentReader.RowsMaterialised, ruledOut = SegmentReader.RowsRuledOut;
        string[] rows = await NamesAsync(filter, forward: true);
        long built = SegmentReader.RowsMaterialised - made;

        Assert.Equal(store.Hot[filter], rows);
        Assert.Equal(Rows.Count(LeftToTheEvaluator) + besides, built);
        Assert.Equal(Rows.Length - built, SegmentReader.RowsRuledOut - ruledOut);
    }

    /// <summary>
    /// Free text says where it does not hold and vouches for no row; under a not that is the
    /// other way about, and a row that cannot hold the term is vouched for.
    /// </summary>
    [Fact]
    public void FreeTextRulesOut_AndVouchesOnlyUnderANot()
    {
        Assert.NotNull(CompiledFilter.Compile("needle").PageFilter);
        Assert.Null(CompiledFilter.Compile("needle").PageVouch);
        Assert.NotNull(CompiledFilter.Compile("needle or hay").PageFilter);
        Assert.NotNull(CompiledFilter.Compile("needle and Row = 4").PageFilter);

        Assert.Null(CompiledFilter.Compile("not needle").PageFilter);
        Assert.NotNull(CompiledFilter.Compile("not needle").PageVouch);
    }

    /// <summary>
    /// A count agrees with the evaluator; and under a not it takes off the columns, unbuilt, the
    /// <paramref name="offColumns"/> rows the columns answer for and no text of which has the term.
    /// </summary>
    [Theory]
    [InlineData("not needle", 96)]
    [InlineData("not (needle or hay)", 95)]
    [InlineData("not zzzznothing", 111)]
    [InlineData("not xxneedleyy", 111)]
    [InlineData("not 'é'", 110)]
    [InlineData("not snap", 110)]
    [InlineData("not TimeoutException", 110)]
    [InlineData("not Exception", 106)]
    [InlineData("needle", 0)]
    [InlineData("needle thread", 0)]
    public async Task ACountAgreesWithTheEvaluator(string filter, int offColumns)
    {
        long before = SegmentReader.RowsTakenOffColumns;
        var result = await new AggregationExecutor(_query).ExecuteAsync(AggregationParser.Parse($"select count(*) where {filter}"), null, null);

        Assert.Equal((double)store.Hot[filter].Length, Assert.Single(result.Rows).Values[0]!.Value);

        if (store is not PageIndexed)
            Assert.Equal(offColumns, SegmentReader.RowsTakenOffColumns - before);
    }

    /// <summary>
    /// A column no text of which has the term is turned down whole: no text of it is judged. And
    /// a term is put to the texts of the columns that may have it, not to every column for every
    /// term of the filter.
    /// </summary>
    [Fact]
    public async Task AColumnWithoutTheTermIsTurnedDownWhole()
    {
        if (store is PageIndexed) return;

        long read = PageFilter.TextColumnsRead;
        Assert.Equal(0, await JudgedAsync("zzzznothing"));
        Assert.Equal(0, await JudgedAsync("12345"));
        Assert.True(PageFilter.TextColumnsRead - read >= 2 * 4, "the columns of text were not read at all");

        long needle = await JudgedAsync("needle");
        Assert.True(needle > 0);
        Assert.Equal(needle, await JudgedAsync("needle zzzznothing"));
        Assert.Equal(needle, await JudgedAsync("zzzznothing needle"));

        // What two neighbours spell is looked for among the texts of their column, and of no other.
        long seam = await JudgedAsync("xxneedleyy");
        Assert.True(seam > 0 && seam < needle, $"{seam} texts judged for the seam, {needle} for a term two columns have");

        async Task<long> JudgedAsync(string filter)
        {
            long before = PageFilter.TextsJudgedOneByOne;
            Assert.Equal(store.Hot[filter], await NamesAsync(filter, forward: true));
            return PageFilter.TextsJudgedOneByOne - before;
        }
    }

    /// <summary>
    /// Of a page the read wants a few rows of — here the edge of a window — free text reads no
    /// text: the rows are built and the evaluator turns them down, as before. One row in
    /// <see cref="PageFilter.FreeTextWantedShare"/> of the page, and it reads them.
    /// </summary>
    [Fact]
    public async Task APageOfWhichAFewRowsAreWantedIsNotReadForThem()
    {
        if (store is PageIndexed) return;

        Assert.Equal(0, Rows.Length % PageFilter.FreeTextWantedShare);
        int few = Rows.Length / PageFilter.FreeTextWantedShare - 1;      // the most rows that are still "a few"
        Assert.True(few >= 2 && few + 1 < Fillers);
        Assert.Equal((0, few, false), await BuiltOfAsync(few));
        Assert.Equal((0, 0, true), await BuiltOfAsync(few + 1));

        // That many of the fillers, which hold no term and which the columns answer for.
        async Task<(int Matched, long Built, bool Read)> BuiltOfAsync(int rows)
        {
            int first = Rows.Length - 1 - Fillers;
            Assert.Equal("filler", Rows[first].Name);
            var from = new DateTimeOffset(Store.BaseTicks + first * TimeSpan.TicksPerSecond, TimeSpan.Zero);

            long made = SegmentReader.RowsMaterialised, read = PageFilter.TextColumnsRead;
            var got = await QuerySegmentFixtures.RunAsync(_query, "zzzznothing", int.MaxValue, from, from.AddSeconds(rows - 1), forward: true);
            return (got.Count, SegmentReader.RowsMaterialised - made, PageFilter.TextColumnsRead > read);
        }
    }

    /// <summary>Rows written for one test, flushed to one segment that has no index, and read by <paramref name="test"/>.</summary>
    private static async Task OnAPageOfAsync(int rows, Func<int, Row> rowOf, Func<QueryExecutor, Task> test)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-freetext-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir, HotTier = new HotTierOptions { MaxAge = TimeSpan.FromHours(6) } };
        var engine  = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        try
        {
            engine.IndexSinkFactory = static () => new Store.NoIndex();
            for (int i = 0; i < rows; i++) Store.Write(engine, i, rowOf(i));
            await engine.FlushHotTierAsync();
            Assert.Single(engine.ListSegments());

            await test(new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance));
        }
        finally
        {
            await engine.DisposeAsync();
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>
    /// A page of errors, each with its exception, is read as any other is. A row is turned down
    /// whose template, values and exception all lack a term; built is the row that has every
    /// term — in its exception's message, in its type, or one there and one in a value. It used
    /// to be every row of such a page.
    /// </summary>
    [Fact]
    public async Task APageOfErrorsIsRead_AndARowWhoseExceptionLacksATermIsNotBuilt()
    {
        const int rows = 40;
        await OnAPageOfAsync(rows,
            i => new Row("error", 1, (ref MessagePackWriter w) => { w.Write("Note"); w.Write("ledger entry " + i); },
                         Ex(i % 4 == 0 ? "System.TimeoutException" : "Billing.PostingException", i == 7 ? "the needle broke" : "gateway timeout")),
            async query =>
            {
                foreach ((string filter, int owed) in new[]
                         {
                             ("needle", 1), ("zzzznothing", 0), ("ledger", rows), ("'entry 7'", 1), ("gateway", rows - 1),
                             ("TimeoutException", rows / 4), ("needle Posting", 1), ("needle TimeoutException", 0),
                             ("gateway 'entry 7'", 0), ("'entry 8' TimeoutException", 1),
                         })
                {
                    long made = SegmentReader.RowsMaterialised, read = PageFilter.TextColumnsRead;
                    Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Count);

                    Assert.True(PageFilter.TextColumnsRead > read, $"{filter}: no column of text was read");
                    Assert.True(owed == SegmentReader.RowsMaterialised - made, $"{filter}: {SegmentReader.RowsMaterialised - made} rows built for {owed} matches");
                }
            });
    }

    /// <summary>
    /// A row kept whole is the evaluator's, whatever the term: of a page of nothing else every
    /// row is built and asked, as before. The one row such a page pulls apart is turned down.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowKeptWholeIsBuiltWhateverTheTerm(bool onePulledApart)
    {
        const int rows = 40;
        await OnAPageOfAsync(rows,
            i => new Row("whole", 1, (ref MessagePackWriter w) => { w.Write("Note"); w.Write("ledger entry " + i); },
                         Whole: !(onePulledApart && i == rows - 1)),
            async query =>
            {
                foreach ((string filter, int owed) in new[] { ("zzzznothing", 0), ("ledger", rows), ("'entry 7'", 1) })
                {
                    long made = SegmentReader.RowsMaterialised;
                    Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Count);

                    bool turnedDown = onePulledApart && filter != "ledger";
                    Assert.Equal(turnedDown ? rows - 1 : rows, SegmentReader.RowsMaterialised - made);
                }
            });
    }

    // ── A text of the reader's own ──────────────────────────────────────────────

    private static void Nil(ref MessagePackWriter w, string key, int levels)
    {
        w.Write(key);
        for (int i = 0; i < levels; i++) { w.WriteMapHeader(1); w.Write("m" + i); }
        w.WriteNil();
    }

    /// <summary>
    /// Rows for the one text free text reads that is in no byte of a value: <c>&lt;null&gt;</c>,
    /// which is how an element of a list reads when it is a nil, an extension, or a container
    /// nested deeper than the reader follows. With them the rows that only look like it — a nil
    /// that is a property's value and reads as nothing, the byte of a nil's code inside bytes —
    /// and the text itself, typed by a client.
    /// </summary>
    private static readonly Row[] Rendered =
    [
        new("nil element",   1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(2); w.Write("a"); w.WriteNil(); }),
        new("ext element",   1, static (ref MessagePackWriter w) =>
        {
            w.Write("Tags"); w.WriteArrayHeader(2); w.Write("a");
            w.WriteExtensionFormat(new ExtensionResult(1, new byte[] { 0x01 }));
        }),
        new("nil below",     1, static (ref MessagePackWriter w) =>
        {
            w.Write("Order"); w.WriteMapHeader(1); w.Write("Items"); w.WriteArrayHeader(1); w.WriteArrayHeader(2); w.Write(7); w.WriteNil();
        }),
        // Seventy lists one in another: the reader follows sixty-four, and the next is an element it does not read.
        new("deep element",  1, static (ref MessagePackWriter w) =>
        {
            w.Write("Tags");
            for (int i = 0; i < 70; i++) w.WriteArrayHeader(1);
            w.Write(7);
        }),
        // The same under three maps, which are above the value a page keeps: sixty-two lists, and the last is not read —
        // and sixty-one, the last of which is.
        new("deep under maps", 1, static (ref MessagePackWriter w) => Lists(ref w, 62)),
        new("typed",         1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("the value was <null> here"); }),
        new("typed in list", 1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(1); w.Write("<NULL>"); }),

        // A nil that is a value reads as nothing, at the top and in a map too deep for a page to pull apart.
        new("nil value",     1, static (ref MessagePackWriter w) => Nil(ref w, "Opt", 0)),
        new("nil far down",  1, static (ref MessagePackWriter w) => Nil(ref w, "Opt", 6)),
        // Bytes are not text, whatever byte is among them; a list of texts and numbers has no such element.
        new("bytes",         1, static (ref MessagePackWriter w) => { w.Write("Blob"); w.Write(new byte[] { 0xC0, 0x3C, 0x6E }.AsSpan()); }),
        new("list",          1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(3); w.Write("a"); w.Write("nul"); w.Write(12); }),
        new("lists",         1, static (ref MessagePackWriter w) =>
        {
            w.Write("Tags");
            for (int i = 0; i < 20; i++) w.WriteArrayHeader(1);
            w.Write("l>");
        }),
        // Letters whose first byte is also the code of an extension (0xD7). A text of a column of
        // texts is not asked what it could hold: it is no list. In a list the byte could be an
        // element, and the row is read.
        new("script",        1, static (ref MessagePackWriter w) => { w.Write("Note"); w.Write("\u05E9\u05DC\u05D5\u05DD"); }),
        new("script list",   1, static (ref MessagePackWriter w) => { w.Write("Tags"); w.WriteArrayHeader(1); w.Write("\u05E9\u05DC\u05D5\u05DD"); }),
        new("not as deep",   1, static (ref MessagePackWriter w) => Lists(ref w, 61)),
    ];

    private static void Lists(ref MessagePackWriter w, int lists)
    {
        w.Write("M");
        foreach (string key in new[] { "a", "b", "c" }) { w.WriteMapHeader(1); w.Write(key); }
        for (int i = 0; i < lists; i++) w.WriteArrayHeader(1);
        w.Write(7);
    }

    /// <summary>
    /// A term the reader's own text holds is found in a row that has such an element, though no
    /// byte of the row spells it — and the rows without one are turned down as for any other
    /// term. <paramref name="besides"/>: rows built that the filter does not return — a value
    /// whose bytes could hold such an element and do not: a nil far down a map, bytes with the
    /// byte of a nil among them, a list of a text in another script, lists one short of too deep.
    /// </summary>
    [Theory]
    [InlineData("'<null>'",      new[] { "nil element", "ext element", "nil below", "deep element", "deep under maps", "typed", "typed in list" }, 4)]
    [InlineData("'null'",        new[] { "nil element", "ext element", "nil below", "deep element", "deep under maps", "typed", "typed in list" }, 4)]
    [InlineData("'NULL'",        new[] { "nil element", "ext element", "nil below", "deep element", "deep under maps", "typed", "typed in list" }, 4)]
    [InlineData("'l>'",          new[] { "nil element", "ext element", "nil below", "deep element", "deep under maps", "typed", "typed in list", "lists" }, 4)]
    [InlineData("nul",           new[] { "nil element", "ext element", "nil below", "deep element", "deep under maps", "typed", "typed in list", "list" }, 4)]
    [InlineData("'<null> here'", new[] { "typed" }, 0)]
    [InlineData("'<null>x'",     new string[0], 0)]
    [InlineData("'null' filler", new string[0], 0)]   // every term has to be somewhere: a row that may hold one is turned down for the other
    [InlineData("'null' value",  new[] { "typed" }, 0)]
    [InlineData("filler",        null, 0)]
    public async Task ATextOfTheReadersOwnIsFoundWhereNoByteSpellsIt(string filter, string[]? owed, int besides)
    {
        const int fillers = 33;   // forty-eight rows: three times what a read has to want for the page to be read
        string dir = Path.Combine(Path.GetTempPath(), "ameto-freetext-null-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir, HotTier = new HotTierOptions { MaxAge = TimeSpan.FromHours(6) } };
        var engine  = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        try
        {
            engine.IndexSinkFactory = static () => new Store.NoIndex();
            var query = new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance);

            Row[] rows = [.. Rendered, .. Enumerable.Range(0, fillers).Select(Filler)];
            for (int i = 0; i < rows.Length; i++) Store.Write(engine, i, rows[i]);
            string NameOfRow(LogEvent ev) => rows[Convert.ToInt32(ev.Properties!["Row"])].Name;

            owed ??= [.. Enumerable.Repeat("filler", fillers)];

            // The evaluator's word first, while the rows are hot.
            var compiled = CompiledFilter.Compile(filter);
            var hot      = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
            Assert.Equal(rows.Length, hot.Count);
            Assert.Equal(owed, hot.Where(compiled.Matches).Select(NameOfRow));

            await engine.FlushHotTierAsync();
            Assert.Single(engine.ListSegments());

            long made = SegmentReader.RowsMaterialised;
            Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(NameOfRow));
            long built = SegmentReader.RowsMaterialised - made;

            string[] back = [.. owed];
            Array.Reverse(back);
            Assert.Equal(back, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: false)).Select(NameOfRow));

            // And under a not, where a row turned down is one vouched for.
            string[] others = [.. rows.Select(r => r.Name).Where(name => name == "filler" ? owed.Length == 0 || owed[0] != "filler" : !owed.Contains(name))];
            Assert.Equal(others, (await QuerySegmentFixtures.RunAsync(query, $"not ({filter})", int.MaxValue, forward: true)).Select(NameOfRow));

            Assert.Equal(owed.Length + besides, built);
        }
        finally
        {
            await engine.DisposeAsync();
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>What <c>MayReadAsNull</c> says of a value's bytes: "no" only where no element could be one the reader does not read.</summary>
    [Fact]
    public void AValueIsAskedWhetherItCouldHoldAnElementTheReaderDoesNotRead()
    {
        static byte[] Pack(Props write)
        {
            var buf = new ArrayBufferWriter<byte>(64);
            var w   = new MessagePackWriter(buf);
            write(ref w);
            w.Flush();
            return buf.WrittenSpan.ToArray();
        }
        static byte[] Lists(int depth) => Pack((ref MessagePackWriter w) => { for (int i = 0; i < depth; i++) w.WriteArrayHeader(1); w.Write(7); });

        Assert.True(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(1); w.WriteNil(); })));
        Assert.True(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(1); w.WriteExtensionFormat(new ExtensionResult(5, new byte[] { 1, 2, 3 })); })));
        Assert.True(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(1); w.WriteExtensionFormat(new ExtensionResult(5, new byte[40])); })));
        Assert.True(PageFilter.MayReadAsNull(Lists(LogEventSerializer.MaxValueNesting + 1)));
        Assert.True(PageFilter.MayReadAsNull(Lists(LogEventSerializer.MaxValueNesting - 8)));
        Assert.True(PageFilter.MayReadAsNull(Lists(LogEventSerializer.MaxValueNesting / 2)));

        // Every code of a nil and of an extension, by its byte.
        foreach (byte code in new byte[] { 0xC0, 0xC7, 0xC8, 0xC9, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8 })
            Assert.True(PageFilter.MayReadAsNull([0x91, code]), code.ToString("X2"));
        Assert.False(PageFilter.MayReadAsNull([0x91, 0xC1, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xCA, 0xD3, 0xD9, 0xDA]));

        // Every header a container may have, one in another to half the depth the reader follows — and one short of it.
        const int half = LogEventSerializer.MaxValueNesting / 2;
        foreach (byte[] header in new byte[][]
                 {
                     [0x81, 0xA1, (byte)'k'], [0x8F], [0x90], [0x9F],
                     [0xDC, 0x00, 0x01], [0xDD, 0x00, 0x00, 0x00, 0x01],
                     [0xDE, 0x00, 0x01, 0xA1, (byte)'k'], [0xDF, 0x00, 0x00, 0x00, 0x01, 0xA1, (byte)'k'],
                 })
        {
            byte[] Nested(int depth) => [.. Enumerable.Repeat(header, depth).SelectMany(static h => h), 0x07];
            Assert.True(PageFilter.MayReadAsNull(Nested(half)), header[0].ToString("X2"));
            Assert.False(PageFilter.MayReadAsNull(Nested(half - 1)), header[0].ToString("X2"));
        }
        // The bytes beside those headers are none: a text's, a number's, the header of bytes.
        Assert.False(PageFilter.MayReadAsNull([.. Enumerable.Repeat<byte>(0x7F, 200), .. Enumerable.Repeat<byte>(0xA0, 200), .. Enumerable.Repeat<byte>(0xDB, 200), .. Enumerable.Repeat<byte>(0xE0, 200)]));

        Assert.False(PageFilter.MayReadAsNull(Lists(LogEventSerializer.MaxValueNesting / 2 - 1)));
        Assert.False(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(3); w.Write("a"); w.Write("<null>"); w.Write(12); })));
        Assert.False(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(1); w.Write(new string('x', 100)); })));
        // "Yes" is not "has one": a text two hundred bytes long is told so by a byte that is also an extension's code.
        Assert.True(PageFilter.MayReadAsNull(Pack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(1); w.Write(new string('x', 200)); })));
        Assert.False(PageFilter.MayReadAsNull([]));
    }

    /// <summary>The same store, its segment indexed by pages.</summary>
    public sealed class PageIndexed : Store
    {
        private protected override SegmentIndexSinkFactory Sink => static () => new PageIndexBuilder();
    }
}

/// <summary>
/// <see cref="FreeTextOnColumnsTests"/> over a segment indexed by pages: the index leaves a page
/// out or in, and the page filter judges the rows of a page left in.
/// </summary>
public sealed class FreeTextOnColumnsUnderPageIndexTests(FreeTextOnColumnsTests.PageIndexed store)
    : FreeTextOnColumnsTests(store), IClassFixture<FreeTextOnColumnsTests.PageIndexed>;
