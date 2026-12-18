using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Xunit.Abstractions;

namespace Ameto.Query.Tests;

/// <summary>
/// CASE FOLDING MAY COST A QUERY ITS ACCELERATION, NEVER ITS ROWS. The scan compares strings
/// <see cref="StringComparison.OrdinalIgnoreCase"/> (<c>=</c>, <c>in</c>, free text,
/// <c>ci</c> functions) and lower-case char by char (<c>like</c>); the segment's index used
/// to fold with <c>ToLowerInvariant</c>, which keeps apart characters both of
/// those call equal — <c>ς</c>/<c>σ</c>, <c>µ</c>/<c>μ</c>, the archaic Cyrillic <c>ᲀ</c> against
/// <c>в</c>, and on ICU hosts every astral case pair ICU does not know (Garay). A row the hot tier
/// returned for <c>Place = 'ΟΔΟΣ'</c> was gone the moment it was flushed.
///
/// <para>Every filter here is asked of the hot tier and of the flushed segment through the real
/// <see cref="StorageEngine"/> and <see cref="QueryExecutor"/>, and the answers must agree with
/// each other and with the expectation spelled next to the filter — so a hot tier that stopped
/// matching cannot make the comparison vacuous.</para>
/// </summary>
public sealed class CaseFoldTierParityTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-casefold-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    public CaseFoldTierParityTests(ITestOutputHelper output) => _out = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) { try { await engine.DisposeAsync(); } catch { /* best effort */ } }
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    // ── The corpus ────────────────────────────────────────────────────────────

    internal delegate void Props(ref MessagePackWriter w);

    internal sealed record Row(string Name, int PropCount, Props Write,
                               string Template = "settle {Row}", string Service = "Ledger.API",
                               ExceptionInfo? Exception = null);

    internal static readonly Row[] Corpus =
    [
        new("gr",        1, static (ref MessagePackWriter w) => { w.Write("Place");  w.Write("οδος"); }),            // final ς
        new("gr-other",  1, static (ref MessagePackWriter w) => { w.Write("Place");  w.Write("αθηνα"); }),
        new("micro",     1, static (ref MessagePackWriter w) => { w.Write("Unit");   w.Write("µs"); }),         // MICRO SIGN
        new("milli",     1, static (ref MessagePackWriter w) => { w.Write("Unit");   w.Write("ms"); }),
        new("logos",     0, static (ref MessagePackWriter w) => { }, Template: "λογος {Row}"),                      // template
        new("account",   0, static (ref MessagePackWriter w) => { }, Service: "Λογαριασμος"),                       // service
        new("odos-ex",   0, static (ref MessagePackWriter w) => { },
            Exception: new ExceptionInfo { Type = "System.Οδος.Exception", Message = "νομος violated", StackTrace = "   at Ledger.Settle()" }),
        new("ve",        1, static (ref MessagePackWriter w) => { w.Write("Word");   w.Write("ᲀода"); }),       // ROUNDED VE → В
        new("garay",     1, static (ref MessagePackWriter w) => { w.Write("Script"); w.Write("\U00010D50\U00010D51\U00010D52"); }),
        new("kelvin",    1, static (ref MessagePackWriter w) => { w.Write("Temp");   w.Write("Kelvin"); }),     // KELVIN SIGN
        new("strasse",   1, static (ref MessagePackWriter w) => { w.Write("Street"); w.Write("STRAẞE"); }),     // CAPITAL SHARP S
        new("cyr",       1, static (ref MessagePackWriter w) => { w.Write("Msg");    w.Write("Ошибка платежа"); }),
        new("ascii",     1, static (ref MessagePackWriter w) => { w.Write("Msg");    w.Write("Connection refused"); }),
        new("emoji",     1, static (ref MessagePackWriter w) => { w.Write("Mood");   w.Write("\U0001F525 hot"); }),
    ];

    /// <summary>
    /// The filters and the rows the SCAN returns for them. What each one asks the index is noted:
    /// "value" is an equality filed under its property or field, "text" a substring of one.
    /// </summary>
    public static TheoryData<string, string[]> Filters() => new()
    {
        // OrdinalIgnoreCase equates ς and σ (both Σ); lowercase keeps them apart.
        { "Place = 'ΟΔΟΣ'",                        ["gr"] },               // value of a property
        { "Place in ['ΟΔΟΣ']",                     ["gr"] },
        { "ΟΔΟΣ",                                  ["gr", "odos-ex"] },    // text: value, exception type
        { "ΛΟΓΟΣ",                                 ["logos"] },            // text: template
        { "ΝΟΜΟΣ",                                 ["odos-ex"] },          // text: exception message
        { "@x.type = 'SYSTEM.ΟΔΟΣ.EXCEPTION'",     ["odos-ex"] },          // value: exception type
        { "@service = 'ΛΟΓΑΡΙΑΣΜΟΣ'",              ["account"] },          // value: service
        // µ (U+00B5) uppercases to Μ, as μ (U+03BC) does.
        { "Unit = 'μs'",                           ["micro"] },
        { "Unit in ['μs']",                        ["micro"] },
        // ᲀ (U+1C80) uppercases to В; lowercase leaves it alone.
        { "Word = 'ВОДА'",                         ["ve"] },
        { "ВОДА",                                  ["ve"] },
        // Garay (Unicode 16): .NET's comparer folds the pairs, ICU on a Windows host does not.
        { "Script = '\U00010D70\U00010D71\U00010D72'", ["garay"] },
        // LIKE lowercases: the Kelvin sign is k, the capital sharp s is ß. OrdinalIgnoreCase
        // says neither, so the equality next to each is empty in both tiers.
        { "Temp like '%kelvin%'",                  ["kelvin"] },
        { "Temp = 'kelvin'",                       [] },
        { "Street like 'straße'",                  ["strasse"] },
        { "Street = 'straße'",                     [] },
        // Ordinary text, which the old fold got right.
        { "Msg = 'ОШИБКА ПЛАТЕЖА'",                ["cyr"] },
        { "ПЛАТЕЖА",                               ["cyr"] },
        { "Msg = 'connection REFUSED'",            ["ascii"] },
        { "REFUSED",                               ["ascii"] },
        { "Mood = '\U0001F525 HOT'",               ["emoji"] },
        // Absent values: no rows anywhere.
        { "Place = 'ΑΘΗΝΑΣ'",                      [] },
        { "ΑΘΗΝΑΣ",                                [] },
        { "Msg = 'nothing here'",                  [] },
        { "nothing",                               [] },
    };

    // ── A segment this build flushes ──────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_hot_tier_and_a_flushed_segment_return_the_same_rows(string filter, string[] expected)
    {
        var (engine, query) = Store("new");
        WriteCorpus(engine);
        Assert.Empty(engine.ListSegments());

        string[] hot = await RowsAsync(query, filter);

        await engine.FlushHotTierAsync();
        var segment = Assert.Single(engine.ListSegments());
        using (var reader = SegmentReader.Open(segment.FilePath))
            Assert.Equal(1, reader.Groups.Length);

        string[] cold = await RowsAsync(query, filter);

        _out.WriteLine($"{filter}: hot [{string.Join(", ", hot)}], flushed [{string.Join(", ", cold)}]");
        Assert.Equal(expected, hot);
        Assert.Equal(hot, cold);
    }

    // ── What the segment's index still proves ─────────────────────────────────

    /// <summary>
    /// The other half of "never its rows": the fold that keeps every row must not have cost the
    /// index its word. Asked of the group's own section (<see cref="QueryExecutor.NarrowPages"/>),
    /// a literal the store does not hold is ruled out — whatever the script, as a value and as
    /// text — and one it holds in another casing is not. The corpus is one page, so the index has
    /// two answers to give: no row, or the page.
    /// </summary>
    [Theory]
    [InlineData("Place = 'ΑΘΗΝΑΣ'",            false)]
    [InlineData("ΑΘΗΝΑΣ",                      false)]
    [InlineData("Msg = 'nothing here'",        false)]
    [InlineData("nothing",                     false)]
    [InlineData("Place = 'ΟΔΟΣ'",              true)]
    [InlineData("ΟΔΟΣ",                        true)]
    [InlineData("Unit = 'μs'",                 true)]
    [InlineData("Msg = 'connection REFUSED'",  true)]
    public async Task The_section_rules_out_a_literal_the_store_does_not_hold_and_no_other(string filter, bool held)
    {
        var (engine, _) = Store("section");
        WriteCorpus(engine);
        await engine.FlushHotTierAsync();

        using var segment = SegmentReader.Open(Assert.Single(engine.ListSegments()).FilePath);
        Assert.Equal(1, segment.Groups.Length);
        Assert.Equal(1, segment.Groups[0].BlockCount);

        var asked   = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), null);
        var verdict = QueryExecutor.NarrowPages(segment, 0, asked, out _);

        _out.WriteLine($"{filter}: {verdict}");
        Assert.Equal(held ? QueryExecutor.GroupVerdict.EveryRow : QueryExecutor.GroupVerdict.Dropped, verdict);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private (StorageEngine Engine, QueryExecutor Query) Store(string name)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir };
        var engine  = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();
        return (engine, new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance));
    }

    internal static readonly long BaseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    internal static void WriteCorpus(StorageEngine engine)
    {
        for (int i = 0; i < Corpus.Length; i++)
        {
            var row = Corpus[i];
            var buf = new ArrayBufferWriter<byte>(128);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(1 + row.PropCount);
            w.Write("Row"); w.Write(row.Name);
            row.Write(ref w);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = BaseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Warning,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern(row.Template),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern(row.Service),
            }, buf.WrittenSpan, row.Template, row.Exception?.ToBytes() ?? default));
        }
    }

    internal static async Task<string[]> RowsAsync(QueryExecutor query, string filter)
    {
        var events = await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);
        return [.. events.Select(static ev => (string)ev.Properties!["Row"]!)];
    }
}
