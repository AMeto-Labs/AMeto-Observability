using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// The terms of services in the store: a service's events of a level go by the service's own
/// number of days, and every other event as it always has. A file is never changed: one that holds
/// events past their term beside events that stay is written again without the first, and what
/// stays is what it was, byte for byte — whatever the moment the server stops at.
/// </summary>
public sealed class ServiceTermsTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-svcterms-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private StorageEngine _engine = null!;
    private ServiceTermsStore _terms = null!;
    private readonly Entries _log = new();
    private int _seq;

    private string SegDir => Path.Combine(_dir, "segments");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _terms  = NewTerms();
        _engine = NewEngine(_terms);
        await _engine.CatalogLoaded;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private ServiceTermsStore NewTerms() => new(new ServerOptions { DataDirectory = _dir }, NullLogger<ServiceTermsStore>.Instance);

    /// <summary>An engine whose maintenance loop stays out of the way: every merge and every pass here is the test's.</summary>
    private StorageEngine NewEngine(ServiceTermsStore? terms) => new(
        Options.Create(new ServerOptions { DataDirectory = _dir }),
        new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
        _log,
        maintenanceStartDelay: TimeSpan.FromHours(1))
    {
        _allowIndexlessMerge = true,
        ServiceTermsStore    = terms,
        ServiceTermPause     = TimeSpan.Zero,   // the pause between two files is its own test's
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

    private static readonly byte[] Boom = MessagePackSerializer.Serialize("System.InvalidOperationException: boom\n   at Svc.Run()");

    private void Write(string? service, LogLevel level, DateTimeOffset at)
    {
        int n = _seq++;
        Assert.True(_engine.TryWrite(new LogEventHeader
        {
            Id                       = new Ameto.Core.EventId(0u, (uint)n).RawValue,
            TimestampUtcTicks        = at.UtcTicks,
            Level                    = level,
            TraceIdHi                = n % 2 == 0 ? 0 : (ulong)n + 1,   // every other event is of a trace
            TraceIdLo                = n % 2 == 0 ? 0 : (ulong)n * 7 + 3,
            SpanId                   = n % 2 == 0 ? 0 : (ulong)n + 11,
            MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {n} of " + (n % 3)),
            ServiceNamePoolIndex     = service is null ? -1 : _engine.TemplatePool.Intern(service),
        }, Props(n), exception: level >= LogLevel.Error ? Boom : default));
    }

    /// <summary>
    /// One file of <paramref name="level"/>: for each of <paramref name="services"/> an event every
    /// <paramref name="step"/> from <paramref name="oldest"/> ago to <paramref name="newest"/> ago, the services' events interleaved.
    /// </summary>
    private async Task<SegmentInfo> FileAsync(LogLevel level, TimeSpan oldest, TimeSpan newest, TimeSpan step, params string?[] services)
    {
        var before = _engine.ListSegments().Select(s => SegmentKey.Of(s)).ToHashSet();
        for (var age = oldest; age >= newest; age -= step)
            foreach (var service in services)
                Write(service, level, _now - age);
        await _engine.FlushHotTierAsync();
        return Assert.Single(_engine.ListSegments(), s => !before.Contains(SegmentKey.Of(s)));
    }

    private static TimeSpan Days(double days) => TimeSpan.FromDays(days);
    private static readonly TimeSpan SixHours = TimeSpan.FromHours(6);

    /// <summary>An event as a file holds it: every field a reader is given, the payloads as their bytes.</summary>
    private sealed record Row(
        ulong Id, long Ticks, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span, string Template, string? Service, string Props, string Exception);

    private static List<Row> RowsOf(string path)
    {
        var rows = new List<Row>();
        using var reader = SegmentReader.Open(path);
        using var source = new MergingSegmentEventSource([reader]);
        while (source.TryReadNext(out var ev))
            rows.Add(new Row(ev.Id, ev.TimestampUtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId, ev.MessageTemplate, ev.ServiceName,
                             Convert.ToHexString(ev.Properties), Convert.ToHexString(ev.ExceptionPayload)));
        return rows;
    }

    private List<Row> AllRows() =>
        [.. _engine.ListSegments().SelectMany(s => RowsOf(s.FilePath)).OrderBy(r => r.Ticks).ThenBy(r => r.Id)];

    private bool Listed(SegmentInfo seg) => _engine.ListSegments().Any(s => SegmentKey.Of(s).Equals(SegmentKey.Of(seg)));

    private long SlotStart(TimeSpan termAgo) =>
        SegmentCountsSummary.UnixEpochTicks
        + SegmentCountsSummary.SlotOf((_now - termAgo).UtcTicks) * SegmentCountsSummary.SlotSeconds * SegmentCountsSummary.TicksPerSecond;

    private Task<ServiceTermsRunResult> RowsPassAsync() => _engine.EnforceServiceTermsAsync(_now, CancellationToken.None);
    private Task<RetentionRunResult> FilesPassAsync() => _engine.EnforceRetentionAsync(_now, CancellationToken.None);

    private int SlotAgo(TimeSpan ago) => (int)SegmentCountsSummary.SlotOf((_now - ago).UtcTicks);

    /// <summary>Every Warning the engine said, formatted.</summary>
    private sealed class Entries : ILogger<StorageEngine>
    {
        private readonly List<string> _warnings = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;
        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            if (level != MsLogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, error));
        }
        public List<string> Warnings(string about)
        {
            lock (_warnings) return _warnings.Where(w => w.Contains(about, StringComparison.Ordinal)).ToList();
        }
    }

    private void AssertNoLeftovers()
    {
        Assert.Empty(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));
        Assert.Empty(Directory.EnumerateFiles(SegDir, "*.tmp"));
        Assert.Equal(_engine.ListSegments().Count, Directory.EnumerateFiles(SegDir, "*.seg").Count());
    }

    // ── With no term of a service's own ──────────────────────────────────────

    [Fact]
    public async Task With_no_service_listed_every_file_goes_by_its_level_and_none_is_written_again()
    {
        var old   = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway", "payments-api");
        var fresh = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");

        var rows  = await RowsPassAsync();
        var files = await FilesPassAsync();

        Assert.Equal(0, rows.RewrittenFiles);
        Assert.Equal(1, files.DeletedSegments);
        Assert.False(Listed(old));
        Assert.True(Listed(fresh));
    }

    [Fact]
    public async Task A_service_listed_with_every_cell_empty_changes_nothing()
    {
        _terms.Set([new ServiceTermsRow("gateway")]);
        var old   = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway", "payments-api");
        var fresh = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");

        Assert.Equal(0, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);
        Assert.False(Listed(old));
        Assert.True(Listed(fresh));
    }

    // ── A shorter term ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Error)]   // every event with an exception
    public async Task Events_past_a_services_shorter_term_go_and_every_other_event_stays_as_it_was(LogLevel level)
    {
        _terms.Set([new ServiceTermsRow("gateway").With(level, 7)]);
        var file   = await FileAsync(level, Days(12), Days(5), SixHours, "gateway", "payments-api", null);
        var before = RowsOf(file.FilePath);
        Assert.Contains(before, r => r.TraceHi != 0 && r.Span != 0);
        Assert.Equal(level == LogLevel.Error, before.All(r => r.Exception.Length > 0));
        long horizon = SlotStart(Days(7));
        var stays  = before.Where(r => r.Service != "gateway" || r.Ticks >= horizon).ToList();
        Assert.InRange(stays.Count, before.Count / 3 + 1, before.Count - 1);

        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);   // not a file to go whole
        var run = await RowsPassAsync();

        Assert.Equal(1, run.RewrittenFiles);
        Assert.Equal(before.Count - stays.Count, run.RemovedEvents);
        Assert.Equal(0, run.PutOff);
        Assert.False(Listed(file));
        Assert.False(File.Exists(file.FilePath));
        var written = Assert.Single(_engine.ListSegments());
        Assert.Equal((uint)stays.Count, written.EventCount);
        Assert.Equal(level, written.MinLevel);
        Assert.Equal(file.CompressedBytes - written.CompressedBytes, run.FreedBytes);
        Assert.Equal(stays, RowsOf(written.FilePath));   // byte for byte, in their order
        AssertNoLeftovers();

        // And a second pass finds nothing left to do.
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
    }

    [Fact]
    public async Task Events_past_their_term_by_less_than_a_day_wait_for_the_day()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(7.9), Days(5), SixHours, "gateway", "payments-api");

        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
        Assert.True(Listed(file));

        // A day later the oldest are past it by a day: every event past the term goes, not only those.
        var later = _now + Days(1);
        var run   = await _engine.EnforceServiceTermsAsync(later, CancellationToken.None);

        Assert.Equal(1, run.RewrittenFiles);
        long horizon = SegmentCountsSummary.UnixEpochTicks
                     + SegmentCountsSummary.SlotOf((later - Days(7)).UtcTicks) * SegmentCountsSummary.SlotSeconds * SegmentCountsSummary.TicksPerSecond;
        Assert.DoesNotContain(AllRows(), r => r.Service == "gateway" && r.Ticks < horizon);
        Assert.Contains(AllRows(), r => r.Service == "gateway");
    }

    [Fact]
    public async Task A_file_all_of_which_is_past_its_services_terms_goes_whole()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("kiosk", InformationDays: 3)]);
        var past  = await FileAsync(LogLevel.Information, Days(9), Days(7.2), SixHours, "gateway", "kiosk");
        var mixed = await FileAsync(LogLevel.Information, Days(9), Days(7.2), SixHours, "gateway", "billing");

        var files = await FilesPassAsync();

        Assert.Equal(1, files.DeletedSegments);
        Assert.Equal(past.CompressedBytes, files.FreedBytes);
        Assert.False(Listed(past));
        Assert.True(Listed(mixed));   // billing's events are the level's: 90 days
    }

    // ── A longer term ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_file_past_its_levels_term_is_kept_for_a_service_of_a_longer_one_and_loses_the_rest()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var file   = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway", "payments-api", null);
        var others = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway");
        var stays  = RowsOf(file.FilePath).Where(r => r.Service == "payments-api").ToList();

        var files = await FilesPassAsync();
        Assert.Equal(1, files.DeletedSegments);   // the one with nothing of a longer term
        Assert.False(Listed(others));
        Assert.True(Listed(file));

        var run = await RowsPassAsync();
        Assert.Equal(1, run.RewrittenFiles);
        Assert.Equal(stays, AllRows());
        AssertNoLeftovers();

        // Kept from then on, until its own term has passed.
        Assert.Equal(0, (await _engine.EnforceRetentionAsync(_now + Days(200), CancellationToken.None)).DeletedSegments);
        Assert.Equal(1, (await _engine.EnforceRetentionAsync(_now + Days(275), CancellationToken.None)).DeletedSegments);
        Assert.Empty(_engine.ListSegments());
    }

    // ── The terms as they are when the pass holds the file ───────────────────

    [Fact]
    public async Task A_term_made_longer_while_the_pass_waited_keeps_what_the_old_one_would_have_dropped()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);
        _engine._afterServiceTermGate = () => _terms.Set([new ServiceTermsRow("gateway", InformationDays: 30)]);

        var run = await RowsPassAsync();

        Assert.Equal(ServiceTermsRunResult.Nothing(_now), run);
        Assert.True(Listed(file));
        Assert.Equal(before, AllRows());
        Assert.Empty(_log.Warnings("though its counts say so"));   // not a rewrite that found nothing to leave out: none was begun

        // And the gate is given back: a pass by the old term again has the file without a wait.
        _engine._afterServiceTermGate = null;
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        _engine.ServiceTermMergeWait = TimeSpan.FromMilliseconds(200);
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
    }

    [Fact]
    public async Task A_term_made_shorter_while_the_pass_waited_is_the_one_the_rows_go_by()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 9)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        _engine._afterServiceTermGate = () => _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);

        var run = await RowsPassAsync();

        Assert.Equal(1, run.RewrittenFiles);
        long horizon = SlotStart(Days(7));
        Assert.DoesNotContain(AllRows(), r => r.Service == "gateway" && r.Ticks < horizon);
        Assert.Contains(AllRows(), r => r.Service == "gateway" && r.Ticks >= horizon);
    }

    [Fact]
    public async Task Terms_that_cannot_be_read_remove_nothing()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        await _engine.DisposeAsync();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "Ameto.db"), Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE service_terms; CREATE TABLE service_terms (service TEXT PRIMARY KEY); INSERT INTO service_terms VALUES ('payments-api');";
            cmd.ExecuteNonQuery();
        }
        _terms  = NewTerms();
        _engine = NewEngine(_terms);
        await _engine.CatalogLoaded;
        Assert.True(_terms.Get().IsUnreadable);
        var old = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway", "payments-api");

        // Which service keeps its events for longer than the level is not known: nothing goes for a term.
        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);
        Assert.Equal(0, (await RowsPassAsync()).RewrittenFiles);
        Assert.True(Listed(old));
        Assert.Null(_engine.ServiceTermVeilsOf([old], _now));   // and nothing is hidden for one

        // Saved again, the terms are in force again.
        _terms.Set([]);
        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);
    }

    // ── A merge in the way, and a stop ───────────────────────────────────────

    [Fact]
    public async Task A_rewrite_that_fails_as_it_reads_leaves_the_file_as_it_was()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);

        _engine._beforeMergeStream = static () => throw new IOException("There is not enough space on the disk.");
        var run = await RowsPassAsync();

        Assert.Equal(0, run.RewrittenFiles);
        Assert.Equal(1, run.PutOff);
        Assert.True(Listed(file));
        Assert.Equal(before, AllRows());
        AssertNoLeftovers();

        // The gate and the heavy-phase permit are given back: the next pass does it.
        _engine._beforeMergeStream = null;
        _engine.ServiceTermMergeWait = TimeSpan.FromMilliseconds(200);
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(_engine.FlushWidth, _engine.FlushConcurrencyForTest.CurrentCount);
    }

    [Fact]
    public async Task A_stop_before_the_new_file_is_in_place_leaves_the_old_one_and_nothing_else()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);

        using var stop = new CancellationTokenSource();
        _engine._beforeMergeStream = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.EnforceServiceTermsAsync(_now, stop.Token));
        _engine._beforeMergeStream = null;

        Assert.Equal(before, AllRows());
        AssertNoLeftovers();

        await _engine.DisposeAsync();
        _engine = NewEngine(_terms);
        await _engine.CatalogLoaded;
        Assert.Equal(before, AllRows());
    }

    [Fact]
    public async Task A_stop_after_the_new_file_is_in_place_serves_each_event_once_after_the_restart()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        long horizon = SlotStart(Days(7));
        var stays  = RowsOf(file.FilePath).Where(r => r.Service != "gateway" || r.Ticks >= horizon).ToList();

        // The process ends between the new file reaching its name and the old one leaving the
        // catalog: both are on disk beside the manifest that names the old one.
        _engine._beforeMergeSwap = static () => throw new OutOfMemoryException("test: the process ends here");
        await Assert.ThrowsAnyAsync<Exception>(RowsPassAsync);
        _engine._beforeMergeSwap = null;
        Assert.True(File.Exists(file.FilePath));
        Assert.Single(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));
        Assert.Equal(2, Directory.EnumerateFiles(SegDir, "*.seg").Count());

        await _engine.DisposeAsync();
        _engine = NewEngine(_terms);
        await _engine.CatalogLoaded;

        Assert.Equal(stays, AllRows());
        Assert.False(File.Exists(file.FilePath));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task A_pass_leaves_its_files_to_the_next_one_while_a_merge_holds_them()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, ErrorDays: 7)]);
        var file  = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var other = await FileAsync(LogLevel.Error, Days(12), Days(5), SixHours, "gateway", "payments-api");
        // Eight small files of one bucket for a merge to be busy with.
        long width = StorageEngine.MergeBucketTicks(RetentionPolicy.Default.GetTtl(LogLevel.Warning));
        var  start = new DateTimeOffset((_now - Days(40)).UtcTicks / width * width, TimeSpan.Zero);
        for (int i = 0; i < 8; i++)
        {
            Write("billing", LogLevel.Warning, start + TimeSpan.FromHours(1) + TimeSpan.FromMinutes(i));
            await _engine.FlushHotTierAsync();
        }

        using var reading = new ManualResetEventSlim();
        using var goOn    = new ManualResetEventSlim();
        _engine._beforeMergeStream = () => { reading.Set(); goOn.Wait(TimeSpan.FromSeconds(60)); };
        var merge = Task.Run(() => _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(60)), "the merge did not start");
        try
        {
            _engine.ServiceTermMergeWait = TimeSpan.FromMilliseconds(50);
            var run = await RowsPassAsync();

            Assert.Equal(0, run.RewrittenFiles);
            Assert.Equal(2, run.PutOff);   // the one it waited for, and the one after it
            Assert.True(Listed(file) && Listed(other));
        }
        finally
        {
            _engine._beforeMergeStream = null;
            goOn.Set();
            await merge;
        }

        _engine.ServiceTermMergeWait = TimeSpan.FromSeconds(60);
        Assert.Equal(2, (await RowsPassAsync()).RewrittenFiles);
    }

    [Fact]
    public async Task The_gate_is_given_back_after_every_file_and_after_the_pass()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, ErrorDays: 7)]);
        await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        await FileAsync(LogLevel.Error, Days(12), Days(5), SixHours, "gateway", "payments-api");
        // Not the five minutes a pass waits for a merge: a second file that finds the gate still taken is left.
        _engine.ServiceTermMergeWait = TimeSpan.FromSeconds(2);

        var run = await RowsPassAsync();

        Assert.Equal(2, run.RewrittenFiles);
        Assert.Equal(0, run.PutOff);
        Assert.NotEqual(MergeOutcome.Busy, await _engine.MergeSmallSegmentsOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Between_two_files_the_gate_is_free_for_a_pass_that_waits_for_it()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, ErrorDays: 7)]);
        var first = await FileAsync(LogLevel.Error, Days(30), Days(6.5), SixHours, "gateway", "payments-api");
        await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        _engine.ServiceTermPause = TimeSpan.FromSeconds(2);

        // Another pass, as the disk limit's is: from the first file on it asks for the gate every few milliseconds.
        using var stop = new CancellationTokenSource();
        Task<bool>? waiter = null;
        bool gotInBeforeTheSecond = false;
        _engine._beforeServiceTermRewrite = seg =>
        {
            if (seg.FilePath != first.FilePath)
            {
                gotInBeforeTheSecond = waiter is { IsCompletedSuccessfully: true, Result: true };
                return;
            }
            waiter = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    if (await _engine.MergeSmallSegmentsOnceAsync(CancellationToken.None) != MergeOutcome.Busy) return true;
                    await Task.Delay(10);
                }
                return false;
            });
        };

        var run = await RowsPassAsync();
        stop.Cancel();

        Assert.Equal(2, run.RewrittenFiles);
        Assert.True(gotInBeforeTheSecond, "the gate was not free between the two files");
    }

    [Fact]
    public async Task A_pass_that_has_had_its_time_leaves_the_rest_to_the_next()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, WarningDays: 7, ErrorDays: 7)]);
        await FileAsync(LogLevel.Warning, Days(20), Days(6), SixHours, "gateway", "payments-api");
        await FileAsync(LogLevel.Error, Days(30), Days(6.5), SixHours, "gateway", "payments-api");
        await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        _engine.ServiceTermPassBudget = TimeSpan.Zero;   // spent by the first file, however fast that is

        // One file a pass at the least: the queue is shorter after every pass.
        var first = await RowsPassAsync();
        Assert.Equal(1, first.RewrittenFiles);
        Assert.Equal(2, first.PutOff);

        var second = await RowsPassAsync();
        Assert.Equal(1, second.RewrittenFiles);
        Assert.Equal(1, second.PutOff);

        _engine.ServiceTermPassBudget = TimeSpan.FromMinutes(20);
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
    }

    [Fact]
    public async Task A_file_the_merge_has_set_aside_is_written_again_like_any_other()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        // Set aside by a merge for the batch it was in, or as an anchor nothing merged with: for nothing of its own.
        _engine._mergeSkip.Add(SegmentKey.Of(file));

        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);

        Assert.False(Listed(file));
        Assert.Empty(_log.Warnings("is damaged"));
    }

    [Fact]
    public async Task A_file_found_damaged_as_it_is_read_is_left_as_it_is_and_not_opened_again()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);
        int taken  = 0;
        _engine._beforeServiceTermRewrite = _ => taken++;
        _engine._beforeMergeStream = static () => throw new InvalidDataException("Corrupt block at 46");

        // Not a file left for the next pass: no pass of this process will do it.
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
        _engine._beforeMergeStream = null;
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.Equal(1, taken);
        Assert.True(Listed(file));
        Assert.Equal(before, AllRows());
        AssertNoLeftovers();
        var said = Assert.Single(_log.Warnings("is damaged and is left as it is"));
        Assert.Contains(file.FilePath, said);
    }

    [Fact]
    public async Task A_file_that_fails_to_be_read_in_a_way_nothing_expects_stops_no_other_files_term()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var bad = await FileAsync(LogLevel.Information, Days(99), Days(95), SixHours, "gateway");
        var old = await FileAsync(LogLevel.Information, Days(98), Days(91), SixHours, "gateway");
        _engine._serviceRunsSeam = seg =>
        {
            if (seg.FilePath == bad.FilePath) throw new InvalidOperationException("test: no reader fails this way");
            return (false, null);
        };

        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);
        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);
        Assert.Equal(0, (await RowsPassAsync()).RewrittenFiles);

        Assert.False(Listed(old));
        // What it holds is not known: it is kept as a file that cannot say is, for the longest term of its level.
        Assert.True(Listed(bad));
        var said = Assert.Single(_log.Warnings("could not be read for what it holds"));
        Assert.Contains(bad.FilePath, said);
    }

    [Fact]
    public async Task A_service_named_in_another_script_keeps_its_own_term()
    {
        const string service = "платежи-шлюз";
        _terms.Set([new ServiceTermsRow(service, InformationDays: 7)]);
        // Beside it, a service whose name is the start of its own.
        var file  = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, service, "payments-api", "платежи");
        var rows  = RowsOf(file.FilePath);
        long horizon = SlotStart(Days(7));
        var stays = rows.Where(r => r.Service != service || r.Ticks >= horizon).ToList();
        Assert.InRange(stays.Count, rows.Count / 3 + 1, rows.Count - 1);

        Assert.Equal(rows.Count(r => r.Service == service), _engine.MeasureServices(_terms.Get())[service].Events);

        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(stays, AllRows());
    }

    [Fact]
    public async Task Files_are_written_again_oldest_first()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, WarningDays: 7, ErrorDays: 7)]);
        var middle = await FileAsync(LogLevel.Warning, Days(20), Days(6), SixHours, "gateway", "payments-api");
        var oldest = await FileAsync(LogLevel.Error, Days(30), Days(6.5), SixHours, "gateway", "payments-api");
        var newest = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var order  = new List<string>();
        _engine._beforeServiceTermRewrite = seg => order.Add(seg.FilePath);

        Assert.Equal(3, (await RowsPassAsync()).RewrittenFiles);

        Assert.Equal([oldest.FilePath, middle.FilePath, newest.FilePath], order);   // by a file's newest event
    }

    [Fact]
    public async Task A_file_removed_while_the_pass_waited_is_not_its_to_write_again()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        _engine._afterServiceTermGate = () => _engine.DeleteSegmentAsync(SegmentKey.Of(file), CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.Empty(_engine.ListSegments());
        AssertNoLeftovers();
    }

    [Fact]
    public async Task Terms_taken_away_while_the_pass_waited_remove_nothing()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);
        _engine._afterServiceTermGate = () => _terms.Set([]);

        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.Equal(before, AllRows());
    }

    [Fact]
    public async Task A_file_is_not_written_again_without_its_indexes()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = RowsOf(file.FilePath);

        // As a server whose indexing layer has not given the engine its sink yet.
        _engine._allowIndexlessMerge = false;
        var waits = await RowsPassAsync();
        Assert.Equal(0, waits.RewrittenFiles);
        Assert.Equal(1, waits.PutOff);
        Assert.Equal(before, AllRows());

        _engine._allowIndexlessMerge = true;
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
    }

    [Fact]
    public async Task A_damaged_file_is_left_as_it_is_and_said_once()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var good = await FileAsync(LogLevel.Error, Days(12), Days(5), SixHours, "gateway", "payments-api");
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, ErrorDays: 7)]);
        // Its counts are read (the first look of a pass), and then its first bytes are no segment's.
        _engine._beforeServiceTermRewrite = seg =>
        {
            if (seg.FilePath != file.FilePath) return;
            using var f = new FileStream(seg.FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            f.Write([0, 0, 0, 0]);
        };

        // Not a file left for the next pass — no pass will do it — and the file after it is done.
        var first = await RowsPassAsync();
        Assert.Equal(1, first.RewrittenFiles);
        Assert.Equal(0, first.PutOff);
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.True(Listed(file));
        Assert.False(Listed(good));
        var said = Assert.Single(_log.Warnings("is damaged and is left as it is"));
        Assert.Contains(file.FilePath, said);
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_just_now_is_left_for_the_next_pass()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        // Held by another, as a file an import is moving into place is: nobody else opens it.
        FileStream? held = null;
        _engine._beforeServiceTermRewrite = seg => held = new FileStream(seg.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var run = await RowsPassAsync();
            Assert.Equal(0, run.RewrittenFiles);
            Assert.Equal(1, run.PutOff);
        }
        finally { held?.Dispose(); }
        _engine._beforeServiceTermRewrite = null;

        // The moment has passed, and nothing was said of the file that is not so.
        Assert.Empty(_log.Warnings("is damaged"));
        Assert.True(Listed(file));
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
    }

    [Fact]
    public async Task A_stop_after_the_files_changed_places_serves_each_event_once_after_the_restart()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        long horizon = SlotStart(Days(7));
        var stays  = RowsOf(file.FilePath).Where(r => r.Service != "gateway" || r.Ticks >= horizon).ToList();

        // The process ends once the catalog names the new file, with the old one not yet unlinked.
        _engine._afterMergeSwap = static () => throw new OutOfMemoryException("test: the process ends here");
        await Assert.ThrowsAnyAsync<Exception>(RowsPassAsync);
        _engine._afterMergeSwap = null;
        Assert.True(File.Exists(file.FilePath));
        Assert.Single(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));
        Assert.Equal(stays, AllRows());   // served once already: the catalog names the new file alone

        await _engine.DisposeAsync();
        _engine = NewEngine(_terms);
        await _engine.CatalogLoaded;

        Assert.Equal(stays, AllRows());
        Assert.False(File.Exists(file.FilePath));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task A_file_whose_own_rewrite_is_not_settled_is_not_written_again()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        long horizon = SlotStart(Days(7));
        var after  = RowsOf(file.FilePath).Where(r => r.Service != "gateway" || r.Ticks >= horizon).ToList();

        // The old file cannot be unlinked: a reader holds it.
        _engine._deleteSegmentFile = path =>
        {
            if (string.Equals(path, file.FilePath, StringComparison.OrdinalIgnoreCase)) throw new IOException("test: the file is held");
            File.Delete(path);
        };
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.True(File.Exists(file.FilePath));
        Assert.Single(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));
        Assert.Equal(after, AllRows());

        // A shorter term makes the new file due at once — and it waits. Written again now, the
        // manifest would name an output that is gone, and the held file would come back at the
        // next start with every event it had.
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 3)]);
        var waits = await RowsPassAsync();
        Assert.Equal(0, waits.RewrittenFiles);
        Assert.Equal(1, waits.PutOff);
        Assert.Equal(after, AllRows());

        // The reader lets go, the sweeps finish the first rewrite — one unlinks the file, the next finds it
        // gone and drops the manifest — and the second goes.
        _engine._deleteSegmentFile = File.Delete;
        await _engine.RunColdMaintenancePassAsync(CancellationToken.None);
        await _engine.RunColdMaintenancePassAsync(CancellationToken.None);
        Assert.False(File.Exists(file.FilePath));
        Assert.Empty(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));

        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(after.Where(r => r.Service != "gateway").ToList(), AllRows());
        AssertNoLeftovers();
    }

    [Fact]
    public async Task A_file_too_large_to_be_written_again_within_the_merge_budget_is_left_and_said_once()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var before = AllRows();
        _engine._mergeSourcesBudgetBytes = 1;

        // Not a file left for the next pass: no pass of this process will do it.
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.True(Listed(file));
        Assert.Equal(before, AllRows());
        var said = Assert.Single(_log.Warnings("too large to be written again"));
        Assert.Contains(file.FilePath, said);

        _engine._mergeSourcesBudgetBytes = long.MaxValue;
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
    }

    // ── A file whose counts are wrong, or missing ────────────────────────────

    [Fact]
    public async Task Counts_that_name_events_past_their_term_which_the_file_does_not_hold_leave_it_whole_and_are_not_believed_again()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file   = await FileAsync(LogLevel.Information, Days(6), Days(5), SixHours, "gateway", "payments-api");   // nothing is past a week
        var before = AllRows();
        int rewrites = 0;
        _engine._beforeServiceTermRewrite = _ => rewrites++;
        _engine._serviceRunsSeam = _ => (true, new SegmentServiceRuns(
            [new ServiceRun("gateway", LogLevel.Information, SlotAgo(Days(12)), SlotAgo(Days(5)), 10)], hasUnlisted: true));

        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());

        Assert.Equal(1, rewrites);
        Assert.True(Listed(file));
        Assert.True(File.Exists(file.FilePath));
        Assert.Equal(before, AllRows());
        AssertNoLeftovers();
        Assert.Single(_log.Warnings("holds no event past its term though its counts say so"));

        // Written again it would be the same file, every pass: it is one that cannot say, from here on.
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
        Assert.Equal(1, rewrites);
        Assert.Single(_log.Warnings("holds no event past its term though its counts say so"));
        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);
    }

    [Fact]
    public async Task Counts_that_name_events_to_keep_which_the_file_does_not_hold_end_in_the_file_going_whole()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(9), SixHours, "gateway");   // all of it is past its week
        _engine._serviceRunsSeam = _ => (true, new SegmentServiceRuns(
            [new ServiceRun("gateway", LogLevel.Information, SlotAgo(Days(12)), SlotAgo(Days(9)), file.EventCount)], hasUnlisted: true));

        var run = await RowsPassAsync();

        Assert.Equal(new ServiceTermsRunResult(1, file.EventCount, file.CompressedBytes, 0, _now), run);
        Assert.Empty(_engine.ListSegments());
        Assert.False(File.Exists(file.FilePath));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task A_file_that_cannot_say_what_it_holds_is_kept_for_the_longest_term_of_its_level()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var file = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway");
        _engine._serviceRunsSeam = _ => (true, null);

        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);   // payments-api may be in it
        Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
        Assert.True(Listed(file));

        Assert.Equal(0, (await _engine.EnforceRetentionAsync(_now + Days(273), CancellationToken.None)).DeletedSegments);
        Assert.Equal(1, (await _engine.EnforceRetentionAsync(_now + Days(275), CancellationToken.None)).DeletedSegments);
    }

    [Fact]
    public async Task A_file_past_every_term_of_its_level_goes_without_being_read()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 100)]);
        var file = await FileAsync(LogLevel.Information, Days(105), Days(101), SixHours, "gateway", "payments-api");
        int asked = 0;
        _engine._serviceRunsSeam = _ => { asked++; return (false, null); };

        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);

        Assert.Equal(0, asked);
        Assert.False(Listed(file));
    }

    [Fact]
    public async Task An_entry_whose_file_is_gone_goes_by_its_level_as_it_always_has()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var past  = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "gateway", "payments-api");
        var fresh = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        File.Delete(past.FilePath);
        File.Delete(fresh.FilePath);

        // Nothing is there for the longer term to keep; and a file not yet past its level's term
        // is no more retention's to drop from the catalog than it was.
        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);

        Assert.False(Listed(past));
        Assert.True(Listed(fresh));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_just_now_stays_for_the_next_pass()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(9), SixHours, "gateway");   // all of it is past its week
        // Past its level's term, and there: what a longer term keeps in it is not known until it is read.
        var kept = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "payments-api", "billing");

        using (new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (new FileStream(kept.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);
            Assert.Equal(ServiceTermsRunResult.Nothing(_now), await RowsPassAsync());
            Assert.True(Listed(file) && Listed(kept));
        }

        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);
        Assert.False(Listed(file));
        Assert.True(Listed(kept));
    }

    [Fact]
    public async Task What_was_read_of_a_file_is_read_again_for_a_table_that_lists_others()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(9), SixHours, "gateway", "payments-api");
        Assert.Equal(0, (await FilesPassAsync()).DeletedSegments);   // payments-api is the level's: read as "something else"

        // Listed now, with a term it is past: the file is all past its terms.
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("payments-api", InformationDays: 8)]);

        Assert.Equal(1, (await FilesPassAsync()).DeletedSegments);
        Assert.False(Listed(file));
    }

    // ── What a reader is shown meanwhile ─────────────────────────────────────

    /// <summary>The rows of a file a reader is shown: all of them, less what the engine's veil for it hides now.</summary>
    private List<Row> ShownOf(SegmentInfo file)
    {
        var veil = _engine.ServiceTermVeilsOf([file], _now)?[0];
        var rows = RowsOf(file.FilePath);
        return veil is null
            ? rows
            : rows.Where(r => !veil.Hides(r.Ticks, r.Level, veil.OwnOf(r.Service is null ? default : System.Text.Encoding.UTF8.GetBytes(r.Service)))).ToList();
    }

    [Fact]
    public async Task A_reader_is_shown_of_a_file_what_the_pass_will_leave_of_it()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("kiosk", InformationDays: 9)]);
        var file  = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api", "kiosk", null);
        var rows  = RowsOf(file.FilePath);
        var shown = ShownOf(file);
        long gateway = SlotStart(Days(7)), kiosk = SlotStart(Days(9));
        Assert.Equal(rows.Where(r => r.Service == "gateway" ? r.Ticks >= gateway : r.Service != "kiosk" || r.Ticks >= kiosk).ToList(), shown);
        Assert.InRange(shown.Count, rows.Count / 2, rows.Count - 2);

        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);

        Assert.Equal(shown, AllRows());
        var left = Assert.Single(_engine.ListSegments());
        Assert.Equal(shown, ShownOf(left));   // and of the file as it now is, everything
    }

    [Fact]
    public async Task Of_a_file_past_its_levels_term_a_reader_is_shown_only_what_a_longer_term_keeps()
    {
        _terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365)]);
        var file = await FileAsync(LogLevel.Information, Days(99), Days(95), SixHours, "gateway", "payments-api", null);
        var kept = RowsOf(file.FilePath).Where(r => r.Service == "payments-api").ToList();

        var shown = ShownOf(file);

        Assert.Equal(kept, shown);
        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);
        Assert.Equal(shown, AllRows());
    }

    [Fact]
    public async Task A_reader_is_shown_everything_where_no_term_has_run_out()
    {
        var young = await FileAsync(LogLevel.Information, Days(6), Days(5), SixHours, "gateway", "payments-api");
        var old   = await FileAsync(LogLevel.Warning, Days(12), Days(8), SixHours, "payments-api", "billing");
        Assert.Null(_engine.ServiceTermVeilsOf([], _now));

        // No service has a term of its own: with none listed, and with one listed that has no days.
        Assert.Null(_engine.ServiceTermVeilsOf([young, old], _now));
        _terms.Set([new ServiceTermsRow("gateway")]);
        Assert.Null(_engine.ServiceTermVeilsOf([young, old], _now));

        // A term, and no file old enough to hold an event past it.
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7, WarningDays: 7)]);
        Assert.Null(_engine.ServiceTermVeilsOf([young], _now));

        // One old enough is veiled until it is known what it holds — here, nothing of the service.
        var veils = _engine.ServiceTermVeilsOf([young, old], _now);
        Assert.NotNull(veils);
        Assert.Null(veils[0]);
        Assert.NotNull(veils[1]);
        Assert.Equal(RowsOf(old.FilePath), ShownOf(old));
        _engine.MeasureServices(_terms.Get());
        Assert.Null(_engine.ServiceTermVeilsOf([young, old], _now));
    }

    [Fact]
    public async Task A_file_is_asked_by_the_shortest_term_there_is_not_the_longest()
    {
        _terms.Set([new ServiceTermsRow("billing", InformationDays: 30), new ServiceTermsRow("gateway", InformationDays: 3)]);
        var file = await FileAsync(LogLevel.Information, Days(10), Days(5), SixHours, "gateway", "billing");

        var shown = ShownOf(file);

        Assert.NotEmpty(shown);
        Assert.All(shown, static r => Assert.Equal("billing", r.Service));
        Assert.Equal(RowsOf(file.FilePath).Count(static r => r.Service == "billing"), shown.Count);
    }

    private async Task<SegmentInfo> FileAtAsync(LogLevel level, string service, params DateTimeOffset[] at)
    {
        var before = _engine.ListSegments().Select(s => SegmentKey.Of(s)).ToHashSet();
        foreach (var t in at) Write(service, level, t);
        await _engine.FlushHotTierAsync();
        return Assert.Single(_engine.ListSegments(), s => !before.Contains(SegmentKey.Of(s)));
    }

    [Fact]
    public async Task A_file_that_begins_a_quarter_hour_before_the_term_is_veiled_and_one_that_begins_at_it_is_not()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var term   = new DateTimeOffset(SlotStart(Days(7)), TimeSpan.Zero);   // the first quarter-hour that is not past the term
        var before = await FileAtAsync(LogLevel.Information, "gateway", term.AddMinutes(-1), term.AddMinutes(1), term.AddHours(2));
        var at     = await FileAtAsync(LogLevel.Information, "gateway", term.AddMinutes(1), term.AddHours(2));

        var veils = _engine.ServiceTermVeilsOf([before, at], _now);

        Assert.NotNull(veils);
        Assert.NotNull(veils[0]);
        Assert.Null(veils[1]);
        Assert.Equal(2, ShownOf(before).Count);   // the row a minute before the term is hidden, and no other
        Assert.Equal(2, ShownOf(at).Count);
    }

    [Fact]
    public async Task What_was_read_of_a_file_for_one_table_does_not_answer_for_the_next()
    {
        // Listed: a service the file does not hold. Read for that table, the file has nothing to hide.
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(8), SixHours, "billing");
        _engine.MeasureServices(_terms.Get());
        Assert.Null(_engine.ServiceTermVeilsOf([file], _now));

        // The next table lists the one it does hold, and nothing has read the file for it yet.
        _terms.Set([new ServiceTermsRow("billing", InformationDays: 7)]);

        Assert.NotNull(_engine.ServiceTermVeilsOf([file], _now)?[0]);
        Assert.Empty(ShownOf(file));
    }

    [Fact]
    public async Task The_veil_of_a_file_is_the_one_of_the_moment_it_is_asked_at()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(6.9), Days(5), TimeSpan.FromHours(1), "gateway", "payments-api");
        int all  = RowsOf(file.FilePath).Count;

        Assert.Null(_engine.ServiceTermVeilsOf([file], _now));
        // Half a day on, the oldest of the service's events are past their term; a day on, more of them.
        int ShownAt(TimeSpan later)
        {
            var veil = _engine.ServiceTermVeilsOf([file], _now + later)![0]!;
            return RowsOf(file.FilePath).Count(r => !veil.Hides(r.Ticks, r.Level, veil.OwnOf(r.Service is null ? default : System.Text.Encoding.UTF8.GetBytes(r.Service))));
        }
        int halfADay = ShownAt(TimeSpan.FromHours(12)), aDay = ShownAt(TimeSpan.FromHours(24));
        Assert.InRange(halfADay, 1, all - 1);
        Assert.InRange(aDay, 1, halfADay - 1);
        Assert.Equal(halfADay, ShownAt(TimeSpan.FromHours(12)));
    }

    // ── The hourly service ───────────────────────────────────────────────────

    [Fact]
    public async Task The_retention_service_removes_whole_files_and_then_the_rows_past_a_services_term()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var mixed = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var whole = await FileAsync(LogLevel.Information, Days(95), Days(91), SixHours, "billing");
        var payments = RowsOf(mixed.FilePath).Where(r => r.Service == "payments-api").ToList();
        long horizon = SlotStart(Days(7));

        using var service = new RetentionBackgroundService(
            _engine, new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance), [],
            NullLogger<RetentionBackgroundService>.Instance, firstRunAfter: TimeSpan.Zero, interval: TimeSpan.FromHours(1));
        await service.StartAsync(CancellationToken.None);
        try
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (Listed(mixed) && DateTime.UtcNow < until) await Task.Delay(20);
        }
        finally { await service.StopAsync(CancellationToken.None); }

        Assert.False(Listed(mixed), "the service did not write the file again");
        Assert.False(Listed(whole));
        var rows = AllRows();
        Assert.Equal(payments, rows.Where(r => r.Service == "payments-api").ToList());
        Assert.DoesNotContain(rows, r => r.Service == "gateway" && r.Ticks < horizon);   // by the service's clock, which is no earlier
        Assert.Contains(rows, r => r.Service == "gateway");
    }

    [Fact]
    public async Task A_step_of_the_retention_service_that_fails_does_not_take_the_rows_pass_with_it()
    {
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var mixed = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");

        using var service = new RetentionBackgroundService(
            _engine, new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance), [new FailingTarget()],
            NullLogger<RetentionBackgroundService>.Instance, firstRunAfter: TimeSpan.Zero, interval: TimeSpan.FromHours(1));
        await service.StartAsync(CancellationToken.None);
        try
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (Listed(mixed) && DateTime.UtcNow < until) await Task.Delay(20);
        }
        finally { await service.StopAsync(CancellationToken.None); }

        Assert.False(Listed(mixed), "the rows pass did not run after the step before it failed");
    }

    /// <summary>A store of another signal whose pruning fails, every hour.</summary>
    private sealed class FailingTarget : IRetentionTarget
    {
        public string RetentionKey => "metrics";
        public Task<int> PruneAsync(TimeSpan ttl, CancellationToken ct = default) =>
            throw new InvalidOperationException("test: this store's pruning fails");
    }

    // ── What a file says of itself ───────────────────────────────────────────

    [Fact]
    public async Task A_file_with_no_counts_of_its_own_is_read_by_its_rows()
    {
        _engine._segmentsCarryCounts = false;
        _terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        var file = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        Assert.Null(SegmentCountsSummary.Read(file.FilePath, file));
        long horizon = SlotStart(Days(7));

        Assert.Equal(1, (await RowsPassAsync()).RewrittenFiles);

        Assert.DoesNotContain(AllRows(), r => r.Service == "gateway" && r.Ticks < horizon);
        Assert.Contains(AllRows(), r => r.Service == "payments-api" && r.Ticks < horizon);
    }

    [Fact]
    public async Task What_services_have_stored_is_counted_from_the_files()
    {
        var a = await FileAsync(LogLevel.Information, Days(12), Days(5), SixHours, "gateway", "payments-api");
        var b = await FileAsync(LogLevel.Error, Days(3), Days(1), SixHours, "gateway");
        var all = AllRows();

        // Listed is enough, with a term or with none.
        var stored = _engine.MeasureServices(new ServiceTerms(
            [new ServiceTermsRow("gateway", InformationDays: 30), new ServiceTermsRow("payments-api"), new ServiceTermsRow("nobody")]));

        Assert.Equal(all.Count(r => r.Service == "gateway"), stored["gateway"].Events);
        Assert.Equal(all.Count(r => r.Service == "payments-api"), stored["payments-api"].Events);
        Assert.Equal(SlotStart(Days(12)), stored["gateway"].OldestTicks);
        Assert.Equal(SlotStart(Days(12)), stored["payments-api"].OldestTicks);
        Assert.Equal(default, stored["nobody"]);
        Assert.Equal(3, stored.Count);
        Assert.True(Listed(a) && Listed(b));
    }
}
