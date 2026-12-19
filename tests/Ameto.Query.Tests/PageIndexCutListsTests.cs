using System.Buffers;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// A GROUP WHOSE ROWS HAVE MORE PROPERTIES THAN ITS LISTS HOLD.
///
/// <para>A page index lists the buckets its group filed values in and the properties its rows
/// have, and both lists are bounded (<see cref="PageIndexFormat.MaxListed"/>): rows that each
/// bring a name of their own would otherwise make them as long as the group. A list that was cut
/// short says so, and of what it left out the group then says nothing. This is the class of
/// change that loses rows when it is wrong, so it is held end to end: every filter here is put to
/// the hot tier and then to the flushed file, and both must give the same rows.</para>
///
/// <para>One file of one group: more rows than a list holds, each with a property no other row
/// has. The pages opened are counted for each filter: a property the lists hold is asked of the
/// pages; one they left out, and one no row has, open every page — where a whole list would
/// have answered the second with none (<see cref="PageIndexAbsentPropertyTests"/>).</para>
/// </summary>
public sealed class PageIndexCutListsTests : IAsyncLifetime
{
    private const int Rows = PageIndexFormat.MaxListed + 3_000;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-cutlists-" + Guid.NewGuid().ToString("N"));
    private StorageEngine? _engine;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    [Fact]
    public async Task WhatACutListLeftOut_IsFound_AndAPropertyNoRowHas_IsNotDeniedByIt()
    {
        Directory.CreateDirectory(_dir);
        var options = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static () => new PageIndexBuilder();
        for (int i = 0; i < Rows; i++) Write(_engine, i);
        var query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);

        int last = Rows - 1, middle = PageIndexFormat.MaxListed + 7;
        (string Filter, int[] Owed)[] filters =
        [
            ("K0 = 'v0'", [0]),                                          // listed
            ($"K{last} = 'v{last}'", [last]),                            // left out, in the last page
            ($"K{middle} = 'v{middle}'", [middle]),                      // left out, among the first that were
            ($"K{last} = 'v0'", []),                                     // left out, and not that value
            ("Missing = 'x'", []),                                       // no row has it
            ($"K{last} = 'v{last}' and Missing = 'x'", []),
            ($"K0 = 'v0' or K{last} = 'v{last}'", [0, last]),
        ];

        var hot = new List<int[]>();
        foreach (var (filter, owed) in filters)
        {
            int[] rows = await RowsAsync(query, filter);
            Assert.Equal(owed, rows);
            hot.Add(rows);
        }

        await _engine.FlushHotTierAsync();
        var segment = Assert.Single(_engine.ListSegments());
        int pages;
        using (var reader = SegmentReader.Open(segment.FilePath))
        {
            Assert.Equal(1, reader.Groups.Length);
            pages = reader.Groups[0].BlockCount;
            Assert.True(pages > 8, "setup: the group is a few pages, so that ruling pages out shows");
            Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(0), pages, out var index));
            Assert.False(index.ListsEveryBucket, "setup: the bucket list was not cut short");
            Assert.False(index.ListsEveryName, "setup: the property list was not cut short");
            Assert.Equal(PageIndexFormat.MaxListed, index.Names);
        }

        for (int f = 0; f < filters.Length; f++)
            Assert.Equal(hot[f], await RowsAsync(query, filters[f].Filter));

        // A property the lists hold is asked of the pages: its own page is opened, and at most a
        // page or two a filter lets through by chance.
        Assert.InRange(await OpenedAsync(query, "K0 = 'v0'"), 1, 3);

        // One they left out: nothing is known of its bucket, and every page is read.
        Assert.Equal(pages, await OpenedAsync(query, $"K{last} = 'v{last}'"));

        // One no row has: a whole list rules the group out; a cut one cannot, and the group is read.
        Assert.Equal(pages, await OpenedAsync(query, "Missing = 'x'"));
    }

    private static async Task<int> OpenedAsync(QueryExecutor query, string filter)
    {
        long before = SegmentReader.PagesOpened;
        await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);
        return (int)(SegmentReader.PagesOpened - before);
    }

    private static async Task<int[]> RowsAsync(QueryExecutor query, string filter)
    {
        var events = await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);
        return [.. events.Select(static ev => Convert.ToInt32(ev.Properties!["Row"]))];
    }

    /// <summary>Row <paramref name="i"/>, a millisecond after the one before it: its number, and a property no other row has.</summary>
    private static void Write(StorageEngine engine, int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("Row");   w.Write(i);
        w.Write("K" + i); w.Write("v" + i);
        w.Flush();

        const string Template = "row {Row}";
        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, (uint)i).RawValue,
            TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerMillisecond,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(Template),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("Ledger.API"),
        }, buf.WrittenSpan, Template, default));
    }
}
