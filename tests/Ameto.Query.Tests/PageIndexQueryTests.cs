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

    /// <summary><see cref="PageFilterTests.Store"/> as it is, one of this class's own.</summary>
    public sealed class Store : PageFilterTests.Store;

    private Task<List<LogEvent>> RunAsync(string? filter, bool forward) =>
        QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, forward: forward);

    private static ulong[] Ids(IEnumerable<LogEvent> events) => events.Select(static e => e.Id.RawValue).ToArray();

    /// <summary>The filter language writes a number with its digits, with no exponent: 1e300 is a one and three hundred of these.</summary>
    private static string Zeros(int count) => new('0', count);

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
        // One of several values, one branch or another, the end of a value: what a page index is
        // asked as a tree (CompiledFilter.IndexDemand).
        "RequestId in ['req-00000a01', 'req-000001f4', 'req-ffffffff']", "Row in [17, 4242, 5999, 6000]", "Row in ['17', 4242]",
        "RequestId in ['REQ-00000A01']", "Path in ['/api/a', 404]", "Path in ['', '/health']", "Ok in [true, 1]", "Ok in ['true']",
        "Tags in ['beta', 'gamma']", "http.status in [500, 201]", "http.method in ['get', 'put']", "Odd in ['Infinity', 0.25, ' 5']",
        "@mt in ['cache miss for {Path}', 'no such template']", "@service in ['svc.api', 'Svc.Web']", "@l in ['Error']",
        $"@tr in ['{PageFilterTests.TraceHexOf(6)}', '{PageFilterTests.TraceHexOf(12)}']", "@x.type in ['System.TimeoutException', 'Nope']",
        "RequestId = 'req-00000a01' or RequestId = 'req-000001f4'", "Row = 4242 or RequestId = 'req-00000a01'",
        "RequestId = 'req-ffffffff' or Row = 6000", "Row = 17 or Row = 18 or Row = 19 or Row = 5000",
        "RequestId = 'req-00000a01' or contains(RequestId, 'req-000001f4')", "'req-00000a01' or 'req-000001f4'",
        "RequestId = 'req-00000a01' or Elapsed > 5990", "RequestId = 'req-00000a01' or not (Row < 5990)",
        "(Row = 4242 and Path = '/api/a') or (Row = 17 and http.status = 200)", "(Row = 4242 and Path = '/nope') or Row = 17",
        "@l = 'Error' and (Row = 4242 or Row = 2)", "@l = 'Error' and (Row = 4242 or Elapsed > 5990)",
        "(Row = 4242 or Row = 17) and (RequestId = 'req-00001092' or RequestId = 'req-zzzzzzzz')",
        "http.status = 201 or http.method = 'PUT'", "http = 'plain' or Tags = 'beta'", "Ghost = 1 or Row = 4242", "Ghost = 1 or Phantom = 2",
        "@mt = 'cache miss for {Path}' or Row = 4242", "@mt = '' or Row = 4242", "@service = 'Svc.Api' or Row = 4242",
        "has(@x) or Row = 4242", "@l = 'Fatal' or Row = 4242", $"@tr = '{PageFilterTests.TraceHexOf(6)}' or Row = 4241",
        "Row in [4242, 17] or needle", "Elapsed.ms = 4007 or Row = 17", "Wide = 9007199254740993 or Odd = 0.25",
        "endsWith(RequestId, '00000a01')", "endsWith(RequestId, 'A01')", "ci_endsWith(RequestId, 'Q-00000A01')", "endsWith(RequestId, 'zzzz')",
        "endsWith(RequestId, 'req-000001f4') or Row = 17", "endsWith(Big, 'needle')", "endsWith(Big, 'xxxxxxxxxxxxthread')",
        "endsWith(pad, 'mmmmmmmm')", "endsWith(Path, '/a')", "endsWith(Path, 'api/a')", "endsWith(Path, '404')", "endsWith(Elapsed, '007')",
        "endsWith(@mt, 'for {Path}')", "endsWith(@mt, 'ms')", "endsWith(Tags, 'eta')", "endsWith(Note, 'αβγ')", "endsWith(@x.type, 'Exception')",
        "endsWith(http.method, 'PUT') and Row > 10", "endsWith(@tr, '0006')", "endsWith(@service, 'Api')",
        // An ordering against a number: the range of a page's numbers under the property — a
        // property of numbers alone (Row, Wide, http.status), and ones that hold text beside them.
        "Row > 5990", "Row >= 5999", "Row > 5999", "Row < 3", "Row <= 0", "Row < 0", "Row > 2000 and Row < 2010", "Row >= 4242 and Row <= 4242",
        "Row > 2.5 and Row < 4.5", "Row > 5998.5", "Row < 0.5", "Row > -1 and Row < 2", "Row > 5990 or Row < 5", "Row > 5990 and Path = '/api/a'",
        "Row > 5990 or RequestId = 'req-00000a01'", "@l = 'Error' and Row > 5900", "Row > 5990 and Row < 5", "not (Row <= 5995)",
        "Wide > 9007199254740992", "Wide >= 9007199254740993", "Wide > 9007199254740993", "Wide < 9007199254740993", "Wide <= 9007199254740993",
        "Wide > 9007199254740992.5", "Wide < 9007199254740994", "Wide > 18446744073709551613", "Wide >= 18446744073709551615",
        "Wide > 18446744073709551615", "Wide < -9223372036854775807", "Wide <= -9223372036854775808", $"Wide > 1{Zeros(299)}.0", $"Wide >= 1{Zeros(300)}.0",
        $"Wide > 1{Zeros(300)}.0", "Wide > 100000000000000000000.0", "Wide < 5", "Wide <= 5", "Wide > 4.5 and Wide < 5.5", "Wide > 5 and Wide < 9007199254740993", $"Wide < -1{Zeros(300)}.0",
        "http.status > 499", "http.status >= 500 and http.method = 'GET'", "http.status < 201", "http.status > 500", "http.status <= 200",
        "Elapsed.ms > 5900", "Elapsed.ms < 100", "Elapsed.ms >= 4007 and Elapsed.ms <= 4007", "Elapsed[%] > 999999", "Elapsed[1] >= 1000000",
        "Elapsed > 5990", "Elapsed >= 5999.5", "Elapsed < 3", "Elapsed <= -1", "Elapsed > 1000000", "Elapsed >= 1000000",
        "Odd > 0.2", "Odd >= 0.25", "Odd < 0", "Odd <= 0", $"Odd > 1{Zeros(308)}.0", $"Odd < -1{Zeros(308)}.0", "Odd > 4", "Path > 400", "Path < 405", "Path >= 404",
        "Ok > 0", "Ok <= 1", "Tags > 5", "Tags < 'b'", "Ghost > 1", "Ghost <= 1 or Row >= 5999", "pad > 5", "Big < 5", "RequestId > 5",
        "Row > 5990 or Elapsed > 5990", "Row > 5990 and Elapsed > 5990", "Row < 100 and Wide > 5", "Row > 5000 and Wide <= 5",
    ];

    public static TheoryData<string> Filters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in PageFilterTests.AllFilters) data.Add(filter);
        foreach (string filter in PageFilterTests.AnyElementFilters) data.Add(filter);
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

    // What a tree is made of here: predicates the index is asked about each in its own way — a
    // value, one of several, a run of text at either end, a header field, a mark — and predicates
    // it is asked nothing about, which an "or" must then ask nothing about either.
    private static readonly string[] Leaves =
    [
        "Row = 4242", "Row = 17", "Row in [5999, 2561, 6000]", "RequestId = 'req-00000a01'", "RequestId = 'req-ffffffff'",
        "RequestId in ['req-000001f4', 'REQ-000015B4']", "endsWith(RequestId, '00000a01')", "startsWith(RequestId, 'req-00000fff')",
        "contains(RequestId, 'eq-000001f')", "RequestId like 'req-0000170%'", "Path = '/api/a'", "Path = 404", "Path in ['/health', true]",
        "http.status = 500", "http.status = 201", "http.method = 'PUT'", "Tags = 'beta'", "Odd = 0.25", "Wide = 5", "Ghost = 1",
        "@l = 'Error'", "@l in ['Fatal', 'Debug']", "@mt = 'cache miss for {Path}'", "@service = 'Svc.Api'", "has(@x)",
        $"@tr = '{PageFilterTests.TraceHexOf(6)}'", "@sp = '0000000000005003'", "needle", "'req-000015b4'", "\"cache miss for\"",
        "endsWith(Big, 'thread')", "endsWith(@mt, 'ms')", "contains(pad, 'mmmmmmmmmmmmmmmm')",
        // An ordering against a number: a range of the page's numbers.
        "Elapsed > 5900", "Elapsed < 40", "Row > 5990", "Row <= 12", "Wide > 9007199254740992", "http.status >= 500", "Ghost > 1",
        // Nothing to ask.
        "Path = null", "not (Row > 30)", "Row != 4242", "endsWith(RequestId, 'f')", "RequestId >= 'req-00001700'", "Row > '5'",
    ];

    private static string Tree(Random random, int depth)
    {
        if (depth == 0 || random.Next(4) == 0)
        {
            string leaf = Leaves[random.Next(Leaves.Length)];
            return random.Next(9) == 0 ? $"not ({leaf})" : leaf;
        }

        int    parts = 2 + random.Next(2);
        string op    = random.Next(2) == 0 ? " and " : " or ";
        var    tree  = new System.Text.StringBuilder("(");
        for (int i = 0; i < parts; i++)
        {
            if (i > 0) tree.Append(op);
            tree.Append(Tree(random, depth - 1));
        }
        return tree.Append(')').ToString();
    }

    /// <summary>
    /// Trees of "and" and "or" over those predicates, made at random from a fixed seed: whatever
    /// the tree, the pages the index leaves hold every row the evaluator matches. A tree is its
    /// own evidence when it fails — the message names it.
    /// </summary>
    [Fact]
    public async Task ATreeOfAndsAndOrsLosesNoRow()
    {
        var everything = await RunAsync(null, forward: true);
        Assert.Equal(Rows, everything.Count);

        var random = new Random(20261225);
        int asked = 0, ruledOut = 0;
        for (int n = 0; n < 400; n++)
        {
            string filter   = Tree(random, depth: 1 + n % 3);
            var    compiled = CompiledFilter.Compile(filter);
            ulong[] owed    = Ids(everything.Where(compiled.Matches));

            ulong[] forward = Ids(await RunAsync(filter, forward: true));
            Assert.True(owed.SequenceEqual(forward), $"forward: {filter}");
            if (n % 4 == 0)
            {
                Array.Reverse(owed);
                ulong[] backward = Ids(await RunAsync(filter, forward: false));
                Assert.True(owed.SequenceEqual(backward), $"backward: {filter}");
            }

            if (compiled.IndexDemand is null) continue;
            asked++;
            if (PagesLeft(filter).Count < _pages) ruledOut++;
        }

        // The trees are not all of one kind: most have something to ask, and for many of those the index rules pages out.
        Assert.True(asked >= 200, $"{asked} of 400 trees had a demand");
        Assert.True(ruledOut >= 100, $"{ruledOut} of {asked} trees with a demand had a page ruled out");
    }

    private readonly int _pages = store.Engine.ListSegments().Sum(static s => { using var r = SegmentReader.Open(s.FilePath); return r.BlockCount; });

    /// <summary>The pages the index leaves to be read for a filter, over every group of every file: each as (file, group, page).</summary>
    private HashSet<(int File, int Group, int Page)> PagesLeft(string filter)
    {
        var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), null);
        var left  = new HashSet<(int, int, int)>();
        var files = _engine.ListSegments();
        for (int f = 0; f < files.Count; f++)
        {
            using var reader = SegmentReader.Open(files[f].FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                var verdict = QueryExecutor.NarrowPages(reader, g, asked, out ulong[]? pages);
                for (int p = 0; p < reader.Groups[g].BlockCount; p++)
                {
                    bool read = verdict switch
                    {
                        QueryExecutor.GroupVerdict.Dropped => false,
                        QueryExecutor.GroupVerdict.Named   => (pages![p >> 6] & (1UL << (p & 63))) != 0,
                        _                                  => true,
                    };
                    if (read) left.Add((f, g, p));
                }
            }
        }
        return left;
    }

    // Predicates the index is asked about, each alone: a value, a text, a header field — and two it is asked nothing about.
    private static readonly string[] Alone =
    [
        "Row = 4242", "Row = 5556", "Row = 6000", "RequestId = 'req-00000a01'", "RequestId = 'req-000015b4'", "RequestId = 'req-ffffffff'",
        "Path = '/health'", "http.status = 500", "http.method = 'PUT'", "Tags = 'beta'", "Odd = 0.25", "Ghost = 1",
        "contains(RequestId, 'req-000001f4')", "endsWith(RequestId, '00000a01')", "endsWith(Big, 'needle')", "needle",
        "@l = 'Error'", "@l = 'Fatal'", "@mt = 'cache miss for {Path}'", "@service = 'Svc.Api'", "has(@x)",
        "Elapsed > 5900", "not (Row = 1)",
    ];

    /// <summary>
    /// What an "or" leaves is what its branches leave, joined; what an "and" leaves is what its
    /// parts leave, met — page for page: a page's filters answer for a value the same whoever
    /// asks. A predicate with nothing to ask leaves every page, and so does an "or" with one.
    /// </summary>
    [Fact]
    public void AnOrLeavesThePagesOfEitherBranch_AndAnAndThePagesOfBoth()
    {
        var alone = Alone.Select(PagesLeft).ToArray();
        Assert.Contains(alone, static set => set.Count == 1);
        Assert.Contains(alone, static set => set.Count == 0);
        Assert.Contains(alone, set => set.Count == _pages);

        for (int a = 0; a < Alone.Length; a++)
        {
            for (int b = 0; b < Alone.Length; b++)
            {
                var either = new HashSet<(int, int, int)>(alone[a]);
                either.UnionWith(alone[b]);
                Assert.True(either.SetEquals(PagesLeft($"{Alone[a]} or {Alone[b]}")), $"{Alone[a]} or {Alone[b]}");

                var both = new HashSet<(int, int, int)>(alone[a]);
                both.IntersectWith(alone[b]);
                Assert.True(both.SetEquals(PagesLeft($"{Alone[a]} and {Alone[b]}")), $"{Alone[a]} and {Alone[b]}");
            }
        }

        // And three deep: the pages of (a and b) or c, and of (a or b) and c.
        for (int a = 0; a < Alone.Length; a += 2)
        {
            for (int b = 1; b < Alone.Length; b += 3)
            {
                for (int c = 0; c < Alone.Length; c += 4)
                {
                    var first = new HashSet<(int, int, int)>(alone[a]);
                    first.IntersectWith(alone[b]);
                    first.UnionWith(alone[c]);
                    Assert.True(first.SetEquals(PagesLeft($"({Alone[a]} and {Alone[b]}) or {Alone[c]}")), $"({Alone[a]} and {Alone[b]}) or {Alone[c]}");

                    var second = new HashSet<(int, int, int)>(alone[a]);
                    second.UnionWith(alone[b]);
                    second.IntersectWith(alone[c]);
                    Assert.True(second.SetEquals(PagesLeft($"({Alone[a]} or {Alone[b]}) and {Alone[c]}")), $"({Alone[a]} or {Alone[b]}) and {Alone[c]}");
                }
            }
        }
    }

    /// <summary>A list leaves the pages its values leave one by one, joined; a value no page holds adds none.</summary>
    [Theory]
    [InlineData("RequestId", "'req-00000a01'", "'req-000015b4'", "'req-ffffffff'")]
    [InlineData("Row", "4242", "5556", "6000")]
    [InlineData("Row", "'17'", "4242", "17")]
    [InlineData("Path", "'/health'", "404", "true")]
    [InlineData("http.status", "500", "201", "'500'")]
    [InlineData("@l", "'Error'", "'Fatal'", "'Debug'")]
    [InlineData("@mt", "'cache miss for {Path}'", "'no such template'", "'request {Row} took {Elapsed} ms'")]
    [InlineData("@service", "'Svc.Api'", "'svc.web'", "'nope'")]
    public void AListLeavesThePagesOfItsValues(string property, string first, string second, string third)
    {
        var one   = PagesLeft($"{property} = {first}");
        var two   = PagesLeft($"{property} = {second}");
        var three = PagesLeft($"{property} = {third}");

        var owed = new HashSet<(int, int, int)>(one);
        owed.UnionWith(two);
        Assert.True(owed.SetEquals(PagesLeft($"{property} in [{first}, {second}]")), "two values");
        owed.UnionWith(three);
        Assert.True(owed.SetEquals(PagesLeft($"{property} in [{first}, {second}, {third}]")), "three values");
        Assert.True(owed.SetEquals(PagesLeft($"{property} in [{third}, {first}, {second}, {first}]")), "in another order, one twice");
        Assert.True(owed.Count < _pages || property is "@l" or "@mt" or "@service" or "Path" or "http.status", $"{owed.Count} of {_pages} pages for {property}");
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
    // One of several values, one branch or another, the end of a value: a page for each row.
    [InlineData("RequestId in ['req-00000a01', 'req-ffffffff']", 1)]
    [InlineData("RequestId in ['req-00000a01', 'req-000015b4', 'req-ffffffff']", 2)]
    [InlineData("RequestId in ['req-ffffffff', 'req-fffffffe']", 0)]
    [InlineData("RequestId = 'req-00000a01' or RequestId = 'req-ffffffff'", 1)]
    [InlineData("RequestId = 'req-ffffffff' or Row = 6000", 0)]
    [InlineData("(RequestId = 'req-00000a01' and Row = 2561) or (RequestId = 'req-000015b4' and Row = 1)", 1)]
    [InlineData("Row = 5556 and (RequestId = 'req-000015b4' or RequestId = 'req-ffffffff')", 1)]
    [InlineData("endsWith(RequestId, 'req-00000a01')", 1)]
    [InlineData("endsWith(RequestId, 'req-ffffffff')", 0)]
    [InlineData("endsWith(RequestId, 'req-00000a01') or RequestId = 'req-000015b4'", 2)]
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
    /// An ordering against a number opens the pages whose numbers may meet it. The rows are
    /// numbered in the order they were written, so the last of them lie at the end of each file:
    /// a page is opened for a row it holds, and a range is exact — no page for a filter's error.
    /// </summary>
    [Theory]
    [InlineData("Row > 5990")]
    [InlineData("Row >= 5999")]
    [InlineData("Row < 3")]
    [InlineData("Row <= 0")]
    [InlineData("Row > 5999")]
    [InlineData("Row < 0")]
    [InlineData("Row > 5990.5")]
    [InlineData("Row > 5990 and @l = 'Error'")]
    [InlineData("Wide > 100000000000000000000.0 and Row < 100")]
    public async Task AnOrderingAgainstANumberOpensThePagesOfItsNumbers(string filter)
    {
        int rows  = (await RunAsync(filter, forward: true)).Count;
        var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), null);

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
        Assert.True(rows <= 12, $"{rows} rows for {filter}");
        Assert.InRange(opened, rows == 0 ? 0 : 1, rows);
    }

    /// <summary>The same through a query: every page but the row's is ruled out, in the files of every level.</summary>
    [Fact]
    public async Task AQueryForTheLastRowByItsNumberLeavesTheOtherPagesClosed()
    {
        int pages = 0;
        foreach (var segment in _engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            pages += reader.BlockCount;
        }

        long ruledOut = QueryExecutor.PagesRuledOut, openedBefore = SegmentReader.PagesOpened;
        var rows = await RunAsync("Row >= 5999", forward: false);
        Assert.Single(rows);
        Assert.Equal(pages - 1, QueryExecutor.PagesRuledOut - ruledOut);
        Assert.Equal(1, SegmentReader.PagesOpened - openedBefore);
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
    [InlineData("Elapsed != 4500")]
    [InlineData("Elapsed > '4500'")]
    [InlineData("Elapsed > Row")]
    [InlineData("not (Elapsed > 4500)")]
    [InlineData("not (Path = '/api/a')")]
    [InlineData("not (Path = '/api/a' or Path = '/api/b')")]
    // An or with a branch the index holds nothing for: a row may match through that branch alone.
    [InlineData("RequestId = 'req-00000a01' or Elapsed != 4500")]
    [InlineData("RequestId = 'req-00000a01' or not (Row = 1)")]
    [InlineData("RequestId = 'req-00000a01' or Path = null")]
    [InlineData("RequestId in ['req-00000a01', null]")]
    [InlineData("RequestId = 'req-00000a01' or endsWith(RequestId, 'f')")]
    [InlineData("endsWith(RequestId, 'f')")]
    [InlineData("endsWith(@tr, '0006')")]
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
        await RunAsync("Elapsed != 4500", forward: true);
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
        private protected override SegmentIndexSinkFactory Sink => static () => new PageIndexBuilder(maxFlattenDepth: 0);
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
