using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>What becomes of the segment files: at a start, on a merge, when the file system refuses something, and when their term is over.</summary>
public sealed partial class SpanSegmentStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-span-store-").FullName;
    private readonly ManualTimeProvider    _clock  = new();
    private readonly Lines                 _log    = new();
    private readonly List<SpanSegmentStore> _stores = [];
    private readonly RandomSpans           _random = new(1);
    private UnreadableRegionLog _unreadable = new();

    public SpanSegmentStoreTests() => _clock.Advance(TimeSpan.FromHours(12));

    public void Dispose()
    {
        foreach (var store in _stores) store.Dispose();
        foreach (string copy in _copies) TestDataDirectory.Delete(copy);
        TestDataDirectory.Delete(_dir);
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private sealed class Lines : ILogger
    {
        public readonly List<(LogLevel Level, string Text)> Said = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? fault, Func<TState, Exception?, string> format)
        {
            lock (Said) Said.Add((level, format(state, fault)));
        }

        public string[] Above(LogLevel level)
        {
            lock (Said) return [.. Said.Where(l => l.Level > level).Select(static l => l.Text)];
        }
    }

    private const long Minute = 60_000_000_000;

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000;

    /// <summary>A store as a start of the server makes it: over what the directory has, knowing nothing.</summary>
    private SpanSegmentStore Start(bool load = true, Action<SpanSegmentStore>? before = null, CancellationToken stopping = default, TimeProvider? clock = null)
    {
        _unreadable = new();
        var store = new SpanSegmentStore(_dir, pools: null, _unreadable, _log, clock ?? _clock, stopping) { Soon = TimeSpan.Zero, IsNeeded = name => name == _needed };
        _stores.Add(store);
        before?.Invoke(store);
        if (load) store.Load();
        return store;
    }

    /// <summary>
    /// The process ends when a merge has its file, before that is listed and its sources go: the next one
    /// finds the directory so. The names that are new in it.
    /// </summary>
    private string[] MergeAndStop(SpanSegmentStore store)
    {
        string[] before = OnDisk();
        store.MergedForTest = static () => throw new InvalidOperationException("the process ends here");
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        return [.. OnDisk().Except(before)];
    }

    private readonly List<string> _copies = [];

    /// <summary>What the next start finds if the process ends now: over a copy, so that this one can go on.</summary>
    private SpanSegmentStore StartOverACopy()
    {
        string copy = Directory.CreateTempSubdirectory("ameto-span-store-copy-").FullName;
        _copies.Add(copy);
        foreach (string path in Directory.GetFiles(_dir)) File.Copy(path, Path.Combine(copy, Path.GetFileName(path)));
        var store = new SpanSegmentStore(copy, pools: null, new UnreadableRegionLog(), _log, _clock) { Soon = TimeSpan.Zero };
        _stores.Add(store);
        store.Load();
        Assert.Equal(store.Files.Length, Directory.GetFiles(copy).Length);
        return store;
    }

    private List<SpanRecord> Flush(SpanSegmentStore store, int traces = 10, long? at = null)
    {
        var spans = _random.Next(traces, at ?? Now - 5 * Minute, 60);
        store.Add(store.Write(spans.InMemory()));
        return spans;
    }

    private static void AssertHas(SpanSegmentStore store, params IEnumerable<SpanRecord>[] flushes)
    {
        var list = store.Hold();
        try { Assert.Equal(SpanSegmentTests.Texts(flushes.SelectMany(static f => f)), SpanSegmentTests.Texts(list.Files.SelectMany(SpanSegmentTests.SpansOf))); }
        finally { list.LetGo(); }
    }

    private string[] OnDisk(string pattern = "*") => [.. Directory.GetFiles(_dir, pattern, SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_dir, p).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static string[] Names(SpanSegmentStore store) => [.. store.Files.Select(static f => f.Name)];

    /// <summary>A file as a build before this format left it: the start of its header, which every version shares, and whatever else.</summary>
    private string Earlier(string name, ushort version = 3)
    {
        byte[] bytes = new byte[200];
        Random.Shared.NextBytes(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, SegmentFormat.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), version);
        File.WriteAllBytes(Path.Combine(_dir, name), bytes);
        return name;
    }

    private static readonly BackgroundRewriteGate Gate = new();

    // ── Files that are written ───────────────────────────────────────

    [Fact]
    public void A_flush_has_its_file_whole_and_under_its_name_before_anybody_is_told_of_it()
    {
        var store = Start();
        var spans = _random.Next(20, Now - 10 * Minute, 60);
        var file  = store.Write(spans.InMemory());
        Assert.Empty(store.Files);
        Assert.Equal([file.Name], OnDisk());
        Assert.True(SegmentFormat.TryParseName(file.Name, out var said));
        Assert.Equal((file.Facts.Starts.From, file.Facts.Starts.To, file.Facts.Spans, _clock.GetUtcNow().ToUnixTimeMilliseconds()), (said.Starts.From, said.Starts.To, said.Spans, said.NamedAt));
        Assert.Equal(Now, file.Facts.Written);

        store.Add(file);
        AssertHas(store, spans);
        AssertHas(Start(), spans);
        Assert.Empty(_log.Above(LogLevel.Information));
    }

    [Fact]
    public void A_name_that_a_power_loss_could_take_back_is_said()
    {
        var store = Start();
        store.NameFile = static (file, path) =>
        {
            Assert.True(file.MoveTo(path));
            return false;                                       // the directory could not be synced
        };
        var spans = Flush(store);
        Assert.Contains("could not be written through", Assert.Single(_log.Above(LogLevel.Information)));
        AssertHas(store, spans);
    }

    [Fact]
    public void The_latest_file_is_the_first_however_they_came()
    {
        var store = Start();
        long[] at = [Now - 50 * Minute, Now - 10 * Minute, Now - 90 * Minute, Now - 30 * Minute];
        foreach (long begin in at) Flush(store, at: begin);
        store.Add(store.Write(_random.Next(5, Now - 200 * Minute, 60).Concat(_random.Next(5, Now - 20 * Minute, 60)).InMemory()));      // by its last span
        Assert.Equal(store.Files.OrderByDescending(static f => f.Facts.Starts.To).Select(static f => f.Name), Names(store));
        string[] names = Names(store);
        Assert.Equal(names, Names(Start()));
    }

    [Fact]
    public void What_is_known_of_older_files_is_kept_while_their_spans_are_the_same()
    {
        var store = Start();
        for (int i = 0; i < 4; i++) Flush(store);
        var known = Older();
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Same(known, Older());
        Flush(store);
        Assert.NotSame(known, Older());

        OlderParts Older()
        {
            var list = store.Hold();
            try { return list.Older; }
            finally { list.LetGo(); }
        }
    }

    [Fact]
    public void A_file_that_cannot_be_written_leaves_nothing_behind()
    {
        var store = Start();
        store.WritingForTest = static path => File.WriteAllText(path, "somebody else's");
        Assert.ThrowsAny<IOException>(() => store.Write(_random.Next(5, Now, 60).InMemory()));
        Assert.Empty(OnDisk());
        Assert.Empty(store.Files);
    }

    [Fact]
    public void Files_nobody_finished_are_deleted_at_a_start()
    {
        foreach (string name in new[] { $"spans-{Guid.NewGuid():N}.tmp", "spans-1-2-3-ab12cd34.stats.tmp", "spans-1-2-3-ab12cd34.tix.tmp", "spans-merge-ab12cd34.trc.mrg.tmp" })
            File.WriteAllText(Path.Combine(_dir, name), "half of it");
        File.WriteAllText(Path.Combine(_dir, "spans.wal"), "the log");
        File.WriteAllText(Path.Combine(_dir, "spans.wal.upgrade.tmp"), "the log's own");
        Start(load: false);
        Assert.Equal(["spans.wal", "spans.wal.upgrade.tmp"], OnDisk());
    }

    /// <summary>They are in nobody's way: that they cannot be looked for is no reason for a server not to start.</summary>
    [Fact]
    public void A_start_that_cannot_look_for_them_is_one_all_the_same()
    {
        string gone = Path.Combine(_dir, "gone");
        var store = new SpanSegmentStore(gone, pools: null, _unreadable, _log, _clock);
        _stores.Add(store);
        Assert.Contains("nobody finished writing", Assert.Single(_log.Above(LogLevel.Information)));
        store.Load();
        Assert.Equal(1, _unreadable.Count);                      // that there may be segments nobody finds is another matter
    }

    // ── Reads hold what they read ────────────────────────────────────

    [Fact]
    public void Who_holds_the_files_reads_them_to_the_end_whatever_becomes_of_them()
    {
        var store = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToArray();
        var list  = store.Hold();
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(1, store.DeleteBefore(Now));
        Assert.Empty(OnDisk());
        Assert.Empty(store.Files);
        Assert.Equal(SpanSegmentTests.Texts(flushes.SelectMany(static f => f)), SpanSegmentTests.Texts(list.Files.SelectMany(SpanSegmentTests.SpansOf)));

        var file = list.Files[0];
        list.LetGo();
        Assert.False(list.TryHold());
        Assert.False(file.TryHold());                           // closed: nobody has it any more
    }

    [Fact]
    public async Task Whatever_goes_on_a_read_has_every_span_of_its_moment_once()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 60).Select(_ => _random.Next(4, Now - 5 * Minute, 30)).ToArray();
        int added   = 0;
        using var done = new CancellationTokenSource();
        var merging = Task.Run(() => { while (!done.IsCancellationRequested) store.Merge(Gate, CancellationToken.None); });
        var reading = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            int reads = 0;
            while (!done.IsCancellationRequested || reads == 0)
            {
                int before = Volatile.Read(ref added);
                var list   = store.Hold();
                int after  = Volatile.Read(ref added);
                try
                {
                    var    read = SpanSegmentTests.Texts(list.Files.SelectMany(SpanSegmentTests.SpansOf));
                    bool whole  = false;
                    for (int n = before; n <= after + 1 && n <= flushes.Length && !whole; n++)      // the one just added may not be counted yet
                        whole = read.AsSpan().SequenceEqual(SpanSegmentTests.Texts(flushes.Take(n).SelectMany(static f => f)));
                    Assert.True(whole, $"from {before} to {after} flushes, {read.Length} spans");
                }
                finally { list.LetGo(); }
                reads++;
            }
        })).ToArray();
        foreach (var spans in flushes)
        {
            store.Add(store.Write(spans.InMemory()));
            Volatile.Write(ref added, added + 1);
            await Task.Delay(5);
        }
        done.Cancel();
        await Task.WhenAll([merging, .. reading]);
        store.Merge(Gate, CancellationToken.None);
        AssertHas(store, flushes);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());
        Assert.InRange(store.Files.Length, 1, 6);
    }

    // ── Merging ──────────────────────────────────────────────────────

    private static string Plan(long now, params (long Spans, long Last)[] files) => Plan(now, Array.ConvertAll(files, static f => new MergeFile(f.Spans, f.Last)));

    private static string Plan(long now, params MergeFile[] files) => string.Join(' ', MergePlan.Next(files, now));

    [Fact]
    public void Files_are_merged_when_each_gains_by_it()
    {
        const long day = 24 * 60 * Minute, noon = 200 * day + 12 * 60 * Minute;
        long[] sizes = [27_000, 27_000, 27_000];
        Assert.Equal("", Plan(noon, [.. sizes.Select(static s => (s, noon))]));                                          // three are too few in a day that goes on
        Assert.Equal("0 1 2 3", Plan(noon, (27_000, noon), (27_000, noon), (27_000, noon), (27_000, noon)));
        Assert.Equal("1 3 0 2", Plan(noon, (30_000, noon), (100, noon), (30_000, noon), (200, noon)));                   // the smallest first
        Assert.Equal("", Plan(noon, (90_100, noon), (30_000, noon), (30_000, noon), (30_000, noon)));                    // the three do not double the large one
        Assert.Equal("1 2 3 0", Plan(noon, (90_000, noon), (30_000, noon), (30_000, noon), (30_000, noon)));
        Assert.Equal("1 2 3 4", Plan(noon, (500_000, noon), (30_000, noon), (30_000, noon), (30_000, noon), (30_000, noon)));
        Assert.Equal("0 1", Plan(noon, (400_000, noon), (400_000, noon), (400_000, noon), (400_000, noon)));             // four of these will never fit into one: two are enough
        Assert.Equal("0 1 2", Plan(noon, (270_000, noon), (270_000, noon), (270_000, noon)));
        Assert.Equal("", Plan(noon, (260_000, noon), (260_000, noon), (260_000, noon)));
        Assert.Equal("", Plan(noon, (27_000, noon), (27_000, noon), (1_040_000, noon)));                                 // of the small ones they do
        Assert.Equal(16, MergePlan.Next([.. Enumerable.Repeat(new MergeFile(1_000, noon), 40)], noon).Count);
        Assert.Equal(10, MergePlan.Next([.. Enumerable.Repeat(new MergeFile(100_000, noon), 40)], noon).Count);          // and no more than a million together
        Assert.Equal("", Plan(noon, (MergePlan.MostSpans + 1, noon), (MergePlan.MostSpans + 1, noon)));
    }

    [Fact]
    public void Files_with_more_cut_traces_or_calls_than_there_is_room_for_are_not_merged()
    {
        const long day = 24 * 60 * Minute, noon = 200 * day + 12 * 60 * Minute, half = MergePlan.MostOutlines / 2;
        Assert.Equal(MergePlan.MostOutlines, MergePlan.MostLateCalls);
        foreach (bool calls in new[] { false, true })
        {
            Assert.Equal("0 1 2 3", Plan(noon, With(half / 2), With(half / 2), With(half / 2), With(half / 2)));
            Assert.Equal("0 1 2 4", Plan(noon, With(half / 2), With(half / 2), With(half / 2), With(half / 2 + 1), With(half / 2)));
            Assert.Equal("1 2 3 4", Plan(noon, With(half + 1), With(0), With(1), With(2), With(3)));                     // what has too many alone does not keep the others apart
            Assert.Equal("", Plan(noon, With(half + 1), With(half + 1), With(half + 1), With(0), With(1), With(2)));     // nor does it make fewer of them enough
            Assert.Equal("0 1", Plan(300 * day, With(half), With(half)));
            Assert.Equal("", Plan(300 * day, With(half + 1), With(0)));

            // Three are too few in a day that goes on, unless a fourth like them would never fit.
            Assert.Equal("", Plan(noon, With(half / 2), With(half / 2), With(half / 2)));
            Assert.Equal("", Plan(noon, With(half / 2), With(half / 2), With(half / 2), With(half / 2 + 1)));
            Assert.Equal("0 1 2", Plan(noon, With(half / 2), With(half / 2), With(half / 2 + 1)));
            Assert.Equal("0 1", Plan(noon, With(half), With(half), With(half)));
            Assert.Equal("", Plan(noon, With(half), With(half) with { Spans = 27_001 }));                                // the smaller is not as much again as the larger

            MergeFile With(long count) => new(27_000, noon, calls ? 0 : count, calls ? count : 0);
        }
    }

    /// <summary>As many traces go on in every flush as it has spans for, over a day. Each merge has the outline of a trace once, whatever it is made of.</summary>
    [Theory]
    [InlineData(50_000, 50_000)]
    [InlineData(50_000, 40_000)]
    [InlineData(27_000, 27_000)]
    [InlineData(27_000, 1_000)]
    [InlineData(27_000, 0)]
    public void Files_stay_few_however_many_traces_go_on_from_one_to_the_next(long spans, long outlines)
    {
        const long day = 24 * 60 * Minute, noon = 200 * day + 12 * 60 * Minute, flushes = 200;
        var  files   = new List<MergeFile>();
        long written = 0;
        int  most    = 0;
        for (int f = 0; f < flushes; f++)
        {
            files.Add(new MergeFile(spans, noon, outlines));
            while (MergePlan.Next(files, noon) is { Count: > 0 } its)
            {
                long sum = its.Sum(i => files[i].Spans);
                written += sum;
                files = [.. files.Where((_, i) => !its.Contains(i)), new MergeFile(sum, noon, outlines)];
            }
            most = Math.Max(most, files.Count);
        }
        Assert.InRange(most, 1, 15);
        Assert.InRange(written / (double)(spans * flushes), 2, 4);             // so often each span was written once more
    }

    [Fact]
    public void Files_of_a_day_that_is_over_are_brought_together_for_good()
    {
        const long hour = 60 * Minute, day = 24 * hour, yesterday = 200 * day + 10 * hour;
        (long, long)[] two = [(27_000, yesterday), (50_000, yesterday)];
        Assert.Equal("", Plan(201 * day + hour - 1, two));                                                              // the last flush of the day may be on its way
        Assert.Equal("0 1", Plan(201 * day + hour, two));
        Assert.Equal("0 1", Plan(300 * day, (100_000, yesterday), (800_000, yesterday)));
        Assert.Equal("", Plan(300 * day, (99_000, yesterday), (800_000, yesterday)));                                    // not written again for so little
        Assert.Equal("0 1", Plan(300 * day, (200, yesterday), (300, yesterday), (800_000, yesterday)));
        Assert.Equal("", Plan(300 * day, (27_000, yesterday), (27_000, yesterday + day)));                               // of one day only
        Assert.Equal("1 2", Plan(300 * day, (27_000, yesterday + day), (27_000, yesterday), (27_000, yesterday)));       // the oldest day first ...
        Assert.Equal("0 1", Plan(300 * day, (27_000, -1), (27_000, -day), (27_000, 0)));                                 // ... those before 1970 too
        Assert.Equal("", Plan(300 * day, (27_000, 0), (27_000, -1)));
        Assert.Equal("", Plan(300 * day, (27_000, long.MinValue), (27_000, long.MaxValue)));
        Assert.Empty(MergePlan.Next([], 300 * day));
    }

    [Fact]
    public void Over_a_day_of_flushes_a_span_is_written_again_a_few_times_only()
    {
        const long day = 24 * 60 * Minute;
        var  files   = new List<MergeFile>();
        long flushed = 0, written = 0;
        for (long now = 200 * day; now < 201 * day + 120 * Minute; now += 10 * Minute)
        {
            if (now < 201 * day)
            {
                files.Add(new(27_000, now));
                flushed += 27_000;
            }
            if (now % (60 * Minute) != 0) continue;
            while (MergePlan.Next(files, now) is { Count: > 0 } chosen)
            {
                long sum = chosen.Sum(i => files[i].Spans), last = chosen.Max(i => files[i].TermFrom);
                Assert.InRange(sum, 1, MergePlan.MostSpans);
                foreach (int i in chosen.OrderDescending()) files.RemoveAt(i);
                files.Add(new(sum, last));
                written += sum;
            }
            Assert.InRange(files.Count, 0, 16);
        }
        Assert.Equal(flushed, files.Sum(static f => f.Spans));
        Assert.InRange(files.Count, 4, 6);                                      // 3.9 million spans, a million at the most in each
        Assert.InRange((double)written / flushed, 1, 2.5);
    }

    [Fact]
    public void Merged_files_have_all_spans_and_their_sources_are_gone()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 7).Select(_ => Flush(store)).ToArray();
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Single(store.Files);
        AssertHas(store, flushes);
        Assert.Equal(Names(store), OnDisk());
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        AssertHas(Start(), flushes);
        Assert.Empty(_log.Above(LogLevel.Information));
    }

    /// <summary>The span log looks for a file by its name until it has let go of the spans that are in it. The others are merged meanwhile, and it joins them after.</summary>
    [Fact]
    public void A_file_that_is_looked_for_by_its_name_is_not_merged()
    {
        var store = Start();
        SpanRecord[][] flushes = [.. Enumerable.Range(0, 5).Select(i => Flush(store, at: Now - (50 - i) * Minute).ToArray())];
        _needed = store.Files[2].Name;
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(2, store.Files.Length);
        Assert.Contains(store.Files, file => file.Name == _needed);
        AssertHas(store, flushes);
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));

        _needed = null;
        for (int i = 0; i < 3; i++) flushes = [.. flushes, [.. Flush(store, at: Now - (20 - i) * Minute)]];
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.True(store.Files.Length < 3, $"{store.Files.Length} files are left");
        AssertHas(store, flushes);
    }

    private string? _needed;

    [Fact]
    public void A_stop_between_a_merge_and_the_deletion_of_its_sources_leaves_no_span_twice()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToArray();
        var last    = store.Files;
        Assert.Single(MergeAndStop(store));
        Assert.Equal(6, OnDisk().Length);

        var next = Start();
        Assert.Single(next.Files);
        Assert.DoesNotContain(next.Files[0].Name, last.Select(static f => f.Name));
        AssertHas(next, flushes);
        Assert.Equal(Names(next), OnDisk());
        Assert.Equal(0, _unreadable.Count);
    }

    /// <summary>The files a merged one stands for are deleted before it is merged itself, or it would not be known that they are there still: whoever stops the server is not kept waiting for that.</summary>
    [Fact]
    public void Nothing_is_merged_by_a_store_that_stopped_before_it_had_tidied_up()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToList();
        Assert.Single(MergeAndStop(store));
        store = Start(stopping: new CancellationToken(canceled: true));
        for (int i = 0; i < 5; i++) flushes.Add(Flush(store, at: Now - 5 * Minute));
        Assert.Equal((6, 11), (store.Files.Length, OnDisk().Length));
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        AssertHas(store, [.. flushes]);
        store = Start();
        AssertHas(store, [.. flushes]);
        Assert.Equal((6, 6), (store.Files.Length, OnDisk().Length));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        AssertHas(Start(), [.. flushes]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_source_that_cannot_be_deleted_is_not_read_twice_and_goes_in_the_end(bool memory)
    {
        var  store   = Start();
        var  flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToList();
        string kept  = store.Files[2].Name;
        bool   held  = true;
        Refuse(store);
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal([.. Names(store).Append(kept).Order(StringComparer.Ordinal)], OnDisk());
        AssertHas(store, [.. flushes]);

        // A merge of the merged file: the one source is there still, and must not be read after the next start either.
        for (int i = 0; i < 8; i++) flushes.Add(Flush(store));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Contains(kept, Assert.Single(store.Files).Replaces);
        var next = Start(before: Refuse);
        AssertHas(next, [.. flushes]);
        Assert.Contains(kept, OnDisk());

        held = false;
        next.Retry();
        Assert.Contains(kept, OnDisk());                        // not due yet
        _clock.Advance(TimeSpan.FromSeconds(10));
        next.Retry();
        Assert.Equal(Names(next), OnDisk());
        Assert.Null(next.NextRetry());
        AssertHas(next, [.. flushes]);

        void Refuse(SpanSegmentStore of) => of.DeleteFile = path =>
        {
            if (held && Path.GetFileName(path) == kept) throw memory ? new OutOfMemoryException() : new IOException("in use");
            File.Delete(path);
        };
    }

    [Fact]
    public void What_is_refused_is_asked_again_later_and_later_and_said_once()
    {
        var store = Start();
        Flush(store);
        string name = store.Files[0].Name;
        int asked   = 0;
        store.DeleteFile = _ =>
        {
            asked++;
            throw new UnauthorizedAccessException("in use");
        };
        Assert.Equal(0, store.DeleteBefore(Now));
        Assert.Empty(store.Files);                              // not read any more, whether it is there or not
        foreach (int seconds in new[] { 10, 20, 40, 80, 160, 320, 600, 600, 600 })
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), store.NextRetry() - _clock.GetUtcNow());
            _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            store.Retry();
            _clock.Advance(TimeSpan.FromSeconds(1));
            store.Retry();
        }
        Assert.Equal(10, asked);
        Assert.Contains(name, Assert.Single(_log.Above(LogLevel.Information)));
    }

    [Fact]
    public void A_damaged_file_is_left_out_of_merges_and_read_as_far_as_it_goes()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToArray();
        string damaged = store.Files[1].Name;
        Damage(damaged, store.Files[1].Pages[0].Offset + 100);
        store = Start();                                                        // it opens: what it is opened by is sound
        Assert.Equal(5, store.Files.Length);
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(2, store.Files.Length);
        Assert.Contains(damaged, Names(store));
        Assert.Contains(damaged, OnDisk());
        Assert.Contains(damaged, Assert.Single(_log.Above(LogLevel.Information)));
        for (int i = 0; i < 4; i++) Flush(store);
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Contains(damaged, Names(store));
        Assert.Single(_log.Above(LogLevel.Information));                        // and said once
        Assert.False(store.IsShort);

        // Nor is it tried again when it would be another file's turn.
        _clock.Advance(TimeSpan.FromHours(1));
        for (int i = 0; i < 4; i++) Flush(store);
        int asked = 0;
        store.Files.Single(f => f.Name == damaged).ReadingForTest = _ => asked++;
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((2, 0), (store.Files.Length, asked));
    }

    private void Damage(string name, long at)
    {
        using var file = File.Open(Path.Combine(_dir, name), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        file.Position = at;
        int was = file.ReadByte();
        file.Position = at;
        file.WriteByte((byte)(was ^ 1));
    }

    [Fact]
    public async Task A_merge_waits_for_its_turn()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();
        var gate    = new BackgroundRewriteGate();
        Task<int> merging;
        using (gate.Enter())
        {
            merging = Task.Run(() => store.Merge(gate, CancellationToken.None));
            Assert.False(merging.Wait(300));
            Assert.Equal(4, store.Files.Length);
        }
        Assert.Equal(1, await merging);
        AssertHas(store, flushes);
    }

    /// <summary>
    /// The time in a file's name is all that is known of it when it does not open: the sources of a merged file are those that were named before it, or no more than a day after it. The clock
    /// may have leapt while they were written, and have been set right since.
    /// </summary>
    [Fact]
    public void A_merged_file_is_named_no_earlier_than_its_sources()
    {
        var clock = new SetClock(_clock);
        var store = Start(clock: clock);
        store.WritingForTest = _ => clock.By += TimeSpan.FromHours(25);
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();
        store.WritingForTest = null;
        SegmentName[] sources = [.. store.Files.Select(static f => NameOf(f))];
        clock.By = TimeSpan.Zero;
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        var file = Assert.Single(store.Files);
        Assert.Equal((sources.Max(static s => s.NamedAt), 25 * 3_600_000), (NameOf(file).NamedAt, NameOf(file).NamedAt - file.Facts.Generation));
        Assert.All(sources, source => Assert.True(NameOf(file).MayBeMadeOf(in source)));
        AssertHas(store, flushes);

        static SegmentName NameOf(SpanSegment file)
        {
            Assert.True(SegmentFormat.TryParseName(file.Name, out var said));
            return said;
        }
    }

    [Fact]
    public void A_file_that_cannot_be_read_just_now_is_let_be_by_the_merges_for_an_hour()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToArray();
        var away    = store.Files[3];
        int asked   = 0;
        away.ReadingForTest = _ =>
        {
            asked++;
            throw new IOException("the disk is away");
        };
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((2, 1), (store.Files.Length, asked));
        Assert.False(away.IsDamaged);

        for (int i = 0; i < 4; i++) flushes = [.. flushes, Flush(store)];
        asked = 0;                                              // the flushes have looked into it
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(0, asked);
        Assert.Contains(away, store.Files);

        away.ReadingForTest = null;
        AssertHas(store, flushes);
        _clock.Advance(TimeSpan.FromHours(1));
        for (int i = 0; i < 4; i++) flushes = [.. flushes, Flush(store)];
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.DoesNotContain(away, store.Files);
        AssertHas(store, flushes);
    }

    /// <summary>
    /// Something about some files that no merge gets over, whatever it is. It is said, once, and the others are
    /// merged all the same: or the files of all days to come would stay as they are for its sake.
    /// </summary>
    [Fact]
    public void Files_that_cannot_be_merged_do_not_keep_the_others_from_it()
    {
        var store = Start();
        var old   = Enumerable.Range(0, 3).Select(_ => Flush(store, at: Now - 2 * 24 * 60 * Minute)).ToList();
        string[] sources = Names(store);
        var others = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToList();
        int tried  = 0;
        store.WritingForTest = _ => { if (++tried == 1) throw new InvalidOperationException("something about them"); };
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((2, 4), (tried, store.Files.Length));
        Assert.All(sources, name => Assert.Contains(name, Names(store)));
        string said = Assert.Single(_log.Above(LogLevel.Information));
        Assert.All(sources, name => Assert.Contains(name, said));
        AssertHas(store, [.. old, .. others]);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());

        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((2, 1), (tried, _log.Above(LogLevel.Information).Length));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((3, 2), (tried, store.Files.Length));
        AssertHas(store, [.. old, .. others]);
    }

    /// <summary>A clock that somebody sets.</summary>
    private sealed class SetClock(TimeProvider clock) : TimeProvider
    {
        public TimeSpan By;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow() + By;
    }

    [Fact]
    public void What_is_let_be_for_a_time_is_not_let_be_for_longer_when_the_clock_is_set_back()
    {
        var clock   = new SetClock(_clock);
        var store   = Start(clock: clock);
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToList();
        foreach (var fault in new Exception[] { new InvalidOperationException("about them"), new IOException("the disk is full") })
        {
            store.WritingForTest = _ => throw fault;
            Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
            store.WritingForTest = null;
            Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
            clock.By -= TimeSpan.FromDays(400);
        }
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        AssertHas(store, [.. flushes]);

        // Nor is a file that does not open.
        bool back = false;
        string name = Assert.Single(store.Files).Name;
        store = Start(clock: clock, before: s => s.OpenFile = path => back ? SpanSegment.Open(path) : throw new IOException("in use"));
        store.Retry();
        Assert.Empty(store.Files);
        back = true;
        store.Retry();
        Assert.Empty(store.Files);                              // not due
        clock.By -= TimeSpan.FromDays(400);
        store.Retry();
        Assert.Equal([name], Names(store));
    }

    [Fact]
    public void A_merge_that_is_stopped_or_cannot_write_changes_nothing()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store)).ToArray();
        string[] files = OnDisk();
        using var stop = new CancellationTokenSource();
        store.WritingForTest = _ => stop.Cancel();
        Assert.Equal(0, store.Merge(Gate, stop.Token));
        Assert.Equal(files, OnDisk());
        Assert.Empty(_log.Above(LogLevel.Information));

        store.WritingForTest = static path => File.WriteAllText(path, "somebody else's");
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(files, OnDisk());
        Assert.Single(_log.Above(LogLevel.Information));
        AssertHas(store, flushes);

        // It is the disk, and no other files would fare better: nothing is tried for an hour.
        store.WritingForTest = null;
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        AssertHas(store, flushes);
    }

    // ── Files that do not open ───────────────────────────────────────

    /// <summary>A store at a start to which the files named are not handed over, until <paramref name="until"/> says otherwise.</summary>
    private SpanSegmentStore StartWithout(Func<bool> until, params string[] names) => Start(before: store => store.OpenFile = path =>
        !until() && names.Contains(Path.GetFileName(path)) ? throw new IOException("in use") : SpanSegment.Open(path));

    [Fact]
    public void A_file_somebody_has_open_is_missing_until_it_opens()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        var file = store.Files[1];
        store.Dispose();
        var holder = File.Open(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        store = Start();
        AssertHas(store, b);
        Assert.True(store.IsShort);
        Assert.True(store.Loaded.IsCompleted);
        var (from, to) = (file.Facts.Starts.From, file.Facts.Starts.To);
        Assert.Equal((false, true, true, false), (_unreadable.Overlaps(from - 10, from - 1), _unreadable.Overlaps(from, from), _unreadable.Overlaps(to, to), _unreadable.Overlaps(to + 1, to + 10)));
        Assert.Contains(file.Name, Assert.Single(_log.Above(LogLevel.Information)));

        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.True(store.IsShort);
        Assert.Single(_log.Above(LogLevel.Information));                        // once
        holder.Dispose();
        _clock.Advance(TimeSpan.FromSeconds(19));
        store.Retry();
        Assert.True(store.IsShort);                                             // not due
        _clock.Advance(TimeSpan.FromSeconds(1));
        store.Retry();
        AssertHas(store, a, b);
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
    }

    /// <summary>
    /// The directory goes between the listing of its files and the opening of them, as with a volume that drops. The
    /// system has no such path then; whether it has the files is not known.
    /// </summary>
    [Fact]
    public void Files_whose_directory_is_away_are_waited_for()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        store.Dispose();
        string aside = _dir + ".aside";
        try
        {
            store = Start(before: s => s.ListFiles = directory =>
            {
                string[] files = Directory.GetFiles(directory, "*.trc");
                Directory.Move(directory, aside);
                return files;
            });
            Assert.Equal((0, true, 2), (store.Files.Length, store.IsShort, _unreadable.Count));
            _clock.Advance(TimeSpan.FromSeconds(10));
            store.Retry();
            Assert.Equal((0, true, 2), (store.Files.Length, store.IsShort, _unreadable.Count));
        }
        finally { Directory.Move(aside, _dir); }
        _clock.Advance(TimeSpan.FromSeconds(20));
        store.Retry();
        AssertHas(store, a, b);
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
    }

    /// <summary>
    /// A file does not open at a start, and a flush is written before it does. What the flush says of a trace may lack what that file has. Its outline
    /// says so of a trace that was there at the time of the file, and of no other; and it is not gone by when the file has opened and the trace goes on.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(30, false)]
    [InlineData(0, true)]
    [InlineData(30, true)]
    public void What_a_flush_says_while_a_file_does_not_open_is_not_gone_by(int minutesBack, bool withOthers)
    {
        TraceId job = new(7, 7), early = new(7, 8);
        long    began = Now, sent = 0;                                          // the senders have clocks of their own, which nobody sets back
        var     spans = new List<SpanRecord>();
        var     clock = new SetClock(_clock);
        var     store = Start(clock: clock);
        FlushOne();
        FlushOne();
        clock.By = TimeSpan.FromMinutes(-minutesBack);
        var  busy  = FlushOne(withEarly: false);
        bool opens = false;
        clock.By = TimeSpan.FromMinutes(-2 * minutesBack);
        store = Start(clock: clock, before: s => s.OpenFile = path => !opens && path == busy.FilePath ? throw new IOException("in use") : SpanSegment.Open(path));
        Assert.True(store.IsShort);
        var flush = FlushOne();
        Assert.True(flush.Facts.Generation > busy.Facts.Generation);           // it is the later one, whatever the clock says
        AssertSays(flush, job, spans: 3, isAll: false);
        AssertSays(flush, early, spans: 3, isAll: false);                       // which traces are in the file nobody knows

        opens = true;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.False(store.IsShort);
        for (uint more = 1; more <= 2; more++)
        {
            flush = FlushOne();
            AssertSays(flush, job, spans: 4 + more, isAll: true);
            AssertSays(flush, early, spans: 3 + more, isAll: true);
            Assert.Equal((4 + more, 3 + more), (RowOf(store, job).SpanCount, RowOf(store, early).SpanCount));
        }
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((6u, 5u), (RowOf(store, job).SpanCount, RowOf(store, early).SpanCount));
        AssertHas(store, spans);

        // A span of each trace. Those of the early one started two days before: they come late.
        SpanSegment FlushOne(bool withEarly = true)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            sent += 5 * Minute;
            var some = withOthers ? _random.Next(300, began + sent - 4 * Minute, 60) : [];
            some.Add(Step(job, began + sent - Minute));
            if (withEarly) some.Add(Step(early, began + sent - 48 * 60 * Minute));
            spans.AddRange(some);
            var file = store.Write(some.InMemory());
            store.Add(file);
            return file;
        }

        SpanRecord Step(TraceId trace, long at) => new() { TraceId = trace, SpanId = new SpanId((ulong)sent), ParentSpanId = new SpanId(99), StartTimeUnixNano = at, DurationNanos = 1000, Name = "step", ServiceName = "worker" };

        static void AssertSays(SpanSegment file, TraceId trace, uint spans, bool isAll)
        {
            var outline = Assert.Single(SpanSegmentJoinTests.OutlinesOf(file), o => o.Id.Equals(trace));
            Assert.Equal((spans, file.Facts.Generation, isAll ? OutlineLacks.Nothing : OutlineLacks.WhatWasAway), (outline.SpanCount, outline.Generation, outline.Lacks));
        }
    }

    [Fact]
    public void A_file_that_is_busy_for_a_moment_is_not_missed_at_all()
    {
        var store = Start();
        var a     = Flush(store);
        int asked = 0;
        store = StartWithout(() => ++asked > 2, store.Files[0].Name);
        AssertHas(store, a);
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Empty(_log.Above(LogLevel.Information));
    }

    [Fact]
    public void A_damaged_file_stays_and_what_it_had_is_missing()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        string path = store.Files[1].FilePath;
        byte[] good = File.ReadAllBytes(path);
        store.Dispose();
        File.WriteAllBytes(path, good.AsSpan(0, good.Length / 2));
        store = Start();
        AssertHas(store, b);
        Assert.Equal((false, 1), (store.IsShort, _unreadable.Count));           // nothing to wait for
        Assert.True(File.Exists(path));
        Assert.Contains(Path.GetFileName(path), Assert.Single(_log.Above(LogLevel.Warning)));

        // It was being copied.
        File.WriteAllBytes(path, good);
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        AssertHas(store, a, b);
        Assert.Equal(0, _unreadable.Count);
    }

    [Fact]
    public void A_damaged_file_goes_when_its_term_is_over()
    {
        var store = Start();
        Flush(store, at: Now - 60 * Minute);
        var file = store.Files[0];
        store.Dispose();
        File.WriteAllBytes(file.FilePath, new byte[500]);
        store = Start();
        Assert.Equal(0, store.DeleteBefore(file.Facts.Starts.To));
        Assert.Equal((1, 1), (OnDisk().Length, _unreadable.Count));
        Assert.Equal(1, store.DeleteBefore(file.Facts.Starts.To + 1));
        Assert.Equal((0, 0, null), (OnDisk().Length, _unreadable.Count, store.NextRetry()));
    }

    [Fact]
    public void A_file_of_a_later_version_is_left_to_that_version()
    {
        var store = Start();
        Flush(store, at: Now - 60 * Minute);
        var file = store.Files[0];
        store.Dispose();
        byte[] bytes = File.ReadAllBytes(file.FilePath);
        bytes[4] = SegmentFormat.Version + 1;
        File.WriteAllBytes(file.FilePath, bytes);
        store = Start();
        Assert.Equal((0, false, 1, null), (store.Files.Length, store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal(bytes, File.ReadAllBytes(file.FilePath));
        Assert.Contains("later version", Assert.Single(_log.Above(LogLevel.Information)));
        Assert.Equal(1, store.DeleteBefore(Now));                               // its term is the same
        Assert.Empty(OnDisk());
    }

    [Fact]
    public void A_file_that_went_away_stays_missing_until_it_comes_back()
    {
        var store = Start();
        var a = Flush(store);
        string path = store.Files[0].FilePath, aside = Path.Combine(_dir, "aside");
        store = StartWithout(() => false, store.Files[0].Name);
        Assert.True(store.IsShort);
        store.OpenFile = SpanSegment.Open;
        File.Move(path, aside);
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal((false, 1), (store.IsShort, _unreadable.Count));
        File.Move(aside, path);
        _clock.Advance(TimeSpan.FromSeconds(20));
        store.Retry();
        AssertHas(store, a);
        Assert.Equal(0, _unreadable.Count);
    }

    /// <summary>The list has it and the file system has not: what went between the two is missing, as what goes later is.</summary>
    [Fact]
    public void A_listed_file_that_is_not_there_is_missing_until_it_comes()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        var file = store.Files[1];
        string path = file.FilePath, aside = Path.Combine(_dir, "aside");
        store.Dispose();
        File.Move(path, aside);
        store = Start(before: s => s.ListFiles = directory => [.. Directory.GetFiles(directory, "*.trc"), path]);
        AssertHas(store, b);
        Assert.Equal((false, 1), (store.IsShort, _unreadable.Count));           // nothing says that it comes back
        Assert.True(_unreadable.Overlaps(file.Facts.Starts.From, file.Facts.Starts.From));
        Assert.Contains("is not there any more", Assert.Single(_log.Above(LogLevel.Information)));

        File.Move(aside, path);
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        AssertHas(store, a, b);
        Assert.Equal((0, null), (_unreadable.Count, store.NextRetry()));
    }

    /// <summary>What it is, or of when, its name does not say: neither is it read nor is anything said to be missing, and it never goes.</summary>
    [Theory]
    [InlineData("notes.trc", false)]
    [InlineData("a copy.trc", true)]
    [InlineData("spans-1-2-3-ab12cd34 (2).trc", true)]
    public void A_strangers_file_is_left_alone(string name, bool isSegment)
    {
        string path = Path.Combine(_dir, name);
        if (isSegment) SpanFlush.Write(path, _random.Next(5, Now, 60).InMemory(), [], null, 1).LetGo();
        else File.WriteAllText(path, "not a segment");
        byte[] bytes = File.ReadAllBytes(path);
        var store = Start();
        Assert.Equal((0, false, 0, null), (store.Files.Length, store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Contains(name, Assert.Single(_log.Above(LogLevel.Information)));
        Assert.Equal(0, store.DeleteBefore(long.MaxValue));
        Assert.Equal([name], OnDisk());
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    /// <summary>
    /// A flush is named after every file that does not open, so that it is found to be the later one when that is there again. One that says it was named in the last moment a name can say leaves no later one, and one that says a time
    /// after that is a stranger's. What is flushed beside either is found by the next start.
    /// </summary>
    [Theory]
    [InlineData("08637bd05af6", 1)]
    [InlineData("ffffffffffff", 0)]
    public void A_flush_has_its_name_whatever_another_file_says_in_its_own(string namedAt, int unread)
    {
        File.WriteAllText(Path.Combine(_dir, $"spans-{Now}-{Now}-1-{namedAt}70008000000000000000.trc"), "not a segment");
        var store = Start();
        Assert.Equal(unread, _unreadable.Count);
        var a = Flush(store);
        var b = Flush(store);
        AssertHas(store, a, b);
        long latest = store.Files.Max(static file => file.Facts.Generation);
        AssertHas(store = Start(), a, b);
        Assert.Equal(latest, store.Files.Max(static file => file.Facts.Generation));
    }

    /// <summary>It is one file that does not open. Those it was made of are not merged meanwhile, if it was; but it may be of a flush, and most are.</summary>
    [Fact]
    public void A_file_that_does_not_open_keeps_no_others_from_being_merged_than_it_may_be_made_of()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store, traces: 20)).ToList();
        var few     = _random.Next(2, Now - 5 * Minute + 1_000_000_000L, 5);
        store.Add(store.Write(few.InMemory()));
        string away = store.Files.MinBy(static f => f.Facts.Spans)!.Name;
        store = StartWithout(() => false, away);
        Assert.Equal((5, 1), (store.Files.Length, _unreadable.Count));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Single(store.Files);
        AssertHas(store, [.. flushes]);
    }

    /// <summary>Whatever comes of opening a file, it is that file's: the others are found, and nobody waits for them for ever.</summary>
    [Fact]
    public void Nothing_a_file_does_when_it_is_opened_keeps_the_others_from_being_found()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        string odd = store.Files[1].Name;
        store = Start(before: s => s.OpenFile = path => Path.GetFileName(path) == odd ? throw new ArgumentOutOfRangeException(nameof(path)) : SpanSegment.Open(path));
        AssertHas(store, b);
        Assert.Equal((true, false, 1), (store.Loaded.IsCompleted, store.IsShort, _unreadable.Count));
        Assert.Contains(odd, Assert.Single(_log.Above(LogLevel.Warning)));
        store.OpenFile = SpanSegment.Open;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        AssertHas(store, a, b);
    }

    /// <param name="yearsAhead">So wrong the clock was when the sources were written; it was set right before they were merged.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void While_a_merged_file_does_not_open_its_sources_are_read_and_not_merged_again(int yearsAhead)
    {
        var clock   = new SetClock(_clock) { By = TimeSpan.FromDays(365 * yearsAhead) };
        var store   = Start(clock: clock);
        var flushes = Enumerable.Range(0, 5).Select(_ => Flush(store, at: Now - 60 * Minute)).ToList();
        string[] sources = Names(store);
        clock.By = TimeSpan.Zero;
        string merged = Assert.Single(MergeAndStop(store));

        bool back = false;
        store = StartWithout(() => back, merged);
        AssertHas(store, [.. flushes]);
        Assert.Equal(1, _unreadable.Count);                                     // nobody knows what it has
        for (int i = 0; i < 4; i++) flushes.Add(Flush(store, at: Now - 5 * Minute));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));             // of the four that came since
        Assert.Equal(6, store.Files.Length);
        Assert.Equal(sources.Order(StringComparer.Ordinal), Names(store).Intersect(sources).Order(StringComparer.Ordinal));

        back = true;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal(2, store.Files.Length);
        Assert.Contains(merged, Names(store));
        AssertHas(store, [.. flushes]);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());
        Assert.Equal(0, _unreadable.Count);
    }

    [Fact]
    public void A_source_and_its_merged_file_may_open_in_any_order()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();
        string[] sources = Names(store);
        string merged = Assert.Single(MergeAndStop(store));

        var away = new HashSet<string> { merged, sources[1], sources[2] };
        store = Start(before: s => s.OpenFile = path => away.Contains(Path.GetFileName(path)) ? throw new IOException("in use") : SpanSegment.Open(path));
        Assert.Equal((2, 3), (store.Files.Length, _unreadable.Count));
        away.Remove(sources[1]);
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal((3, 2), (store.Files.Length, _unreadable.Count));
        away.Remove(merged);                                                    // and the last source stays away
        _clock.Advance(TimeSpan.FromSeconds(20));
        store.Retry();
        Assert.Equal([merged], Names(store));
        AssertHas(store, flushes);
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal([merged], OnDisk());
    }

    [Fact]
    public void Only_segments_are_deleted_on_the_word_of_a_file()
    {
        var store = Start();
        Flush(store);
        string outside = Path.GetFileName(_dir) + "-outside.txt", beyond = Path.Combine(Path.GetDirectoryName(_dir)!, outside);
        File.WriteAllText(beyond, "somebody's");
        try
        {
            foreach (string name in new[] { "spans.wal", "notes.txt" }) File.WriteAllText(Path.Combine(_dir, name), "kept");
            string path = Path.Combine(_dir, $"spans-1-2-3-{Guid.NewGuid():N}.trc");
            SpanSegmentMerge.Write(path, store.Files, ["spans.wal", "notes.txt", "../" + outside], null, 1).LetGo();
            bool back = false;
            store = StartWithout(() => back, Path.GetFileName(path));
            back  = true;
            _clock.Advance(TimeSpan.FromSeconds(10));
            store.Retry();
            Assert.Equal([Path.GetFileName(path)], Names(store));
            Start();
            Assert.Equal(["notes.txt", Path.GetFileName(path), "spans.wal"], OnDisk());
            Assert.True(File.Exists(beyond));
        }
        finally { File.Delete(beyond); }
    }

    /// <summary>
    /// Flushes, merges, stops, starts, files that do not open and files that cannot be deleted, in any
    /// order. At every moment the spans of a flush are all there once, or its time is said to be missing.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Whatever_happens_to_the_files_no_span_is_there_twice_or_missing_unsaid(int seed)
    {
        var rng     = new Random(seed);
        var flushes = new List<(string[] Texts, long From, long To)>();
        var away    = new HashSet<string>(StringComparer.Ordinal);
        var held    = new HashSet<string>(StringComparer.Ordinal);
        var store   = Begin();
        for (int step = 0; step < 60; step++)
        {
            switch (rng.Next(9))
            {
                case 0 or 1 or 2 or 3:
                    var spans = _random.Next(2, Now - rng.Next(1, 40) * Minute, 30);
                    store.Add(store.Write(spans.InMemory()));
                    flushes.Add((SpanSegmentTests.Texts(spans), spans.Min(static s => s.StartTimeUnixNano), spans.Max(static s => s.StartTimeUnixNano)));
                    break;
                case 4:
                    store.Merge(Gate, CancellationToken.None);
                    break;
                case 5:                                                         // a stop, with the merged file there and its sources too
                    MergeAndStop(store);
                    store = Begin();
                    break;
                case 6:
                    foreach (string name in OnDisk()) if (rng.Next(4) == 0) away.Add(name);
                    store = Begin();
                    break;
                case 7:
                    foreach (string name in OnDisk()) if (rng.Next(3) == 0) held.Add(name);
                    break;
                default:
                    away.RemoveWhere(_ => rng.Next(2) == 0);
                    held.RemoveWhere(_ => rng.Next(2) == 0);
                    _clock.Advance(TimeSpan.FromMinutes(11));
                    store.Retry();
                    break;
            }
            Check();
        }
        away.Clear();
        held.Clear();
        _clock.Advance(TimeSpan.FromMinutes(11));
        store.Retry();
        Check();
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());

        SpanSegmentStore Begin() => Start(before: s =>
        {
            s.OpenFile   = path => away.Contains(Path.GetFileName(path)) ? throw new IOException("in use") : SpanSegment.Open(path);
            s.DeleteFile = path =>
            {
                if (held.Contains(Path.GetFileName(path))) throw new IOException("in use");
                File.Delete(path);
            };
        });

        void Check()
        {
            var had  = new Dictionary<string, int>(StringComparer.Ordinal);
            var list = store.Hold();
            try { foreach (string text in SpanSegmentTests.Texts(list.Files.SelectMany(SpanSegmentTests.SpansOf))) had[text] = had.GetValueOrDefault(text) + 1; }
            finally { list.LetGo(); }
            foreach (var (texts, from, to) in flushes)
            {
                int there = 0;
                foreach (var same in texts.GroupBy(static t => t))
                    if (had.Remove(same.Key, out int count))
                    {
                        Assert.Equal(same.Count(), count);
                        there += count;
                    }
                Assert.True(there == texts.Length || there == 0 && _unreadable.Overlaps(from, to), $"{there} of the {texts.Length} spans of a flush");
            }
            Assert.Empty(had);
        }
    }

    // ── A start ──────────────────────────────────────────────────────

    [Fact]
    public void A_directory_that_cannot_be_listed_is_asked_again()
    {
        var store = Start();
        var a     = Flush(store);
        bool back = false;
        int asked = 0;
        store = Start(before: s => s.ListFiles = directory =>
        {
            asked++;
            return back ? Directory.GetFiles(directory, "*.trc") : throw new IOException("away");
        });
        Assert.Equal((0, true, true), (store.Files.Length, store.IsShort, store.Loaded.IsCompleted));
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();       // what comes meanwhile is taken
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));             // and is merged when it is known what else there is
        Assert.True(_unreadable.Overlaps(0, 0));                                // nobody knows what is missing
        store.Retry();
        Assert.Equal(1, asked);                                                 // not due
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal(2, asked);
        Assert.Single(_log.Above(LogLevel.Information));                        // and says so once

        back = true;
        _clock.Advance(TimeSpan.FromSeconds(20));
        store.Retry();
        AssertHas(store, [a, .. flushes]);
        Assert.Equal((false, null), (store.IsShort, store.NextRetry()));
        Assert.False(_unreadable.Overlaps(long.MinValue, long.MaxValue));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        AssertHas(store, [a, .. flushes]);
    }

    /// <summary>
    /// Whatever else ends a search for the files, there being no memory for them: it is as if the directory
    /// could not be listed. A store that had some of its files and said nothing would be asked no more.
    /// </summary>
    [Theory]
    [InlineData("open")]
    [InlineData("ask again")]
    [InlineData("list")]
    public void A_search_for_the_files_that_does_not_come_to_its_end_is_made_again(string where)
    {
        var store = Start();
        var a     = Flush(store);
        var b     = Flush(store);
        var c     = Flush(store);
        string busy = store.Files[1].Name;
        bool back = false;
        int  opened = 0;
        var  had  = new List<SpanSegment>();
        File.WriteAllText(Path.Combine(_dir, "notes.trc"), "somebody's");
        store = Start(before: s =>
        {
            s.OpenFile = path =>
            {
                if (back) return SpanSegment.Open(path);
                opened++;
                if (where == "open" && opened == 2 || where == "ask again" && opened == 4) throw new OutOfMemoryException();
                if (where != "open" && Path.GetFileName(path) == busy) throw new IOException("busy");
                had.Add(SpanSegment.Open(path));
                return had[^1];
            };
            if (where == "list") s.ChangingForTest = () => throw new OutOfMemoryException();
        });
        Assert.Equal((0, true, true), (store.Files.Length, store.IsShort, store.Loaded.IsCompleted));
        Assert.True(_unreadable.Overlaps(0, 0));
        Assert.NotEmpty(had);
        Assert.All(had, static file => Assert.False(file.TryHold()));           // they are closed again
        store.ChangingForTest = null;
        var d = Flush(store);

        back = true;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        AssertHas(store, a, b, c, d);
        Assert.Equal((false, null), (store.IsShort, store.NextRetry()));
        Assert.False(_unreadable.Overlaps(long.MinValue, long.MaxValue));
        Assert.Single(_log.Said, static line => line.Text.Contains("notes.trc"));       // however often it was found
    }

    /// <summary>
    /// A file and one it was merged into have not opened, and were asked again not long ago, when a search that did not come to its end before is made again: what it finds is not missing
    /// from then on, nor is what the merged file stands for, though that still does not open.
    /// </summary>
    [Fact]
    public void What_a_search_finds_is_not_missing_any_more()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();
        string source = store.Files[1].Name, merged = Assert.Single(MergeAndStop(store));
        var  away = new HashSet<string> { merged, source };
        bool back = false;
        store = Start(before: s =>
        {
            s.ListFiles = directory => back ? Directory.GetFiles(directory, "*.trc") : throw new IOException("away");
            s.OpenFile  = path => away.Contains(Path.GetFileName(path)) ? throw new IOException("in use") : SpanSegment.Open(path);
        });
        back = true;
        store.ChangingForTest = static () => throw new OutOfMemoryException();
        After(10);
        Assert.Equal((0, 3), (store.Files.Length, _unreadable.Count));          // the two, and the directory
        store.ChangingForTest = null;
        After(10);
        Assert.Equal((0, 3), (store.Files.Length, _unreadable.Count));          // the two were due and the search was not
        away.Remove(merged);
        After(10);
        Assert.Equal([merged], Names(store));
        AssertHas(store, flushes);
        Assert.Equal((false, 0, null), (store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal([merged], OnDisk());

        void After(int seconds)
        {
            _clock.Advance(TimeSpan.FromSeconds(seconds));
            store.Retry();
        }
    }

    /// <summary>The process ended between a merge and the deletion of its sources, and one of these does not open: the merged file has what it had, and nobody is told of a loss.</summary>
    [Fact]
    public void A_source_that_does_not_open_is_no_loss()
    {
        var store   = Start();
        var flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToArray();
        string source = store.Files[1].Name;
        Assert.Single(MergeAndStop(store));
        int said = _log.Above(LogLevel.Information).Length;
        store = StartWithout(() => false, source);
        AssertHas(store, flushes);
        Assert.Equal((said, false, 0, null), (_log.Above(LogLevel.Information).Length, store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal(Names(store), OnDisk());
    }

    /// <summary>A read that has the other files is told that they are not all there are.</summary>
    [Fact]
    public void What_is_missing_is_known_before_the_other_files_are_listed()
    {
        var store = Start();
        Flush(store, at: Now - 60 * Minute);
        Flush(store, at: Now - 30 * Minute);
        string busy = store.Files[1].Name;
        var lost = new List<int>();
        store = Start(before: s =>
        {
            s.OpenFile        = path => Path.GetFileName(path) == busy ? throw new IOException("in use") : SpanSegment.Open(path);
            s.ChangingForTest = () => lost.Add(_unreadable.Count);
        });
        Assert.Single(store.Files);
        Assert.Equal([1], lost);
    }

    [Fact]
    public void A_file_that_opened_but_could_not_be_listed_is_asked_for_again()
    {
        var store = Start();
        var a     = Flush(store);
        var b     = Flush(store);
        string busy = store.Files[0].Name;
        store = Start(before: s => s.OpenFile = path => Path.GetFileName(path) == busy ? throw new IOException("busy") : SpanSegment.Open(path));
        Assert.Single(store.Files);

        SpanSegment? lost = null;
        store.OpenFile        = path => lost = SpanSegment.Open(path);
        store.ChangingForTest = static () => throw new OutOfMemoryException();
        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Throws<OutOfMemoryException>(() => store.Retry());
        Assert.Equal((1, true), (store.Files.Length, store.IsShort));
        Assert.False(lost!.TryHold());                                          // it is closed again

        store.ChangingForTest = null;
        store.Retry();
        AssertHas(store, a, b);
        Assert.Equal((false, null), (store.IsShort, store.NextRetry()));
    }

    /// <summary>
    /// A file that is there but in no list has spans that somebody else has too: those of a flush are
    /// back in memory, those of a merge in its sources. The next start would find them twice.
    /// </summary>
    [Fact]
    public void A_file_that_cannot_be_listed_does_not_stay()
    {
        var store = Start();
        var a     = Flush(store);
        var file  = store.Write(_random.Next(10, Now, 60).InMemory());
        store.ChangingForTest = static () => throw new OutOfMemoryException();
        Assert.Throws<OutOfMemoryException>(() => store.Add(file));
        Assert.False(file.TryHold());
        Assert.Equal(Names(store), OnDisk());

        store.ChangingForTest = null;
        var b = Flush(store);
        var c = Flush(store);
        var d = Flush(store);
        string[] before = OnDisk();
        store.MergedForTest = () => store.ChangingForTest = static () => throw new OutOfMemoryException();
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(before, OnDisk());
        AssertHas(store, a, b, c, d);

        store.ChangingForTest = null;
        store.MergedForTest   = null;
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        AssertHas(store, a, b, c, d);
        AssertHas(Start(), a, b, c, d);
    }

    /// <summary>No file can be listed; or a file gets its name, and an error comes of it all the same. What is given ends it.</summary>
    private static Action Fail(SpanSegmentStore store, bool withItsName)
    {
        var name = store.NameFile;
        if (withItsName) store.NameFile = (file, path) => name(file, path) ? throw new IOException("nobody knows what became of it") : false;
        else store.ChangingForTest = static () => throw new OutOfMemoryException();
        return () =>
        {
            store.NameFile        = name;
            store.ChangingForTest = null;
        };
    }

    /// <summary>
    /// The file of a flush can be neither listed nor deleted. Its spans are its caller's again, and all of them are in the next flush, whose file
    /// says that it stands for the first: as long as that is there, and no longer.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_file_that_can_be_neither_listed_nor_deleted_is_stood_for_by_the_next_flush(bool deletedInTime, bool failsWithItsName)
    {
        var  store   = Start();
        var  a       = Flush(store);
        bool refuses = true;
        store.DeleteFile = path => { if (refuses) throw new IOException("in use"); File.Delete(path); };
        var goOn  = Fail(store, failsWithItsName);
        var spans = _random.Next(10, Now - 5 * Minute, 60);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(failsWithItsName ? typeof(IOException) : typeof(OutOfMemoryException), Record.Exception(() => store.Add(store.Write(spans.InMemory())))?.GetType());
            spans.AddRange(_random.Next(3, Now - 4 * Minute, 60));
        }
        goOn();
        string[] left = [.. OnDisk().Except(Names(store))];
        Assert.Equal(2, left.Length);

        if (deletedInTime)
        {
            refuses = false;
            _clock.Advance(TimeSpan.FromSeconds(10));
            store.Retry();
            left = [];
        }
        var next = store.Write(spans.InMemory());
        Assert.Equal(left, next.Replaces.Order(StringComparer.Ordinal));
        store.Add(next);
        AssertHas(store, a, spans);
        AssertHas(StartOverACopy(), a, spans);
        var b = Flush(store);
        Assert.Empty(Assert.Single(store.Files, f => f.Facts.Generation > next.Facts.Generation).Replaces);

        // The next ones do not have those spans. Merged with others the word is handed on, as long as it is needed.
        List<IEnumerable<SpanRecord>> all = [a, spans, b, Flush(store)];
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(left, Assert.Single(store.Files).Replaces.Intersect(left).Order(StringComparer.Ordinal));
        AssertHas(StartOverACopy(), [.. all]);

        refuses = false;
        _clock.Advance(TimeSpan.FromSeconds(30));
        store.Retry();
        Assert.Equal(Names(store), OnDisk());
        AssertHas(Start(), [.. all]);
    }

    /// <summary>
    /// And that of a merge: its sources are listed still, and are not merged with others while it is there. The next start takes its word that it
    /// stands for them, and theirs is not asked: spans that were in one of them and in a third file would be there twice.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_merged_file_that_can_be_neither_listed_nor_deleted_keeps_its_sources_from_the_merges(bool failsWithItsName)
    {
        var  store   = Start();
        var  flushes = Enumerable.Range(0, 4).Select(_ => Flush(store)).ToList();
        bool refuses = true;
        string[] sources = Names(store);
        store.DeleteFile = path => { if (refuses) throw new IOException("in use"); File.Delete(path); };
        var goOn = Fail(store, failsWithItsName);
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        goOn();
        Assert.Equal(5, OnDisk().Length);
        AssertHas(store, [.. flushes]);
        AssertHas(StartOverACopy(), [.. flushes]);

        // The hour is over in which they are let be. Others come, and are merged without them.
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        for (int i = 0; i < 4; i++) flushes.Add(Flush(store));
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Empty(sources.Except(Names(store)));
        AssertHas(store, [.. flushes]);
        AssertHas(StartOverACopy(), [.. flushes]);

        refuses = false;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(2, store.Files.Length);
        AssertHas(store, [.. flushes]);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());
        AssertHas(Start(), [.. flushes]);
    }

    /// <summary>
    /// A flush is tried again and nothing has come meanwhile: the second file has the very spans of the first, and stands for it all the same. At the next start it is
    /// the one that does not open, and what it may stand for is not merged with others until it does.
    /// </summary>
    [Fact]
    public void A_flush_that_is_written_again_with_the_same_spans_stands_for_its_first_file()
    {
        var store = Start();
        List<IEnumerable<SpanRecord>> all = [Flush(store)];
        store.DeleteFile = static _ => throw new IOException("in use");
        var goOn  = Fail(store, withItsName: false);
        var spans = _random.Next(10, Now - 5 * Minute, 60);
        Assert.Throws<OutOfMemoryException>(() => store.Add(store.Write(spans.InMemory())));
        goOn();
        string first = Assert.Single(OnDisk().Except(Names(store)));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = store.Write(spans.InMemory());
        Assert.Equal([first], second.Replaces);
        store.Add(second);
        all.Add(spans);
        for (int i = 0; i < 4; i++) all.Add(Flush(store));
        AssertHas(store, [.. all]);

        bool opens = false;
        store = StartWithout(() => opens, second.Name);
        AssertHas(store, [.. all]);                                             // the first has them
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Contains(first, Names(store));
        opens = true;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.False(store.IsShort);
        AssertHas(store, [.. all]);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());
        AssertHas(Start(), [.. all]);
    }

    /// <summary>The file of a flush that failed waits to be deleted when the directory, which was away until now, is searched. It is not to be found there: its spans are the caller's.</summary>
    [Fact]
    public void A_file_that_waits_to_be_deleted_is_not_found_by_a_search()
    {
        var  a    = Flush(Start());
        bool away = true, refuses = true;
        var store = Start(before: s => s.ListFiles = directory => away ? throw new IOException("the volume is away") : Directory.GetFiles(directory, "*.trc"));
        store.DeleteFile = path => { if (refuses) throw new IOException("in use"); File.Delete(path); };
        var goOn  = Fail(store, withItsName: false);
        var spans = _random.Next(10, Now - 5 * Minute, 60);
        Assert.Throws<OutOfMemoryException>(() => store.Add(store.Write(spans.InMemory())));
        goOn();
        away = false;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.False(store.IsShort);
        AssertHas(store, a);

        spans.AddRange(_random.Next(3, Now - 4 * Minute, 60));
        store.Add(store.Write(spans.InMemory()));
        AssertHas(store, a, spans);
        AssertHas(StartOverACopy(), a, spans);
        refuses = false;
        _clock.Advance(TimeSpan.FromHours(1));
        store.Retry();
        AssertHas(store, a, spans);
        Assert.Equal(Names(store).Order(StringComparer.Ordinal), OnDisk());
        AssertHas(Start(), a, spans);
    }

    [Fact]
    public void A_flush_that_ends_while_the_files_are_searched_for_is_listed_once()
    {
        var store = Start();
        var a     = Flush(store);
        List<SpanRecord> b = [], c = [];
        store = Start(before: s =>
        {
            s.LongestWaitForLoad = TimeSpan.Zero;                               // or it would wait for what it is in
            s.ListFiles = directory =>
            {
                b = Flush(s);                                                   // before the directory is looked at ...
                string[] files = Directory.GetFiles(directory, "*.trc");
                c = Flush(s);                                                   // ... and after
                return files;
            };
        });
        AssertHas(store, a, b, c);
    }

    [Fact]
    public void A_flush_searches_for_the_files_when_nobody_has()
    {
        var a = Flush(Start());
        int searches = 0;
        var store = Start(load: false, s => s.ListFiles = directory =>
        {
            searches++;
            return Directory.GetFiles(directory, "*.trc");
        });
        var b = Flush(store);
        AssertHas(store, a, b);
        Assert.True(store.Loaded.IsCompleted);
        store.Load();
        Flush(store);
        Assert.Equal(1, searches);
    }

    [Fact]
    public async Task A_flush_waits_for_a_search_that_is_under_way()
    {
        var a     = Flush(Start());
        var store = Start(load: false);
        using ManualResetEventSlim listing = new(), go = new();
        store.ListFiles = directory =>
        {
            listing.Set();
            go.Wait();
            return Directory.GetFiles(directory, "*.trc");
        };
        var loading = Task.Run(() => store.Load());
        listing.Wait();
        bool written = false;
        store.WritingForTest = _ => written = true;
        var flushing = Task.Run(() => Flush(store));
        Assert.False(flushing.Wait(50));
        Assert.Equal((false, false), (written, store.Loaded.IsCompleted));
        go.Set();
        await loading;
        AssertHas(store, a, await flushing);
        Assert.True(written);
    }

    /// <summary>There may be thousands of files to give another name, at the first start after an update: neither a flush nor a read is to wait for that.</summary>
    [Fact]
    public async Task The_files_are_found_before_those_of_an_earlier_version_are_set_aside()
    {
        var a = Flush(Start());
        string earlier = Earlier($"spans-{Now - Minute}-{Now}-100-ab12cd34.trc");
        var store = Start(load: false);
        using ManualResetEventSlim moving = new(), go = new();
        store.MoveFile = (from, to) =>
        {
            moving.Set();
            go.Wait();
            File.Move(from, to);
        };
        var loading = Task.Run(() => store.Load());
        moving.Wait();
        try
        {
            Assert.True(store.Loaded.IsCompleted);
            AssertHas(store, a, Flush(store));
            Assert.Contains(earlier, OnDisk());
        }
        finally { go.Set(); }
        await loading;
        Assert.Contains(earlier + ".old", OnDisk());
        Assert.DoesNotContain(earlier, OnDisk());
    }

    /// <summary>The spans have to get out of the memory above all: with none left to look for the older parts of their traces they are written without.</summary>
    [Fact]
    public void A_flush_that_has_no_memory_to_look_for_its_traces_is_written_all_the_same()
    {
        var store = Start();
        var spans = _random.Next(40, Now, 60);
        var a     = store.Write(spans.GetRange(0, spans.Count / 2).InMemory());
        store.Add(a);
        a.ReadingForTest = static _ => throw new OutOfMemoryException();
        var b = store.Write(spans.GetRange(spans.Count / 2, spans.Count - spans.Count / 2).InMemory());
        a.ReadingForTest = null;
        store.Add(b);
        Assert.Equal((0L, 0), (b.CutTraces, _unreadable.Count));
        Assert.Contains("no memory", Assert.Single(_log.Above(LogLevel.Information)));
        AssertHas(store, spans);
        AssertHas(Start(), spans);
    }

    [Fact]
    public async Task A_flush_does_not_wait_for_the_files_when_the_server_stops()
    {
        var a = Flush(Start());
        using var stop = new CancellationTokenSource();
        var store = Start(load: false, stopping: stop.Token);
        using ManualResetEventSlim listing = new(), go = new();
        store.ListFiles = directory =>
        {
            listing.Set();
            go.Wait();
            return Directory.GetFiles(directory, "*.trc");
        };
        store.PageSize = new PageSize(16, 4096);
        store.LongestWaitForLoad = TimeSpan.FromMinutes(5);
        var loading = Task.Run(() => store.Load());
        listing.Wait();
        try
        {
            var flushing = Task.Run(() => Flush(store));
            Assert.False(flushing.Wait(50));
            stop.Cancel();
            AssertHas(store, await flushing.WaitAsync(TimeSpan.FromMinutes(1)));
            Assert.False(store.Loaded.IsCompleted);

            // Nor does it say of a trace that it has all of it.
            var one  = new TraceId(7, 7);
            var file = store.Write(Enumerable.Range(1, 40).Select(i => new SpanRecord { TraceId = one, SpanId = new SpanId((ulong)i), StartTimeUnixNano = Now + i, Name = "step", ServiceName = "worker" }).InMemory());
            store.Add(file);
            var outline = Assert.Single(SpanSegmentJoinTests.OutlinesOf(file));
            Assert.Equal((40u, OutlineLacks.WhatWasAway), (outline.SpanCount, outline.Lacks));
        }
        finally { go.Set(); }
        await loading;
    }

    /// <summary>
    /// The server stops, or its process ends, while the files of an earlier version are set aside: the next start does the rest. Who called for it may be told to end before the
    /// store itself is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_a_start_did_not_come_to_set_aside_the_next_one_does(bool isItsCaller)
    {
        string[] segments = [.. Enumerable.Range(0, 3).Select(i => Earlier($"spans-{Now - Minute}-{Now + i}-100-ab12cd34.trc"))];
        foreach (string segment in segments)
            foreach (string ending in new[] { ".stats", ".tracesum" }) File.WriteAllText(Path.Combine(_dir, Path.ChangeExtension(segment, ending)), "beside it");
        File.WriteAllText(Path.Combine(_dir, "traces.manifest"), "the catalogue");
        string[] all = OnDisk();
        for (int moves = 0; moves < all.Length; moves++)
        {
            foreach (string name in OnDisk()) File.Move(Path.Combine(_dir, name), Path.Combine(_dir, name.Replace(".old", "")));
            using var stop = new CancellationTokenSource();
            int left = moves;
            if (left == 0) stop.Cancel();
            var store = Start(load: false, stopping: isItsCaller ? default : stop.Token, before: s => s.MoveFile = (from, to) =>
            {
                File.Move(from, to);
                if (--left == 0) stop.Cancel();
            });
            store.Load(isItsCaller ? stop.Token : default);
            Assert.Equal(moves, OnDisk().Count(static n => n.EndsWith(".old")));
            Start();
            Assert.Equal(all.Select(static n => n + ".old").Order(StringComparer.Ordinal), OnDisk());
        }
    }

    // ── Files of earlier versions, and terms ─────────────────────────

    [Fact]
    public void Files_of_earlier_versions_are_set_aside_as_they_are()
    {
        long day = 24 * 60 * Minute, old = Now - 13 * day, recent = Now - 2 * day;
        string[] segments = [Earlier($"spans-{old - Minute}-{old}-100-ab12cd34.trc"), Earlier($"spans-{recent - Minute}-{recent}-100-ab12cd35.trc", version: 4), Earlier($"spans-{recent - Minute}-{recent + 1}-100.trc", version: 1)];
        foreach (string ending in new[] { ".stats", ".svcgraph", ".tracesum", ".tix" })
            foreach (string segment in segments) File.WriteAllText(Path.Combine(_dir, Path.ChangeExtension(segment, ending)), segment + ending);
        File.WriteAllText(Path.Combine(_dir, "traces.manifest"), "the catalogue");
        File.WriteAllText(Path.Combine(_dir, "traces.manifest.tmp"), "half of it");
        File.WriteAllText(Path.Combine(_dir, $"tix-L5-{Guid.NewGuid():N}.tix"), "an index");
        File.WriteAllText(Path.Combine(_dir, "spans.wal"), "the log");
        var before = OnDisk().ToDictionary(static n => n, n => File.ReadAllBytes(Path.Combine(_dir, n)));

        var store = Start();
        Assert.Equal((0, false, 0, null), (store.Files.Length, store.IsShort, _unreadable.Count, store.NextRetry()));     // not read, and nothing said to be missing
        string[] kept = [.. before.Keys.Where(static n => !n.EndsWith(".tix") && !n.EndsWith(".tmp") && n != "spans.wal")];
        Assert.Equal(1 + 3 * 4, kept.Length);
        Assert.Equal([.. kept.Select(static n => n + ".old").Append("spans.wal").Order(StringComparer.Ordinal)], OnDisk());
        foreach (string name in kept) Assert.Equal(before[name], File.ReadAllBytes(Path.Combine(_dir, name + ".old")));      // the ending off, and all is as it was
        Assert.StartsWith("3 span segments (600 bytes)", Assert.Single(_log.Above(LogLevel.Information)));     // the one word of it an operator gets

        // Their term is that of any other trace; the catalogue is of use as long as one of them is there.
        Assert.Equal(0, store.DeleteBefore(old));
        Assert.Equal(1, store.DeleteBefore(old + 1));
        Assert.Equal([.. kept.Where(n => !n.StartsWith(Path.GetFileNameWithoutExtension(segments[0]))).Select(static n => n + ".old").Append("spans.wal").Order(StringComparer.Ordinal)], OnDisk());
        Assert.Equal(1, Start().DeleteBefore(recent + 1));                      // a day later, after another start
        Assert.Contains("traces.manifest.old", OnDisk());
        Assert.Equal(1, store.DeleteBefore(recent + 2));
        Assert.Equal(["spans.wal"], OnDisk());
        Assert.Single(_log.Said, static l => l.Text.Contains("set aside"));
    }

    /// <summary>Somebody goes back to the earlier version, and gives the files their names again before this server has stopped: only a start sets them aside. And no store does that before it has looked which files there are.</summary>
    [Fact]
    public void Files_are_set_aside_by_a_start_and_by_nothing_else()
    {
        string segment = Earlier($"spans-{Now - Minute}-{Now}-100-ab12cd34.trc"), beside = Path.ChangeExtension(segment, ".stats");
        File.WriteAllText(Path.Combine(_dir, beside), "beside it");
        string[] names = OnDisk();
        var store = Start(load: false);
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(names, OnDisk());
        store.Load();
        Assert.Equal(names.Select(static n => n + ".old"), OnDisk());

        foreach (string name in names) File.Move(Path.Combine(_dir, name + ".old"), Path.Combine(_dir, name));
        store.Retry();
        Assert.Equal(0, store.Merge(Gate, CancellationToken.None));
        Assert.Equal(0, store.DeleteBefore(Now - 60 * Minute));
        Assert.Equal(names, OnDisk());
    }

    [Fact]
    public void Copies_an_earlier_version_put_aside_go_by_the_same_term()
    {
        string copies = Path.Combine(_dir, "redundant");
        Directory.CreateDirectory(copies);
        long old = Now - 100 * Minute;
        Earlier($"redundant/spans-{old - 5}-{old}-100-ab12cd34.trc");
        File.WriteAllText(Path.Combine(copies, $"spans-{old - 5}-{old}-100-ab12cd34.stats"), "beside it");
        string nameless = Path.Combine(copies, "spans-of-somebody.trc");
        File.WriteAllText(nameless, "its name does not say when");
        File.SetLastWriteTimeUtc(nameless, _clock.GetUtcNow().UtcDateTime);
        var store = Start();
        Assert.Equal(3, OnDisk().Length);
        Assert.Equal(0, store.DeleteBefore(old));
        Assert.Equal(1, store.DeleteBefore(old + 1));
        Assert.Equal(["redundant/spans-of-somebody.trc"], OnDisk());
        Assert.Equal(0, store.DeleteBefore(Now));
        Assert.Equal(1, store.DeleteBefore(Now + 1));
        Assert.False(Directory.Exists(copies));
    }

    [Fact]
    public void A_file_of_an_earlier_version_that_cannot_be_set_aside_is_asked_again()
    {
        string name = Earlier($"spans-{Now - 5}-{Now}-100-ab12cd34.trc");
        bool   held = true;
        var store = Start(before: s => s.MoveFile = (from, to) =>
        {
            if (held) throw new IOException("in use");
            File.Move(from, to, overwrite: true);
        });
        Assert.Equal([name], OnDisk());
        Assert.Equal((0, 0, false), (store.Files.Length, _unreadable.Count, store.IsShort));
        Assert.StartsWith("1 span segments (200 bytes) were written by an earlier version", Assert.Single(_log.Above(LogLevel.Information)));     // the one word of it an operator gets
        held = false;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Assert.Equal([name + ".old"], OnDisk());
        Assert.Null(store.NextRetry());
        Assert.Single(_log.Above(LogLevel.Information));
    }

    /// <summary>
    /// That version writes a segment as <c>.trc.tmp</c> and renames it, and a power loss takes the last rename back: the segment is whole, and what it was made of may be gone. It would
    /// be given its name by the next start of that version. When this one starts next the file is set aside like any other, with what lies beside it; and goes by its term.
    /// </summary>
    [Fact]
    public void A_segment_an_earlier_version_has_not_given_its_name_yet_is_set_aside_too()
    {
        long day = 24 * 60 * Minute, old = Now - 13 * day, recent = Now - 2 * day;
        string a = Path.GetFileNameWithoutExtension(Earlier($"spans-{old - Minute}-{old}-100-ab12cd34.trc.tmp")[..^4]);
        string b = Path.GetFileNameWithoutExtension(Earlier($"spans-{recent - Minute}-{recent}-100-ab12cd35.trc.tmp")[..^4]);
        // Two of the three beside it have their names already.
        foreach (string name in new[] { a + ".stats", a + ".svcgraph", a + ".tracesum.tmp", b + ".stats.tmp", b + ".svcgraph.tmp", b + ".tracesum.tmp", "traces.manifest" })
            File.WriteAllText(Path.Combine(_dir, name), name);
        var before = OnDisk().ToDictionary(static n => n, n => File.ReadAllBytes(Path.Combine(_dir, n)));

        var store = Start();
        Assert.Equal((0, false, 0, null), (store.Files.Length, store.IsShort, _unreadable.Count, store.NextRetry()));
        Assert.Equal(before.Keys.Select(static n => n + ".old").Order(StringComparer.Ordinal), OnDisk());
        foreach (var (name, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_dir, name + ".old")));      // the ending off, and all is as it was

        Assert.Equal(0, store.DeleteBefore(old));
        Assert.Equal(before.Count, OnDisk().Length);
        Assert.Equal(1, Start().DeleteBefore(old + 1));
        Assert.Equal(before.Keys.Where(n => !n.StartsWith(a)).Select(static n => n + ".old").Order(StringComparer.Ordinal), OnDisk());
        Assert.Equal(1, store.DeleteBefore(recent + 1));
        Assert.Empty(OnDisk());
    }

    /// <summary>What lies beside a segment has its ending before that has when another program holds the segment. It is not left alone, and stays.</summary>
    [Theory]
    [InlineData(".trc")]
    [InlineData(".trc.tmp")]
    public void What_lies_beside_a_segment_is_kept_while_that_waits_for_its_ending(string ending)
    {
        string stem = $"spans-{Now - Minute}-{Now}-100-ab12cd34";
        Earlier(stem + ending);
        foreach (string beside in new[] { ".stats", ".svcgraph", ".tracesum" }) File.WriteAllText(Path.Combine(_dir, stem + beside), beside);
        File.WriteAllText(Path.Combine(_dir, "traces.manifest"), "the catalogue");
        bool held = true;
        var store = Start(before: s => s.MoveFile = (from, to) =>
        {
            if (held && from.EndsWith(ending, StringComparison.Ordinal)) throw new IOException("a scanner has it");
            File.Move(from, to, overwrite: true);
        });
        string[] waiting = [.. new[] { stem + ending, stem + ".stats.old", stem + ".svcgraph.old", stem + ".tracesum.old", "traces.manifest.old" }.Order(StringComparer.Ordinal)];
        Assert.Equal(waiting, OnDisk());
        Assert.Equal(0, store.DeleteBefore(Now - 14 * 24 * 60 * Minute));
        Assert.Equal(waiting, OnDisk());

        // A segment of this version keeps nothing of an earlier one: once that one is gone the rest goes.
        held = false;
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Retry();
        Flush(store, at: Now + 60 * Minute);
        Assert.Equal(1, store.DeleteBefore(Now));
        Assert.Equal(Names(store), OnDisk());
    }

    /// <summary>What was beside a segment that is gone, for another program had it when that went, goes with a later round.</summary>
    [Theory]
    [InlineData(".stats.old")]
    [InlineData(".tracesum.tmp.old")]
    [InlineData("manifest")]
    public void What_lies_beside_no_segment_goes(string ending)
    {
        string name = ending.EndsWith("manifest", StringComparison.Ordinal) ? "traces.manifest.old" : $"spans-{Now - Minute}-{Now}-100-ab12cd34{ending}";
        File.WriteAllText(Path.Combine(_dir, name), "beside it");
        var store = Start();
        Assert.Equal([name], OnDisk());
        Assert.Equal(0, store.DeleteBefore(Now - 60 * Minute));
        Assert.Empty(OnDisk());
    }

    /// <summary>The process ends when the segments have their endings and what lies beside them has not: the operator has been told what became of the traces, for no later start finds the segments.</summary>
    [Fact]
    public void It_is_said_before_it_is_done()
    {
        string segment = Earlier($"spans-{Now - Minute}-{Now}-100-ab12cd34.trc");
        File.WriteAllText(Path.Combine(_dir, Path.ChangeExtension(segment, ".stats")), "beside it");
        Assert.Throws<InvalidOperationException>(() => Start(before: static s => s.MoveFile = static (from, to) =>
        {
            if (!from.EndsWith(".trc", StringComparison.Ordinal)) throw new InvalidOperationException("the process ends here");
            File.Move(from, to, overwrite: true);
        }));
        Assert.StartsWith("1 span segments (200 bytes) were written by an earlier version", Assert.Single(_log.Above(LogLevel.Information)));
        Start();
        Assert.All(OnDisk(), static n => Assert.EndsWith(".old", n));
        Assert.Single(_log.Above(LogLevel.Information));
    }

    // ── A trace of days ───────────────────────────────────────────────

    /// <summary>
    /// A flush every half an hour with ordinary traces in it, merges as they are planned, and a job of so many hours that has a step
    /// in every flush. Its own span is sent when it ends, or some flushes later: it is one row of the list, then and for good.
    /// </summary>
    [Theory]
    [InlineData(23, 0)]
    [InlineData(25, 1)]
    [InlineData(30, 6)]
    [InlineData(50, 1)]
    public void A_job_of_more_than_a_day_is_one_trace_in_a_store_that_merges(int hours, int flushesLater)
    {
        var  store = Start();
        var  job   = new TraceId(7, 7);
        long begun = Now;
        int  steps = hours * 2, merges = 0;
        for (int s = 1; s <= steps + flushesLater; s++)
        {
            _clock.Advance(TimeSpan.FromMinutes(30));
            var spans = _random.Next(5, Now - 20 * Minute, 600);
            if (s <= steps)
                spans.Add(new SpanRecord { TraceId = job, SpanId = new SpanId((ulong)s + 1), ParentSpanId = new SpanId(1), StartTimeUnixNano = Now - 25 * Minute, DurationNanos = 20 * Minute, Name = "step", ServiceName = "worker" });
            if (s == steps + flushesLater)
                spans.Add(new SpanRecord { TraceId = job, SpanId = new SpanId(1), StartTimeUnixNano = begun, DurationNanos = steps * 30 * Minute, Name = "the job", ServiceName = "scheduler", Status = SpanStatusCode.Error });
            store.Add(store.Write(spans.InMemory()));
            merges += store.Merge(Gate, CancellationToken.None);
        }
        Assert.InRange(merges, steps / 8, steps);
        AssertIsOneRow();
        _clock.Advance(TimeSpan.FromDays(3));
        store.Merge(Gate, CancellationToken.None);
        Assert.InRange(store.Files.Length, 1, 4);
        AssertIsOneRow();

        void AssertIsOneRow()
        {
            var row = RowOf(store, job);
            Assert.Equal(((uint)steps + 1, true, true, "the job"), (row.SpanCount, row.HasRoot, row.HasError, row.Name));
        }
    }

    /// <summary>The one row a list of all time has of a trace.</summary>
    private static TraceSummary RowOf(SpanSegmentStore store, TraceId trace)
    {
        var list = store.Hold();
        try
        {
            using var read = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100_000), list.Files, new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
            return Assert.Single(read.Read(default, default).Rows, r => r.TraceId.Equals(trace));
        }
        finally { list.LetGo(); }
    }

    /// <summary>
    /// A trace of ten days in a store that merges what it can after every flush, which is what a server does. Its row has all its spans after each.
    /// In hours: when each span starts, ends, and is flushed; and the flushes, each with a hundred spans of others, or only those without one of the trace's own.
    /// </summary>
    [Theory]
    [InlineData("a span comes three days late", false, "118 118 198, 107 119 119, 144 144 144, 164 164 164",
        "89 95 96 103 106 111 114 116 117 119 125 131 134 137 143 144 151 158 163 164 167 172 179 183 188 195 198 205 208 209 211 216 223 228 234 241")]
    [InlineData("its spans are flushed alone", true, "81 81 81, 84 84 84, 145 145 146, 87 171 172, 235 235 237, 159 273 273",
        "66 69 76 81 82 84 87 89 91 92 96 99 105 113 118 122 128 130 136 138 146 150 158 165 170 172 180 186 190 198 206 208 209 217 224 225 229 237 242 247 252 257 258 262 269 273 281 285 293 299 307 311 318")]
    [InlineData("steps in one another, each in its time", false, "82 82 84, 113 113 113, 135 135 137, 105 138 139, 164 164 166, 193 193 194, 228 228 229, 188 239 243",
        "56 59 63 65 66 70 75 79 84 89 94 96 101 105 110 113 114 118 123 126 127 130 134 137 139 142 145 146 147 151 156 161 166 170 173 177 181 186 191 194 197 200 202 207 212 217 218 222 227 229 234 237 238 243 248 253 258 259 260 262 267 271 276 280")]
    public void A_trace_of_days_has_all_its_spans_in_its_row_whatever_was_merged(string what, bool alone, string spans, string flushes)
    {
        const long Hour = 60 * Minute;
        var    trace = new TraceId(7, 7);
        _clock.Advance(TimeSpan.FromHours(12));                                 // from midnight: files of one day are merged
        long   begun = Now;
        long[] at    = Array.ConvertAll(flushes.Split(' '), long.Parse);
        var    its   = Array.ConvertAll(spans.Split(", "), static s => Array.ConvertAll(s.Split(' '), long.Parse));
        _clock.Advance(TimeSpan.FromHours(at[0]));
        var  store = Start();
        uint came  = 0;
        int  merges = 0;
        ulong others = 0;
        for (int f = 1; f < at.Length; f++)
        {
            _clock.Advance(TimeSpan.FromHours(at[f] - at[f - 1]));
            var some = new List<SpanRecord>();
            for (int i = 0; i < its.Length; i++)
                if (its[i][2] == at[f])
                    some.Add(Step(trace, i + 1, its[i][0], its[i][1]));
            came += (uint)some.Count;
            if (!alone || some.Count == 0) for (int i = 0; i < 100; i++) some.Add(Step(new TraceId(9, ++others), 1, at[f - i % 2], at[f - i % 2]));
            store.Add(store.Write(some.InMemory()));
            merges += store.Merge(Gate, CancellationToken.None);
            if (came > 0) Assert.True(came == RowOf(store, trace).SpanCount, $"{what}: after {at[f]} hours {came} spans have come, and the row says {RowOf(store, trace).SpanCount}");
        }
        _clock.Advance(TimeSpan.FromDays(7));
        merges += store.Merge(Gate, CancellationToken.None);
        Assert.True(merges > 5);
        Assert.Equal((came, (uint)its.Length), (RowOf(store, trace).SpanCount, came));

        SpanRecord Step(TraceId id, int number, long from, long to) => new()
        {
            TraceId = id, SpanId = new SpanId((ulong)number), ParentSpanId = new SpanId(99), StartTimeUnixNano = begun + from * Hour, DurationNanos = (to - from) * Hour, Name = "step", ServiceName = "worker",
        };
    }

    [Fact]
    public void Files_go_when_their_last_span_is_past_the_term()
    {
        var store = Start();
        var a = Flush(store, at: Now - 60 * Minute);
        var b = Flush(store, at: Now - 30 * Minute);
        long last = store.Files[1].Facts.Starts.To;
        Assert.Equal(0, store.DeleteBefore(long.MinValue));
        Assert.Equal(0, store.DeleteBefore(last));
        AssertHas(store, a, b);
        Assert.Equal(1, store.DeleteBefore(last + 1));
        AssertHas(store, b);
        Assert.Equal(Names(store), OnDisk());
        AssertHas(Start(), b);
    }

    /// <summary>A sender whose clock is a year ahead does not have the spans of all others kept for a year with its own.</summary>
    [Fact]
    public void A_span_from_the_future_does_not_keep_its_file_past_its_term()
    {
        long written = Now, ahead = Now + 365 * 24 * 60 * Minute;
        var  store   = Start();
        var  spans   = _random.Next(10, Now - 60 * Minute, 60);
        spans.AddRange(_random.Next(1, ahead, 60));
        store.Add(store.Write(spans.InMemory()));
        Assert.Equal(written, store.Files[0].Facts.TermFrom);

        // It is merged with those of the day it was written on, and the merged file has the term of the last of them.
        foreach (int _ in Enumerable.Range(0, 3))
        {
            _clock.Advance(TimeSpan.FromMinutes(9));
            spans.AddRange(Flush(store));
        }
        written = Now;
        long term = store.Files.Max(static file => file.Facts.TermFrom);
        Assert.InRange(term, written - 5 * Minute, written - 1);
        Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
        Assert.Equal((term, true), (Assert.Single(store.Files).Facts.TermFrom, store.Files[0].Facts.Starts.To >= ahead));

        // One that does not open goes by its name, and by when it got it.
        store = Start(before: static s => s.OpenFile = static _ => throw new InvalidDataException("not what was written"));
        Assert.Equal((0, 1), (store.Files.Length, _unreadable.Count));
        Assert.Equal(0, store.DeleteBefore(written));
        store = StartOverACopy();
        AssertHas(store, spans);
        Assert.Equal(0, store.DeleteBefore(term));
        Assert.Equal(1, store.DeleteBefore(term + 1));
        store = Start(before: static s => s.OpenFile = static _ => throw new InvalidDataException("not what was written"));
        Assert.Equal(1, store.DeleteBefore(written + 1));
        Assert.Empty(OnDisk());
    }

    /// <summary>
    /// Each day has a sender whose clock is a year ahead, and a flush just after midnight that has spans of the evening. The files of a day are merged when it is over, and stay that day's: were what they make
    /// the next day's by when it was written, that would be merged with it, and so on. One file would have all days, and nothing would ever be past its term.
    /// </summary>
    [Fact]
    public void A_span_from_the_future_does_not_bring_the_days_together()
    {
        const int Days = 4;
        var  store = Start();
        long noon  = Now;
        for (int day = 0; day < Days; day++)
        {
            store.Add(store.Write(_random.Next(10, Now - 60 * Minute, 60).Concat(_random.Next(1, Now + 365 * 24 * 60 * Minute, 60)).InMemory()));
            _clock.Advance(TimeSpan.FromHours(6));
            Flush(store);
            _clock.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(5));
            Flush(store, at: Now - 15 * Minute);
            _clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(1, store.Merge(Gate, CancellationToken.None));
            _clock.Advance(TimeSpan.FromHours(10) - TimeSpan.FromMinutes(5));
        }
        Assert.Equal(Enumerable.Range(0, Days), store.Files.Select(file => (int)((file.Facts.TermFrom - noon + 12 * 60 * Minute) / (24 * 60 * Minute))).Order());
        Assert.Equal(1, store.DeleteBefore(noon + 12 * 60 * Minute));
        Assert.Equal(Days - 1, store.Files.Length);
    }
}
