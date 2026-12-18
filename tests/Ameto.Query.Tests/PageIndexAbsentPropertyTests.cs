using System.Buffers;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// A GROUP NONE OF WHOSE ROWS HAS THE PROPERTY.
///
/// <para>A flush leaves a file a level, and the events of one level seldom carry what those of
/// another do: a search by a request's id goes through the files of levels that never log a
/// request. Such a group knows no bucket of the equality, and an unknown bucket says nothing —
/// every page of the group used to be read to find no row in it. A section now lists the
/// properties its rows have (<see cref="PageIndexSection.Has"/>), and a group where no row has a
/// key the value could be read through is not read.</para>
///
/// <para>Five files here, one a level: the property plain, absent, under a list and under a map,
/// there with nothing filed under it, and a level below another key. Each filter is put to the
/// hot tier, then to the flushed files, and both must give the rows the evaluator matches; the
/// pages opened are counted apart.</para>
/// </summary>
public sealed class PageIndexAbsentPropertyTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-absentprop-" + Guid.NewGuid().ToString("N"));
    private StorageEngine? _engine;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private delegate void Body(ref MessagePackWriter w);

    private static readonly (string Row, LogLevel Level, int Pairs, Body? Write)[] Rows =
    [
        // Information: the property as a value, as a nil, and one key spelled with a dot.
        ("plain",     LogLevel.Information, 1, static (ref MessagePackWriter w) => { w.Write("Tenant"); w.Write("acme"); }),
        ("other",     LogLevel.Information, 1, static (ref MessagePackWriter w) => { w.Write("Tenant"); w.Write("zeta"); }),
        ("nil",       LogLevel.Information, 1, static (ref MessagePackWriter w) => { w.Write("Tenant"); w.WriteNil(); }),
        ("flat",      LogLevel.Information, 1, static (ref MessagePackWriter w) => { w.Write("geo.city"); w.Write("almaty"); }),

        // Warning: none of what the filters ask for.
        ("bare",      LogLevel.Warning, 0, null),
        ("unrelated", LogLevel.Warning, 1, static (ref MessagePackWriter w) => { w.Write("Elapsed"); w.Write(12); }),

        // Error: the property is a list, and the dotted name is a map with a key.
        ("list",      LogLevel.Error, 1, static (ref MessagePackWriter w) => { w.Write("Tenant"); w.WriteArrayHeader(2); w.Write("acme"); w.Write("b"); }),
        ("nested",    LogLevel.Error, 1, static (ref MessagePackWriter w) => { w.Write("geo"); w.WriteMapHeader(1); w.Write("city"); w.Write("almaty"); }),

        // Fatal: the keys are there, and nothing is filed under them.
        ("hollow",    LogLevel.Fatal, 2, static (ref MessagePackWriter w) => { w.Write("Tenant"); w.WriteMapHeader(0); w.Write("geo"); w.WriteMapHeader(0); }),

        // Debug: the property a level below another key.
        ("below",     LogLevel.Debug, 1, static (ref MessagePackWriter w) => { w.Write("Owner"); w.WriteMapHeader(1); w.Write("Tenant"); w.Write("acme"); }),
    ];

    private const int Files = 5;

    /// <summary>The filter, and the rows it is known to return — so that a case cannot pass by matching nothing in both tiers.</summary>
    public static TheoryData<string, string[]> Filters() => new()
    {
        { "Tenant = 'acme'",                    ["plain", "list"] },
        { "Tenant = 'ACME'",                    ["plain", "list"] },
        { "Tenant = 'nobody'",                  [] },
        { "Tenant in ['acme']",                 ["plain", "list"] },
        { "Tenant[0] = 'acme'",                 ["list"] },
        { "Tenant[1] = 'b'",                    ["list"] },
        { "geo.city = 'almaty'",                ["flat", "nested"] },
        { "['geo.city'] = 'almaty'",            ["flat"] },
        { "Owner.Tenant = 'acme'",              ["below"] },
        { "Elapsed = 12",                       ["unrelated"] },
        { "Missing = 'x'",                      [] },
        { "Missing.Deeper = 'x'",               [] },
        { "Missing = 'x' and Tenant = 'acme'",  [] },
        { "Tenant = 'acme' and Missing = 'x'",  [] },
        { "Missing = 'x' or Tenant = 'acme'",   ["plain", "list"] },
        { "not (Missing = 'x')",                ["plain", "other", "nil", "flat", "bare", "unrelated", "list", "nested", "hollow", "below"] },
        { "Missing != 'x' and Row = 'bare'",    ["bare"] },
        { "Tenant = null",                      ["nil", "flat", "bare", "unrelated", "nested", "below"] },
        { "Tenant = 'acme' and @l = 'Error'",   ["list"] },
        { "Tenant = 'acme' and Row = 'plain'",  ["plain"] },
        { "@service = 'Nobody.API'",            [] },
        { "@service = 'Ledger.API' and Tenant = 'zeta'", ["other"] },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatches_HotAndFlushed(string filter, string[] owed)
    {
        var query = Start();

        // The evaluator's word first: what the fixture is meant to hold.
        var compiled = CompiledFilter.Compile(filter);
        var hot      = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
        Assert.Equal(Rows.Length, hot.Count);
        Assert.Equal(owed, hot.Where(compiled.Matches).Select(RowOf));
        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));

        // Every row an equality holds for has one of the keys the equality is said to be read
        // through: a key missing from that list would have a group without the others drop it.
        var equalities = compiled.GetInvertedHints();
        foreach (var ev in hot.Where(compiled.Matches))
            for (int i = 0; i < equalities.Count; i++)
                if (QueryExecutor.PageQuestions.TopLevelKeys(equalities[i].property) is { } keys)
                    Assert.Contains(ev.Properties!.Keys, keys.Contains);

        await FlushAsync();

        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));
        string[] back = [.. owed];
        Array.Reverse(back);
        Assert.Equal(back, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: false)).Select(RowOf));
    }

    /// <summary>
    /// What a filter opens: the pages of the groups that may hold its rows, and of those that
    /// have the property and filed nothing under it — the one file whose row has the key over an
    /// empty map. A group none of whose rows has the key is ruled out with every page it has.
    /// </summary>
    [Theory]
    [InlineData("Tenant = 'acme'", 3, 2)]                       // the plain value, the list, and the empty map
    [InlineData("Tenant = 'nobody'", 1, 4)]                     // the empty map alone: two files know the bucket and lack the value
    [InlineData("Tenant[0] = 'acme'", 3, 2)]
    [InlineData("geo.city = 'almaty'", 3, 2)]                   // the dotted key, the map, and the empty map
    [InlineData("['geo.city'] = 'almaty'", 1, 4)]               // one key of that name: a map called geo is not it
    [InlineData("Owner.Tenant = 'acme'", 1, 4)]
    [InlineData("Elapsed = 12", 1, 4)]
    [InlineData("Missing = 'x'", 0, 5)]
    [InlineData("Missing.Deeper = 'x'", 0, 5)]
    [InlineData("Missing = 'x' and Tenant = 'acme'", 0, 5)]
    [InlineData("Tenant = 'acme' and Missing = 'x'", 0, 5)]
    [InlineData("Missing = 'x' or Tenant = 'acme'", 5, 0)]      // under an `or` nothing is required
    [InlineData("not (Missing = 'x')", 5, 0)]
    [InlineData("Tenant = null", 5, 0)]                         // a missing property is null: not an equality to ask for
    public async Task AGroupWithoutTheProperty_IsNotRead(string filter, int opened, int ruledOut)
    {
        // The count is of this index's own narrowing: another index in its place narrows otherwise.
        if (SegmentWriter.SinkFactoryOverride is not null) return;

        var query = Start();
        await FlushAsync();

        long opened0 = SegmentReader.PagesOpened, ruled0 = QueryExecutor.PagesRuledOut;
        await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);
        Assert.Equal((opened, ruledOut), ((int)(SegmentReader.PagesOpened - opened0), (int)(QueryExecutor.PagesRuledOut - ruled0)));
    }

    /// <summary>
    /// A field of the header is read off no map of properties, and its hint names no key: the
    /// group is asked through the field's bucket, which every section knows, and never by a
    /// property that happens to be spelled as the field is.
    /// </summary>
    [Theory]
    [InlineData("@l = 'Error'")]
    [InlineData("Level = 'Error'")]
    [InlineData("@service = 'Ledger.API'")]
    [InlineData("service.name = 'Ledger.API'")]
    [InlineData("ServiceName = 'Ledger.API'")]
    [InlineData("@tr = '0123456789abcdeffedcba9876543210'")]
    [InlineData("TraceId = '0123456789abcdeffedcba9876543210'")]
    [InlineData("@sp = '00000000000050aa'")]
    [InlineData("@x.type = 'System.TimeoutException'")]
    [InlineData("Exception.Type = 'System.TimeoutException'")]
    [InlineData("@x.inner.type = 'System.IO.IOException'")]
    [InlineData("has(@x)")]
    [InlineData("@x.exists = true")]
    public void AFieldOfTheHeaderIsReadThroughNoKey(string filter)
    {
        var equalities = CompiledFilter.Compile(filter).GetInvertedHints();
        Assert.NotEmpty(equalities);
        foreach (var (property, _) in equalities)
        {
            Assert.True(BuiltinFields.IsIndexBucket(property), property);
            Assert.Null(QueryExecutor.PageQuestions.TopLevelKeys(property));
        }
    }

    [Fact]
    public void APropertyIsReadThroughItsFirstKey_OrThroughOneKeySpelledWithItsDots()
    {
        Assert.Equal(["Tenant"], QueryExecutor.PageQuestions.TopLevelKeys("Tenant"));
        Assert.Equal(["geo.city"], QueryExecutor.PageQuestions.TopLevelKeys("geo.city"));
        Assert.Equal(["geo", "geo.city"], QueryExecutor.PageQuestions.TopLevelKeys("geo" + PropertyPath.Separator + "city"));
        Assert.Equal(["a", "a.b.c"], QueryExecutor.PageQuestions.TopLevelKeys("a" + PropertyPath.Separator + "b" + PropertyPath.Separator + "c"));
        Assert.Null(QueryExecutor.PageQuestions.TopLevelKeys(string.Empty));

        // The hint of a path with a subscript is the path without it.
        Assert.Equal("Items" + PropertyPath.Separator + "Name", Assert.Single(CompiledFilter.Compile("Items[0].Name = 'x'").GetInvertedHints()).property);
        Assert.Equal("Tenant", Assert.Single(CompiledFilter.Compile("Tenant[0] = 'acme'").GetInvertedHints()).property);
    }

    // ── The fixture ──────────────────────────────────────────────────────────────

    private QueryExecutor Start()
    {
        Directory.CreateDirectory(_dir);
        var options = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();

        for (int i = 0; i < Rows.Length; i++) Write(_engine, i);
        return new QueryExecutor(_engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);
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
        var (row, level, pairs, write) = Rows[i];

        var buf = new ArrayBufferWriter<byte>(128);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1 + pairs);
        w.Write("Row"); w.Write(row);
        write?.Invoke(ref w);
        w.Flush();

        const string Template = "row {Row}";
        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, (uint)i).RawValue,
            TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
            Level                    = level,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(Template),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("Ledger.API"),
        }, buf.WrittenSpan, Template, default));
    }
}
