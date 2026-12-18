using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A COMPACTION THAT DID NOT FINISH LEAVES ON DISK. A compaction puts its merged segment in place, moves the
/// catalog from its sources to it, and then deletes the sources' files, once, best effort. A delete refused (on
/// Windows, a handle that does not share delete) left a source's <c>.trc</c> without its sidecars; a server stopped
/// between the catalog's move and the deletes left every file of the sources; one stopped between the merged
/// segment's rename and the catalog's move left the merged segment beside its catalogued sources. The next start
/// adopted what the catalog did not name, beside catalogued segments holding the same spans, and every read that
/// adds segments up counted them twice.
///
/// <para>Two answers, both here: the engine's own readers share delete, so a read does not keep a file a merge
/// takes; and the start moves an uncatalogued segment whose every span the catalogued segments hold — one of them
/// or several — into <c>redundant/</c> instead of adopting it, adopts anything short of that, as before, and
/// retention removes what it moved with the window it holds.</para>
///
/// <para>Since the catalog lists the files a merge lets go of, a start deletes a leftover the list names
/// (<see cref="LetGoFileTests"/>), and what comes here is what it does not: a leftover a build before that list
/// left, or one whose list a manifest write refused. The tests that leave a merge's sources model that with
/// <see cref="AsAnEarlierBuildLeftIt"/>.</para>
/// </summary>
public sealed class MergeSourceLeftoverTests : IDisposable
{
    private const long Ms   = 1_000_000L;
    private const long Hour = 3_600_000L * Ms;
    private static readonly DateTimeOffset Base     = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;
    // A minute each side: the trace volume of a sealed segment stands at the middle of its ten-second cell.
    private static readonly DateTimeOffset From     = Base.AddMinutes(-1);
    private static readonly DateTimeOffset To       = Base.AddMinutes(1);

    private readonly string                   _root = Path.Combine(Path.GetTempPath(), "ameto-leftover-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public MergeSourceLeftoverTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_root);
    }

    // ── A read does not keep a file a merge takes ───────────────────────────────

    /// <summary>
    /// A MERGE DELETES A SOURCE A SPAN SCAN IS READING. The scan holds its cursor on the first segment it reads,
    /// inside a block, while the merge takes both sources and deletes them: the delete goes through — on Windows
    /// because the scan's handle shares delete — and the scan ends without a part it could not read (a source
    /// gone under it is a handover). The next start finds the merged segment alone and counts the window once.
    /// </summary>
    [Fact]
    public async Task A_merge_deletes_a_source_a_span_scan_is_reading()
    {
        string dir = Dir("under-a-reader");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath)];
        Assert.Equal(2, sources.Length);

        using var inside = new ManualResetEventSlim();
        using var go     = new ManualResetEventSlim();
        e._scanBlockDecodedForTest = _ =>
        {
            e._scanBlockDecodedForTest = null;
            inside.Set();
            Assert.True(go.Wait(TimeSpan.FromSeconds(30)), "the test never let the scan go on");
        };
        var page = Task.Run(() => Scan(e, "{}"));
        string merged;
        try
        {
            Assert.True(inside.Wait(TimeSpan.FromSeconds(30)), "the scan never reached a block");
            e.CompactSmallSegments();
            merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
            Assert.DoesNotContain(merged, sources);
            // The name goes at once where Windows deletes with POSIX semantics (NTFS); on FAT/exFAT or an SMB share
            // a delete-pending name stays until the scan's handle closes, and this would fail there.
            Assert.All(sources, f => Assert.False(File.Exists(f), $"the merge could not delete {Path.GetFileName(f)}, which a scan was reading"));
        }
        finally { go.Set(); }
        var (_, floor) = await page;
        Assert.False(floor.Unreadable);

        e.Dispose();
        var reopened = Open(dir);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(200L, await SpansCounted(reopened));
    }

    // ── What the start does with a file the catalog does not name ──────────────────

    /// <summary>
    /// A MERGE'S SOURCE LEFT ON DISK IS SET ASIDE AT THE NEXT START, AND COUNTED ONCE. "held": a program held the
    /// source's <c>.trc</c> without sharing delete when the merge deleted it — on Windows the <c>.trc</c> stays and
    /// its sidecars go; where the system unlinks an open file, the test puts the <c>.trc</c> back, to the same
    /// state. "crashed": the server stopped between the catalog's move and the deletes — every file of both sources
    /// stays. Either way the next start moves what the merged segment holds into <c>redundant/</c>, says so, and
    /// counts each span once where it used to count it twice: the window statistics (after the rebuild of the
    /// sidecar a held source lost), the trace volume, the spans a scan examines.
    /// </summary>
    [Theory]
    [InlineData("held")]
    [InlineData("crashed")]
    public async Task A_merge_source_left_on_disk_is_set_aside_at_the_next_start_and_counted_once(string how)
    {
        string dir = Dir("left-" + how), kept = Dir("kept-" + how);
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];
        string   held    = sources[0];
        string[] left    = how == "held" ? [held] : [.. sources.SelectMany(FilesOf)];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));

        var holder = how == "held" ? new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        try { e.CompactSmallSegments(); }
        finally { holder?.Dispose(); }
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);
        if (how == "held") Assert.False(File.Exists(Path.ChangeExtension(held, ".stats")), "the merge's delete kept the sidecars");
        e.Dispose();
        AsAnEarlierBuildLeftIt(dir);

        var log      = new Lines();
        var reopened = Open(dir, log);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.All(left, f =>
        {
            Assert.False(File.Exists(f), $"{Path.GetFileName(f)} is still in the data directory");
            Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(f))), $"{Path.GetFileName(f)} is not in {aside}");
        });
        foreach (string trc in left.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal)))
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(trc),    StringComparison.Ordinal)
                                     && l.Message.Contains(Path.GetFileName(merged), StringComparison.Ordinal)
                                     && l.Message.Contains("nothing was deleted",    StringComparison.Ordinal));

        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.Equal(200,  (await reopened.GetTraceVolumeAsync(From, To, 10)).TotalTraces);
        var list = await reopened.GetTraceListAsync(From, To, null, null, null, null, null, 1_000);
        Assert.Equal(200, list.Rows.Count);
        Assert.All(list.Rows, static r => Assert.Equal(1u, r.SpanCount));
        var (spans, floor) = await Scan(reopened, "{}");
        Assert.Equal((200L, 200L, 200), (floor.Examined, floor.Selected, spans.Count));
    }

    /// <summary>
    /// A SPAN WRITTEN TWICE — a client that sent its batch again — is one span to the comparison: a source that
    /// holds it twice is held by the merged segment all the same and goes aside, and the window counts the merged
    /// segment's spans alone.
    /// </summary>
    [Fact]
    public async Task A_leftover_with_a_span_written_twice_is_set_aside()
    {
        string dir = Dir("twice"), kept = Dir("twice-kept");
        var e = Open(dir, load: false);
        Write(e, 1, BaseNano);                                   // the first source's first span, sent twice
        WriteTwoSources(e);
        string[] left = [.. e.ColdSegmentsForTest.SelectMany(static s => FilesOf(s.FilePath))];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        Assert.Single(e.ColdSegmentsForTest);
        e.Dispose();
        AsAnEarlierBuildLeftIt(dir);
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);

        var reopened = Open(dir);
        var merged   = Assert.Single(reopened.ColdSegmentsForTest);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Assert.All(left, f => Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(f))), $"{Path.GetFileName(f)} is not in {aside}"));
        Assert.Equal((long)merged.SpanCount, await SpansCounted(reopened));
    }

    /// <summary>
    /// A LEFTOVER THE START CANNOT COMPARE IS ADOPTED, AND SAID. Both sources of a merge are left on disk, as a
    /// crash leaves them; at the next start the comparison cannot be made — "too large": more spans than the
    /// start compares in one compaction pass's memory; "read fails": a read it needs throws; "count short": the
    /// walk of the file reads fewer spans than its header counts, as a footer torn short ends it, so "every
    /// span" would be every span the walk reached; "count long": it reads more, past the array its header
    /// sized — and past the memory the header's count was held to. A doubt adopts: the start goes on, nothing
    /// goes aside, the copies count twice, and a warning names each source and the catalogued segment it was
    /// to be compared with.
    /// </summary>
    [Theory]
    [InlineData("too large")]
    [InlineData("read fails")]
    [InlineData("count short")]
    [InlineData("count long")]
    public async Task A_leftover_the_start_cannot_compare_is_adopted_and_said(string why)
    {
        string dir = Dir("doubt-" + why.Replace(' ', '-')), kept = Dir("doubt-kept-" + why.Replace(' ', '-'));
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] left = [.. e.ColdSegmentsForTest.SelectMany(static s => FilesOf(s.FilePath))];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();
        AsAnEarlierBuildLeftIt(dir);
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);
        if (why.StartsWith("count", StringComparison.Ordinal))
            foreach (string trc in left.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal)))
            {
                byte[] bytes = File.ReadAllBytes(trc);
                var    count = bytes.AsSpan(6, 4);                 // the header's span count, after the magic and the version
                uint   was   = BinaryPrimitives.ReadUInt32LittleEndian(count);
                BinaryPrimitives.WriteUInt32LittleEndian(count, why == "count short" ? was + 1 : was - 1);
                File.WriteAllBytes(trc, bytes);
            }

        var log = new Lines();
        // One span short of a source's hundred: the merge budget the comparison is held to.
        var options  = why == "too large" ? new TracesOptions { MergeBudgetBytes = 99L * TraceStorageEngine.SetAsideBytesPerSpan } : null;
        var reopened = Open(dir, log, load: false, options);
        if (why == "read fails") reopened._setAsideComparingForTest = static (_, _) => throw new IOException("injected");
        reopened.LoadColdSegments();

        Assert.False(reopened.ColdTierIncompleteForTest);
        Assert.Equal(3, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        foreach (string trc in left.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal)))
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(trc),    StringComparison.Ordinal)
                                     && l.Message.Contains(Path.GetFileName(merged), StringComparison.Ordinal)
                                     && l.Message.Contains("it is adopted, as before", StringComparison.Ordinal));
        Assert.Equal(400L, await SpansCounted(reopened));
    }

    /// <summary>
    /// AN UNCATALOGUED SEGMENT WITH SPANS OF ITS OWN IS ADOPTED, as every one was before: a catalogued segment
    /// covers its range, but holds none of its spans ("own spans") or only half ("partly held") — a flush the
    /// server stopped between its rename and its catalog write, a file that may be the only copy of the rest.
    /// Nothing goes aside, nothing is said, and every span of both is counted, the shared ones twice.
    /// </summary>
    [Theory]
    [InlineData("own spans")]
    [InlineData("partly held")]
    public async Task An_uncatalogued_segment_with_spans_of_its_own_is_adopted(string how)
    {
        string dir = Dir("adopt-" + how.Replace(' ', '-')), other = Dir("adopt-source-" + how.Replace(' ', '-'));
        var e = Open(dir, load: false);
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);    // [Base, Base + 99 ms]
        Flush(e);
        e.Dispose();

        // Twenty spans inside that range, written by another engine: ten of them the catalogued segment's own
        // spans 11..20 when "partly held", the rest — or all — spans it does not have.
        var o = Open(other, load: false);
        for (int k = 0; k < 20; k++)
            Write(o, how == "partly held" && k < 10 ? 11 + (ulong)k : 1_000 + (ulong)k, BaseNano + (10 + k) * Ms);
        Flush(o);
        string foreign = Assert.Single(o.ColdSegmentsForTest).FilePath;
        o.Dispose();
        foreach (string f in FilesOf(foreign, withIndex: false)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(2, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.DoesNotContain(log.All, l => l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Equal(120L, await SpansCounted(reopened));
    }

    /// <summary>
    /// THE HOLDER MUST BE CATALOGUED. Two uncatalogued copies of one segment each hold every span of the other;
    /// a start that took "any other segment" for the holder would move both aside, and their spans with them.
    /// Both are adopted. (The directory has a catalogued segment of its own, thirty seconds on: a start with no
    /// catalogued segment at all compares nothing.)
    /// </summary>
    [Fact]
    public async Task Two_uncatalogued_copies_of_one_segment_are_both_adopted()
    {
        string dir = Dir("two-copies"), other = Dir("two-copies-source");
        var e = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 500 + (ulong)k, BaseNano + (30_000 + k) * Ms);
        Flush(e);
        e.Dispose();

        var o = Open(other, load: false);
        for (int k = 0; k < 20; k++) Write(o, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(o);
        string foreign = Assert.Single(o.ColdSegmentsForTest).FilePath;
        o.Dispose();
        // The name's last part is a nonce: a second one names a second segment of the same range and count.
        string name   = Path.GetFileNameWithoutExtension(foreign);
        string second = name[..(name.LastIndexOf('-') + 1)] + "0badc0de";
        foreach (string f in FilesOf(foreign, withIndex: false))
        {
            File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
            File.Copy(f, Path.Combine(dir, second + Path.GetExtension(f)));
        }

        var reopened = Open(dir);
        Assert.Equal(3, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(50L, await SpansCounted(reopened));
    }

    /// <summary>
    /// A MERGED SEGMENT THE SERVER STOPPED BEFORE CATALOGUING IS SET ASIDE. The merge put its segment in place and
    /// the server stopped before the catalog moved to it: the sources stay catalogued and on disk, and the merged
    /// segment lies beside them, named by nothing. Neither source covers its range; the two hold its spans between
    /// them. The next start moves it aside, names both, and counts each span once.
    /// </summary>
    [Fact]
    public async Task A_merged_segment_the_server_stopped_before_cataloguing_is_set_aside()
    {
        string dir = Dir("merged-uncatalogued");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];
        // The stop: once the merged segment is in place, before the pass claims or catalogues anything.
        e._compactionStageForTest = static stage =>
        {
            if (stage == TraceStorageEngine.CompactionStage.Merged) throw new IOException("the server stopped");
        };
        e.CompactSmallSegments();
        e._compactionStageForTest = null;
        string merged = Assert.Single(Directory.GetFiles(dir, "*.trc"), f => !sources.Contains(f));
        Assert.False(File.Exists(Path.ChangeExtension(merged, ".tix")), "the merged segment's index run is the catalog step's");
        e.Dispose();

        var log      = new Lines();
        var reopened = Open(dir, log);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Assert.Equal(sources, reopened.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(merged), "the merged segment is still in the data directory");
        Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(merged))), $"the merged segment is not in {aside}");
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains(Path.GetFileName(merged),     StringComparison.Ordinal)
                                 && l.Message.Contains(Path.GetFileName(sources[0]), StringComparison.Ordinal)
                                 && l.Message.Contains(Path.GetFileName(sources[1]), StringComparison.Ordinal)
                                 && l.Message.Contains("nothing was deleted",        StringComparison.Ordinal));

        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.Equal(200,  (await reopened.GetTraceVolumeAsync(From, To, 10)).TotalTraces);
        var (spans, floor) = await Scan(reopened, "{}");
        Assert.Equal((200L, 200L, 200), (floor.Examined, floor.Selected, spans.Count));
    }

    /// <summary>
    /// A SEGMENT SET ASIDE IS REMOVED BY RETENTION WITH THE WINDOW IT HOLDS: by the newest span its header names,
    /// at the cutoff a catalogued segment goes by. An uncatalogued copy of a catalogued segment whose spans lie two
    /// hours apart goes aside at the start; then retention runs. "past": the cutoff a day ago — both segments go,
    /// the copy's sidecars with it. "straddles": the cutoff an hour after their oldest span and an hour before
    /// their newest — both stay.
    /// </summary>
    [Theory]
    [InlineData("past")]
    [InlineData("straddles")]
    public async Task A_segment_set_aside_is_removed_by_retention_with_the_window_it_holds(string cutoff)
    {
        string dir = Dir("retention-" + cutoff);
        var e = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 1  + (ulong)k, BaseNano + k * Ms);
        for (int k = 0; k < 10; k++) Write(e, 11 + (ulong)k, BaseNano + 2 * Hour + k * Ms);
        Flush(e);
        string original = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();
        string copy = CopyAsSecond(original);

        var reopened = Open(dir);
        Assert.Equal(original, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        string   aside      = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName, Path.GetFileName(copy));
        string[] asideFiles = [.. FilesOf(aside)];
        Assert.Contains(aside, asideFiles);
        Assert.True(asideFiles.Length > 1, "the copy's sidecars did not go aside with it");

        var ttl = cutoff == "past" ? TimeSpan.FromDays(1) : DateTimeOffset.UtcNow - Base.AddHours(1);
        int pruned = await reopened.PruneAsync(ttl);
        if (cutoff == "past")
        {
            Assert.Equal(2, pruned);                              // the catalogued segment, and its copy set aside
            Assert.All(asideFiles, f => Assert.False(File.Exists(f), $"retention left {Path.GetFileName(f)}"));
        }
        else
        {
            Assert.Equal(0, pruned);
            Assert.All(asideFiles, f => Assert.True(File.Exists(f), $"retention took {Path.GetFileName(f)}, whose window it may keep"));
            Assert.Single(reopened.ColdSegmentsForTest);
        }
    }

    /// <summary>
    /// A FILE SET ASIDE THAT RETENTION CANNOT DATE IS KEPT, AND SAID: "junk" is no segment at all; "newer" is a
    /// segment whose header names a format this build does not know, where the bytes that would be its range may
    /// mean anything. Neither is deleted, each pass says so, and the catalogued segment beside them goes as before.
    /// </summary>
    [Theory]
    [InlineData("junk")]
    [InlineData("newer")]
    public async Task A_file_set_aside_that_retention_cannot_date_is_kept_and_said(string what)
    {
        string dir = Dir("undated-" + what);
        var e = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        string segment = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();

        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Directory.CreateDirectory(aside);
        string file = Path.Combine(aside, Path.GetFileName(segment));
        if (what == "junk") File.WriteAllBytes(file, [1, 2, 3, 4, 5]);
        else
        {
            byte[] bytes = File.ReadAllBytes(segment);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 99);    // the version, after the magic
            File.WriteAllBytes(file, bytes);
        }

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(1, await reopened.PruneAsync(TimeSpan.FromDays(1)));         // the catalogued segment, months past
        Assert.True(File.Exists(file), "retention deleted a file it could not date");
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains(Path.GetFileName(file), StringComparison.Ordinal)
                                 && l.Message.Contains("It is kept",           StringComparison.Ordinal));
    }

    /// <summary>
    /// A LEFTOVER WHOSE NAME IS TAKEN IN redundant/ GOES THERE UNDER A NEW ONE — not adopted. A crash left both
    /// sources of a merge, and the first start set them aside; then their files were put back in the data
    /// directory (by hand, or a backup restored over it), and the next start finds their names taken — "every
    /// file", or "a sidecar alone": retention removed the .trc there and could not delete a sidecar. Each goes
    /// aside again under its name with a new nonce, which still says its window, its sidecars beside it; nothing
    /// already there is touched, and the window counts once.
    /// </summary>
    [Theory]
    [InlineData("every file")]
    [InlineData("a sidecar alone")]
    public async Task A_leftover_whose_name_is_taken_in_redundant_goes_there_under_a_new_one(string taken)
    {
        string dir = Dir("taken-" + taken.Replace(' ', '-'));
        var (merged, sources) = LeaveBothSources(dir);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Open(dir).Dispose();                                                     // the first start sets both aside
        string[] first = Directory.GetFiles(aside);
        Assert.Contains(first, static f => f.EndsWith(".stats", StringComparison.Ordinal));
        foreach (string f in first) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
        if (taken == "a sidecar alone")
            foreach (string f in first.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal))) File.Delete(f);
        string[] there = Directory.GetFiles(aside);

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.All(first, f => Assert.False(File.Exists(Path.Combine(dir, Path.GetFileName(f))), $"{Path.GetFileName(f)} is still in the data directory"));
        Assert.All(there, f => Assert.True(File.Exists(f), $"{Path.GetFileName(f)}, in {aside} before, is gone"));
        string[] second = [.. Directory.GetFiles(aside).Except(there)];
        Assert.Equal(first.Length, second.Length);
        string[] secondTrc = [.. second.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal))];
        Assert.Equal(2, secondTrc.Length);
        Assert.All(secondTrc, f => Assert.True(SpanWriter.TryParseSegmentName(f, out _, out _), $"{Path.GetFileName(f)} no longer says its window"));
        Assert.All(secondTrc, f => Assert.True(File.Exists(Path.ChangeExtension(f, ".stats")), $"{Path.GetFileName(f)} went aside without its sidecars"));
        foreach (string src in sources)
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(src), StringComparison.Ordinal)
                                     && l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(reopened));
    }

    /// <summary>
    /// A LEFTOVER THAT CANNOT BE MOVED IS ADOPTED, AND SAID — here a file, not a directory, has the name
    /// redundant/ would take. Each source is read as before and counted twice, and a warning says it could not be
    /// moved.
    /// </summary>
    [Fact]
    public async Task A_leftover_that_cannot_be_moved_is_adopted_and_said()
    {
        string dir = Dir("unmovable");
        var (_, sources) = LeaveBothSources(dir);
        File.WriteAllText(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName), "a file, not a directory");

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(3, reopened.ColdSegmentsForTest.Length);
        Assert.All(sources, s => Assert.True(File.Exists(s), $"{Path.GetFileName(s)} left the data directory"));
        foreach (string src in sources)
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(src), StringComparison.Ordinal)
                                     && l.Message.Contains("could not be moved",  StringComparison.Ordinal));
        Assert.Equal(400L, await SpansCounted(reopened));
    }

    /// <summary>
    /// THE START STOPS COMPARING WHEN ITS TIME IS SPENT — here its limit to the tick once the first of two leftovers
    /// is compared: that one goes aside, the other is adopted as before, and one line says how many were left.
    /// </summary>
    [Fact]
    public async Task The_start_stops_comparing_when_its_time_is_spent()
    {
        string dir = Dir("budget");
        var (merged, sources) = LeaveBothSources(dir);

        var log      = new Lines();
        var reopened = Open(dir, log, load: false);
        reopened._setAsideElapsedForTest = static compared => compared >= 1 ? TraceStorageEngine.SetAsideBudget : TimeSpan.Zero;
        reopened.LoadColdSegments();

        string aside   = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        string adopted = Assert.Single(sources, static s => File.Exists(s));
        Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(Assert.Single(sources, s => s != adopted)))));
        Assert.Equal(new[] { adopted, merged }.Order(StringComparer.Ordinal), reopened.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Single(log.All, static l => l.Level == MsLogLevel.Warning
                                        && l.Message.Contains("the other 1 are adopted", StringComparison.Ordinal));
        Assert.Equal(300L, await SpansCounted(reopened));
    }

    /// <summary>
    /// THE START STOPS COMPARING WHEN THE ENGINE CLOSES. A teardown that begins while the start compares the first
    /// of two leftovers waits for the load, and the load does not go on to read the second — nor says that its
    /// time was spent.
    /// </summary>
    [Fact]
    public async Task The_start_stops_comparing_when_the_engine_closes()
    {
        string dir = Dir("closing");
        var (_, sources) = LeaveBothSources(dir);

        var log      = new Lines();
        var reopened = Open(dir, log, load: false);
        var compared = new List<string>();
        Task? closing = null;
        bool  closed  = false;          // asked here, not in the seam: what the seam throws, the comparison catches
        reopened._setAsideComparingForTest = (seg, _) =>
        {
            lock (compared) compared.Add(seg.FilePath);
            if (closing is not null) return;
            closing = Task.Run(reopened.Dispose);
            closed  = SpinWait.SpinUntil(() => reopened.WritesClosedForTest, TimeSpan.FromSeconds(30));
        };
        reopened.LoadColdSegments();
        Assert.NotNull(closing);
        await closing;

        Assert.True(closed, "the teardown never began");
        string first = Assert.Single(compared);
        Assert.True(File.Exists(Assert.Single(sources, s => s != first)), "the start moved the second leftover after the teardown began");
        Assert.DoesNotContain(log.All, static l => l.Message.Contains("its limit", StringComparison.Ordinal));   // not a spent budget
    }

    /// <summary>
    /// A SEGMENT THIS PROCESS ALREADY SERVES IS NOT SET ASIDE. A flush published before the start's listing, whose
    /// catalog write failed, holds only spans a catalogued segment holds — a client's batch sent again. The start
    /// leaves it where the snapshot serves it, and the window stays readable: moved from under the snapshot, its
    /// first read met a file gone, and its window read as lost until retention passed it.
    /// </summary>
    [Fact]
    public async Task A_segment_this_process_already_serves_is_not_set_aside()
    {
        string dir = Dir("served");
        var e = Open(dir, load: false);
        for (int k = 0; k < 20; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        e.Dispose();

        var b = Open(dir, load: false);
        for (int k = 0; k < 20; k++) Write(b, 1 + (ulong)k, BaseNano + k * Ms);    // the same twenty spans, again
        b._beforeCatalogRegistrationForTest = static () => throw new IOException("injected");
        Flush(b);
        b._beforeCatalogRegistrationForTest = null;
        string served = Assert.Single(b.ColdSegmentsForTest, static s => s.SegmentId == 0).FilePath;

        b.LoadColdSegments();
        Assert.True(File.Exists(served), "the start moved a segment this process serves");
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(2, b.ColdSegmentsForTest.Length);
        Assert.Equal(40L, await SpansCounted(b));                                   // both, as before — and readable
    }

    /// <summary>
    /// THE WARNING NAMES THE SEGMENTS THAT HOLD THE SPANS, AND NO OTHER. A catalogued segment of other traces meets
    /// the leftover's range, and the start reads it first; it holds none of the leftover's spans, and the warning
    /// names only the segment that holds them.
    /// </summary>
    [Fact]
    public void The_warning_names_the_segments_that_hold_the_spans_and_no_other()
    {
        string dir = Dir("bystander");
        var e = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 101 + (ulong)k, BaseNano + (k * 6 - 10) * Ms);   // [Base − 10 ms, Base + 44 ms]
        Flush(e);
        string bystander = Assert.Single(e.ColdSegmentsForTest).FilePath;
        for (int k = 0; k < 10; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);                // [Base, Base + 9 ms]
        Flush(e);
        string holder = Assert.Single(e.ColdSegmentsForTest, s => s.FilePath != bystander).FilePath;
        e.Dispose();
        string copy = CopyAsSecond(holder);

        var log      = new Lines();
        var read     = new List<string>();
        var reopened = Open(dir, log, load: false);
        reopened._setAsideComparingForTest = (_, candidate) => read.Add(candidate.FilePath);
        reopened.LoadColdSegments();

        Assert.Contains(bystander, read);                                                       // read, and passed over
        var line = Assert.Single(log.All, static l => l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Contains(Path.GetFileName(copy),         line.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(holder),       line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFileName(bystander), line.Message, StringComparison.Ordinal);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private TraceStorageEngine Open(string dir, Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>? log = null,
                                    bool load = true, TracesOptions? options = null)
    {
        var e = new TraceStorageEngine(dir, log ?? NullLogger<TraceStorageEngine>.Instance, options: options);
        _engines.Add(e);
        if (load) e.LoadColdSegments();
        return e;
    }

    /// <summary>Two sources one merge takes: a hundred spans each, two hundred milliseconds apart, one trace a span.</summary>
    private static void WriteTwoSources(TraceStorageEngine e)
    {
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        for (int k = 0; k < 100; k++) Write(e, 101 + (ulong)k, BaseNano + (200 + k) * Ms);
        Flush(e);
    }

    /// <summary>
    /// Two sources merged, and every file of both put back, as a server stopped between the catalog's move and the
    /// deletes leaves them — one of a build before the catalog listed what a merge lets go of
    /// (<see cref="AsAnEarlierBuildLeftIt"/>): the merged segment's path, and the sources' (in order).
    /// </summary>
    private (string Merged, string[] Sources) LeaveBothSources(string dir)
    {
        string kept = Dir(Path.GetFileName(dir) + "-kept");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];
        string[] left    = [.. sources.SelectMany(FilesOf)];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();
        AsAnEarlierBuildLeftIt(dir);
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);
        return (merged, sources);
    }

    /// <summary>
    /// The manifest's list of the files a merge or retention let go of, emptied, as a build before that list leaves
    /// the manifest: its next write is without the section. A leftover is then the set-aside's to find.
    /// </summary>
    private static void AsAnEarlierBuildLeftIt(string dir)
    {
        var m = TraceManifest.Load(dir, NullLogger.Instance);
        m.ForgetRetired([.. m.Retired]);
    }

    /// <summary>
    /// An uncatalogued copy of a segment beside it — its files without the index run, under its name with another
    /// nonce: a second segment of the same range and count. The copy's <c>.trc</c>.
    /// </summary>
    private static string CopyAsSecond(string trc)
    {
        string name   = Path.GetFileNameWithoutExtension(trc);
        string second = name[..(name.LastIndexOf('-') + 1)] + "0badc0de";
        string dir    = Path.GetDirectoryName(trc)!;
        foreach (string f in FilesOf(trc, withIndex: false))
            File.Copy(f, Path.Combine(dir, second + Path.GetExtension(f)));
        return Path.Combine(dir, second + ".trc");
    }

    private static void Write(TraceStorageEngine e, ulong id, long start) =>
        e.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(0xC0, id), SpanId = new SpanId(id), ParentSpanId = default,
            StartTimeUnixNano = start, DurationNanos = 2 * Ms,
            Name = "GET /orders", ServiceName = "billing", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        });

    private static void Flush(TraceStorageEngine e)
    {
        e.FlushHotTier();
        e.WaitForFlushForTest();
    }

    /// <summary>
    /// A segment's <c>.trc</c> and each sidecar it has — without its trace-id index run when it is copied from
    /// another data directory, whose run names another catalog's segment id.
    /// </summary>
    private static IEnumerable<string> FilesOf(string trc) => FilesOf(trc, withIndex: true);

    private static IEnumerable<string> FilesOf(string trc, bool withIndex) =>
        new[] { ".trc", ".stats", ".svcgraph", ".tracesum", ".tix" }
            .Where(ext => withIndex || ext != ".tix")
            .Select(ext => Path.ChangeExtension(trc, ext))
            .Where(File.Exists);

    /// <summary>
    /// The spans the window statistics count over the whole window — read once, every sidecar the read queued
    /// rebuilt, and read again: a segment that lost its <c>.stats</c> is counted from the second read on.
    /// </summary>
    private static async Task<long> SpansCounted(TraceStorageEngine e)
    {
        await e.GetWindowStatsAsync(From, To);
        while (e.RebuildNextStatsSidecar()) { }
        var read = await e.GetWindowStatsAsync(From, To);
        Assert.False(read.Unreadable);
        return read.Services.Sum(static s => (long)s.SpanCount);
    }

    private static async Task<(List<SpanRecord> Spans, SpanScanFloor Floor)> Scan(ITraceProvider store, string query)
    {
        var floor = new SpanScanFloor();
        var spans = new List<SpanRecord>();
        var scan  = new SpanScan
        {
            FromNano = From.ToUnixTimeMilliseconds() * Ms, ToNano = To.ToUnixTimeMilliseconds() * Ms,
            Predicate = TraceQLParser.Parse(query), Limit = 1_000,
        };
        await foreach (var s in store.ScanSpansAsync(scan, floor, CancellationToken.None)) spans.Add(s);
        return (spans, floor);
    }

    /// <summary>Every line the engine logs, with its level.</summary>
    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public (MsLogLevel Level, string Message)[] All { get { lock (_lines) return [.. _lines]; } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state,
                                Exception? error, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }
}
