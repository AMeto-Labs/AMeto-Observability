using System.Buffers;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using LogLevel = Ameto.Core.LogLevel;
using EventId = Ameto.Core.EventId;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// The storage limit an administrator set, and what the limit has done, are kept in the database
/// across restarts; a size no limit can have is refused whole; and a limit the database holds
/// wrong is off, not applied wrong. The service that keeps the limit runs a pass as soon as a
/// look finds it passed.
/// </summary>
public sealed class StorageLimitStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-limitstore-" + Guid.NewGuid().ToString("N"));
    private readonly Entries _log = new();

    public StorageLimitStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private StorageLimitStore Open() => new(new ServerOptions { DataDirectory = _dir }, _log);

    private static readonly DateTimeOffset At = new(2026, 12, 13, 2, 0, 0, TimeSpan.Zero);

    private static StorageLimitRun Removal(DateTimeOffset at, int files, long bytes, LogLevel level, long cut, StorageLimitUnkept? unkept = null)
    {
        var cuts = new long[StorageLimitState.Levels];
        cuts[(int)level] = cut;
        return new StorageLimitRun(at, true, 1000, 500, files, bytes, cuts, unkept);
    }

    private static StorageLimitRun Nothing(DateTimeOffset at, StorageLimitUnkept? unkept = null) =>
        new(at, true, 1000, 500, 0, 0, new long[StorageLimitState.Levels], unkept);

    // ── The settings ─────────────────────────────────────────────────────────

    [Fact]
    public void With_nothing_saved_the_limit_is_off_and_has_done_nothing()
    {
        var store = Open();

        Assert.Equal(new StorageLimitSettings(false, 0, 0), store.Get());
        var state = store.GetState();
        Assert.Null(state.LastRemovalAt);
        Assert.Null(state.Unkept);
        Assert.Equal(new long[StorageLimitState.Levels], state.CutTicks);
    }

    [Fact]
    public void A_saved_limit_is_read_back_by_the_next_start()
    {
        var limit = new StorageLimitSettings(true, 200L << 30, 20L << 30);
        Open().Set(limit);

        Assert.Equal(limit, Open().Get());
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public void The_sizes_are_kept_while_the_limit_is_off()
    {
        var limit = new StorageLimitSettings(false, 200L << 30, 20L << 30);
        Open().Set(limit);

        Assert.Equal(limit, Open().Get());
    }

    [Theory]
    [InlineData(true, -1L, 0L, "maxLogBytes")]
    [InlineData(false, -1L, 0L, "maxLogBytes")]
    [InlineData(true, 0L, 0L, "maxLogBytes")]                  // on, and no size to keep under
    [InlineData(true, (1L << 20) - 1, 0L, "maxLogBytes")]
    [InlineData(true, (1L << 50) + 1, 0L, "maxLogBytes")]
    [InlineData(true, 1L << 30, -1L, "minFreeBytes")]
    [InlineData(false, 1L << 30, (1L << 50) + 1, "minFreeBytes")]
    public void A_size_no_limit_can_have_is_refused_whole_and_named(bool enabled, long max, long minFree, string field)
    {
        var store  = Open();
        var before = new StorageLimitSettings(true, 5L << 30, 1L << 30);
        store.Set(before);

        var refused = new StorageLimitSettings(enabled, max, minFree);
        Assert.Equal(field, refused.FirstInvalidField());
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => store.Set(refused));
        Assert.Equal(field, ex.ParamName);

        Assert.Equal(before, store.Get());
        Assert.Equal(before, Open().Get());
    }

    [Theory]
    [InlineData(true, 1L << 20, 0L)]            // the least a limit that is on may ask for
    [InlineData(true, 1L << 50, 1L << 50)]      // the most
    [InlineData(false, 0L, 0L)]                 // off needs no size
    [InlineData(false, (1L << 20) - 1, 0L)]     // nor a sensible one
    public void The_bounds_themselves_are_accepted(bool enabled, long max, long minFree)
    {
        var limit = new StorageLimitSettings(enabled, max, minFree);
        Assert.Null(limit.FirstInvalidField());

        Open().Set(limit);
        Assert.Equal(limit, Open().Get());
    }

    [Fact]
    public void A_limit_the_database_holds_wrong_is_off_and_said()
    {
        Open().Set(new StorageLimitSettings(true, 5L << 30, 0));
        Overwrite("max_log_bytes", 5);   // on, and under any size a limit may have: every log file older than a day would go

        var store = Open();

        Assert.False(store.Get().Enabled);
        Assert.Equal(5, store.Get().MaxLogBytes);
        var said = Assert.Single(_log.Warnings);
        Assert.Contains("maxLogBytes", said);
        Assert.Contains("off until it is saved again", said);
    }

    [Fact]
    public void A_table_that_cannot_be_read_leaves_the_limit_off_and_the_store_working()
    {
        Open().Set(new StorageLimitSettings(true, 5L << 30, 0));
        using (var conn = new SqliteConnection(ConnStr))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // A table of this name that is not the limit's: reading it fails.
            cmd.CommandText = "DROP TABLE storage_limit; CREATE TABLE storage_limit (name TEXT PRIMARY KEY); " +
                              "INSERT INTO storage_limit VALUES ('enabled');";
            cmd.ExecuteNonQuery();
        }

        var store = Open();

        Assert.Equal(StorageLimitSettings.Default, store.Get());
        Assert.Contains("could not be read", Assert.Single(_log.Warnings));
        Assert.Null(store.GetState().LastRemovalAt);
    }

    // ── What the limit has done ──────────────────────────────────────────────

    [Fact]
    public void A_removal_is_kept_as_the_last_one_with_the_cut_of_its_level()
    {
        Open().Apply(Removal(At, 6, 3_100_000_000, LogLevel.Information, cut: 777));

        var state = Open().GetState();
        Assert.Equal(At, state.LastRemovalAt);
        Assert.Equal(6, state.LastRemovalFiles);
        Assert.Equal(3_100_000_000, state.LastRemovalBytes);
        Assert.Equal(777, state.CutTicks[(int)LogLevel.Information]);
        Assert.Equal(0, state.CutTicks[(int)LogLevel.Error]);
    }

    [Fact]
    public void A_pass_that_removed_nothing_leaves_the_last_removal_as_it_was()
    {
        var store = Open();
        store.Apply(Removal(At, 6, 3_100_000_000, LogLevel.Information, cut: 777));

        store.Apply(Nothing(At.AddHours(1)));

        Assert.Equal(At, store.GetState().LastRemovalAt);
        Assert.Equal(6, store.GetState().LastRemovalFiles);
        Assert.Equal(777, store.GetState().CutTicks[(int)LogLevel.Information]);
    }

    [Fact]
    public void A_cut_only_moves_forward_and_each_level_keeps_its_own()
    {
        var store = Open();
        store.Apply(Removal(At, 1, 10, LogLevel.Information, cut: 777));
        store.Apply(Removal(At.AddHours(1), 1, 10, LogLevel.Information, cut: 500));   // an older file, removed later
        store.Apply(Removal(At.AddHours(2), 2, 20, LogLevel.Error, cut: 900));

        var state = Open().GetState();
        Assert.Equal(777, state.CutTicks[(int)LogLevel.Information]);
        Assert.Equal(900, state.CutTicks[(int)LogLevel.Error]);
        Assert.Equal(At.AddHours(2), state.LastRemovalAt);
        Assert.Equal(2, state.LastRemovalFiles);
        Assert.Equal(20, state.LastRemovalBytes);
    }

    [Fact]
    public void A_limit_that_cannot_be_kept_remembers_since_when_and_its_latest_sizes()
    {
        var store = Open();
        store.Set(new StorageLimitSettings(true, 200L << 30, 0));
        store.Apply(Nothing(At, new StorageLimitUnkept(At, true, 231, 40, true)));
        store.Apply(Nothing(At.AddMinutes(1), new StorageLimitUnkept(At.AddMinutes(1), false, 232, 41, false)));

        var unkept = Assert.IsType<StorageLimitUnkept>(Open().GetState().Unkept);
        Assert.Equal(new StorageLimitUnkept(At, false, 232, 41, false), unkept);
    }

    [Fact]
    public void A_pass_that_kept_the_limit_clears_what_could_not_be_kept()
    {
        var store = Open();
        store.Set(new StorageLimitSettings(true, 200L << 30, 0));
        store.Apply(Nothing(At, new StorageLimitUnkept(At, true, 231, 40, true)));

        store.Apply(Nothing(At.AddMinutes(1)));

        Assert.Null(store.GetState().Unkept);
        Assert.Null(Open().GetState().Unkept);
    }

    [Fact]
    public void Switching_the_limit_off_forgets_that_it_could_not_be_kept_and_keeps_the_last_removal()
    {
        var store = Open();
        store.Set(new StorageLimitSettings(true, 200L << 30, 0));
        store.Apply(Removal(At, 6, 31, LogLevel.Information, cut: 777, new StorageLimitUnkept(At, true, 231, 40, true)));
        Assert.NotNull(store.GetState().Unkept);

        store.Set(new StorageLimitSettings(false, 200L << 30, 0));

        Assert.Null(store.GetState().Unkept);
        Assert.Equal(At, store.GetState().LastRemovalAt);
        Assert.Null(Open().GetState().Unkept);

        // A pass that was running when it was switched off has nothing to keep either.
        store.Apply(Nothing(At.AddMinutes(1), new StorageLimitUnkept(At.AddMinutes(1), true, 231, 40, true)));
        Assert.Null(store.GetState().Unkept);
    }

    [Theory]
    [InlineData(300, 0)]   // a larger size
    [InlineData(200, 1)]   // another reserve
    public void A_limit_that_was_changed_forgets_that_the_old_one_could_not_be_kept(long maxGb, long minFree)
    {
        var store = Open();
        var limit = new StorageLimitSettings(true, 200L << 30, 0);
        store.Set(limit);
        store.Apply(Removal(At, 6, 31, LogLevel.Information, cut: 777, new StorageLimitUnkept(At, true, 231, 40, true)));

        store.Set(limit);   // saved again as it is: still the limit that could not be kept
        Assert.NotNull(store.GetState().Unkept);

        store.Set(new StorageLimitSettings(true, maxGb << 30, minFree));   // this one has not been tried

        Assert.Null(store.GetState().Unkept);
        Assert.Equal(At, store.GetState().LastRemovalAt);
        Assert.Null(Open().GetState().Unkept);
    }

    [Fact]
    public void What_the_disk_owes_is_kept_across_a_restart_and_forgotten_with_the_limit_off()
    {
        var store = Open();
        var limit = new StorageLimitSettings(true, 200L << 30, 20L << 30);
        store.Set(limit);
        var owed = new StorageLimitUnkept(At, false, 231, 40, false, 5_000);
        store.Apply(Nothing(At, owed) with { UnfreedBytes = 5_000, UnfreedBase = 40 });

        var state = Open().GetState();
        Assert.Equal(5_000, state.UnfreedBytes);
        Assert.Equal(40, state.UnfreedBase);
        Assert.Equal(owed, state.Unkept);

        // A pass that only saw the disk rise is written too, though nothing else of it changed.
        store.Apply(Nothing(At.AddMinutes(1), owed) with { UnfreedBytes = 4_000, UnfreedBase = 40 });
        Assert.Equal(4_000, Open().GetState().UnfreedBytes);
        store.Apply(Nothing(At.AddMinutes(2), owed) with { UnfreedBytes = 4_000, UnfreedBase = 41 });
        Assert.Equal(41, Open().GetState().UnfreedBase);

        // A changed limit is still owed what the disk has not given back.
        store.Set(limit with { MinFreeBytes = 30L << 30 });
        Assert.Equal(4_000, store.GetState().UnfreedBytes);
        Assert.Equal(41, store.GetState().UnfreedBase);

        store.Set(limit with { Enabled = false });
        Assert.Equal(0, store.GetState().UnfreedBytes);
        Assert.Equal(0, store.GetState().UnfreedBase);
        Assert.Equal(0, Open().GetState().UnfreedBytes);
        Assert.Equal(0, Open().GetState().UnfreedBase);

        // And a pass that was running when it was switched off brings none back.
        store.Apply(Nothing(At.AddMinutes(3)) with { UnfreedBytes = 9, UnfreedBase = 8 });
        Assert.Equal(0, store.GetState().UnfreedBytes);
        Assert.Equal(0, store.GetState().UnfreedBase);
    }

    [Fact]
    public void What_the_database_holds_wrong_of_what_the_disk_owes_is_no_size_below_nothing()
    {
        var store = Open();
        store.Set(new StorageLimitSettings(true, 200L << 30, 20L << 30));
        store.Apply(Nothing(At, new StorageLimitUnkept(At, false, 231, 40, false, 5_000)) with { UnfreedBytes = 5_000, UnfreedBase = 40 });
        Overwrite("unfreed_bytes", -5);
        Overwrite("unfreed_base", -7);
        Overwrite("unkept_unfreed_bytes", long.MaxValue);

        var state = Open().GetState();

        Assert.Equal(0, state.UnfreedBytes);
        Assert.Equal(0, state.UnfreedBase);
        Assert.Equal(StorageLimitSettings.MaxBytes, Assert.IsType<StorageLimitUnkept>(state.Unkept).UnfreedBytes);
    }

    [Fact]
    public void A_limit_the_database_would_not_take_is_in_force_and_is_written_by_the_next_pass()
    {
        var store = Open();
        Sql("CREATE TABLE storage_limit (name TEXT PRIMARY KEY);");   // of this name and not the limit's: a write to it fails
        var limit = new StorageLimitSettings(true, 5L << 30, 0);

        store.Set(limit);

        Assert.Equal(limit, store.Get());   // in force from memory
        Assert.Contains("Failed to persist", Assert.Single(_log.Warnings));

        // The database takes it again. A pass with nothing to tell writes what is still unsaved…
        Sql("DROP TABLE storage_limit;");
        store.Apply(Nothing(At));
        Assert.Equal(limit, Open().Get());

        // …and, saved, a pass with nothing to tell writes nothing.
        Sql("DROP TABLE storage_limit;");
        store.Apply(Nothing(At.AddHours(1)));
        Assert.Equal(StorageLimitSettings.Default, Open().Get());
    }

    // ── The service ──────────────────────────────────────────────────────────

    private static StorageEngine NewEngine(ServerOptions options) => new(
        Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
        NullLogger<StorageEngine>.Instance, maintenanceStartDelay: TimeSpan.FromHours(1));

    private static async Task UntilAsync(Func<bool> holds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!holds() && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(holds(), what);
    }

    [Fact]
    public async Task The_service_asks_again_of_a_limit_that_could_not_be_kept_though_it_is_no_longer_passed()
    {
        var options = new ServerOptions { DataDirectory = _dir };
        var store   = Open();
        var engine  = NewEngine(options);
        try
        {
            await engine.CatalogLoaded;
            await FileAsync(engine, DateTimeOffset.UtcNow.AddHours(-2), 0);   // of the last day: the limit may not take it
            long free = 1_000_000;
            engine._volumeAvailableBytes = _ => Volatile.Read(ref free);
            store.Set(new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001));

            using var service = new StorageLimitBackgroundService(engine, store, NullLogger<StorageLimitBackgroundService>.Instance)
            {
                Look     = TimeSpan.FromMilliseconds(20),
                Interval = TimeSpan.FromHours(1),
            };
            await service.StartAsync(CancellationToken.None);
            try
            {
                await UntilAsync(() => store.GetState().Unkept is not null, "the pass did not say that the free space cannot be kept");

                // Something else frees the disk. No look finds the limit passed and the next pass
                // is an hour away, yet the page must not go on saying that it cannot be kept.
                Volatile.Write(ref free, 2_000_000);
                await UntilAsync(() => store.GetState().Unkept is null, "a limit that holds again is still said not to");

                // And once it holds, the looks only look.
                await Task.Delay(200);   // the pass that found it counts itself after it has told the store
                int passes = service.Passes;
                await Task.Delay(200);
                Assert.Equal(passes, service.Passes);
            }
            finally { await service.StopAsync(CancellationToken.None); }

            Assert.Single(engine.ListSegments());
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task The_service_runs_a_pass_at_the_next_look_while_a_limit_is_said_not_to_be_kept()
    {
        var options = new ServerOptions { DataDirectory = _dir };
        var store   = Open();
        var engine  = NewEngine(options);
        try
        {
            await engine.CatalogLoaded;
            await FileAsync(engine, DateTimeOffset.UtcNow.AddHours(-2), 0);
            engine._volumeAvailableBytes = _ => 2_000_000;   // never short: no look finds the limit passed
            store.Set(new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001));

            using var service = new StorageLimitBackgroundService(engine, store, NullLogger<StorageLimitBackgroundService>.Instance)
            {
                Look     = TimeSpan.FromMilliseconds(20),
                Interval = TimeSpan.FromHours(1),
            };
            await service.StartAsync(CancellationToken.None);
            try
            {
                await UntilAsync(() => service.Passes == 1, "the service ran no first pass");
                Assert.Null(store.GetState().Unkept);

                // As a pass that found the disk short left it. The disk is not short and the next
                // pass is an hour away: only a look that asks of what is said takes it back. (No
                // pass is on its way here, as there may be in the test above.)
                var at = DateTimeOffset.UtcNow;
                store.Apply(Nothing(at, new StorageLimitUnkept(at, false, 231, 1_000_000, true)));

                await UntilAsync(() => service.Passes == 2, "no pass asked again of a limit said not to be kept");
                Assert.Null(store.GetState().Unkept);

                await Task.Delay(200);
                Assert.Equal(2, service.Passes);   // and once it holds, the looks only look
            }
            finally { await service.StopAsync(CancellationToken.None); }

            Assert.Single(engine.ListSegments());
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task The_service_counts_what_the_disk_owed_before_the_restart_and_forgets_it_with_the_limit_off()
    {
        var options = new ServerOptions { DataDirectory = _dir };
        var store   = Open();
        var limit   = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001);
        store.Set(limit);
        store.Apply(Nothing(At) with { UnfreedBytes = 5_000, UnfreedBase = 1_000_000 });
        var engine = NewEngine(options);
        try
        {
            await engine.CatalogLoaded;
            await FileAsync(engine, DateTimeOffset.UtcNow.AddDays(-9), 0);
            engine._volumeAvailableBytes = _ => 1_000_000;   // one byte short, and never more whatever is removed

            using var service = new StorageLimitBackgroundService(engine, store, NullLogger<StorageLimitBackgroundService>.Instance)
            {
                Look     = TimeSpan.FromMilliseconds(20),
                Interval = TimeSpan.FromHours(1),
            };
            await service.StartAsync(CancellationToken.None);
            try
            {
                // The old file is not removed for the byte the disk already owes 5 000 for.
                await UntilAsync(() => service.Passes >= 2, "the service ran no pass");
                Assert.Single(engine.ListSegments());
                Assert.Equal(5_000, Assert.IsType<StorageLimitUnkept>(store.GetState().Unkept).UnfreedBytes);

                // Switched off, the limit is owed nothing; on again, the same byte takes the file.
                store.Set(limit with { Enabled = false });
                await UntilAsync(() => engine.StorageLimitUnfreedBytes == 0, "the engine still counts what a limit that is off was owed");
                store.Set(limit);
                await UntilAsync(() => store.GetState().LastRemovalAt is not null, "nothing was removed for the limit switched on again");
            }
            finally { await service.StopAsync(CancellationToken.None); }

            Assert.Empty(engine.ListSegments());
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task The_service_removes_the_oldest_files_as_soon_as_a_look_finds_the_limit_passed()
    {
        var options = new ServerOptions { DataDirectory = _dir };
        var store   = Open();
        var engine  = new StorageEngine(
            Options.Create(options), new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance, maintenanceStartDelay: TimeSpan.FromHours(1));
        try
        {
            await engine.CatalogLoaded;
            var now = DateTimeOffset.UtcNow;
            var old   = await FileAsync(engine, now.AddDays(-9), 0);
            var newer = await FileAsync(engine, now.AddDays(-5), 100);

            using var service = new StorageLimitBackgroundService(engine, store, NullLogger<StorageLimitBackgroundService>.Instance)
            {
                Look     = TimeSpan.FromMilliseconds(20),
                Interval = TimeSpan.FromHours(1),
            };
            await service.StartAsync(CancellationToken.None);
            try
            {
                // Off, the limit is not looked at.
                await Task.Delay(200);
                Assert.Equal(0, service.Passes);

                // On, with room to spare: the first look runs a pass, and the looks after it only
                // look — the next pass is an hour away.
                long total = engine.MeasureLogDisk().Total;
                store.Set(new StorageLimitSettings(true, total, 0));
                var until = DateTime.UtcNow.AddSeconds(30);
                while (service.Passes == 0 && DateTime.UtcNow < until) await Task.Delay(20);
                await Task.Delay(200);
                Assert.Equal(1, service.Passes);
                Assert.Equal(2, engine.ListSegments().Count);
                Assert.Null(store.GetState().LastRemovalAt);

                // Passed by one byte, long before that hour is over: a look sees it and a pass follows.
                store.Set(new StorageLimitSettings(true, total - 1, 0));
                until = DateTime.UtcNow.AddSeconds(30);
                while (store.GetState().LastRemovalAt is null && DateTime.UtcNow < until) await Task.Delay(20);
                await Task.Delay(200);
                Assert.Equal(2, service.Passes);   // and, the limit holding again, no pass after it
            }
            finally { await service.StopAsync(CancellationToken.None); }

            var left = Assert.Single(engine.ListSegments());
            Assert.Equal(SegmentKey.Of(newer), SegmentKey.Of(left));
            var state = store.GetState();
            Assert.NotNull(state.LastRemovalAt);
            Assert.Equal(1, state.LastRemovalFiles);
            Assert.Equal(old.CompressedBytes, state.LastRemovalBytes);
            Assert.Equal(old.MaxTimestampTicks, state.CutTicks[(int)LogLevel.Information]);
            Assert.Null(state.Unkept);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string ConnStr => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "Ameto.db"), Pooling = false }.ToString();

    private void Sql(string sql)
    {
        using var conn = new SqliteConnection(ConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void Overwrite(string name, long value)
    {
        using var conn = new SqliteConnection(ConnStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE storage_limit SET value = @v WHERE name = @n";
        cmd.Parameters.AddWithValue("@v", value);
        cmd.Parameters.AddWithValue("@n", name);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private static async Task<SegmentInfo> FileAsync(StorageEngine engine, DateTimeOffset end, int firstId)
    {
        var before = engine.ListSegments().Select(s => SegmentKey.Of(s)).ToHashSet();
        for (int i = 0; i < 40; i++)
        {
            var buf = new ArrayBufferWriter<byte>(32);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("n"); w.Write((long)(firstId + i));
            w.Flush();
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)(firstId + i)).RawValue,
                TimestampUtcTicks        = end.UtcTicks - (39 - i) * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("evt {n}"),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern("Svc.A"),
            }, buf.WrittenSpan.ToArray()));
        }
        await engine.FlushHotTierAsync();
        return Assert.Single(engine.ListSegments(), s => !before.Contains(SegmentKey.Of(s)));
    }

    private sealed class Entries : ILogger<StorageLimitStore>
    {
        private readonly List<string> _warnings = new();
        public IReadOnlyList<string> Warnings { get { lock (_warnings) return _warnings.ToArray(); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (logLevel < Microsoft.Extensions.Logging.LogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, exception));
        }
    }
}
