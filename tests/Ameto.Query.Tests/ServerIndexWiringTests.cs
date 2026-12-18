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
/// WHAT INDEX A SERVER'S SEGMENT GETS: the page index, flattened as deep as the server's options
/// say, and nothing beside it.
///
/// <para>Nothing else says so. The suite's fixtures give their stores a builder of their own,
/// and every query answers alike with no index at all — a group without a section is read
/// whole. So a server whose wiring gave its segments no index, or one cut at another depth than
/// its queries assume, would pass every other test, only slower or, at a depth it does not
/// hold, with rows missing. What a group was indexed with is read here off the file: the first
/// bytes of its section are the index's own mark, and the section records its depth.</para>
/// </summary>
public sealed class ServerIndexWiringTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-indexwiring-" + Guid.NewGuid().ToString("N"));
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
    /// A store wired as a server wires it writes every group a page index — one section, where
    /// the file has room for three — at the depth <c>Indexing:MaxPropertyFlattenDepth</c> gives,
    /// and at the default when the options say nothing.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task AServerIndexesByPages_AtTheDepthItsOptionsGive(int? depth)
    {
        var options = new ServerOptions
        {
            DataDirectory = Path.Combine(_dir, "wired-" + depth),
            Indexing      = depth is { } asked ? new IndexingOptions { MaxPropertyFlattenDepth = asked } : new IndexingOptions(),
        };
        Directory.CreateDirectory(options.DataDirectory);
        var engine = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);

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

        // Two levels, so two segments: the wiring is asked for a builder more than once.
        await WriteAndFlushAsync(engine);

        var segments = engine.ListSegments();
        Assert.Equal(2, segments.Count);
        foreach (var info in segments)
        {
            using var reader = SegmentReader.Open(info.FilePath);
            Assert.NotEqual(0, reader.Groups.Length);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                var group = reader.Groups[g];
                Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(g));
                Assert.NotEqual(0, group.InvertedOffset);
                Assert.Equal(0, group.TrigramOffset);
                Assert.Equal(0, group.BloomOffset);

                Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(g), group.BlockCount, out var section));
                Assert.Equal(depth ?? IndexingOptions.DefaultMaxPropertyFlattenDepth, section.Shape.Depth);
            }
        }
    }

    /// <summary>
    /// The builders a server makes count the exception payloads they cannot read into the one
    /// figure <c>/api/diagnostics</c> reports (<c>indexMalformedExceptionPayloads</c>). A wiring
    /// that made its builders without the counters would leave the figure at zero for ever, and
    /// nothing else would notice: the rows are written and found either way.
    /// </summary>
    [Fact]
    public async Task TheServersBuilders_CountWhatTheyCannotRead_WhereDiagnosticsReadsIt()
    {
        var options = new ServerOptions { DataDirectory = Path.Combine(_dir, "counted") };
        Directory.CreateDirectory(options.DataDirectory);
        var engine = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);

        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(options))
            .AddSingleton(engine)
            .AddSingleton<ISegmentProvider>(engine)
            .AddAmetoIndexing()
            .AddAmetoQuery()
            .BuildServiceProvider();
        _disposables.Add(provider);
        var wiring = provider.GetRequiredService<IndexingWiring>();
        await wiring.StartAsync(CancellationToken.None);
        Assert.Equal(0, wiring.Counters.MalformedExceptionPayloads);

        // An exception map whose type is a number: an exception to a scan, unreadable to the index.
        var x = new ArrayBufferWriter<byte>(32);
        var xw = new MessagePackWriter(x);
        xw.WriteMapHeader(2);
        xw.Write("type"); xw.Write(42L);
        xw.Write("msg");  xw.Write("m");
        xw.Flush();

        long baseTicks = new DateTimeOffset(2026, 9, 2, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        byte[] noProperties = [0x80];
        for (int i = 0; i < 3; i++)
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("Settlement failed"),
            }, noProperties, exception: i == 1 ? x.WrittenSpan : default));
        await engine.FlushHotTierAsync();

        Assert.Single(engine.ListSegments());
        Assert.Equal(1, wiring.Counters.MalformedExceptionPayloads);
    }

    /// <summary>A few rows of each of two levels: two segments, each of one index group.</summary>
    private static async Task WriteAndFlushAsync(StorageEngine engine)
    {
        long baseTicks = new DateTimeOffset(2026, 9, 2, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        var  buf       = new ArrayBufferWriter<byte>(64);
        for (int i = 0; i < 40; i++)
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
                Level                    = i % 2 == 0 ? LogLevel.Warning : LogLevel.Information,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("Row {Row} written"),
            }, buf.WrittenSpan));
        }
        await engine.FlushHotTierAsync();
    }
}
