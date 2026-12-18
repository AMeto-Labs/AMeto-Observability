using System.Buffers;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// The engine's own merge, twice over: flushed files are merged into one, more flushed files into
/// another, and the two merged files into a third. The last merge is the one that moves pages
/// (<see cref="SegmentWriter.CopiesReadyPages"/>) — its sources were packed by a merge and follow
/// one another in time — and its file has to serve every row through its page index, the moved
/// pages' part of it included.
///
/// <para><c>MergeCopiesReadyPagesTests</c> and <c>MergeCopiesPageIndexTests</c> hold the writer
/// and the index to their word on files built by hand. This is the road a server takes: the
/// planner picks the sources, the engine opens them, and a query is what reads the result.</para>
/// </summary>
public sealed class MergeCopiesThroughTheEngineTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-copyengine-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private StorageEngine _engine = null!;

    public MergeCopiesThroughTheEngineTests(ITestOutputHelper o) => _out = o;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var options = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        // A group every few pages, so the moved pages of one source group go to several.
        _engine._groupPayloadBudgetBytes = 256 * 1024;
        _engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    [Fact]
    public async Task AMergeOfMergedFilesMovesTheirPages_AndEveryRowIsFoundThroughTheIndex()
    {
        // On the grid, in a bucket that is sealed: see StreamingMergeOrderTests for why.
        long old  = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        int  tmpl = _engine.TemplatePool.Intern("order {OrderId} processed");
        int  svc  = _engine.TemplatePool.Intern("Svc.Orders");

        const int Rounds = 10, PerRound = 900, Half = Rounds * PerRound, Total = 2 * Half;

        long copied = 0;
        for (int half = 0; half < 2; half++)
        {
            for (int r = 0; r < Rounds; r++)
            {
                for (int i = 0; i < PerRound; i++)
                {
                    int n = half * Half + r * PerRound + i;
                    Assert.True(_engine.TryWrite(new LogEventHeader
                    {
                        TimestampUtcTicks        = old + n * TimeSpan.TicksPerSecond,
                        Level                    = LogLevel.Information,
                        MessageTemplatePoolIndex = tmpl,
                        ServiceNamePoolIndex     = svc,
                    }, Props(n)));
                }
                await _engine.FlushHotTierAsync();
            }

            // The first time round the flushed files become one. The second time the new ones
            // become another, and then the two are merged: every pass that finds work is taken.
            long before = SegmentWriter.PagesCopied;
            int  passes = 0;
            while (await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None)) passes++;
            copied = SegmentWriter.PagesCopied - before;
            _out.WriteLine($"half {half}: {passes} merge(s), {copied} page(s) moved, {_engine.ListSegments().Count} file(s)");
        }

        var merged = _engine.ListSegments().Single();
        Assert.Equal((uint)Total, merged.EventCount);

        using (var reader = SegmentReader.Open(merged.FilePath))
        {
            _out.WriteLine($"{reader.BlockCount} pages in {reader.Groups.Length} groups");
            Assert.True(reader.PackedHard);
            Assert.True(reader.Groups.Length >= 6, $"only {reader.Groups.Length} group(s)");
            Assert.True(copied >= 40, $"{copied} of {reader.BlockCount} pages were moved: the merge of the two merged files was meant to move most of them");

            // Every group's section is a page index of exactly its pages.
            for (int g = 0; g < reader.Groups.Length; g++)
                Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(g), reader.Groups[g].BlockCount, out _),
                            $"group {g} has no page index of its {reader.Groups[g].BlockCount} pages");
        }

        var query = new QueryExecutor(_engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);

        Assert.Equal(Total, (await RunAsync(query, null, Total + 10)).Count);

        // One value from every part of the file, each in exactly one page: found, and found by the
        // index — the pages that do not hold it are not opened.
        long leftOut = SegmentReader.PagesLeftOut;
        for (int n = 0; n < Total; n += 137)
            Assert.True((await RunAsync(query, $"OrderId = 'order-{n}'", 10)).Count == 1,
                        $"order-{n} is unreachable through the merged file's index");
        Assert.True(SegmentReader.PagesLeftOut > leftOut, "no page was left closed: the index was not what answered");

        // A value in every page, a text inside one value, and a value in no row.
        Assert.Equal(Enumerable.Range(0, Total).Count(static i => i % 40 == 7), (await RunAsync(query, "Customer = 'cust-7'", Total)).Count);
        Assert.Single(await RunAsync(query, "'order-4242'", 10));
        Assert.Empty(await RunAsync(query, $"OrderId = 'order-{Total}'", 10));
    }

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(384);
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(3);
        w.Write("OrderId");  w.Write("order-" + i);          // unique per event
        w.Write("Customer"); w.Write("cust-" + (i % 40));    // in every page
        w.Write("pad");      w.Write(new string((char)('a' + i % 26), 220));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static async Task<List<LogEvent>> RunAsync(QueryExecutor q, string? filter, int count)
    {
        var res = new List<LogEvent>();
        await foreach (var ev in q.ExecuteAsync(new QueryRequest
        {
            Filter = filter, Count = count, Direction = QueryDirection.Backward,
        }))
        {
            res.Add(ev);
            if (res.Count >= count) break;
        }
        return res;
    }
}
