using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Xunit;

namespace Ameto.Query.Tests;

/// <summary>
/// A LEVEL-ONLY FILTER. The compiled filter derives a level set from its own AND-chain, so
/// <c>@l != 'Error'</c> with no <c>levels=</c> parameter asks the index about levels as a query
/// that names them does. Against a level-split store the level set IS the group: every page of
/// a group holds rows of an admitted level, or none does.
///
/// <para>So the index has two things to say, and both are whole groups: "every row" — no list
/// of pages, the plain read of the group — and "dropped". What these tests pin is that both are
/// reached and that neither is "no information"; and, the part that matters most, that the rows
/// do not change — where files of the admitted levels stand beside a file of the one the filter
/// excludes, and where the filter narrows within the level as well.</para>
/// </summary>
public sealed class LevelOnlyNarrowingTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-levelonly-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _extra = [];

    private StorageEngine _engine  = null!;
    private QueryExecutor _query   = null!;
    private string        _segPath = null!;

    public async Task InitializeAsync() =>
        (_engine, _query, _segPath, _) = await QuerySegmentFixtures.GroupedSegmentAsync(Path.Combine(_dir, "pure"));

    public async Task DisposeAsync()
    {
        foreach (var e in _extra) { try { await e.DisposeAsync(); } catch { } }
        await _engine.DisposeAsync();
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    /// <summary>The level hints QueryExecutor builds from a derived level set.</summary>
    private static (string, object?)[][] HintsFor(HashSet<LogLevel> levels)
    {
        var hints = new (string, object?)[levels.Count][];
        int i = 0;
        foreach (var l in levels) hints[i++] = [(ClefFields.Level, l.ToSeqString())];
        return hints;
    }

    // ── What the index says ───────────────────────────────────────────────────

    /// <summary>
    /// The fixture writes Information events only, so every group is level-pure. The five levels
    /// <c>@l != 'Error'</c> admits are then in every page of every group: "every row", and no
    /// list of pages — not "no information", which reads the same rows and says nothing was
    /// proved. The one level the filter excludes is in no page: the group is dropped.
    /// </summary>
    [Fact]
    public void ALevelPureGroupIsReadWhole_AndOneOfAnotherLevelIsDropped()
    {
        using var reader = SegmentReader.Open(_segPath);
        Assert.True(reader.Groups.Length >= 2, $"fixture produced {reader.Groups.Length} group(s)");

        var admitting = CompiledFilter.Compile("@l != 'Error'");
        Assert.NotNull(admitting.DerivedLevels);       // the step that routes this query to the index at all
        Assert.Equal(5, admitting.DerivedLevels!.Count);
        var excluding = CompiledFilter.Compile("@l = 'Error'");

        var admits   = new QueryExecutor.PageQuestions(admitting, HintsFor(admitting.DerivedLevels!));
        var excludes = new QueryExecutor.PageQuestions(excluding, HintsFor(excluding.DerivedLevels!));

        for (int g = 0; g < reader.Groups.Length; g++)
        {
            Assert.Equal(QueryExecutor.GroupVerdict.EveryRow, QueryExecutor.NarrowPages(reader, g, admits, out ulong[]? pages));
            Assert.Null(pages);
            Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(reader, g, excludes, out _));
        }
    }

    // ── The rows do not change ────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]                              // no filter at all — the baseline
    [InlineData("@l != 'Error'")]                   // derives five levels, no other hint
    [InlineData("@l in ['Information','Warning']")] // derives two
    [InlineData("@l = 'Information'")]              // derives one (this shape already hinted before)
    public async Task ALevelOnlyFilterOverALevelPureStoreReturnsEveryRow(string? filter)
    {
        var got = await QuerySegmentFixtures.RunAsync(_query, filter, QuerySegmentFixtures.GroupedEvents + 10);
        Assert.Equal(QuerySegmentFixtures.GroupedEvents, got.Count);
    }

    /// <summary>A filter that derives levels AND narrows must still get exactly its own row.</summary>
    [Fact]
    public async Task AFilterThatNarrowsAndDerivesLevelsStillGetsExactlyItsRows()
    {
        var got = await QuerySegmentFixtures.RunAsync(_query, "@l != 'Error' and OrderId = 'order-4321'", 10);

        Assert.Single(got);
        Assert.Equal("order-4321", QuerySegmentFixtures.OrderIdOf(got[0]));
    }

    /// <summary>
    /// THE MIXED STORE. The first run of events is one level and the rest alternate with Error.
    /// The flush splits by level, so the admitted level's file has several groups and the Error
    /// file stands beside it: a derived level set has to keep every group of the one, drop the
    /// other whole, and leave the rows in their order.
    /// </summary>
    [Fact]
    public async Task AMixedLevelSegmentReturnsExactlyTheEventsTheFilterAdmits()
    {
        const int Pure = 1_500, Mixed = 1_500;

        string dir = Path.Combine(_dir, "mixed");
        Directory.CreateDirectory(dir);
        var opts   = new ServerOptions { DataDirectory = dir };
        var engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _extra.Add(engine);
        engine._groupPayloadBudgetBytes = QuerySegmentFixtures.GroupBudget;   // several groups, one small file
        engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();

        var query     = new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);
        long baseTicks = new DateTimeOffset(2026, 8, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        int  tmplIdx   = engine.TemplatePool.Intern("order {OrderId} processed");

        // The first run is one level; the rest alternate with Error.
        var buf      = new ArrayBufferWriter<byte>(512);
        int expected = 0;
        for (int i = 0; i < Pure + Mixed; i++)
        {
            var level = i < Pure || i % 2 == 0 ? LogLevel.Information : LogLevel.Error;
            if (level != LogLevel.Error) expected++;

            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("OrderId"); w.Write("order-" + i);
            w.Write("pad");     w.Write(new string((char)('a' + i % 26), 220));
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = level,
                MessageTemplatePoolIndex = tmplIdx,
            }, buf.WrittenSpan.ToArray()));
        }
        await engine.FlushHotTierAsync();

        // The flush splits by level, so the two levels are separate files: this is a query that
        // reads every group of the one and none of the other.
        var got = await QuerySegmentFixtures.RunAsync(query, "@l != 'Error'", Pure + Mixed + 10, forward: true);

        Assert.Equal(expected, got.Count);
        Assert.All(got, ev => Assert.NotEqual(LogLevel.Error, ev.Level));

        // …in the order they were written.
        for (int i = 1; i < got.Count; i++)
            Assert.True(got[i].Timestamp >= got[i - 1].Timestamp, "results left ascending order");
    }
}
