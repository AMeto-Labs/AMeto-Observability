using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>What a flush could not look into: files that did not open, and places in files that were not handed over. What it costs while it is so, and that nothing is left of it when it is over.</summary>
public sealed partial class SpanSegmentStoreTests
{
    private const long HourNanos = 60 * Minute;

    /// <summary>One trace that has a step now and then, in a store of small pages, with what the machine does to it.</summary>
    private sealed class LongTrace(SpanSegmentStoreTests test, bool withOthers = false)
    {
        public readonly TraceId Id    = new(7, 7);
        public readonly SetClock Clock = new(test._clock);
        private ulong _others;

        /// <summary>How many steps came.</summary>
        public uint Came;

        /// <summary>The sender's clock, which nobody sets back.</summary>
        public long At = test.Now;

        public SpanSegmentStore Store = null!;

        /// <summary>The server starts again, and cannot open some files.</summary>
        public void Start(Func<string, Exception?>? fault = null, Func<string, string[]>? listing = null) =>
            Store = test.Start(clock: Clock, before: store =>
            {
                store.PageSize = new PageSize(16, 100_000);
                store.OpenFile = path => fault?.Invoke(path) is { } its ? throw its : SpanSegment.Open(path);
                if (listing is not null) store.ListFiles = listing;
            });

        public void After(TimeSpan time)
        {
            test._clock.Advance(time);
            At += time.Ticks * 100;
        }

        /// <summary>Some of its steps, each having started so many hours ago and ended now; with spans of other traces.</summary>
        public List<SpanRecord> Steps(params int[] hoursAgo)
        {
            var spans = hoursAgo.Select(ago => new SpanRecord
            {
                TraceId = Id, SpanId = new SpanId(++Came), ParentSpanId = new SpanId(99), StartTimeUnixNano = At - Minute - ago * HourNanos, DurationNanos = ago * HourNanos + 1000, Name = "step", ServiceName = "worker",
            }).ToList();
            if (withOthers || spans.Count == 0)
                spans.AddRange(Enumerable.Range(0, 3).Select(_ => new SpanRecord { TraceId = new TraceId(9, ++_others), SpanId = new SpanId(1), StartTimeUnixNano = At - Minute, DurationNanos = 1000, Name = "other", ServiceName = "other" }));
            return spans;
        }

        /// <summary>Such a flush some time after the last.</summary>
        public SpanSegment Flush(TimeSpan after, params int[] hoursAgo)
        {
            After(after);
            var file = Store.Write(Steps(hoursAgo).InMemory());
            Store.Add(file);
            return file;
        }

        public SpanSegment Latest => Store.Files.MaxBy(static file => file.Facts.Generation)!;

        /// <summary>All that came is in one row. The list is asked for one at a time: on one page of it the parts of a trace that know nothing of each other are put together.</summary>
        public void AssertIsWhole() => Assert.Equal([(long)Came], SpanSegmentJoinTests.RowsOf([.. Store.Files], Id, long.MinValue, long.MaxValue).Select(static row => row.Spans));
    }

    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A trace in three files, a step in each. At a start there is something with the last of them, or with the directory, and a flush has a step of the trace. When the file is there again and the trace goes on, its row has all
    /// steps, whatever kept the file away and wherever the clock is.
    /// </summary>
    [Theory]
    [InlineData("busy", 0)]
    [InlineData("busy", 90)]
    [InlineData("damaged", 0)]
    [InlineData("damaged", 90)]
    [InlineData("gone", 0)]
    [InlineData("newer", 0)]
    [InlineData("newer", 90)]
    [InlineData("not listed", 0)]
    [InlineData("not listed", 90)]
    [InlineData("not listed", 23 * 60)]
    public void A_trace_that_went_on_while_a_file_was_away_is_whole_when_that_is_there_again(string why, int minutesBack)
    {
        var its = new LongTrace(this);
        its.Start();
        for (int f = 0; f < 3; f++) its.Flush(FiveMinutes, 0);
        string  last = its.Latest.FilePath;
        string? away = last;
        its.Clock.By = TimeSpan.FromMinutes(-minutesBack);
        its.Start(fault: path => path != away ? null : why switch
                  {
                      "busy"    => new IOException("in use"),
                      "damaged" => new InvalidDataException("the copy is not finished"),
                      "gone"    => new FileNotFoundException("not there"),
                      _         => new OtherSpanFormatException(path, SegmentFormat.Version + 1),
                  },
                  listing: why != "not listed" ? null : directory => away is null ? Directory.GetFiles(directory, "*.trc") : throw new IOException("the volume is away"));
        Assert.Equal(why == "not listed" ? 0 : 2, its.Store.Files.Length);
        for (int f = 0; f < 2; f++) Assert.All(SpanSegmentJoinTests.OutlinesOf(its.Flush(FiveMinutes, 0)), static outline => Assert.Equal(OutlineLacks.WhatWasAway, outline.Lacks));

        away = null;
        its.After(FiveMinutes);
        if (why == "newer") its.Start();                                       // another version of the server is started
        else its.Store.Retry();
        Assert.Equal((5, false), (its.Store.Files.Length, its.Store.IsShort));
        for (int f = 0; f < 3; f++)
        {
            var outline = Assert.Single(SpanSegmentJoinTests.OutlinesOf(its.Flush(FiveMinutes, 0)));
            Assert.Equal((its.Came, OutlineLacks.Nothing, its.Latest.Facts.Generation), (outline.SpanCount, outline.Lacks, outline.Generation));
            its.AssertIsWhole();
        }
    }

    /// <summary>
    /// A file is known by its name while it does not open: of when its spans are, and not of when the traces are that it says something of. Its own span is what is in this one, and its outline is of all the days since that
    /// started. Whatever the name says, a flush says that it may lack something.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_that_does_not_open_may_have_more_than_its_name_says(bool isBusy)
    {
        var its = new LongTrace(this);
        its.Start();
        its.Flush(TimeSpan.FromHours(10), 0);
        its.Flush(TimeSpan.FromHours(2), 0);
        foreach (int hours in new[] { 28, 20, 10 }) its.Flush(TimeSpan.FromHours(hours));
        its.Flush(TimeSpan.FromHours(10), 0);
        its.Flush(TimeSpan.FromHours(5), 65);
        string? away = isBusy ? its.Latest.FilePath : null;
        its.Start(path => path == away ? new IOException("in use") : null);
        its.Flush(TimeSpan.FromHours(5), 0);
        away = null;
        its.After(FiveMinutes);
        its.Store.Retry();
        its.Flush(TimeSpan.FromHours(5), 0);
        its.AssertIsWhole();
    }

    /// <summary>
    /// Two files in turn do not open, at two starts, and each is there again before the next flush. The first makes an outline that is not to be gone by, and that is of days the second has spans of: whoever comes to it has to know
    /// that something was there, though it lacks some.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Files_that_are_away_in_turn_leave_nothing_out(bool others, bool firstDay, bool merging)
    {
        var its = new LongTrace(this);
        _clock.Advance(TimeSpan.FromHours(12));                                 // from midnight: files of one day are merged
        its.At = Now;
        its.Start();
        its.Flush(TimeSpan.FromHours(2), 0, 0, 0, 0, 0);
        its.Flush(TimeSpan.FromHours(20), 18);
        its.After(TimeSpan.FromHours(4));
        Assert.Equal(1, its.Store.Merge(Gate, CancellationToken.None));
        string first = its.Latest.FilePath, second = its.Flush(TimeSpan.FromHours(9)).FilePath;
        Without(others ? second : null, TimeSpan.FromHours(9), 0);
        Without(firstDay ? first : null, TimeSpan.FromHours(20), 5);
        Assert.Equal(its.Came, RowOf(its.Store, its.Id).SpanCount);             // in two rows, on a page of the list, while no flush has looked for them since
        its.Flush(TimeSpan.FromHours(20), 45);
        if (merging) its.Store.Merge(Gate, CancellationToken.None);
        its.AssertIsWhole();

        void Without(string? file, TimeSpan after, int hoursAgo)
        {
            string? away = file;
            its.Start(path => path == away ? new IOException("in use") : null);
            Assert.Equal(file is not null, its.Store.IsShort);
            its.Flush(after, hoursAgo);
            away = null;
            its.After(FiveMinutes);
            its.Store.Retry();
            Assert.False(its.Store.IsShort);
            if (merging) its.Store.Merge(Gate, CancellationToken.None);
        }
    }

    /// <summary>
    /// A file is there again just when a flush is being written, or before it is listed, or before one is that waited for another, whether that is listed too or not. What it wrote says of a trace that it may lack something: that
    /// is looked for all the same.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, true, false)]
    public void What_is_there_again_while_a_flush_is_written_is_not_missed(bool beforeItIsMade, bool waits, bool areListed = true)
    {
        var its = new LongTrace(this);
        its.Start();
        for (int f = 0; f < 3; f++) its.Flush(FiveMinutes, 0);
        string  last = its.Latest.FilePath;
        string? away = last;
        its.Start(path => path == away ? new IOException("in use") : null);
        its.After(FiveMinutes);
        if (beforeItIsMade) its.Store.WritingForTest = _ => ItIsThereAgain();
        var file = its.Store.Write(its.Steps(0).InMemory());
        its.Store.WritingForTest = null;
        if (!beforeItIsMade) ItIsThereAgain();
        var others = waits ? its.Store.Write(its.Steps().InMemory()) : null;
        its.Store.Add(file);
        if (areListed && others is not null) its.Store.Add(others);
        else others?.LetGo();
        its.Flush(FiveMinutes, 0);
        its.AssertIsWhole();

        void ItIsThereAgain()
        {
            away = null;
            its.Store.Retry();
            Assert.False(its.Store.IsShort);
        }
    }

    /// <summary>Two files were away. The one is there again, and in the middle of the next flush the other is too. No file was made between the two, but the second is as much a reason to look as the first was.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_is_there_again_right_after_something_else_is_not_missed(bool beforeItIsMade)
    {
        var its = new LongTrace(this);
        its.Start();
        for (int f = 0; f < 3; f++) its.Flush(FiveMinutes, 0);
        var away = its.Store.Files.OrderBy(static file => file.Facts.Generation).Skip(1).Select(static file => file.FilePath).ToList();
        its.Start(path => away.Contains(path) ? new IOException("in use") : null);
        its.Flush(FiveMinutes, 0);
        its.After(FiveMinutes);
        away.RemoveAt(1);
        its.Store.Retry();
        Assert.Equal((3, true), (its.Store.Files.Length, its.Store.IsShort));

        if (beforeItIsMade) its.Store.WritingForTest = _ => ItIsThereAgain();
        var file = its.Store.Write(its.Steps(0).InMemory());
        its.Store.WritingForTest = null;
        if (!beforeItIsMade) ItIsThereAgain();
        its.Store.Add(file);
        its.Flush(FiveMinutes, 0);
        its.AssertIsWhole();

        void ItIsThereAgain()
        {
            away.Clear();
            its.After(FiveMinutes);
            its.Store.Retry();
            Assert.False(its.Store.IsShort);
        }
    }

    // ── Places that are not handed over ────────────────────────────────────

    /// <summary>Has every read of some places of a file refused, for as long as it is asked to. How often they were asked for.</summary>
    private sealed class BadPlaces
    {
        public int Asked;

        public BadPlaces(SpanSegment file, Func<bool> are, params long[] places) => file.ReadingForTest = at =>
        {
            if (!places.Contains(at)) return;
            Asked++;
            if (are()) throw new IOException("Data error (cyclic redundancy check).");
        };
    }

    /// <summary>
    /// A page of a file is not handed over when a trace goes on that has spans there, for one flush after another. When it is handed over the trace has all its spans with the next flush it goes on in: whether it is a flush
    /// that finds that out, or a merge, which takes the file away with the place in it.
    /// </summary>
    [Theory]
    [InlineData("flush")]
    [InlineData("merge")]
    [InlineData("merge while a flush is written")]
    [InlineData("damaged")]
    public void What_was_not_handed_over_is_looked_for_when_it_is(string then)
    {
        var its = new LongTrace(this);
        its.Start();
        its.Flush(FiveMinutes, 0, 0);
        var  first = its.Latest;
        bool isBad = true;
        var  page  = new BadPlaces(first, () => isBad, first.Pages[0].Offset);
        for (int f = 0; f < 3; f++)
        {
            page.Asked = 0;
            var outline = SpanSegmentJoinTests.OutlinesOf(its.Flush(FiveMinutes, 0));
            // The first tries again in a moment, as whatever it is may be over. The others ask for the page before they look for anything, and in looking once more. An outline is there since the second.
            Assert.Equal(f == 0 ? 3 : 2, page.Asked);
            Assert.All(outline, one => Assert.Equal(((long)f, OutlineLacks.WhatWasAway), (one.SpanCount - 1, one.Lacks)));
            Assert.True(first.WithholdsAny);
        }

        isBad = false;
        switch (then)
        {
            case "damaged":
                first.ReadingForTest = at => { if (at == first.Pages[0].Offset) throw new InvalidDataException("not what was written"); };
                break;
            case "merge":
                Assert.Equal(1, its.Store.Merge(Gate, CancellationToken.None));
                break;
            case "merge while a flush is written":
                isBad = true;
                its.After(FiveMinutes);
                var file = its.Store.Write(its.Steps(0).InMemory());
                isBad = false;
                Assert.Equal(1, its.Store.Merge(Gate, CancellationToken.None));
                its.Store.Add(file);
                break;
        }
        its.Flush(FiveMinutes, 0);
        Assert.False(first.WithholdsAny && then == "flush");
        if (then == "damaged") Assert.Equal((its.Came - 2, OutlineLacks.Nothing), (Assert.Single(SpanSegmentJoinTests.OutlinesOf(its.Latest)).SpanCount, SpanSegmentJoinTests.OutlinesOf(its.Latest)[0].Lacks));
        else its.AssertIsWhole();
    }

    /// <summary>
    /// Flushes went without a page, and a merge of the files of the day before has read that since: another file is there instead, and nobody can ask the first one again. The outline the flushes made lies in a file that was not
    /// merged. It is not gone by all the same.
    /// </summary>
    [Fact]
    public void What_a_merge_has_read_that_flushes_went_without_is_there_again()
    {
        var its = new LongTrace(this);
        _clock.Advance(TimeSpan.FromHours(12));                                 // from midnight: files of one day are merged
        its.At = Now;
        its.Start();
        its.Flush(TimeSpan.FromHours(20), 0, 0);
        var first = its.Latest;
        its.Flush(TimeSpan.FromHours(1));
        bool isBad = true;
        _ = new BadPlaces(first, () => isBad, first.Pages[0].Offset);
        its.Flush(TimeSpan.FromHours(5), 0);
        its.Flush(FiveMinutes, 0);
        Assert.Equal((2L, OutlineLacks.WhatWasAway), Assert.Single(SpanSegmentJoinTests.OutlinesOf(its.Latest).ConvertAll(static one => (one.SpanCount, one.Lacks))));
        isBad = false;
        Assert.Equal(1, its.Store.Merge(Gate, CancellationToken.None));
        Assert.DoesNotContain(first, its.Store.Files);
        its.Flush(FiveMinutes, 0);
        its.AssertIsWhole();
    }

    /// <summary>
    /// A flush that had no memory to look for the rest of a trace makes an outline of what it has itself, when that is more than a page. The next one does not go by that, though no file has refused anything. What it would
    /// miss lies in the midst of the outline, where a list takes it to be counted.
    /// </summary>
    [Fact]
    public void What_there_was_no_memory_to_look_for_is_looked_for_by_the_next_flush()
    {
        var its = new LongTrace(this);
        its.Start();
        its.Flush(FiveMinutes, 0, 0);
        its.Latest.ReadingForTest = static _ => throw new OutOfMemoryException();
        its.After(FiveMinutes);
        var file = its.Store.Write(its.Steps([1, .. new int[39]]).InMemory());
        its.Latest.ReadingForTest = null;
        its.Store.Add(file);
        var outline = Assert.Single(SpanSegmentJoinTests.OutlinesOf(file));
        Assert.Equal((40L, OutlineLacks.WhatWasAway), (outline.SpanCount, outline.Lacks));
        its.Flush(FiveMinutes, 0);
        its.AssertIsWhole();
    }

    /// <summary>
    /// Some traces go on that have spans on pages of several files, and none of these pages is handed over. The flush does without them all. Those after it are of other traces: each asks for four of the places that were asked for
    /// longest ago, whichever files they are in, and for more only when it is handed over something. So each has its turn, and what there is an answer to is not asked for any more.
    /// </summary>
    [Fact]
    public void Of_many_places_that_were_not_handed_over_each_flush_asks_for_a_few()
    {
        const int Files = 3, Pages = 5;
        ulong others = 0;
        var store = Start(before: static s => s.PageSize = new PageSize(1, 100_000));
        for (int f = 0; f < Files; f++) Add([.. Enumerable.Range(1, Pages).Select(t => One(new TraceId(1, (ulong)(f * Pages + t)), 1))]);
        var asked  = new List<(string File, long Place)>();
        var faults = new Dictionary<(string File, long Place), Exception?>();
        foreach (var file in store.Files)
        {
            foreach (var page in file.Pages) faults.Add((file.Name, page.Offset), new IOException("Data error (cyclic redundancy check)."));
            file.ReadingForTest = at =>
            {
                if (!faults.TryGetValue((file.Name, at), out var fault)) return;
                asked.Add((file.Name, at));
                if (fault is not null) throw fault;
            };
        }
        Assert.Equal(Files * Pages, faults.Count);
        Assert.All(store.Files, static file => Assert.False(file.WithholdsAny));

        // It tries three times. What else asks for them is not waited for.
        AsksFor(3 * Files * Pages, Enumerable.Range(1, Files * Pages).Select(t => One(new TraceId(1, (ulong)t), 2)));
        var all = asked[^(Files * Pages)..];
        Assert.Equal(faults.Keys.Order(), all.Order());
        Assert.Equal(Files, store.Files.Count(static file => file.WithholdsAny));
        var read = SpanReadSession.Rent();
        foreach (var file in store.Files.Where(static file => file.WithholdsAny)) Assert.Throws<IOException>(() => file.OpenPage(0, read));
        SpanReadSession.Return(read);
        long returned = Returned();

        // In turns: whatever was refused is the last again.
        var turns = new Queue<(string, long)>(all);
        for (int flush = 0; flush < 6; flush++) AsksInTurn(4);
        Assert.Equal(returned, Returned());

        // What is handed over, and what is known to be damaged, costs no refusal and is asked for no more.
        var next = turns.ToArray();
        (faults[next[1]], faults[next[2]], faults[next[6]], faults[next[9]]) = (null, new InvalidDataException("not what was written"), null, null);
        for (int flush = 0; flush < 2; flush++)
        {
            AsksInTurn(6);
            Assert.True(Returned() > returned);
            returned = Returned();
        }
        Assert.Equal(Files * Pages - 4, turns.Count);
        for (int flush = 0; flush < 6; flush++) AsksInTurn(4);
        Assert.Equal(returned, Returned());
        foreach (var place in turns) faults[place] = null;
        AsksInTurn(turns.Count);
        Assert.All(store.Files, static file => Assert.False(file.WithholdsAny));
        AsksInTurn(0);

        // The next places, up to the fourth that is refused.
        void AsksInTurn(int count)
        {
            var some = turns.Take(count).ToArray();
            Assert.True(some.Count(place => faults[place] is IOException) == Math.Min(4, count) || count == turns.Count);
            AsksFor(count, []);
            Assert.Equal(some, asked);
            foreach (var place in some)
                if (turns.Dequeue() is var one && faults[place] is IOException) turns.Enqueue(one);
        }

        void AsksFor(int count, IEnumerable<SpanRecord> spans)
        {
            asked.Clear();
            Add([.. spans, One(new TraceId(9, ++others), 1)]);
            Assert.Equal(count, asked.Count);
        }

        long Returned()
        {
            var list = store.Hold();
            try { return list.Older.Returned; }
            finally { list.LetGo(); }
        }

        void Add(List<SpanRecord> spans)
        {
            _clock.Advance(FiveMinutes);
            store.Add(store.Write(spans.InMemory()));
        }

        SpanRecord One(TraceId trace, ulong span) => new() { TraceId = trace, SpanId = new SpanId(span), ParentSpanId = new SpanId(99), StartTimeUnixNano = Now - Minute, DurationNanos = 1000, Name = "step", ServiceName = "worker" };
    }

    /// <summary>
    /// A merge ends while a flush looks for its traces, and only then does a file refuse something to the flush that the merge has taken away. When the merge changed the list no flush had gone without anything, and nobody asks that file
    /// again. What the flush made of the trace is not gone by all the same.
    /// </summary>
    [Fact]
    public void What_a_file_refuses_after_a_merge_has_taken_it_away_is_not_missed()
    {
        var its = new LongTrace(this, withOthers: true);
        its.Start();
        its.Flush(FiveMinutes, 0, 0);
        var first = its.Latest;
        its.Start(path => path == first.FilePath ? new IOException("in use") : null);
        its.Flush(FiveMinutes, 0);                      // knows nothing of the first
        its.After(TimeSpan.FromMinutes(11));
        its.Start();
        its.Flush(FiveMinutes);
        its.Flush(FiveMinutes);
        first = Assert.Single(its.Store.Files, file => file.Name == first.Name);
        var  pages  = first.Pages.Select(static page => page.Offset).ToHashSet();
        int  merged = -1;
        foreach (var file in its.Store.Files)
            file.ReadingForTest = at =>
            {
                if (merged < 0)
                {
                    merged = 0;
                    merged = its.Store.Merge(Gate, CancellationToken.None);
                }
                if (merged > 0 && file == first && pages.Contains(at)) throw new IOException("not now");
            };
        var outline = Assert.Single(SpanSegmentJoinTests.OutlinesOf(its.Flush(FiveMinutes, 0)), one => one.Id.Equals(its.Id));
        Assert.Equal((1, 2L, OutlineLacks.WhatWasAway), (merged, outline.SpanCount, outline.Lacks));
        Assert.DoesNotContain(first, its.Store.Files);
        its.Flush(FiveMinutes, 0);
        its.AssertIsWhole();
    }

    /// <summary>
    /// Between two flushes many reads ask what the files have of the traces that go on. One that was not handed over a place finds what it can, and says that some is missing; so does the next, which looks for the traces that have
    /// something there and for no others. After a few times in a row nobody asks for it until the next flush, and nobody does at all when a flush has gone without it: a list of traces is read several times a second. When it is
    /// handed over all is found.
    /// </summary>
    [Fact]
    public void Reads_ask_a_few_times_for_what_was_not_handed_over()
    {
        var store = Start(before: static s => s.PageSize = new PageSize(16, 100_000));
        TraceId there = new(1, 1), away = new(1, 2), beside = new(1, 3), another = new(1, 4);
        Add(there, 1);
        var bad = Add(away, 1, One(beside, 1));
        Add(another, 1);
        Assert.Single(bad.Pages);
        bool isBad = true;
        long page  = bad.Pages[0].Offset;
        int  reads = 0, asked = 0;
        foreach (var file in store.Files)
            file.ReadingForTest = at =>
            {
                reads++;
                if (file != bad || at != page) return;
                asked++;
                if (isBad) throw new IOException("Data error (cyclic redundancy check).");
            };
        List<SpanRecord> goOn = [One(there, 2), One(away, 2), One(another, 2)];

        // Three times in vain, and once more; and it begins anew when it was handed over in between, or when there is a new file.
        for (int time = 0; time < 2; time++)
        {
            AssertFinds(isWhole: false, pages: 1);
            int first = reads;
            for (int i = 0; i < 2; i++)
            {
                AssertFinds(isWhole: false, pages: 1);
                Assert.InRange(reads, 1, first - 2);
            }
            if (time > 0) break;
            isBad = false;
            AssertFinds(isWhole: true, pages: 1);
            AssertFinds(isWhole: true, pages: 0);
            Assert.Equal(0, reads);
            isBad = true;
            for (int i = 0; i < 3; i++)
            {
                asked = 0;
                Assert.True(Join(store, [One(beside, 2)]).LacksSome);
                Assert.Equal(1, asked);
            }
            Add(new TraceId(5, 5), 1);
        }
        AssertFinds(isWhole: false, pages: 1);
        AssertFinds(isWhole: false, pages: 1);          // for the last time, and what was found is remembered
        for (int i = 0; i < 3; i++)
        {
            AssertFinds(isWhole: false, pages: 0);
            Assert.Equal(0, reads);
        }
        AsksOnce(beside);
        isBad = false;
        AssertFinds(isWhole: false, pages: 0);
        Add(new TraceId(5, 6), 1);
        AssertFinds(isWhole: true, pages: 1);
        AssertFinds(isWhole: true, pages: 0);

        // A flush goes without it.
        isBad = true;
        Add(away, 3);
        AsksOnce(beside);

        // Who needs it for another trace, when it is known not to be handed over.
        void AsksOnce(TraceId other)
        {
            for (int i = 0; i < 2; i++)
            {
                asked = 0;
                Assert.True(Join(store, [One(other, 2)]).LacksSome);
                Assert.Equal(1 - i, asked);
            }
        }

        void AssertFinds(bool isWhole, int pages)
        {
            reads = asked = 0;
            var found = Join(store, goOn);
            Assert.Equal((isWhole, pages), (!found.LacksSome, asked));
            Assert.Equal((2L, isWhole ? 2L : 1L, 2L), (found.Traces[there].SpanCount, found.Traces[away].SpanCount, found.Traces[another].SpanCount));
        }

        SpanSegment Add(TraceId trace, ulong span, params SpanRecord[] more)
        {
            _clock.Advance(FiveMinutes);
            SpanRecord[] all = [One(trace, span), .. more];
            var file = store.Write(all.InMemory());
            store.Add(file);
            return file;
        }

        SpanRecord One(TraceId trace, ulong span) => new() { TraceId = trace, SpanId = new SpanId(span), ParentSpanId = new SpanId(99), StartTimeUnixNano = Now - Minute, DurationNanos = 1000, Name = "step", ServiceName = "worker" };
    }

    // ── What it costs ───────────────────────────────────────────────

    /// <summary>
    /// A week of a store: every hour a flush of short traces, some of them cut by it, and of traces that never end. From the second day on there is one odd thing. It costs a flush some reads, and no more of them from day to day: what
    /// is odd stays for years, and a flush that read a little more of the store each day would read all of it in the end.
    /// </summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("a sender two days ahead")]
    [InlineData("a span a year ahead")]
    [InlineData("a file that does not open")]
    [InlineData("a file that does not open, and readers are refused a page for a moment")]
    [InlineData("a file that does not open, and flushes are refused a page for a moment")]
    [InlineData("a page that is not handed over")]
    public void One_odd_thing_does_not_make_the_flushes_read_more_every_day(string odd)
    {
        const int Days = 7, Flushes = 24;
        _clock.Advance(TimeSpan.FromHours(12));
        string? away = null;
        string  bad  = "";
        long    badPage = 0, flushReads = 0, listReads = 0;
        bool    refusesOnce = false;
        ulong   trace = 0;
        var cut   = new List<SpanRecord>();
        var reads = new List<(long Flush, long List)>();
        var store = StartHere();
        for (int flush = 0; flush < Days * Flushes; flush++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            if (flush == Flushes)
            {
                var one = store.Files.MaxBy(static f => f.Facts.Generation)!;
                if (odd == "a page that is not handed over") (bad, badPage) = (one.Name, one.Pages[^1].Offset);
                if (odd.StartsWith("a file that does not open", StringComparison.Ordinal))
                {
                    away  = one.FilePath;
                    store = StartHere();
                }
            }
            // What reads ask for before the flush, twice: the second time it is known.
            var spans = Some(flush);
            for (int time = 0; time < 2; time++) Count(ref listReads, isCounted: time == 1, () => Join(store, spans.GetRange(0, spans.Count / 2)));
            if (flush > Flushes && odd.Contains("readers are refused"))
            {
                var file  = store.Files[flush % store.Files.Length];
                bool isBad = true;
                file.ReadingForTest = _ => { if (isBad) throw new IOException("in use"); };
                var read = SpanReadSession.Rent();
                Assert.Throws<IOException>(() => file.OpenPage(0, read));
                isBad = false;
                file.OpenPage(0, read);
                SpanReadSession.Return(read);
            }
            SpanSegment made = null!;
            refusesOnce = flush > Flushes && flush % 6 == 0 && odd.Contains("flushes are refused");
            Count(ref flushReads, isCounted: true, () => made = store.Write(spans.InMemory()));
            Assert.False(refusesOnce);
            store.Add(made);
            store.Merge(Gate, CancellationToken.None);
            if ((flush + 1) % Flushes != 0) continue;
            reads.Add((flushReads / Flushes, listReads / Flushes));
            flushReads = listReads = 0;
        }
        string said = $"{odd}: {string.Join(", ", reads)}";

        Assert.True(reads[^1].Flush <= reads[^3].Flush * 1.05 && reads[^1].Flush <= 120, said);
        Assert.True(reads.TrueForAll(static day => day.List == 0), said);

        SpanSegmentStore StartHere() => Start(before: s =>
        {
            s.PageSize = new PageSize(64, 1 << 20);
            s.OpenFile = path => path == away ? throw new UnauthorizedAccessException("not yours") : SpanSegment.Open(path);
        });

        void Count(ref long reads, bool isCounted, Action act)
        {
            long its = 0;
            foreach (var file in store.Files)
            {
                bool isBad = file.Name == bad;
                file.ReadingForTest = at =>
                {
                    its++;
                    if (isBad && at == badPage) throw new IOException("Data error (cyclic redundancy check).");
                    if (!refusesOnce) return;
                    refusesOnce = false;
                    throw new IOException("in use");
                };
            }
            act();
            foreach (var file in store.Files) file.ReadingForTest = file.Name != bad ? null : at => { if (at == badPage) throw new IOException("Data error (cyclic redundancy check)."); };
            if (isCounted) reads += its;
        }

        List<SpanRecord> Some(int flush)
        {
            var spans = new List<SpanRecord>(cut);
            cut.Clear();
            for (int t = 0; t < 40; t++)
            {
                var id = new TraceId(1, ++trace);
                for (ulong s = 1; s <= 3; s++) (t % 10 == 0 && s == 3 ? cut : spans).Add(One(id, s, Now - (50 - t) * Minute + (long)s));
            }
            for (ulong e = 1; e <= 40; e++)
                for (int i = 0; i < 4; i++) spans.Add(One(new TraceId(2, e), (ulong)(flush * 4 + i) + 1, Now - i * 10 * Minute));
            if (odd == "a sender two days ahead" && flush >= Flushes) spans.Add(One(new TraceId(3, (ulong)flush), 1, Now + 48 * HourNanos));
            if (odd == "a span a year ahead" && flush == Flushes) spans.Add(One(new TraceId(3, 1), 1, Now + 365 * 24 * HourNanos));
            return spans;
        }

        static SpanRecord One(TraceId id, ulong span, long at) => new() { TraceId = id, SpanId = new SpanId(span), ParentSpanId = new SpanId(span == 1 ? 0UL : 1UL), StartTimeUnixNano = at, DurationNanos = 1000, Name = "step", ServiceName = "worker" };
    }

    // ── What goes with its term ─────────────────────────────────────────

    /// <summary>
    /// A trace that is older than the term, in a store that merges what it can after every flush and lets go of what is past its term. Of what went the outlines count some for as long as they are gone by. One that is made anew counts what
    /// is there, and that may be less; but whatever came last is in either, and so is all that did not go.
    /// </summary>
    /// <param name="steps">In hours, when each started, ended and is flushed.</param>
    /// <param name="flushes">When there is a flush. Each has a hundred spans of others too.</param>
    /// <param name="odd">What happens to the flush after 144 hours: it can read nothing, or the newest file does not open.</param>
    [Theory]
    [InlineData("33 33 33, 63 63 63, 101 101 101, 65 65 110, 119 119 119", "32 33 63 95 101 110 119", "nothing")]
    [InlineData("89 89 89, 106 106 106, 135 135 135, 164 164 164, 113 113 169", "37 89 106 134 135 164 169", "nothing")]
    [InlineData("", "11 12 24 36 48 60 72 84 96 108 120 132 144 156 168 180 192", "nothing")]
    [InlineData("", "11 12 24 36 48 60 72 84 96 108 120 132 144 156 168 180 192", "blind")]
    [InlineData("", "11 12 24 36 48 60 72 84 96 108 120 132 144 156 168 180 192", "busy")]
    public void What_goes_with_its_term_takes_no_later_span_with_it(string steps, string flushes, string odd)
    {
        const int Term = 72, OddAt = 144;
        _clock.Advance(TimeSpan.FromHours(12));
        var     trace = new TraceId(7, 7);
        long    begun = Now;
        long[]  at    = Array.ConvertAll(flushes.Split(' '), long.Parse);
        long[][] its  = steps == "" ? [.. at[1..].Select(static hour => new[] { hour, hour, hour })] : Array.ConvertAll(steps.Split(", "), static s => Array.ConvertAll(s.Split(' '), long.Parse));
        string? away  = null;
        ulong   others = 0;
        long    before = 0, gone = 0;
        bool    isMadeAnew = false;
        var     store = StartHere();
        _clock.Advance(TimeSpan.FromHours(at[0]));
        for (int f = 1; f < at.Length; f++)
        {
            _clock.Advance(TimeSpan.FromTicks((begun + at[f] * HourNanos - Now) / 100));
            var some = Enumerable.Range(0, its.Length).Where(i => its[i][2] == at[f]).Select(i => One(trace, (ulong)i + 1, its[i][0], its[i][1])).ToList();
            int own  = some.Count;
            for (int i = 0; i < 100; i++) some.Add(One(new TraceId(9, ++others), 1, at[f - i % 2], at[f - i % 2]));
            bool isOdd = at[f] == OddAt && odd != "nothing";
            if (isOdd && odd == "busy")
            {
                away  = store.Files.MaxBy(static file => file.Facts.Generation)!.FilePath;
                store = StartHere();
                away  = null;
            }
            if (isOdd && odd == "blind") foreach (var file in store.Files) file.ReadingForTest = static _ => throw new IOException("not now");
            var made = store.Write(some.InMemory());
            foreach (var file in store.Files) file.ReadingForTest = null;
            store.Add(made);
            if (store.IsShort)
            {
                _clock.Advance(TimeSpan.FromSeconds(30));
                store.Retry();
                Assert.False(store.IsShort);
            }

            long said = Said(), there = store.Files.SelectMany(SpanSegmentTests.SpansOf).Count(span => span.TraceId.Equals(trace));
            isMadeAnew |= said == there && gone > 0;
            if (!isOdd) Assert.True(said == before + own || said == there, $"after {at[f]} hours {own} came, and the rows go from {before} spans to {said}; {there} are there");
            store.Merge(Gate, CancellationToken.None);
            if (!isOdd) Assert.Equal(said, Said());
            gone  += store.DeleteBefore(Now - Term * HourNanos);
            before = Said();
        }
        Assert.InRange(gone, 1, at.Length);
        Assert.Equal(steps != "" || odd != "nothing", isMadeAnew);

        long Said()
        {
            var list = store.Hold();
            try
            {
                using var read = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100_000), list.Files, new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
                return read.Read(default, default).Rows.Where(row => row.TraceId.Equals(trace)).Sum(static row => (long)row.SpanCount);
            }
            finally { list.LetGo(); }
        }

        SpanSegmentStore StartHere() => Start(before: s => s.OpenFile = path => path == away ? throw new IOException("in use") : SpanSegment.Open(path));

        SpanRecord One(TraceId id, ulong number, long from, long to) => new()
        {
            TraceId = id, SpanId = new SpanId(number), ParentSpanId = new SpanId(99), StartTimeUnixNano = begun + from * HourNanos, DurationNanos = (to - from) * HourNanos, Name = "step", ServiceName = "worker",
        };
    }

    /// <summary>Looks in the files for the traces of spans that no file has, as every read does.</summary>
    private static UnflushedSpans Join(SpanSegmentStore store, List<SpanRecord> spans)
    {
        var list = store.Hold();
        var read = SpanReadSession.Rent();
        try
        {
            var unflushed = new UnflushedSpans();
            unflushed.Add(spans.InMemory());
            unflushed.Join(list.Older, list.Files, read, null, static (_, _) => { });
            return unflushed;
        }
        finally
        {
            SpanReadSession.Return(read);
            list.LetGo();
        }
    }
}
