using System.Buffers;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// The storage limit keeps the log files under a size and the disk above a free space by removing
/// the files whose newest event is oldest — whatever their level or service, and never a file with
/// an event of the last day. What has passed its own term goes first, the files go between merges,
/// and a limit that cannot be kept says what is in the way instead of removing it.
/// </summary>
public sealed class StorageLimitTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-limit-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private StorageEngine _engine = null!;
    private int _seq;

    private string SegDir => Path.Combine(_dir, "segments");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _engine = NewEngine();
        await _engine.CatalogLoaded;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>An engine whose maintenance loop stays out of the way: every merge here is the test's.</summary>
    private StorageEngine NewEngine() => new(
        Options.Create(new ServerOptions { DataDirectory = _dir }),
        new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
        NullLogger<StorageEngine>.Instance,
        maintenanceStartDelay: TimeSpan.FromHours(1))
    {
        _allowIndexlessMerge = true,
    };

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("n");   w.Write((long)i);
        w.Write("key"); w.Write("wallet:" + i);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private void Write(int count, LogLevel level, DateTimeOffset from, TimeSpan step)
    {
        for (int i = 0; i < count; i++)
        {
            int n = _seq++;
            Assert.True(_engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)n).RawValue,
                TimestampUtcTicks        = (from + step * i).UtcTicks,
                Level                    = level,
                MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {n}"),
                ServiceNamePoolIndex     = _engine.TemplatePool.Intern("Svc.A"),
            }, Props(n)));
        }
    }

    private const int EventsAFile = 40;

    /// <summary>One file of <paramref name="level"/> whose events end <paramref name="age"/> before now.</summary>
    private Task<SegmentInfo> FileAsync(LogLevel level, TimeSpan age, TimeSpan? span = null) =>
        FileEndingAtAsync(level, _now - age, span);

    private async Task<SegmentInfo> FileEndingAtAsync(LogLevel level, DateTimeOffset end, TimeSpan? span = null)
    {
        var before = _engine.ListSegments().Select(s => SegmentKey.Of(s)).ToHashSet();
        var step   = (span ?? TimeSpan.FromSeconds(EventsAFile - 1)) / (EventsAFile - 1);
        Write(EventsAFile, level, end - step * (EventsAFile - 1), step);
        await _engine.FlushHotTierAsync();
        return Assert.Single(_engine.ListSegments(), s => !before.Contains(SegmentKey.Of(s)));
    }

    /// <summary>
    /// Eight Information files of one merge bucket, some forty days old, a minute apart. In one
    /// bucket by construction: forty days back from now may lie a minute from a bucket's edge.
    /// </summary>
    private async Task<List<SegmentInfo>> EightFilesOfOneBucketAsync()
    {
        long width = StorageEngine.MergeBucketTicks(RetentionPolicy.Default.GetTtl(LogLevel.Information));
        long start = (_now - TimeSpan.FromDays(40)).UtcTicks / width * width;
        var  files = new List<SegmentInfo>();
        for (int i = 0; i < 8; i++)
            files.Add(await FileEndingAtAsync(
                LogLevel.Information, new DateTimeOffset(start, TimeSpan.Zero) + TimeSpan.FromHours(1) + TimeSpan.FromMinutes(i)));
        return files;
    }

    private bool Listed(SegmentInfo seg) => _engine.ListSegments().Any(s => SegmentKey.Of(s).Equals(SegmentKey.Of(seg)));

    /// <summary>A size limit the log files pass by exactly <paramref name="bytes"/>.</summary>
    private StorageLimitSettings PassedBy(long bytes) => new(true, _engine.MeasureLogDisk().Total - bytes, 0);

    /// <summary>
    /// One pass — and, before it, the count of what it would remove (<see cref="StorageEngine.PlanStorageLimit(StorageLimitSettings)"/>),
    /// which every pass of these tests is held to: the count takes nothing, writes nothing down,
    /// and names what the pass then removes and what it then says is left.
    /// </summary>
    /// <param name="counted">False where the pass meets what no count can know: a file that turns out not to be deletable.</param>
    private async Task<StorageLimitRun> RunAsync(StorageLimitSettings limit, DateTimeOffset? now = null, bool counted = true)
    {
        var  at     = now ?? _now;
        var  files  = _engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal).ToList();
        long owed   = _engine.StorageLimitUnfreedBytes;
        var  plan   = _engine.PlanStorageLimit(limit, at);
        Assert.Equal(files, _engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.All(files, static path => Assert.True(File.Exists(path), path));
        Assert.Equal(owed, _engine.StorageLimitUnfreedBytes);
        Assert.Equal(Steady(plan), Steady(_engine.PlanStorageLimit(limit, at)));   // asked twice, the same answer

        var run = Assert.IsType<StorageLimitRun>(await _engine.EnforceStorageLimitAsync(limit, at, CancellationToken.None));
        if (counted) AssertCounted(limit, plan, run);
        return run;
    }

    private void AssertCounted(StorageLimitSettings limit, StorageLimitPlan plan, StorageLimitRun run)
    {
        Assert.Equal(run.RemovedFiles, plan.Files);
        Assert.Equal(run.RemovedBytes, plan.Bytes);
        // A file whose header names no level is in no level's cut: the count names its events all the same.
        Assert.True(plan.NewestTicks >= run.CutTicks.Max(), $"events up to {plan.NewestTicks}, cut at {run.CutTicks.Max()}");
        Assert.Equal(plan.Files == 0, plan.NewestTicks == 0);

        // The count says what is left over when every file that may go has gone, in the pass's
        // words. What the disk owes from earlier passes, with the limit kept by it, is not the
        // count's to say: it is said already.
        bool leftOver = run.Unkept is { } said &&
            (said.LeftLogBytes > limit.MaxLogBytes ||
             (run.FreeBytes >= 0 && run.FreeBytes + said.UnfreedBytes + run.RemovedBytes < limit.MinFreeBytes));
        Assert.Equal(Steady(leftOver ? run.Unkept : null), Steady(plan.Unkept));
    }

    /// <summary>
    /// The machine's own disk is written to while a test runs: what it has free is the same at two
    /// looks only where a disk of the test's stands in. Elsewhere it is left out of a comparison.
    /// </summary>
    private StorageLimitUnkept? Steady(StorageLimitUnkept? unkept) =>
        unkept is not null && OnTheMachinesDisk ? unkept with { FreeBytes = 0 } : unkept;

    private StorageLimitPlan Steady(StorageLimitPlan plan) => plan with { Unkept = Steady(plan.Unkept) };

    private bool OnTheMachinesDisk => _engine._volumeAvailableBytes.Method == ((Func<string, long>)StorageEngine.VolumeAvailableBytes).Method;

    // ── What goes, and in which order ────────────────────────────────────────

    [Fact]
    public async Task A_limit_that_holds_removes_nothing()
    {
        var a = await FileAsync(LogLevel.Information, TimeSpan.FromDays(10));
        var b = await FileAsync(LogLevel.Error, TimeSpan.FromDays(5));
        long total = _engine.MeasureLogDisk().Total;

        var run = await RunAsync(new StorageLimitSettings(true, total, 0));   // at the limit is not past it

        Assert.Equal(0, run.RemovedFiles);
        Assert.Equal(0, run.RemovedBytes);
        Assert.Null(run.Unkept);
        Assert.Equal(total, run.LogBytes);
        Assert.True(run.Enabled);
        Assert.True(Listed(a) && Listed(b));
    }

    [Fact]
    public async Task A_limit_that_is_off_removes_nothing_however_small()
    {
        var a = await FileAsync(LogLevel.Information, TimeSpan.FromDays(10));

        var run = await RunAsync(new StorageLimitSettings(false, 1, long.MaxValue / 2));

        Assert.False(run.Enabled);
        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(a));
        Assert.False(_engine.StorageLimitIsPassed(new StorageLimitSettings(false, 1, 0)));
    }

    [Fact]
    public async Task Past_the_size_the_oldest_file_goes_first_whatever_its_level()
    {
        // The oldest is an Error file, which its term would keep for 90 days; the Debug file is
        // younger and one day from the end of its own 3-day term.
        var oldError  = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var newerInfo = await FileAsync(LogLevel.Information, TimeSpan.FromDays(6));
        var debug     = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(2));

        var run = await RunAsync(PassedBy(1));

        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(oldError.CompressedBytes, run.RemovedBytes);
        Assert.False(Listed(oldError));
        Assert.False(File.Exists(oldError.FilePath));
        Assert.True(Listed(newerInfo) && Listed(debug));
        Assert.Null(run.Unkept);

        // The cut says which level lost events before its term, and up to when.
        for (int level = 0; level < StorageLimitState.Levels; level++)
            Assert.Equal(level == (int)LogLevel.Error ? oldError.MaxTimestampTicks : 0, run.CutTicks[level]);
    }

    [Fact]
    public async Task It_removes_as_many_of_the_oldest_as_the_limit_asks_and_no_more()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));
        var fourth = await FileAsync(LogLevel.Information, TimeSpan.FromDays(6));

        // One byte more than the first two free: the third has to go as well, the fourth not.
        var run = await RunAsync(PassedBy(first.CompressedBytes + second.CompressedBytes + 1));

        Assert.Equal(3, run.RemovedFiles);
        Assert.Equal(first.CompressedBytes + second.CompressedBytes + third.CompressedBytes, run.RemovedBytes);
        Assert.False(Listed(first) || Listed(second) || Listed(third));
        Assert.True(Listed(fourth));
        Assert.Equal(third.MaxTimestampTicks, run.CutTicks[(int)LogLevel.Information]);
        Assert.Null(run.Unkept);
    }

    [Fact]
    public async Task Exactly_what_the_oldest_frees_takes_the_oldest_alone()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));

        var run = await RunAsync(PassedBy(first.CompressedBytes));

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(first));
        Assert.True(Listed(second));
        Assert.Null(run.Unkept);   // it holds again, to the byte
    }

    // ── Nothing of the last day ──────────────────────────────────────────────

    [Fact]
    public async Task A_file_goes_once_its_newest_event_is_a_day_old_and_not_a_tick_sooner()
    {
        var seg = await FileAsync(LogLevel.Information, TimeSpan.FromHours(30));
        var day = new DateTimeOffset(seg.MaxTimestampTicks, TimeSpan.Zero) + StorageEngine.StorageLimitYoungest;

        var early = await RunAsync(PassedBy(1), day - TimeSpan.FromTicks(1));
        Assert.Equal(0, early.RemovedFiles);
        Assert.True(Listed(seg));
        Assert.NotNull(early.Unkept);

        var due = await RunAsync(PassedBy(1), day);
        Assert.Equal(1, due.RemovedFiles);
        Assert.False(Listed(seg));
        Assert.Null(due.Unkept);
    }

    [Fact]
    public async Task The_day_is_twenty_four_hours()
    {
        var justOver  = await FileAsync(LogLevel.Information, TimeSpan.FromHours(25));
        var justUnder = await FileAsync(LogLevel.Information, TimeSpan.FromHours(23));

        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(justOver));
        Assert.True(Listed(justUnder));
    }

    [Fact]
    public async Task What_is_left_of_the_last_day_is_said_and_not_removed()
    {
        var old   = await FileAsync(LogLevel.Information, TimeSpan.FromDays(4));
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(2));
        long total = _engine.MeasureLogDisk().Total;

        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(old));
        Assert.True(Listed(fresh));
        var unkept = Assert.IsType<StorageLimitUnkept>(run.Unkept);
        Assert.True(unkept.Size);
        Assert.Equal(_now, unkept.At);
        Assert.Equal(total - old.CompressedBytes, unkept.LeftLogBytes);
        Assert.True(unkept.OnlyLastDay);   // every event left is of the last day
    }

    [Fact]
    public async Task A_file_kept_for_its_newest_events_with_older_ones_in_it_is_not_the_last_day_alone()
    {
        // One file from three days ago to an hour ago: kept whole for the hour.
        var straddling = await FileAsync(LogLevel.Information, TimeSpan.FromHours(1), TimeSpan.FromDays(3));

        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(straddling));
        var unkept = Assert.IsType<StorageLimitUnkept>(run.Unkept);
        Assert.False(unkept.OnlyLastDay);
    }

    [Fact]
    public async Task A_damaged_file_set_aside_is_counted_and_never_removed()
    {
        var old = await FileAsync(LogLevel.Information, TimeSpan.FromDays(4));
        string aside = Path.Combine(SegDir, "0-999-1-2.seg.corrupt");
        File.WriteAllBytes(aside, new byte[5000]);
        File.SetLastWriteTimeUtc(aside, _now.UtcDateTime.AddDays(-30));

        var usage = _engine.MeasureLogDisk();
        Assert.Equal(5000, usage.QuarantinedBytes);
        Assert.Equal(usage.CatalogBytes + usage.WalBytes + 5000, usage.Total);

        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.True(File.Exists(aside));
        Assert.False(Listed(old));
        Assert.Equal(1, run.RemovedFiles);
        // What is in the way is not only the last day's events.
        Assert.False(Assert.IsType<StorageLimitUnkept>(run.Unkept).OnlyLastDay);
    }

    // ── Terms first ──────────────────────────────────────────────────────────

    [Fact]
    public async Task What_has_passed_its_term_goes_before_the_limit_takes_anything()
    {
        // The Error file is the older one, and its term keeps it; the Debug file's 3 days are over.
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));

        var run = await RunAsync(PassedBy(1));

        Assert.False(Listed(expiredDebug));
        Assert.True(Listed(oldError));
        Assert.Equal(0, run.RemovedFiles);   // the term removed it, not the limit
        Assert.All(run.CutTicks, cut => Assert.Equal(0, cut));
        Assert.Null(run.Unkept);
    }

    [Fact]
    public async Task A_limit_that_holds_does_not_run_the_terms()
    {
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));

        var run = await RunAsync(PassedBy(0));

        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(expiredDebug));   // retention's own pass takes it, on retention's hour
    }

    // ── The free space of the disk ───────────────────────────────────────────

    /// <summary>A disk of <paramref name="size"/> bytes with nothing on it but the segment files.</summary>
    private void OnADiskOf(long size) =>
        _engine._volumeAvailableBytes = _ => size - new DirectoryInfo(SegDir).EnumerateFiles("*.seg").Sum(f => f.Length);

    [Fact]
    public async Task Short_of_free_space_the_oldest_files_go_until_it_is_back()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Warning, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));
        long files = first.CompressedBytes + second.CompressedBytes + third.CompressedBytes;
        OnADiskOf(files + 10_000);   // 10 000 bytes free

        // 10 001 bytes to keep free: one byte short, so the oldest file goes and the rest stay.
        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 10_001);
        Assert.True(_engine.StorageLimitIsPassed(limit));
        var run = await RunAsync(limit);

        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(10_000, run.FreeBytes);
        Assert.False(Listed(first));
        Assert.True(Listed(second) && Listed(third));
        Assert.Null(run.Unkept);
        Assert.False(_engine.StorageLimitIsPassed(limit));
    }

    [Fact]
    public async Task Free_space_that_is_exactly_the_reserve_is_enough()
    {
        var first = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        OnADiskOf(first.CompressedBytes + 10_000);

        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 10_000);
        Assert.False(_engine.StorageLimitIsPassed(limit));
        var run = await RunAsync(limit);

        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(first));
    }

    [Fact]
    public async Task A_reserve_the_old_files_cannot_free_is_said_as_free_space_not_size()
    {
        var old   = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(3));
        OnADiskOf(old.CompressedBytes + fresh.CompressedBytes + 10_000);

        var run = await RunAsync(new StorageLimitSettings(true, long.MaxValue / 2, 1_000_000_000));

        Assert.False(Listed(old));
        Assert.True(Listed(fresh));
        var unkept = Assert.IsType<StorageLimitUnkept>(run.Unkept);
        Assert.False(unkept.Size);
        Assert.Equal(10_000 + old.CompressedBytes, unkept.FreeBytes);
    }

    [Fact]
    public async Task A_disk_that_cannot_say_what_is_free_keeps_the_size_only()
    {
        var old = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        _engine._volumeAvailableBytes = _ => -1;

        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 1_000_000_000);
        Assert.False(_engine.StorageLimitIsPassed(limit));
        var run = await RunAsync(limit);

        Assert.Equal(0, run.RemovedFiles);
        Assert.Equal(-1, run.FreeBytes);
        Assert.Null(run.Unkept);
        Assert.True(Listed(old));
    }

    [Fact]
    public async Task A_size_that_cannot_be_kept_on_a_disk_that_cannot_say_names_no_free_space()
    {
        var old   = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(2));
        _engine._volumeAvailableBytes = _ => -1;

        // The old file goes for the size, and the last day's alone is still over it.
        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(old));
        Assert.True(Listed(fresh));
        var unkept = Assert.IsType<StorageLimitUnkept>(run.Unkept);
        Assert.True(unkept.Size);
        Assert.Equal(_engine.MeasureLogDisk().Total, unkept.LeftLogBytes);
        Assert.Equal(-1, unkept.FreeBytes);   // not the removed file's size, as if the disk had said it had none free before
        Assert.Equal(-1, run.FreeBytes);
    }

    [Fact]
    public async Task A_file_whose_unlink_waits_for_a_reader_is_counted_as_freed()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        OnADiskOf(first.CompressedBytes + second.CompressedBytes + 10_000);
        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 10_001);

        // The first file's unlink fails, as under a reader on Windows: its entry goes, the file stays.
        _engine.SegmentDeleteRetryInitialDelay = TimeSpan.FromHours(1);
        _engine._deleteSegmentFile = path =>
        {
            if (path == first.FilePath) throw new IOException("held by a reader");
            File.Delete(path);
        };
        var run = await RunAsync(limit);
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(first));
        Assert.True(File.Exists(first.FilePath));
        Assert.Equal(1, _engine.PendingSegmentDeleteCount);

        // The disk still has it, so the free space reads short; the next pass must not take the second for it.
        Assert.False(_engine.StorageLimitIsPassed(limit));
        var again = await RunAsync(limit);
        Assert.Equal(0, again.RemovedFiles);
        Assert.True(Listed(second));
        Assert.Null(again.Unkept);

        _engine._deleteSegmentFile = File.Delete;
        Assert.Equal(0, _engine.RetryPendingSegmentDeletes());
    }

    [Fact]
    public async Task A_disk_that_names_no_size_and_nothing_free_cannot_say()
    {
        var old = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        _engine._volumeAvailableBytes = _ => 0;
        _engine._volumeTotalBytes     = _ => 0;

        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 1_000_000_000);
        Assert.False(_engine.StorageLimitIsPassed(limit));
        var run = await RunAsync(limit);

        Assert.Equal(0, run.RemovedFiles);
        Assert.Equal(-1, run.FreeBytes);
        Assert.Null(run.Unkept);
        Assert.True(Listed(old));
        Assert.Equal((0L, 0L), _engine.MeasureDisk());   // as the disk said it: the page draws no bar of it

        // With anything free at all it has said what it has, size or no size.
        _engine._volumeAvailableBytes = _ => 5;
        Assert.True(_engine.StorageLimitIsPassed(limit));
        _engine._volumeAvailableBytes = _ => 0;

        // One that names its size and has nothing free is full: the old file goes for it.
        _engine._volumeTotalBytes = _ => 500L << 30;
        Assert.True(_engine.StorageLimitIsPassed(limit));
        Assert.Equal(1, (await RunAsync(limit)).RemovedFiles);
        Assert.False(Listed(old));
    }

    // ── A disk that does not give back what is removed ───────────────────────

    /// <summary>A disk that says what the test says, whatever is removed: one with snapshots, or whose files a program holds.</summary>
    private void OnADiskThatSays(Func<long> free) => _engine._volumeAvailableBytes = _ => free();

    /// <summary>A reserve the disk of <see cref="OnADiskThatSays"/> at 1 000 000 bytes free is one byte short of.</summary>
    private static readonly StorageLimitSettings OneByteShort = new(true, long.MaxValue / 2, 1_000_001);

    [Fact]
    public async Task What_the_disk_does_not_give_back_is_not_removed_for_twice()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));
        OnADiskThatSays(() => 1_000_000);

        var run = await RunAsync(OneByteShort);

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(first));
        Assert.Null(run.Unkept);   // counted as freed: the disk has had no time to say otherwise
        Assert.Equal(first.CompressedBytes, run.UnfreedBytes);
        Assert.Equal(1_000_000, run.UnfreedBase);
        Assert.Equal(first.CompressedBytes, _engine.StorageLimitUnfreedBytes);

        // The disk is where it was. The look goes by the disk, so a pass follows — and every pass
        // removes nothing more for the same byte, and says what the disk owes.
        for (int pass = 0; pass < 3; pass++)
        {
            Assert.True(_engine.StorageLimitIsPassed(OneByteShort));
            var again = await RunAsync(OneByteShort);

            Assert.Equal(0, again.RemovedFiles);
            Assert.Equal(
                new StorageLimitUnkept(_now, Size: false, _engine.MeasureLogDisk().Total, 1_000_000, OnlyLastDay: false, first.CompressedBytes),
                again.Unkept);
            Assert.Equal(first.CompressedBytes, again.UnfreedBytes);
            Assert.Equal(1_000_000, again.UnfreedBase);
        }
        Assert.True(Listed(second) && Listed(third));
    }

    [Fact]
    public async Task A_shortfall_that_grows_takes_only_what_it_grew_by()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));
        long free = 1_000_000;
        OnADiskThatSays(() => free);
        await RunAsync(OneByteShort);   // the first goes, and the disk says 1 000 000 still

        // Others write as much as the first file took: with what the disk owes counted, the same
        // one byte is short again — one file's worth, not everything the disk reads short by.
        free -= first.CompressedBytes;
        var run = await RunAsync(OneByteShort);

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(second));
        Assert.True(Listed(third));
        Assert.Equal(first.CompressedBytes + second.CompressedBytes, run.UnfreedBytes);
        Assert.Equal(free, run.UnfreedBase);
        // What it owed before this pass is said at once; what went now has a pass to show up.
        Assert.Equal(
            new StorageLimitUnkept(_now, Size: false, _engine.MeasureLogDisk().Total, free, OnlyLastDay: false, first.CompressedBytes),
            run.Unkept);
    }

    [Fact]
    public async Task What_the_disk_gives_back_later_is_owed_no_longer()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        long free = 1_000_000;
        OnADiskThatSays(() => free);
        await RunAsync(OneByteShort);
        Assert.NotNull((await RunAsync(OneByteShort)).Unkept);

        // The program that held the file lets go: the space is there, and the limit holds by the disk alone.
        free += first.CompressedBytes;
        var run = await RunAsync(OneByteShort);

        Assert.Equal(0, run.RemovedFiles);
        Assert.Null(run.Unkept);
        Assert.Equal(0, run.UnfreedBytes);
        Assert.Equal(0, run.UnfreedBase);
        Assert.False(_engine.StorageLimitIsPassed(OneByteShort));
        Assert.True(Listed(second));
    }

    [Theory]
    [InlineData(5000, 0, 0)]              // all of it and more
    [InlineData(1000, 0, 0)]              // all of it
    [InlineData(500, 0, 0)]               // half back is the disk giving back: the rest was written to it meanwhile
    [InlineData(499, 501, 1_000_499)]     // less than half is a part of it, counted over the new height
    [InlineData(1, 999, 1_000_001)]
    [InlineData(0, 1000, 1_000_000)]
    [InlineData(-300, 1000, 1_000_000)]   // fallen: nothing is written off, and the height it rose to stays
    public async Task What_the_disk_owes_is_written_off_as_the_disk_rises(long rise, long owed, long over)
    {
        var old = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        OnADiskThatSays(() => 1_000_000 + rise);
        _engine.RestoreStorageLimitUnfreed(1000, 1_000_000);

        var run = await RunAsync(new StorageLimitSettings(true, long.MaxValue / 2, 1));   // a reserve the disk has

        Assert.Equal(0, run.RemovedFiles);
        Assert.Null(run.Unkept);
        Assert.Equal(owed, run.UnfreedBytes);
        Assert.Equal(over, run.UnfreedBase);
        Assert.True(Listed(old));
    }

    [Theory]
    [InlineData(1_000_000, false)]   // the disk has the reserve itself: what it owes is nobody's concern
    [InlineData(1_000_001, true)]
    public async Task What_the_disk_owes_is_said_only_while_the_disk_is_short(long reserve, bool said)
    {
        await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        OnADiskThatSays(() => 1_000_000);
        _engine.RestoreStorageLimitUnfreed(1000, 1_000_000);

        var run = await RunAsync(new StorageLimitSettings(true, long.MaxValue / 2, reserve));

        Assert.Equal(0, run.RemovedFiles);
        Assert.Equal(said, run.Unkept is not null);
        Assert.Equal(1000, run.UnfreedBytes);
    }

    [Fact]
    public async Task With_nothing_left_to_remove_what_the_disk_owes_is_said_beside_it()
    {
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(3));
        OnADiskThatSays(() => 1_000_000);
        _engine.RestoreStorageLimitUnfreed(1000, 1_000_000);

        // Short by more than the disk owes, and no file old enough to go for the rest.
        var run = await RunAsync(new StorageLimitSettings(true, long.MaxValue / 2, 1_005_000));

        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(fresh));
        Assert.Equal(
            new StorageLimitUnkept(_now, Size: false, _engine.MeasureLogDisk().Total, 1_000_000, OnlyLastDay: true, UnfreedBytes: 1000),
            run.Unkept);
    }

    [Fact]
    public async Task What_the_disk_owed_before_a_restart_is_counted_after_it_and_forgotten_with_the_limit()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        OnADiskThatSays(() => 1_000_000);
        var run = await RunAsync(OneByteShort);
        Assert.False(Listed(first));

        await _engine.DisposeAsync();
        _engine = NewEngine();
        await _engine.CatalogLoaded;
        OnADiskThatSays(() => 1_000_000);
        _engine.RestoreStorageLimitUnfreed(run.UnfreedBytes, run.UnfreedBase);

        var after = await RunAsync(OneByteShort);
        Assert.Equal(0, after.RemovedFiles);
        Assert.True(Listed(second));
        Assert.Equal(first.CompressedBytes, Assert.IsType<StorageLimitUnkept>(after.Unkept).UnfreedBytes);

        // Forgotten, as a limit that is switched off forgets it, the same byte takes the next file.
        _engine.ForgetStorageLimitUnfreed();
        Assert.Equal(0, _engine.StorageLimitUnfreedBytes);
        Assert.Equal(1, (await RunAsync(OneByteShort)).RemovedFiles);
        Assert.False(Listed(second));
    }

    [Theory]
    [InlineData(-5, 7, 0, 0)]                         // nothing owed has no height to be counted over
    [InlineData(0, 7, 0, 0)]
    [InlineData(9, -7, 9, 0)]
    [InlineData(long.MaxValue, 7, StorageLimitSettings.MaxBytes, 7)]
    public async Task What_is_restored_is_a_size_the_disk_could_owe(long bytes, long over, long owed, long counted)
    {
        OnADiskThatSays(() => 0);
        _engine._volumeTotalBytes = _ => 1L << 40;
        _engine.RestoreStorageLimitUnfreed(bytes, over);

        var run = await RunAsync(new StorageLimitSettings(true, long.MaxValue / 2, 0));

        Assert.Equal(owed, run.UnfreedBytes);
        Assert.Equal(counted, run.UnfreedBase);
    }

    [Fact]
    public async Task What_goes_for_the_size_alone_is_not_owed_by_the_disk()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        OnADiskThatSays(() => 1_000_000);

        // Past the size by a byte, with exactly the free space to keep.
        var run = await RunAsync(new StorageLimitSettings(true, _engine.MeasureLogDisk().Total - 1, 1_000_000));

        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(first));
        Assert.True(Listed(second));
        Assert.Equal(0, run.UnfreedBytes);
        Assert.Equal(0, run.UnfreedBase);
    }

    [Fact]
    public async Task Only_the_files_that_went_while_the_free_space_was_short_are_owed()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));
        OnADiskThatSays(() => 1_000_000);

        // The size asks for two files, the free space for one byte: the first file covers the byte.
        long total = _engine.MeasureLogDisk().Total;
        var run = await RunAsync(new StorageLimitSettings(true, total - first.CompressedBytes - 1, 1_000_001));

        Assert.Equal(2, run.RemovedFiles);
        Assert.True(Listed(third));
        Assert.Equal(first.CompressedBytes, run.UnfreedBytes);
        Assert.Equal(1_000_000, run.UnfreedBase);
    }

    // ── The limit as it is when the pass holds the files ─────────────────────

    [Fact]
    public async Task A_pass_removes_by_the_limit_as_it_is_once_it_holds_the_files()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        long total = _engine.MeasureLogDisk().Total;
        var strict = new StorageLimitSettings(true, 1, 0);           // everything older than a day
        var saved  = new StorageLimitSettings(true, total - 1, 0);   // saved while the pass waited: one file

        int asked = 0;
        var run = Assert.IsType<StorageLimitRun>(await _engine.EnforceStorageLimitAsync(
            () => asked++ == 0 ? strict : saved, _now, CancellationToken.None));

        Assert.Equal(2, asked);
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(first));
        Assert.True(Listed(second));
    }

    [Fact]
    public async Task A_limit_switched_off_while_a_pass_waited_removes_nothing()
    {
        var first  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var strict = new StorageLimitSettings(true, 1, 0);
        bool reached = false;
        _engine._afterStorageLimitGate = () => reached = true;

        int asked = 0;
        var run = Assert.IsType<StorageLimitRun>(await _engine.EnforceStorageLimitAsync(
            () => asked++ == 0 ? strict : strict with { Enabled = false }, _now, CancellationToken.None));

        Assert.False(run.Enabled);
        Assert.Equal(0, run.RemovedFiles);
        Assert.False(reached);
        Assert.True(Listed(first) && Listed(second));

        // And the files are let go of: the next pass has them without a wait.
        _engine.StorageLimitMergeWait = TimeSpan.FromMilliseconds(200);
        Assert.Equal(2, (await RunAsync(strict)).RemovedFiles);
    }

    // ── Files of an older format ─────────────────────────────────────────────

    [Fact]
    public async Task A_file_of_an_older_format_is_a_log_file_too_and_goes_by_its_own_newest_event()
    {
        var oldest = await FileAsync(LogLevel.Warning, TimeSpan.FromDays(12));
        var newer  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(6));

        // Set aside as a start after an upgrade does: out of the catalog, under the name .seg.old.
        await _engine.DisposeAsync();
        string aside = oldest.FilePath + StorageEngine.OldFormatMark;
        File.Move(oldest.FilePath, aside);
        _engine = NewEngine();
        await _engine.CatalogLoaded;
        Assert.False(Listed(oldest));
        var usage = _engine.MeasureLogDisk();
        Assert.Equal(oldest.CompressedBytes, usage.OldFormatBytes);

        // A limit that everything else fits under: it is this file that passes it.
        var run = await RunAsync(new StorageLimitSettings(true, usage.CatalogBytes + usage.WalBytes, 0));

        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(oldest.CompressedBytes, run.RemovedBytes);
        Assert.False(File.Exists(aside));
        Assert.True(Listed(newer));
        Assert.Equal(oldest.MaxTimestampTicks, run.CutTicks[(int)LogLevel.Warning]);
        Assert.Equal(0, _engine.MeasureLogDisk().OldFormatBytes);
    }

    [Fact]
    public async Task A_file_of_an_older_format_that_cannot_be_deleted_is_passed_over()
    {
        var oldest = await FileAsync(LogLevel.Warning, TimeSpan.FromDays(12));
        var newer  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(6));
        await _engine.DisposeAsync();
        string aside = oldest.FilePath + StorageEngine.OldFormatMark;
        File.Move(oldest.FilePath, aside);
        _engine = NewEngine();
        await _engine.CatalogLoaded;
        _engine._deleteOldFormatFile = _ => throw new UnauthorizedAccessException("not ours to delete");

        // The count names the file: that it cannot be deleted is found out by deleting it.
        Assert.Equal(new StorageLimitPlan(1, oldest.CompressedBytes, oldest.MaxTimestampTicks, null), _engine.PlanStorageLimit(PassedBy(1), _now));
        var run = await RunAsync(PassedBy(1), counted: false);

        Assert.True(File.Exists(aside));
        Assert.False(Listed(newer));          // the next oldest went in its place
        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(newer.CompressedBytes, run.RemovedBytes);
    }

    [Fact]
    public async Task A_file_of_an_older_format_whose_header_cannot_be_read_goes_by_when_it_was_last_written()
    {
        await FileAsync(LogLevel.Information, TimeSpan.FromHours(2));
        string old   = Path.Combine(SegDir, "0-996-1-2.seg.old");
        string young = Path.Combine(SegDir, "0-997-1-2.seg.old");
        File.WriteAllBytes(old, new byte[900]);
        File.WriteAllBytes(young, new byte[700]);
        File.SetLastWriteTimeUtc(old, (_now - TimeSpan.FromDays(3)).UtcDateTime);
        File.SetLastWriteTimeUtc(young, (_now - TimeSpan.FromHours(3)).UtcDateTime);

        var plan = _engine.PlanStorageLimit(new StorageLimitSettings(true, 1, 0), _now);
        Assert.Equal((1, 900L, File.GetLastWriteTimeUtc(old).Ticks), (plan.Files, plan.Bytes, plan.NewestTicks));
        var run = await RunAsync(new StorageLimitSettings(true, 1, 0));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(young));   // written in the last day: it may hold the last day's events
        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(900, run.RemovedBytes);
        Assert.Equal(new long[StorageLimitState.Levels], run.CutTicks);   // of no level it can name
        Assert.False(Assert.IsType<StorageLimitUnkept>(run.Unkept).OnlyLastDay);
    }

    // ── Between merges ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_file_a_merge_is_reading_is_not_removed_under_it()
    {
        // Eight old files of one bucket, which a merge takes together, and one of the last day.
        var bucket = await EightFilesOfOneBucketAsync();
        var fresh  = await FileAsync(LogLevel.Information, TimeSpan.FromHours(2));

        using var reading = new ManualResetEventSlim();
        using var goOn    = new ManualResetEventSlim();
        _engine._beforeMergeStream = () => { reading.Set(); goOn.Wait(TimeSpan.FromSeconds(60)); };
        var merge = Task.Run(() => _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(60)), "the merge did not start");

        // A pass that will not wait finds the files held and leaves them: nothing is found out.
        var limit = new StorageLimitSettings(true, 1, 0);   // passed before the merge and after it
        _engine.StorageLimitMergeWait = TimeSpan.FromMilliseconds(50);
        Assert.Null(await _engine.EnforceStorageLimitAsync(limit, _now, CancellationToken.None));
        Assert.All(bucket, seg => Assert.True(Listed(seg)));

        // One that waits removes the oldest file there is once the merge has ended: its output,
        // with the eight files' events in it. Taken under the merge, the oldest of the eight
        // would have come back in that output.
        _engine.StorageLimitMergeWait = TimeSpan.FromSeconds(60);
        var pass = _engine.EnforceStorageLimitAsync(limit, _now, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(pass.IsCompleted, "the pass did not wait for the merge");
        goOn.Set();
        Assert.True(await merge);
        var run = Assert.IsType<StorageLimitRun>(await pass);

        Assert.Equal(1, run.RemovedFiles);
        var left = Assert.Single(_engine.ListSegments());
        Assert.Equal(SegmentKey.Of(fresh), SegmentKey.Of(left));
        Assert.Equal(bucket.Max(s => s.MaxTimestampTicks), run.CutTicks[(int)LogLevel.Information]);
        Assert.All(bucket, seg => Assert.False(File.Exists(seg.FilePath)));
    }

    [Fact]
    public async Task A_limit_that_is_off_does_not_wait_for_a_merge_to_end()
    {
        await EightFilesOfOneBucketAsync();

        using var reading = new ManualResetEventSlim();
        using var goOn    = new ManualResetEventSlim();
        _engine._beforeMergeStream = () => { reading.Set(); goOn.Wait(TimeSpan.FromSeconds(60)); };
        var merge = Task.Run(() => _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(60)), "the merge did not start");
        try
        {
            // Switched on, a pass finds the files held and is put off. Off, it has nothing to hold
            // them for: it answers at once, and is not a pass that found nothing out.
            _engine.StorageLimitMergeWait = TimeSpan.FromMilliseconds(50);
            var on = new StorageLimitSettings(true, 1, 0);
            Assert.Null(await _engine.EnforceStorageLimitAsync(on, _now, CancellationToken.None));

            var run = Assert.IsType<StorageLimitRun>(
                await _engine.EnforceStorageLimitAsync(on with { Enabled = false }, _now, CancellationToken.None));
            Assert.False(run.Enabled);
            Assert.Equal(0, run.RemovedFiles);
            Assert.Null(run.Unkept);
        }
        finally
        {
            goOn.Set();
            await merge;
        }
    }

    [Fact]
    public async Task A_merge_finds_the_gate_taken_while_a_pass_removes_files()
    {
        await EightFilesOfOneBucketAsync();

        bool? merged = null;
        _engine._afterStorageLimitGate = () =>
            merged = _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        var run = await RunAsync(PassedBy(1));

        Assert.False(merged);                 // Busy: the pass holds the gate
        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(7, _engine.ListSegments().Count);

        // And the gate is given back: the seven left merge afterwards.
        _engine._afterStorageLimitGate = null;
        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
    }

    // ── What is measured ─────────────────────────────────────────────────────

    [Fact]
    public async Task The_log_files_are_the_segments_the_write_ahead_logs_and_what_was_set_aside()
    {
        await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        await FileAsync(LogLevel.Error, TimeSpan.FromDays(8));
        Write(5, LogLevel.Warning, _now.AddMinutes(-5), TimeSpan.FromSeconds(1));   // not flushed: in the log only
        File.WriteAllBytes(Path.Combine(SegDir, "0-998-1-2.seg.corrupt"), new byte[3000]);
        File.WriteAllBytes(Path.Combine(SegDir, "0-997-1-2.seg.old"), new byte[700]);
        File.WriteAllBytes(Path.Combine(SegDir, "note.txt"), new byte[90]);          // not a log file

        var usage = _engine.MeasureLogDisk();

        long Bytes(string dir, string pattern) =>
            new DirectoryInfo(dir).EnumerateFiles(pattern, SearchOption.AllDirectories).Sum(f => f.Length);
        Assert.Equal(Bytes(SegDir, "*.seg"), usage.CatalogBytes);
        Assert.Equal(Bytes(Path.Combine(_dir, "wal"), "*"), usage.WalBytes);
        Assert.True(usage.WalBytes > 0);
        Assert.Equal(3000, usage.QuarantinedBytes);
        Assert.Equal(700, usage.OldFormatBytes);
        Assert.Equal(Bytes(SegDir, "*.seg") + Bytes(Path.Combine(_dir, "wal"), "*") + 3700, usage.Total);
    }

    // ── The look between passes ──────────────────────────────────────────────

    [Fact]
    public async Task The_look_between_passes_sees_a_size_that_is_passed()
    {
        await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        long total = _engine.MeasureLogDisk().Total;

        Assert.False(_engine.StorageLimitIsPassed(new StorageLimitSettings(true, total, 0)));
        Assert.True(_engine.StorageLimitIsPassed(new StorageLimitSettings(true, total - 1, 0)));
    }

    // ── The count before a limit is saved ────────────────────────────────────
    //
    // Every pass above is held to the count made before it (RunAsync). Here: what the count is
    // of, in numbers, where a pass alone would not tell.

    [Fact]
    public async Task The_count_is_of_the_oldest_files_a_pass_would_take_and_names_the_newest_event_among_them()
    {
        var first  = await FileAsync(LogLevel.Warning, TimeSpan.FromDays(9));
        var second = await FileAsync(LogLevel.Information, TimeSpan.FromDays(8));
        var third  = await FileAsync(LogLevel.Information, TimeSpan.FromDays(7));

        Assert.Equal(
            new StorageLimitPlan(1, first.CompressedBytes, first.MaxTimestampTicks, null),
            _engine.PlanStorageLimit(PassedBy(first.CompressedBytes), _now));
        Assert.Equal(
            new StorageLimitPlan(2, first.CompressedBytes + second.CompressedBytes, second.MaxTimestampTicks, null),
            _engine.PlanStorageLimit(PassedBy(first.CompressedBytes + 1), _now));

        // Counted, and all of them there still: nothing goes until a pass.
        Assert.True(Listed(first) && Listed(second) && Listed(third));
        Assert.All(new[] { first, second, third }, static seg => Assert.True(File.Exists(seg.FilePath)));
    }

    [Fact]
    public async Task A_limit_that_is_off_or_that_holds_counts_nothing()
    {
        await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));

        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(new StorageLimitSettings(false, 1, 0), _now));
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(PassedBy(0), _now));
        Assert.Equal(1, _engine.PlanStorageLimit(PassedBy(1), _now).Files);
    }

    [Fact]
    public async Task What_has_passed_its_term_is_not_in_the_count_and_is_space_the_limit_need_not_make()
    {
        // The Error file is the older one, and its term keeps it; the Debug file's 3 days are over.
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));

        // Passed by no more than the term frees: nothing goes for the limit.
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(PassedBy(1), _now));
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(PassedBy(expiredDebug.CompressedBytes), _now));

        // By a byte more: the Error file goes for the limit, and it alone is counted.
        var limit = PassedBy(expiredDebug.CompressedBytes + 1);
        Assert.Equal(new StorageLimitPlan(1, oldError.CompressedBytes, oldError.MaxTimestampTicks, null), _engine.PlanStorageLimit(limit, _now));

        var run = await RunAsync(limit);
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(oldError) || Listed(expiredDebug));
    }

    [Fact]
    public async Task What_a_term_frees_is_free_space_in_the_count_and_writes_off_what_the_disk_owes()
    {
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));
        long term = expiredDebug.CompressedBytes;
        OnADiskOf(oldError.CompressedBytes + term + 10_000);   // 10 000 bytes free, and it gives back what is removed

        // The term's file is the reserve's whole shortfall: nothing is left for the limit to take.
        var covered = new StorageLimitSettings(true, long.MaxValue / 2, 10_000 + term);
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(covered, _now));
        var aByteMore = covered with { MinFreeBytes = covered.MinFreeBytes + 1 };
        Assert.Equal(new StorageLimitPlan(1, oldError.CompressedBytes, oldError.MaxTimestampTicks, null), _engine.PlanStorageLimit(aByteMore, _now));

        // The disk owes 100 bytes from an earlier pass, counted as free over the 10 000. Risen by
        // the term's file — more than it owes — it owes nothing, so the same byte is short still.
        _engine.RestoreStorageLimitUnfreed(100, 10_000);
        Assert.True(term > 100);
        Assert.Equal(1, _engine.PlanStorageLimit(aByteMore, _now).Files);
        Assert.Equal(100, _engine.StorageLimitUnfreedBytes);   // the count wrote nothing off

        var run = await RunAsync(aByteMore);
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(oldError) || Listed(expiredDebug));
    }

    [Fact]
    public async Task A_limit_that_holds_by_what_the_disk_owes_counts_nothing_though_a_term_would_write_it_off()
    {
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));
        long term = expiredDebug.CompressedBytes;
        OnADiskOf(oldError.CompressedBytes + term + 10_000);   // 10 000 bytes free
        // The disk owes more than the term's file would give back, and less than twice as much:
        // were that file removed, the disk would be seen to rise by most of what it owes, and owe nothing.
        long owes = term + term / 2;
        _engine.RestoreStorageLimitUnfreed(owes, 10_000);

        // The reserve holds by what the disk owes, to the byte. A pass leaves the terms alone
        // then, and so does the count: with the term's file gone the reserve would be short.
        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 10_000 + owes);
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(limit, _now));

        var run = await RunAsync(limit);
        Assert.Equal(0, run.RemovedFiles);
        Assert.True(Listed(oldError) && Listed(expiredDebug));
    }

    [Fact]
    public async Task What_the_disk_owes_is_written_off_in_the_count_as_a_pass_would_and_is_owed_still()
    {
        var old = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        // The disk owed 1 000 bytes over 1 000 000 free, and has risen by 600 since: more than
        // half of what it owes, so a pass takes it to owe nothing.
        OnADiskThatSays(static () => 1_000_600);
        _engine.RestoreStorageLimitUnfreed(1000, 1_000_000);

        // A byte more than the disk has: short by that byte, with nothing owed to count over it.
        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 1_000_601);
        Assert.Equal(new StorageLimitPlan(1, old.CompressedBytes, old.MaxTimestampTicks, null), _engine.PlanStorageLimit(limit, _now));
        Assert.Equal(1000, _engine.StorageLimitUnfreedBytes);   // the count's own arithmetic: nothing is written down

        var run = await RunAsync(limit);
        Assert.Equal(1, run.RemovedFiles);
        Assert.Equal(old.CompressedBytes, run.UnfreedBytes);    // the pass wrote the 1 000 off, and is owed what it removed
    }

    [Fact]
    public async Task What_is_left_over_is_counted_after_the_terms_have_taken_theirs()
    {
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(10));
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));
        var fresh        = await FileAsync(LogLevel.Information, TimeSpan.FromHours(3));
        OnADiskOf(oldError.CompressedBytes + expiredDebug.CompressedBytes + fresh.CompressedBytes + 10_000);
        long total = _engine.MeasureLogDisk().Total;

        // A size nothing fits under: the term takes the Debug file, the limit the Error file, and
        // what is left is said with both gone — from the size and into the free space.
        var limit = new StorageLimitSettings(true, 1, 0);
        Assert.Equal(
            new StorageLimitPlan(1, oldError.CompressedBytes, oldError.MaxTimestampTicks,
                new StorageLimitUnkept(
                    _now, Size: true, total - expiredDebug.CompressedBytes - oldError.CompressedBytes,
                    10_000 + expiredDebug.CompressedBytes + oldError.CompressedBytes, OnlyLastDay: true)),
            _engine.PlanStorageLimit(limit, _now));

        var run = await RunAsync(limit);
        Assert.Equal(1, run.RemovedFiles);
        Assert.True(Listed(fresh));
    }

    [Fact]
    public async Task A_file_of_an_older_format_past_its_term_is_the_terms_to_take_and_not_in_the_count()
    {
        var expiredDebug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));
        var oldError     = await FileAsync(LogLevel.Error, TimeSpan.FromDays(4));

        // Set aside as a start after an upgrade does: out of the catalog, under the name .seg.old.
        await _engine.DisposeAsync();
        string aside = expiredDebug.FilePath + StorageEngine.OldFormatMark;
        File.Move(expiredDebug.FilePath, aside);
        _engine = NewEngine();
        await _engine.CatalogLoaded;

        // It is the older file, and past the 3 days of its level: a pass leaves it to the terms.
        Assert.Equal(StorageLimitPlan.Nothing, _engine.PlanStorageLimit(PassedBy(expiredDebug.CompressedBytes), _now));
        var aByteMore = PassedBy(expiredDebug.CompressedBytes + 1);
        Assert.Equal(new StorageLimitPlan(1, oldError.CompressedBytes, oldError.MaxTimestampTicks, null), _engine.PlanStorageLimit(aByteMore, _now));

        var run = await RunAsync(aByteMore);
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(File.Exists(aside));
        Assert.False(Listed(oldError));
    }

    [Fact]
    public async Task The_count_says_what_would_be_left_over_a_size_that_cannot_be_kept()
    {
        var old   = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(3));
        OnADiskThatSays(static () => 5_000_000);
        long total = _engine.MeasureLogDisk().Total;

        var plan = _engine.PlanStorageLimit(new StorageLimitSettings(true, 1, 0), _now);

        Assert.Equal(
            new StorageLimitPlan(1, old.CompressedBytes, old.MaxTimestampTicks,
                new StorageLimitUnkept(_now, Size: true, total - old.CompressedBytes, 5_000_000 + old.CompressedBytes, OnlyLastDay: true)),
            plan);
        Assert.True(Listed(old) && Listed(fresh));
    }

    [Fact]
    public async Task The_count_says_what_the_disk_would_have_free_under_a_reserve_that_cannot_be_kept()
    {
        var old   = await FileAsync(LogLevel.Information, TimeSpan.FromDays(9));
        var fresh = await FileAsync(LogLevel.Information, TimeSpan.FromHours(3));
        OnADiskThatSays(static () => 1_000_000);
        long total = _engine.MeasureLogDisk().Total;

        // Short by the old file and 500 bytes more, which no file old enough is there to give.
        var limit = new StorageLimitSettings(true, long.MaxValue / 2, 1_000_500 + old.CompressedBytes);
        var plan  = _engine.PlanStorageLimit(limit, _now);

        Assert.Equal(
            new StorageLimitPlan(1, old.CompressedBytes, old.MaxTimestampTicks,
                new StorageLimitUnkept(_now, Size: false, total - old.CompressedBytes, 1_000_000 + old.CompressedBytes, OnlyLastDay: true)),
            plan);
        Assert.True(Listed(old) && Listed(fresh));

        // Exactly the old file short: it is enough, and nothing is left over to say.
        Assert.Null(_engine.PlanStorageLimit(limit with { MinFreeBytes = 1_000_000 + old.CompressedBytes }, _now).Unkept);
    }

    /// <summary>Terms of services' own, kept in this test's directory; <paramref name="broken"/>: a table that cannot be read.</summary>
    private ServiceTermsStore TermsOfServices(ServiceTermsRow row, bool broken = false)
    {
        var options = new ServerOptions { DataDirectory = _dir };
        new ServiceTermsStore(options, NullLogger<ServiceTermsStore>.Instance).Set([row]);
        if (broken)
        {
            // A table of the terms' name that is not theirs: reading it fails.
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "Ameto.db"), Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE service_terms; CREATE TABLE service_terms (service TEXT PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }
        var store = new ServiceTermsStore(options, NullLogger<ServiceTermsStore>.Instance);
        Assert.Equal(broken, store.Get().IsUnreadable);
        return store;
    }

    [Fact]
    public async Task A_file_a_service_keeps_for_longer_is_the_limits_to_count_not_the_terms()
    {
        // Debug is kept for 3 days — and for 30 by the service every event here is of.
        var debug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));
        _engine.ServiceTermsStore = TermsOfServices(new ServiceTermsRow("Svc.A", DebugDays: 30));

        Assert.Equal(new StorageLimitPlan(1, debug.CompressedBytes, debug.MaxTimestampTicks, null), _engine.PlanStorageLimit(PassedBy(1), _now));

        var run = await RunAsync(PassedBy(1));
        Assert.Equal(1, run.RemovedFiles);   // by the limit: the term kept it
        Assert.Equal(debug.MaxTimestampTicks, run.CutTicks[(int)LogLevel.Debug]);
    }

    [Fact]
    public async Task With_terms_that_cannot_be_read_nothing_goes_for_a_term_and_the_count_takes_none_for_gone()
    {
        var debug = await FileAsync(LogLevel.Debug, TimeSpan.FromDays(5));   // past the 3 days of its level
        _engine.ServiceTermsStore = TermsOfServices(new ServiceTermsRow("Svc.A", DebugDays: 30), broken: true);

        Assert.Equal(new StorageLimitPlan(1, debug.CompressedBytes, debug.MaxTimestampTicks, null), _engine.PlanStorageLimit(PassedBy(1), _now));

        var run = await RunAsync(PassedBy(1));
        Assert.Equal(1, run.RemovedFiles);
        Assert.False(Listed(debug));
    }
}
