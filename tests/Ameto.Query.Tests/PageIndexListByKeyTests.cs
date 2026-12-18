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
/// A LIST READ THROUGH A KEY, BESIDE A MAP THAT HAS THE KEY.
///
/// <para><c>P['0']</c> and <c>P.0</c> reach a list's first element as <c>P[0]</c> does
/// (<see cref="PropertyPath.TryReadPosition"/>). The index walk files a list's elements under the
/// list's own name, <c>P</c>; the bucket the path spells, <c>P.0</c>, is where a MAP with the key
/// <c>"0"</c> is filed. So once one row of a group has such a map, the group knows the bucket,
/// the list's value is not in it — and an index asked through that bucket says no page holds the
/// row that the scan returns.</para>
///
/// <para>An index of page granularity is not asked such a question
/// (<c>QueryExecutor.PageQuestions</c>). Each filter here is put to the hot tier, then to the
/// flushed segment, and both must give the rows the evaluator matches.</para>
/// </summary>
public sealed class PageIndexListByKeyTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-listbykey-" + Guid.NewGuid().ToString("N"));
    private StorageEngine? _engine;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private delegate void Value(ref MessagePackWriter w);

    private static readonly (string Row, string? Property, Value? Write)[] Rows =
    [
        ("list",    "P", static (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.Write("v"); w.Write("w"); }),
        ("map",     "P", static (ref MessagePackWriter w) => { w.WriteMapHeader(2); w.Write("0"); w.Write("x"); w.Write("1"); w.Write("v"); }),
        ("text",    "P", static (ref MessagePackWriter w) => w.Write("v")),
        ("none",    null, null),
        ("deep",    "Q", static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("Items"); w.WriteArrayHeader(1); w.Write("v"); }),
        ("deepmap", "Q", static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("Items"); w.WriteMapHeader(1); w.Write("0"); w.Write("z"); }),
    ];

    /// <summary>The filter, and the rows it is known to return — so that a case cannot pass by matching nothing in both tiers.</summary>
    public static TheoryData<string, string[]> Filters() => new()
    {
        { "P['0'] = 'v'",                  ["list"] },
        { "P.0 = 'v'",                     ["list"] },
        { "P[0] = 'v'",                    ["list"] },
        { "P['0'] = 'V'",                  ["list"] },
        { "P['0'] in ['v']",               ["list"] },
        { "P['0'] = 'v' and Row = 'list'", ["list"] },
        { "P['1'] = 'w'",                  ["list"] },
        { "P['0'] = 'x'",                  ["map"] },
        { "P['1'] = 'v'",                  ["map"] },
        { "P[0] = 'x'",                    [] },
        { "P['0'] = 'none of them'",       [] },
        { "Q.Items['0'] = 'v'",            ["deep"] },
        { "Q.Items.0 = 'v'",               ["deep"] },
        { "Q.Items[0] = 'v'",              ["deep"] },
        { "Q.Items['0'] = 'z'",            ["deepmap"] },
        { "Q.Items.0 = 'z'",               ["deepmap"] },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task AListReadThroughAKey_IsReturnedFromTheSegmentAsFromTheHotTier(string filter, string[] owed)
    {
        Directory.CreateDirectory(_dir);
        var options = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();
        var query = new QueryExecutor(_engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);

        for (int i = 0; i < Rows.Length; i++) Write(_engine, i);

        // The evaluator's word first: what the fixture is meant to hold.
        var compiled = CompiledFilter.Compile(filter);
        var hot      = await QuerySegmentFixtures.RunAsync(query, null, int.MaxValue, forward: true);
        Assert.Equal(Rows.Length, hot.Count);
        Assert.Equal(owed, hot.Where(compiled.Matches).Select(RowOf));
        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));

        await _engine.FlushHotTierAsync();

        // The premise: one segment, one group, indexed by pages — the list and the map met.
        var segment = Assert.Single(_engine.ListSegments());
        using (var reader = SegmentReader.Open(segment.FilePath))
        {
            Assert.Equal(1, reader.Groups.Length);
            Assert.Equal((uint)Rows.Length, reader.Groups[0].EventCount);
            Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(0));
        }

        Assert.Equal(owed, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)).Select(RowOf));
        string[] back = [.. owed];
        Array.Reverse(back);
        Assert.Equal(back, (await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: false)).Select(RowOf));
    }

    private static string RowOf(LogEvent ev) => (string)ev.Properties!["Row"]!;

    /// <summary>One row, a second after the one before it; every row a Warning, so a flush leaves them in one file.</summary>
    private static void Write(StorageEngine engine, int i)
    {
        var (row, property, write) = Rows[i];

        var buf = new ArrayBufferWriter<byte>(128);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(property is null ? 1 : 2);
        w.Write("Row"); w.Write(row);
        if (property is not null)
        {
            w.Write(property);
            write!(ref w);
        }
        w.Flush();

        const string Template = "row {Row}";
        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, (uint)i).RawValue,
            TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
            Level                    = LogLevel.Warning,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(Template),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("Ledger.API"),
        }, buf.WrittenSpan, Template, default));
    }
}
