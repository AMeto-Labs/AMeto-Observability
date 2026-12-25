using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// A VALUE LONGER THAN A WINDOW, ASKED FOR.
///
/// <para>The page index folds, hashes and cuts a text longer than
/// <see cref="PageIndexBuilder.TextWindow"/> a window at a time, and a question hashes the same
/// text whole. The two must agree, or a search by a long value — a whole body, a line that lies
/// across the end of a window — passes by the one page that has it. Here the rows hold such
/// texts on every road into the index: a property in one byte a character and in two, an
/// exception's message, a message template. Each filter is put to the hot tier, then to the
/// flushed files, and both must give the same rows; and of the files, the one with the row is
/// the only one whose page is opened.</para>
/// </summary>
public sealed class LongValueOnBothTiersTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-longvalue-" + Guid.NewGuid().ToString("N"));
    private StorageEngine? _engine;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private const int Window = PageIndexBuilder.TextWindow;

    // Texts of two windows and more, none alike.
    private static readonly string Latin     = Text(new Random(1), 20_000, 'a', 26);
    private static readonly string Cyrillic  = Text(new Random(2), 12_000, 'а', 32);      // two bytes a letter: 24 KB
    private static readonly string Message   = Text(new Random(3), 30_000, 'a', 26);
    private static readonly string Template  = Text(new Random(4), 18_000, 'a', 26);
    private static readonly string Neighbour = Text(new Random(5), 20_000, 'a', 26);

    private static readonly (string Row, LogLevel Level, string? Body, string? Message, string? Template)[] Rows =
    [
        ("latin",     LogLevel.Information, Latin,             null,    null),
        ("cyrillic",  LogLevel.Warning,     Cyrillic,          null,    null),
        ("neighbour", LogLevel.Error,       Neighbour,         null,    null),
        ("short",     LogLevel.Fatal,       "an ordinary row", null,    null),
        ("exception", LogLevel.Debug,       null,              Message, null),
        ("template",  LogLevel.Verbose,     null,              null,    Template),
    ];

    private const int Files = 6;

    /// <summary>The filter, and the row it finds.</summary>
    public static TheoryData<string, string, string[]> Filters() => new()
    {
        // The value whole: its hash made a window at a time must be the hash of the question.
        { "a body whole",                $"Body = '{Latin}'",                                  ["latin"] },
        { "a body whole, in capitals",   $"Body = '{Latin.ToUpperInvariant()}'",               ["latin"] },
        { "a body of two-byte letters",  $"Body = '{Cyrillic}'",                               ["cyrillic"] },
        { "a body one letter short",     $"Body = '{Latin[..^1]}'",                            [] },
        { "a body one letter long",      $"Body = '{Latin}x'",                                 [] },

        // A text across the end of the first window, and of the second: its grams must be cut
        // as the whole text's are.
        { "across the first window",     $"'{Latin.Substring(Window - 20, 40)}'",              ["latin"] },
        { "across the second window",    $"'{Latin.Substring(2 * Window - 7, 40)}'",           ["latin"] },
        { "the end of a body",           $"'{Latin[^40..]}'",                                  ["latin"] },
        { "across a window of bytes",    $"'{Cyrillic.Substring(Window / 2 - 20, 40)}'",       ["cyrillic"] },
        { "in an exception's message",   $"'{Message.Substring(Window - 20, 40)}'",            ["exception"] },
        { "in a message template",       $"'{Template.Substring(Window - 20, 40)}'",           ["template"] },
        { "by contains",                 $"contains(Body, '{Latin.Substring(Window - 20, 40)}')", ["latin"] },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task ALongValueIsFoundInTheHotTierAndInItsFile_AndNoOtherPageIsOpened(string what, string filter, string[] owed)
    {
        var query = Start();

        Assert.Equal(Rows.Length, (await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true)).Count);
        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));

        await FlushAsync();

        long opened0 = SegmentReader.PagesOpened, ruled0 = QueryExecutor.PagesRuledOut;
        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));
        int opened = (int)(SegmentReader.PagesOpened - opened0), ruledOut = (int)(QueryExecutor.PagesRuledOut - ruled0);

        Assert.True(opened == owed.Length && ruledOut == Files - owed.Length,
                    $"{what}: {opened} pages opened and {ruledOut} ruled out, where the row's own page was to be the only one read");
    }

    // ── The fixture ──────────────────────────────────────────────────────────────

    private QueryExecutor Start()
    {
        Directory.CreateDirectory(_dir);
        var options = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static () => new PageIndexBuilder();

        for (int i = 0; i < Rows.Length; i++) Write(_engine, i);
        return new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);
    }

    /// <summary>Flushes, and holds the premise: a file a level, each one group of one page, indexed by pages.</summary>
    private async Task FlushAsync()
    {
        await _engine!.FlushHotTierAsync();

        var segments = _engine.ListSegments();
        Assert.Equal(Files, segments.Count);
        foreach (var segment in segments)
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            Assert.Equal(1, reader.Groups.Length);
            Assert.Equal(1, reader.Groups[0].BlockCount);
            Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(0));
        }
    }

    private static string RowOf(LogEvent ev) => (string)ev.Properties!["Row"]!;

    /// <summary>One row, a second after the one before it, at its own level.</summary>
    private static void Write(StorageEngine engine, int i)
    {
        var (row, level, body, message, template) = Rows[i];

        byte[] props = body is null ? Map(("Row", row)) : Map(("Row", row), ("Body", body));
        byte[] error = message is null ? [] : Map(("type", "System.InvalidOperationException"), ("msg", message));
        template ??= "row {Row}";

        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, (uint)i).RawValue,
            TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
            Level                    = level,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(template),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("Ledger.API"),
        }, props, template, error));
    }

    /// <summary>A msgpack map of strings.</summary>
    private static byte[] Map(params (string Key, string Value)[] fields)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(fields.Length);
        foreach (var (key, value) in fields) { w.Write(key); w.Write(value); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>Letters of one alphabet with a space now and then: words to search for, and no word twice.</summary>
    private static string Text(Random rng, int length, char first, int letters)
    {
        var text = new StringBuilder(length);
        while (text.Length < length)
            text.Append(text.Length > 0 && text[^1] != ' ' && rng.Next(9) == 0 ? ' ' : (char)(first + rng.Next(letters)));
        if (text[^1] == ' ') text[^1] = first;
        return text.ToString();
    }
}
