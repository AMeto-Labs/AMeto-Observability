using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;

namespace Ameto.Query.Tests;

/// <summary>
/// A store whose segments are indexed by PAGES answers every query as the evaluator would.
///
/// <para>The rows and the filters are <see cref="PageFilterTests"/>' — numbers, text, lists, dotted
/// names, the header fields, trees — and the store is the same but for the index its segments get.
/// A page the index rules out is not read, so a row lost to it is a row missing from an answer
/// here: every filter is put to the store in both directions and compared with the evaluator run
/// over every row.</para>
///
/// <para>The store is written once for the class: no test here writes to it.</para>
/// </summary>
public sealed class PageIndexQueryTests(PageIndexQueryTests.Store store) : IClassFixture<PageIndexQueryTests.Store>
{
    private const int Rows = PageFilterTests.Rows;

    private readonly StorageEngine _engine = store.Engine;
    private readonly QueryExecutor _query  = store.Query;

    /// <summary><see cref="PageFilterTests.Store"/>, its segments indexed by pages.</summary>
    public sealed class Store : PageFilterTests.Store
    {
        private protected override SegmentIndexSinkFactory Sink => static (_, _) => new PageIndexBuilder();
    }

    private Task<List<LogEvent>> RunAsync(string? filter, bool forward) =>
        QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, forward: forward);

    private static ulong[] Ids(IEnumerable<LogEvent> events) => events.Select(static e => e.Id.RawValue).ToArray();

    // What the fixture's own list has little of: an identifier asked for as text, text long enough
    // to have kept grams, and equalities under trees.
    private static readonly string[] MoreFilters =
    [
        "Row = 4242", "Row = 4242 and Path = '/api/a'", "Row = '17'", "Row in [5999]", "Row = 6000",
        "RequestId = 'req-00000a01' and Row = 2561", "RequestId = 'REQ-00000A01'", "RequestId = 'req-ffffffff'",
        "contains(RequestId, 'req-000001f4')", "contains(RequestId, 'eq-00000a0')", "RequestId like 'req-0000170%'",
        "ci_contains(RequestId, 'REQ-0000000')", "startsWith(RequestId, 'req-00000fff')",
        "'req-00000a01'", "'REQ-000001F4'", "'req-zzzzzzzz'", "\"cache miss for\"", "'took'", "FAILED", "'/api/a'", "needle", "thread",
        "'ünïcödé'", "'αβγ'", "xxxxxxxxxxxxxxxxneedle", "'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'", "'zzzzzzzzzzzzzzzzzzzz'", "'qqqqqqqqqqqqqqqqqqqqq'",
        "contains(pad, 'mmmmmmmmmmmmmmmm')", "pad = 'cccccccccccccccccccccccccccccccccccccccc'", "contains(Big, 'xxxxxxxxxxxxxxxxxxxxthread')",
        "http.status = 500 and @l = 'Error'", "http.status = 201 and http.method = 'GET'", "http.method = 'put'", "http = 'plain'",
        "Tags = 'beta'", "Tags = 'alpha' and Tags = 'beta'", "Ok = 'true' and Path = 404", "Odd = 'Infinity'", "Odd = 0.25", "Odd = ' 5'",
        "Wide = 9007199254740993", "Wide = 5", "Wide = '1E+300'", "Elapsed = 1000000", "Elapsed.ms = 4007",
        "@mt = 'cache miss for {Path}' and Path = '/health'", "@mt = 'request {Row} took {Elapsed} ms' and Elapsed = 1210",
        "@service = 'Svc.Api' and RequestId = 'req-00000a01'", "@service = 'svc.web' and miss",
        $"@tr = '{PageFilterTests.TraceHexOf(6)}' and Path = '/api/a'", "@sp = '0000000000005003' and @l = 'Information'",
        "@l = 'Fatal'", "@l in ['Fatal', 'Verbose']", "@l = 'Debug' and RequestId = 'req-00000003'",
        "has(@x)", "not has(@x)", "@x.type = 'System.TimeoutException'",
    ];

    public static TheoryData<string> Filters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in PageFilterTests.AllFilters) data.Add(filter);
        foreach (string filter in MoreFilters) data.Add(filter);
        return data;
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatches_InBothDirections(string filter)
    {
        var everything = await RunAsync(null, forward: true);
        Assert.Equal(Rows, everything.Count);

        var compiled = CompiledFilter.Compile(filter);
        ulong[] owed = Ids(everything.Where(compiled.Matches));

        Assert.Equal(owed, Ids(await RunAsync(filter, forward: true)));
        Array.Reverse(owed);
        Assert.Equal(owed, Ids(await RunAsync(filter, forward: false)));
    }

    /// <summary>The premise: every group of every file has a page index, one page of it per block, and nothing else.</summary>
    [Fact]
    public void EveryGroupIsIndexedByPages()
    {
        var segments = _engine.ListSegments();
        Assert.Equal(4, segments.Count);
        foreach (var segment in segments)
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            Assert.True(reader.BlockCount >= 3, $"{reader.BlockCount} pages for {segment.EventCount} rows");
            Assert.True(reader.Groups.Length >= 1);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(g));
                Assert.Equal(0, reader.Groups[g].TrigramOffset);
                Assert.Equal(0, reader.Groups[g].BloomOffset);
                using var section = reader.RentInvertedIndexBytes(g);
                Assert.True(PageIndexSection.TryOpen(section.Span, reader.Groups[g].BlockCount, out var index));
                Assert.Equal(reader.Groups[g].BlockCount, index.Pages);
            }
        }
    }

    /// <summary>
    /// What the index is for: a row asked for by a value of its own is found by opening its page,
    /// not the file. Counted on the files themselves, since the process's counters are every
    /// class's at once.
    /// </summary>
    [Theory]
    [InlineData("RequestId = 'req-00000a01'", 1)]
    [InlineData("Row = 4242", 1)]
    [InlineData("contains(RequestId, 'req-000001f4')", 1)]
    [InlineData("'req-00000a01'", 1)]
    [InlineData("RequestId = 'req-ffffffff'", 0)]
    [InlineData("'req-zzzzzzzz'", 0)]
    public void ARowAskedForByItsOwnValueOpensItsPage(string filter, int rows)
    {
        var compiled = CompiledFilter.Compile(filter);
        var asked    = new QueryExecutor.PageQuestions(compiled, null);

        int pages = 0, opened = 0;
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                int blocks = reader.Groups[g].BlockCount;
                pages += blocks;
                var verdict = QueryExecutor.NarrowPages(reader, g, asked, out ulong[]? left);
                opened += verdict switch
                {
                    QueryExecutor.GroupVerdict.Dropped => 0,
                    QueryExecutor.GroupVerdict.Named   => left!.Sum(static w => System.Numerics.BitOperations.PopCount(w)),
                    _                                  => blocks,
                };
            }
        }

        Assert.True(pages >= 12, $"{pages} pages in the fixture");
        // The page that holds the row, and at most one more for the filters' own error.
        Assert.InRange(opened, rows, rows + 1);
    }

    /// <summary>
    /// The same through a query: the prefilter asks the page index, and the scan leaves closed the
    /// pages it ruled out. The counters are the process's, so only what this query must add to
    /// them is asserted: three files of another level dropped page by page, and in the fourth
    /// every page but the row's.
    /// </summary>
    [Fact]
    public async Task AQueryAsksThePageIndexAndLeavesTheOtherPagesClosed()
    {
        int pages = 0, most = 0;
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            pages += reader.BlockCount;
            most   = Math.Max(most, reader.BlockCount);
        }

        long ruledOut = QueryExecutor.PagesRuledOut, leftOut = SegmentReader.PagesLeftOut;
        var rows = await RunAsync("RequestId = 'req-00000a01'", forward: true);
        Assert.Single(rows);

        Assert.True(QueryExecutor.PagesRuledOut - ruledOut >= pages - 2, $"{QueryExecutor.PagesRuledOut - ruledOut} of {pages} pages ruled out");
        Assert.True(SegmentReader.PagesLeftOut - leftOut >= 1, "the row's file was read with no page left out");
    }

    /// <summary>A filter the index has nothing to ask about reads every page, and says so by leaving the group whole.</summary>
    [Theory]
    [InlineData("Elapsed > 4500")]
    [InlineData("not (Path = '/api/a')")]
    [InlineData("Path = '/api/a' or Path = '/api/b'")]
    [InlineData("endsWith(RequestId, 'f')")]
    public void AFilterWithNothingToAskLeavesEveryPage(string filter)
    {
        var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), null);
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                Assert.Equal(QueryExecutor.GroupVerdict.NoInformation, QueryExecutor.NarrowPages(reader, g, asked, out ulong[]? left));
                Assert.Null(left);
            }
        }
    }

    /// <summary>
    /// A section that cannot be believed says nothing: with one byte of it changed, the group is
    /// read whole for a filter that the sound section answers with a single page or none.
    /// </summary>
    [Fact]
    public void ADamagedSectionLeavesItsGroupToBeReadWhole()
    {
        var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile("RequestId = 'req-ffffffff'"), null);
        string dir = Path.Combine(Path.GetTempPath(), "ameto-pageindex-damaged-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = _engine.ListSegments()[0].FilePath, copy = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, copy);

            long at;
            using (var sound = SegmentReader.Open(copy))
            {
                Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(sound, 0, asked, out _));
                using var section = sound.RentInvertedIndexBytes(0);
                // Past the length and the header, inside the first page's filters.
                at = sound.Groups[0].InvertedOffset + 4 + section.Span.Length / 2;
            }

            using (var file = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Position = at;
                int was = file.ReadByte();
                file.Position = at;
                file.WriteByte((byte)(was ^ 0x04));
            }

            using var damaged = SegmentReader.Open(copy);
            Assert.Equal(QueryExecutor.GroupVerdict.NoInformation, QueryExecutor.NarrowPages(damaged, 0, asked, out ulong[]? pages));
            Assert.Null(pages);
        }
        finally
        {
            TestDataDirectory.Delete(dir);
        }
    }

    // ── The checksum: read through once, then taken on that word ─────────────────────

    private static (long Computed, long Remembered) ChecksSince((long Computed, long Remembered) then) =>
        (PageIndexChecks.Computed - then.Computed, PageIndexChecks.Remembered - then.Remembered);

    private static (long, long) ChecksNow() => (PageIndexChecks.Computed, PageIndexChecks.Remembered);

    /// <summary>Where the middle of group 0's section lies in the file: past its length and header, inside a page's filters.</summary>
    private static long MiddleOfTheSection(SegmentReader reader)
    {
        using var section = reader.RentInvertedIndexBytes(0);
        return reader.Groups[0].InvertedOffset + 4 + section.Span.Length / 2;
    }

    private static void FlipABit(string path, long at)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        file.Position = at;
        int was = file.ReadByte();
        file.Position = at;
        file.WriteByte((byte)(was ^ 0x04));
    }

    /// <summary>A clock that stands until it is moved; its timestamps are ticks.</summary>
    private sealed class StandingClock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    /// <summary>
    /// A section's checksum is over all of it, megabytes for a group, and a question reads a few
    /// bits a page: the second query of a group takes the section on the word of the first. Not
    /// so once the file under the name is another — here the same file with one bit of the
    /// section changed and a later time: it is read through, found wrong, and never taken as
    /// sound.
    /// </summary>
    [Fact]
    public void ASectionFoundSoundIsTakenOnThatWord_UntilTheFileIsAnother()
    {
        var asked  = new QueryExecutor.PageQuestions(CompiledFilter.Compile("RequestId = 'req-ffffffff'"), null);
        var checks = new PageIndexChecks();
        string dir = Path.Combine(Path.GetTempPath(), "ameto-pageindex-word-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = _engine.ListSegments()[0].FilePath, copy = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, copy);

            long at;
            var then = ChecksNow();
            using (var sound = SegmentReader.Open(copy))
            {
                Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(sound, 0, asked, out _, checks));
                Assert.Equal((1L, 0L), ChecksSince(then));
                Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(sound, 0, asked, out _, checks));
                Assert.Equal((1L, 1L), ChecksSince(then));
                at = MiddleOfTheSection(sound);
            }

            // Opened again, the same file is the same bytes.
            using (var again = SegmentReader.Open(copy))
            {
                Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(again, 0, asked, out _, checks));
                Assert.Equal((1L, 2L), ChecksSince(then));
            }

            DateTime written = File.GetLastWriteTimeUtc(copy);
            FlipABit(copy, at);
            File.SetLastWriteTimeUtc(copy, written.AddSeconds(2));

            using var damaged = SegmentReader.Open(copy);
            Assert.Equal(QueryExecutor.GroupVerdict.NoInformation, QueryExecutor.NarrowPages(damaged, 0, asked, out ulong[]? pages, checks));
            Assert.Null(pages);
            Assert.Equal(QueryExecutor.GroupVerdict.NoInformation, QueryExecutor.NarrowPages(damaged, 0, asked, out _, checks));
            // Read through both times, and found wrong both times.
            Assert.Equal((3L, 2L), ChecksSince(then));
        }
        finally
        {
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>
    /// What the word of an earlier pass costs, and for how long: bytes that change under the
    /// file's own name, length and time are believed while the proof holds
    /// (<see cref="PageIndexChecks.Holds"/>), and are read through — and found wrong — by the
    /// first query after it.
    /// </summary>
    [Fact]
    public void ASectionChangedUnderItsOwnNameAndTime_IsFoundWrongOnceTheProofIsOld()
    {
        var asked  = new QueryExecutor.PageQuestions(CompiledFilter.Compile("RequestId = 'req-ffffffff'"), null);
        var clock  = new StandingClock();
        var checks = new PageIndexChecks(clock);
        string dir = Path.Combine(Path.GetTempPath(), "ameto-pageindex-old-word-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = _engine.ListSegments()[0].FilePath, copy = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, copy);

            long at;
            using (var sound = SegmentReader.Open(copy))
            {
                Assert.Equal(QueryExecutor.GroupVerdict.Dropped, QueryExecutor.NarrowPages(sound, 0, asked, out _, checks));
                at = MiddleOfTheSection(sound);
            }

            DateTime written = File.GetLastWriteTimeUtc(copy);
            FlipABit(copy, at);
            File.SetLastWriteTimeUtc(copy, written);

            using var damaged = SegmentReader.Open(copy);
            var then = ChecksNow();
            clock.Advance(PageIndexChecks.Holds - TimeSpan.FromTicks(1));
            QueryExecutor.NarrowPages(damaged, 0, asked, out _, checks);
            Assert.Equal((0L, 1L), ChecksSince(then));

            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(QueryExecutor.GroupVerdict.NoInformation, QueryExecutor.NarrowPages(damaged, 0, asked, out ulong[]? pages, checks));
            Assert.Null(pages);
            Assert.Equal((1L, 1L), ChecksSince(then));
        }
        finally
        {
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>The executor keeps the word between its queries: the second reads no section through.</summary>
    [Fact]
    public async Task ASecondQueryReadsNoSectionThrough()
    {
        int groups = 0;
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            groups += reader.Groups.Length;
        }

        // Whatever this class's queries have not proved yet, or proved too long ago, is proved now.
        Assert.Single(await RunAsync("RequestId = 'req-00000a01'", forward: true));

        var then = ChecksNow();
        Assert.Single(await RunAsync("RequestId = 'req-00000a01'", forward: false));
        Assert.Equal((0L, (long)groups), ChecksSince(then));
    }

    /// <summary>A filter with nothing to ask reads no section through, on a first query or a later one: there is no answer to protect.</summary>
    [Fact]
    public async Task AQueryWithNothingToAskReadsNoSectionThrough()
    {
        var then = ChecksNow();
        await RunAsync("Elapsed > 4500", forward: true);
        Assert.Equal((0L, 0L), ChecksSince(then));
    }

    /// <summary>A level set alone drops the files of the other levels: each file here holds one level.</summary>
    [Fact]
    public void ALevelSetDropsTheGroupsOfOtherLevels()
    {
        var asked = new QueryExecutor.PageQuestions(
            CompiledFilter.Compile(null), [[(ClefFields.Level, LogLevel.Error.ToSeqString())]]);

        int dropped = 0, whole = 0;
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                switch (QueryExecutor.NarrowPages(reader, g, asked, out _))
                {
                    case QueryExecutor.GroupVerdict.Dropped:  dropped++; break;
                    case QueryExecutor.GroupVerdict.EveryRow: whole++; break;
                    default: Assert.Fail("a level is in every page of its file or in none"); break;
                }
            }
        }
        Assert.True(whole >= 1 && dropped >= 3, $"{whole} whole, {dropped} dropped");
    }
}

/// <summary>
/// The same rows and filters over segments indexed by a builder that flattened NOTHING: a server
/// whose <c>Indexing:MaxPropertyFlattenDepth</c> was zero when it wrote them, read by one whose
/// depth is the default.
///
/// <para>Such a section holds no bucket of a nested property and not a character of a nested
/// value. Of the buckets that is plain — the group does not know them, so nothing is asked. Of
/// the text it is not: a filter of text is under no bucket, and the absence of what the builder
/// never walked down to would read as proof that no row holds it. So a section is asked only
/// what a filter cut to the section's own depth would ask
/// (<see cref="CompiledFilter.ForIndexDepth"/>), and the rows a nested value matches are read.</para>
/// </summary>
public sealed class PageIndexShallowQueryTests(PageIndexShallowQueryTests.Store store) : IClassFixture<PageIndexShallowQueryTests.Store>
{
    private readonly StorageEngine _engine = store.Engine;
    private readonly QueryExecutor _query  = store.Query;

    /// <summary><see cref="PageFilterTests.Store"/>, its segments indexed by pages and flattened to no depth.</summary>
    public sealed class Store : PageFilterTests.Store
    {
        private protected override SegmentIndexSinkFactory Sink => static (_, _) => new PageIndexBuilder(maxFlattenDepth: 0);
    }

    // Values the fixture holds one map level down, and nowhere at the top: http → method, Elapsed → ms.
    private static readonly string[] BelowTheTop =
    [
        "GET", "'PUT'", "'get'", "http.method = 'GET'", "http.method = 'put'", "contains(http.method, 'GET')",
        "http.method like 'P%T'", "http.status = 201 and GET", "GET and @l = 'Warning'", "Elapsed.ms = 4007", "Elapsed.ms = 4007 and Row = 4007",
    ];

    public static TheoryData<string> Filters()
    {
        var data = PageIndexQueryTests.Filters();
        foreach (string filter in BelowTheTop) data.Add(filter);
        return data;
    }

    private async Task<ulong[]> IdsAsync(string? filter, bool forward) =>
        [.. (await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, forward: forward)).Select(static e => e.Id.RawValue)];

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task TheRowsAreTheOnesTheEvaluatorMatches_InBothDirections(string filter)
    {
        var everything = await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, forward: true);
        Assert.Equal(PageFilterTests.Rows, everything.Count);

        var compiled = CompiledFilter.Compile(filter);
        ulong[] owed = [.. everything.Where(compiled.Matches).Select(static e => e.Id.RawValue)];

        Assert.Equal(owed, await IdsAsync(filter, forward: true));
        Array.Reverse(owed);
        Assert.Equal(owed, await IdsAsync(filter, forward: false));
    }

    /// <summary>The premise: the sections say they hold nothing below the top, and the text asked for is in the rows.</summary>
    [Fact]
    public async Task TheSectionsHoldNothingBelowTheTop_AndTheRowsDo()
    {
        // A run that indexes every segment by pages puts its own builder, of the usual depth, in this store's place.
        if (SegmentWriter.SinkFactoryOverride is not null) return;

        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                using var section = reader.RentInvertedIndexBytes(g);
                Assert.True(PageIndexSection.TryOpen(section.Span, reader.Groups[g].BlockCount, out var index));
                Assert.Equal(0, index.Shape.Depth);
                Assert.False(index.Knows(PageIndexFormat.Bucket("http\u0001method"u8)));
                Assert.True(index.Knows(PageIndexFormat.Bucket("RequestId"u8)));
            }
        }

        Assert.NotEmpty(await IdsAsync("GET", forward: true));
        Assert.NotEmpty(await IdsAsync("'PUT'", forward: true));
        Assert.NotEmpty(await IdsAsync("Elapsed.ms = 4007", forward: true));
    }
}
