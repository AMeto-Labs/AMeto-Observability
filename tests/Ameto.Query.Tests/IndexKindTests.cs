using System.Buffers;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;

namespace Ameto.Query.Tests;

/// <summary>
/// WHICH INDEX A SEGMENT GETS: the page index, from a server unless its options say otherwise,
/// and from a test fixture unless the test or the run keeps the index that names rows.
///
/// <para>Nothing else says so. Every query answers alike under either index — that is what the
/// rest of the suite holds them to — so a server that went back to the row index, or a run whose
/// fixtures were quietly left on it, would pass every other test, several times the size on disk
/// and with the page index untested under hundreds of filters. What a group was indexed with is
/// read here off the file: the first bytes of its section are the index's own mark.</para>
/// </summary>
public sealed class IndexKindTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-indexkind-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines     = [];
    private readonly List<IDisposable>   _disposables = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables) d.Dispose();
        foreach (var engine in _engines) await engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>
    /// A store wired as a server wires it indexes by pages when its options say nothing of the
    /// index, and when they ask for pages; by rows only when they ask for that.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AServerIndexesByPagesUnlessItsOptionsSayRows(bool? option, bool pages)
    {
        // What the OPTIONS give is the question: the run's own choice for fixtures stands aside.
        using var asWired = TestIndexKind.RowIndex();

        var options = new ServerOptions
        {
            DataDirectory = Path.Combine(_dir, "wired-" + option),
            Indexing      = option is { } asked ? new IndexingOptions { PageIndex = asked } : new IndexingOptions(),
        };
        var engine = Engine(options);

        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(options))
            .AddSingleton(engine)
            .AddSingleton<ISegmentProvider>(engine)
            .AddAmetoIndexing()
            .AddAmetoQuery()
            .BuildServiceProvider();
        _disposables.Add(provider);
        await provider.GetRequiredService<IndexingWiring>().StartAsync(CancellationToken.None);

        await WriteAndFlushAsync(engine);

        uint mark = MarkOfTheIndex(engine);
        Assert.NotEqual(0u, mark);
        Assert.Equal(pages, mark == PageIndexSection.Magic);
    }

    /// <summary>
    /// A fixture that wires the row index by hand, as the suite's fixtures do, gets the page index
    /// under it; a test that takes <see cref="TestIndexKind.RowIndex"/> keeps the row index for as
    /// long as it holds it, and no longer; and a sink of a test's own choosing is left as it is.
    /// A run with <c>AMETO_TEST_INDEX=rows</c> keeps the row index everywhere.
    /// </summary>
    [Fact]
    public async Task AFixturesRowIndexIsThePageIndex_UnlessTheTestOrTheRunKeepsRows()
    {
        bool runKeepsRows = string.Equals(
            Environment.GetEnvironmentVariable("AMETO_TEST_INDEX"), "rows", StringComparison.OrdinalIgnoreCase);

        var fixture = Engine("fixture");
        fixture.IndexSinkFactory = static (events, terms) => new SegmentIndexBuilder(events, 5, terms);
        await WriteAndFlushAsync(fixture);
        Assert.Equal(!runKeepsRows, MarkOfTheIndex(fixture) == PageIndexSection.Magic);

        using (TestIndexKind.RowIndex())
        {
            var kept = Engine("kept");
            kept.IndexSinkFactory = static (events, terms) => new SegmentIndexBuilder(events, 5, terms);
            await WriteAndFlushAsync(kept);

            uint mark = MarkOfTheIndex(kept);
            Assert.NotEqual(0u, mark);
            Assert.NotEqual(PageIndexSection.Magic, mark);
        }

        var after = Engine("after");
        after.IndexSinkFactory = static (events, terms) => new SegmentIndexBuilder(events, 5, terms);
        await WriteAndFlushAsync(after);
        Assert.Equal(!runKeepsRows, MarkOfTheIndex(after) == PageIndexSection.Magic);

        // A page index flattened to no depth at all is not the one a run would put in its place.
        var own = Engine("own");
        own.IndexSinkFactory = static (_, _) => new PageIndexBuilder(maxFlattenDepth: 0);
        await WriteAndFlushAsync(own);
        using var reader = SegmentReader.Open(own.ListSegments().Single().FilePath);
        Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(0), reader.Groups[0].BlockCount, out var section));
        Assert.Equal(0, section.Shape.Depth);
    }

    private StorageEngine Engine(string name) =>
        Engine(new ServerOptions { DataDirectory = Path.Combine(_dir, name) });

    private StorageEngine Engine(ServerOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        var engine = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        return engine;
    }

    /// <summary>A few rows of one level, so one segment with one index group.</summary>
    private static async Task WriteAndFlushAsync(StorageEngine engine)
    {
        long baseTicks = new DateTimeOffset(2026, 9, 2, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        var  buf       = new ArrayBufferWriter<byte>(64);
        for (int i = 0; i < 20; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("Row"); w.Write("r" + i);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Warning,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("Row {Row} written"),
            }, buf.WrittenSpan));
        }
        await engine.FlushHotTierAsync();
    }

    /// <summary>The first four bytes of the index section of the store's one group: zero when it has none.</summary>
    private static uint MarkOfTheIndex(StorageEngine engine)
    {
        using var reader = SegmentReader.Open(engine.ListSegments().Single().FilePath);
        Assert.Single(reader.Groups.ToArray());
        return reader.IndexSectionLead(0);
    }
}
