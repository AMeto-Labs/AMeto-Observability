using System.Buffers;
using System.Collections;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// Deleting events by a filter, in the store. A deletion is a veil and the files that held a match
/// when it was shown: confirmed, its events are in no answer at once, and each file is then
/// written again without them — and only without them: what stays is what it was, byte for byte.
/// The veil here is the test's own (the events of one service in a range); the engine does not
/// know what a filter is.
/// </summary>
public sealed class LogDeletionTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-deletion-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private StorageEngine _engine = null!;
    private ServiceTermsStore _terms = null!;
    private readonly Entries _log = new();
    private int _seq;

    /// <summary>Inside a bucket of the merge grid that is sealed: two files of a level there are a merge.</summary>
    private static readonly DateTimeOffset T0 =
        new DateTimeOffset(MergeBucketGrid.SealedBucketStart(LogLevel.Information), TimeSpan.Zero).AddHours(2);

    private string SegDir => Path.Combine(_dir, "segments");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _terms  = new ServiceTermsStore(new ServerOptions { DataDirectory = _dir }, NullLogger<ServiceTermsStore>.Instance);
        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>An engine whose maintenance loop stays out of the way: every merge and every pass here is the test's.</summary>
    private StorageEngine NewEngine(IEventVeilCompiler? compiler) => new(
        Options.Create(new ServerOptions { DataDirectory = _dir }),
        new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
        _log,
        maintenanceStartDelay: TimeSpan.FromHours(1))
    {
        _allowIndexlessMerge = true,
        DeletionStore        = new LogDeletionStore(new ServerOptions { DataDirectory = _dir }),
        VeilCompiler         = compiler,
        ServiceTermsStore    = _terms,
        ServiceTermPause     = TimeSpan.Zero,
        DeletionPause        = TimeSpan.Zero,
        DeletionMergeWait    = TimeSpan.FromSeconds(2),   // nothing here keeps the store: a wait is a fault, and is seen at once
    };

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>The events of one service in a range: what a filter's veil is to the engine.</summary>
    private sealed class OfService(string service, long fromTicks, long toTicks) : EventVeil
    {
        public override bool Hides(LogEvent ev) =>
            ev.ServiceName == service && ev.Timestamp.UtcTicks >= fromTicks && ev.Timestamp.UtcTicks <= toTicks;
    }

    /// <summary>These events and no other: a veil that tells an event by everything a reader is given of it.</summary>
    private sealed class Exactly(HashSet<Row> rows) : EventVeil
    {
        public override bool Hides(LogEvent ev) => rows.Contains(new Row(
            ev.Id.RawValue, ev.Timestamp.UtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId, ev.MessageTemplate, ev.ServiceName,
            Convert.ToHexString(ev.RawProperties.Span), Convert.ToHexString(ev.RawException.Span)));
    }

    /// <summary>Reads <c>service:name</c> as <see cref="OfService"/>, and nothing else.</summary>
    private sealed class Compiler : IEventVeilCompiler
    {
        public EventVeil Compile(string filter, long fromTicks, long toTicks) =>
            filter.StartsWith("service:", StringComparison.Ordinal)
                ? new OfService(filter["service:".Length..], fromTicks, toTicks)
                : throw new FormatException("not a filter this reads");
    }

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("key"); w.Write("wallet:" + i);
        w.Write("n");   w.Write((long)i);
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
            TraceIdHi                = n % 2 == 0 ? 0 : (ulong)n + 1,
            TraceIdLo                = n % 2 == 0 ? 0 : (ulong)n * 7 + 3,
            SpanId                   = n % 2 == 0 ? 0 : (ulong)n + 11,
            MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {n} of " + (n % 3)),
            ServiceNamePoolIndex     = service is null ? -1 : _engine.TemplatePool.Intern(service),
        }, Props(n), exception: level >= LogLevel.Error ? Boom : default));
    }

    /// <summary>One file of <paramref name="level"/>: an event of each of <paramref name="services"/> a minute, <paramref name="minutes"/> times from <paramref name="start"/>.</summary>
    private async Task<SegmentInfo> FileAsync(LogLevel level, DateTimeOffset start, int minutes, params string?[] services)
    {
        var before = _engine.ListSegments().Select(s => SegmentKey.Of(s)).ToHashSet();
        for (int i = 0; i < minutes; i++)
            foreach (var service in services)
                Write(service, level, start.AddMinutes(i));
        await _engine.FlushHotTierAsync();
        return Assert.Single(_engine.ListSegments(), s => !before.Contains(SegmentKey.Of(s)));
    }

    /// <summary>An event as a file holds it: every field a reader is given, the payloads as their bytes.</summary>
    private sealed record Row(
        ulong Id, long Ticks, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span, string Template, string? Service, string Props, string Exception)
    {
        public LogEvent Event() => new()
        {
            Id              = new Ameto.Core.EventId(Id),
            Timestamp       = new DateTimeOffset(Ticks, TimeSpan.Zero),
            Level           = Level,
            MessageTemplate = Template,
            ServiceName     = Service,
            RawProperties   = Convert.FromHexString(Props),
            RawException    = Convert.FromHexString(Exception),
            TraceIdHi       = TraceHi,
            TraceIdLo       = TraceLo,
            SpanId          = Span,
        };
    }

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

    /// <summary>What a reader is shown of the store now: every row less what the engine's veils hide.</summary>
    private List<Row> Shown()
    {
        var files = _engine.ListSegments();
        var veils = _engine.VeilsOf(files);
        var shown = new List<Row>();
        for (int i = 0; i < files.Count; i++)
            shown.AddRange(RowsOf(files[i].FilePath).Where(r => veils?[i] is not { } veil || !veil.Hides(r.Event())));
        return [.. shown.OrderBy(r => r.Ticks).ThenBy(r => r.Id)];
    }

    private sealed record Preview(long Token, List<HeldFile> Files, long Events, DateTimeOffset From, DateTimeOffset To);

    /// <summary>A preview as the server makes one: the files of the range held, counted, and narrowed to the ones with a match.</summary>
    private async Task<Preview> PreviewAsync(EventVeil veil, DateTimeOffset from, DateTimeOffset to)
    {
        var held = await _engine.HoldForPreviewAsync(veil, from, to);
        Assert.NotNull(held);
        var  files  = new List<HeldFile>();
        long events = 0;
        foreach (var seg in held.Value.Files)
        {
            long matches = RowsOf(seg.FilePath).Count(r => veil.Hides(r.Event()));
            if (matches == 0) continue;
            files.Add(HeldFile.Of(seg, matches));
            events += matches;
        }
        Assert.True(_engine.NarrowPreview(held.Value.Token, files));
        return new Preview(held.Value.Token, files, events, from, to);
    }

    private LogDeletion Confirm(Preview preview, string filter) =>
        _engine.BeginDeletion(preview.Token, "tester", filter, preview.From.UtcTicks, preview.To.UtcTicks, allStored: false, preview.Events, _now);

    private OfService Gateway(DateTimeOffset from, DateTimeOffset to) => new("gateway", from.UtcTicks, to.UtcTicks);

    private sealed class Entries : ILogger<StorageEngine>
    {
        private readonly List<string> _warnings = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;
        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            if (level < MsLogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, error));
        }
        public List<string> Warnings(string about)
        {
            lock (_warnings) return _warnings.Where(w => w.Contains(about, StringComparison.Ordinal)).ToList();
        }
    }

    /// <summary>Told by what a filter decodes of an event — its level, its exception as a tree, a property by its name — not by its bytes.</summary>
    private sealed class Decoded : EventVeil
    {
        public override bool Hides(LogEvent ev) =>
            ev.Level == LogLevel.Error
            && (ev.Exception is not null
                || Convert.ToInt64(ev.Properties!["n"], System.Globalization.CultureInfo.InvariantCulture) % 5 == 0);
    }

    /// <summary>The files of a count, and a word to the test at each one the engine reads of them.</summary>
    private sealed class Watched(List<HeldFile> files, Action onRead) : IReadOnlyList<HeldFile>
    {
        public int Count => files.Count;
        public HeldFile this[int index] { get { onRead(); return files[index]; } }
        public IEnumerator<HeldFile> GetEnumerator()
        {
            foreach (var file in files)
            {
                onRead();
                yield return file;
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The database the deletions are recorded in, from outside the engine.</summary>
    private void Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static SegmentKey[] Keys(IEnumerable<SegmentInfo>? files) => [.. (files ?? []).Select(s => SegmentKey.Of(s)).OrderBy(k => k.Id.Value)];

    private void AssertNoLeftovers()
    {
        Assert.Empty(Directory.EnumerateFiles(SegDir, "*.mergemanifest"));
        Assert.Empty(Directory.EnumerateFiles(SegDir, "*.tmp"));
        Assert.Equal(_engine.ListSegments().Count, Directory.EnumerateFiles(SegDir, "*.seg").Count());
    }

    // ── Hidden at once, removed by the pass ──────────────────────────────────

    [Fact]
    public async Task A_confirmed_deletion_hides_its_events_at_once_and_the_pass_removes_exactly_them()
    {
        var info    = await FileAsync(LogLevel.Information, T0, 20, "gateway", "billing");
        var warn    = await FileAsync(LogLevel.Warning, T0, 20, "gateway", "billing");
        var error   = await FileAsync(LogLevel.Error, T0.AddMinutes(5), 10, "gateway", null);
        var noMatch = await FileAsync(LogLevel.Fatal, T0, 20, "billing");
        var outside = await FileAsync(LogLevel.Information, T0.AddHours(3), 20, "gateway");
        var all     = AllRows();
        var from    = T0.AddMinutes(4);
        var to      = T0.AddMinutes(11);
        var veil    = Gateway(from, to);
        var hidden  = all.Where(r => veil.Hides(r.Event())).ToList();
        Assert.Equal(8 + 8 + 7, hidden.Count);   // minutes 4…11 of two files, 5…11 of the third

        // Shown and counted: the files with a match are held, and nothing is hidden yet.
        var preview = await PreviewAsync(veil, from, to);
        Assert.Equal(hidden.Count, preview.Events);
        Assert.Equal(new[] { info, warn, error }.Select(s => SegmentKey.Of(s)).OrderBy(k => k.Id.Value),
                     preview.Files.Select(f => f.Key).OrderBy(k => k.Id.Value));
        Assert.Null(_engine.VeilsOf(_engine.ListSegments()));
        Assert.False(_engine.DeletionRunning);
        // A pass meanwhile leaves a preview that is in its time alone, and nothing has woken one.
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Equal(0, _engine.DeletionBegun.CurrentCount);

        // Confirmed: in no answer, and every file as it was. The pass is woken — once.
        var deletion = Confirm(preview, "service:gateway");
        Assert.Equal(1, _engine.DeletionBegun.CurrentCount);
        Assert.Equal(LogDeletionState.Running, deletion.State);
        Assert.True(_engine.DeletionRunning);
        Assert.Equal(all.Except(hidden), Shown());
        Assert.Equal(all, AllRows());
        var veils = _engine.VeilsOf([info, noMatch, outside, warn, error])!;
        Assert.NotNull(veils[0]);
        Assert.Null(veils[1]);
        Assert.Null(veils[2]);
        Assert.NotNull(veils[3]);
        Assert.NotNull(veils[4]);
        var running = Assert.Single(_engine.Deletions());
        Assert.Equal((3, 0, 0, LogDeletionState.Running), (running.FilesTotal, running.FilesDone, running.FilesLeft, running.State));

        // The pass: the three files written again without them, and nothing else touched.
        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 3, RemovedEvents: hidden.Count, LeftFiles: 0, PutOffFiles: 0, Finished: 1), pass);
        Assert.Equal(all.Except(hidden), AllRows());
        Assert.Equal(AllRows(), Shown());
        Assert.False(Listed(info));
        Assert.False(Listed(warn));
        Assert.False(Listed(error));
        Assert.True(Listed(noMatch));
        Assert.True(Listed(outside));
        Assert.Null(_engine.VeilsOf(_engine.ListSegments()));
        Assert.False(_engine.DeletionRunning);
        AssertNoLeftovers();

        var done = Assert.Single(_engine.Deletions());
        Assert.Equal(deletion.Id, done.Id);
        Assert.Equal(("tester", "service:gateway", from.UtcTicks, to.UtcTicks, false, (long)hidden.Count),
                     (done.User, done.Filter, done.FromTicks, done.ToTicks, done.AllStored, done.Events));
        Assert.Equal((3, 3, 0, LogDeletionState.Done), (done.FilesTotal, done.FilesDone, done.FilesLeft, done.State));
        Assert.NotNull(done.FinishedAt);

        // And a pass with nothing to do does nothing.
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
    }

    [Fact]
    public async Task A_file_all_of_whose_events_go_is_removed()
    {
        var only  = await FileAsync(LogLevel.Information, T0, 10, "gateway");
        var mixed = await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var kept  = RowsOf(mixed.FilePath).Where(static r => r.Service == "billing").ToList();
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");

        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal((2, 20L, 1), (pass.RewrittenFiles, pass.RemovedEvents, pass.Finished));
        Assert.False(Listed(only));
        Assert.False(File.Exists(only.FilePath));
        Assert.Equal(kept, AllRows());
        Assert.Equal(LogDeletionState.Done, Assert.Single(_engine.Deletions()).State);
        AssertNoLeftovers();
    }

    [Fact]
    public async Task The_veil_is_asked_of_the_event_a_reader_would_build()
    {
        // Rows with a trace and without, with an exception and without, with a service and without:
        // the veil hides every third one, told by its id, time, level, trace, span, template,
        // service, properties and exception together.
        await FileAsync(LogLevel.Information, T0, 30, "gateway", "billing");
        await FileAsync(LogLevel.Error, T0, 30, "gateway", null);
        var all  = AllRows();
        var gone = all.Where(static (_, i) => i % 3 == 0).ToList();   // four kinds of row a minute: every kind is among them
        var veil = new Exactly([.. gone]);
        Assert.Equal(40, gone.Count);
        Assert.Contains(gone, static r => r.TraceHi != 0 && r.Exception.Length > 0 && r.Service is null);
        Assert.Contains(gone, static r => r.TraceHi == 0 && r.Exception.Length == 0 && r.Service == "gateway");
        Assert.Contains(gone, static r => r.TraceHi != 0 && r.Exception.Length == 0 && r.Service == "billing");
        Assert.Contains(gone, static r => r.TraceHi == 0 && r.Exception.Length > 0 && r.Service == "gateway");

        var preview = await PreviewAsync(veil, T0, T0.AddHours(1));
        Assert.Equal(gone.Count, preview.Events);
        Confirm(preview, "every third");
        Assert.Equal(all.Except(gone), Shown());

        var pass = await _engine.RunDeletionsOnceAsync();

        // The rewrite found every one of them: a row it had shown the veil as another event would
        // not have been left out, and a file whose count disagrees with the preview's is left whole.
        Assert.Equal((2, (long)gone.Count, 0), (pass.RewrittenFiles, pass.RemovedEvents, pass.LeftFiles));
        Assert.Equal(all.Except(gone), AllRows());
    }

    [Fact]
    public async Task The_one_event_every_row_is_shown_as_keeps_nothing_of_the_row_before()
    {
        // One file whose rows differ in what a filter decodes of them: every other one has an exception.
        for (int i = 0; i < 20; i++)
        {
            int n = _seq++;
            Assert.True(_engine.TryWrite(new LogEventHeader
            {
                Id                       = new Ameto.Core.EventId(0u, (uint)n).RawValue,
                TimestampUtcTicks        = T0.AddMinutes(i).UtcTicks,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {n}"),
                ServiceNamePoolIndex     = _engine.TemplatePool.Intern("gateway"),
            }, Props(n), exception: i % 2 == 0 ? Boom : default));
        }
        await _engine.FlushHotTierAsync();
        var all  = AllRows();
        var veil = new Decoded();
        var gone = all.Where(r => veil.Hides(r.Event())).ToList();
        Assert.Equal(12, gone.Count);   // the ten with an exception, and two told by a property alone
        Assert.Contains(gone, static r => r.Exception.Length == 0);

        var preview = await PreviewAsync(veil, T0, T0.AddHours(1));
        Confirm(preview, "decoded");
        var pass = await _engine.RunDeletionsOnceAsync();

        // A row shown with the exception or the properties of the one before it would have been
        // counted with it: the file would hold another number of matches, and be left whole.
        Assert.Equal((1, 12L, 0), (pass.RewrittenFiles, pass.RemovedEvents, pass.LeftFiles));
        Assert.Equal(all.Except(gone), AllRows());
    }

    [Fact]
    public async Task A_file_with_a_match_is_held_all_through_the_narrowing_of_its_preview()
    {
        var gateway = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var other   = await FileAsync(LogLevel.Warning, T0, 10, "billing");
        var held    = await _engine.HoldForPreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Assert.True(_engine.IsHeld(gateway) && _engine.IsHeld(other));

        // A merge asks whether a file is held without the lock the narrowing has: at no moment of it is the answer no.
        int asked = 0;
        var files = new Watched([HeldFile.Of(gateway, 10)], () =>
        {
            asked++;
            Assert.True(_engine.IsHeld(gateway));
        });
        Assert.True(_engine.NarrowPreview(held!.Value.Token, files));

        Assert.True(asked > 0);
        Assert.True(_engine.IsHeld(gateway));
        Assert.False(_engine.IsHeld(other));   // no match in it: a merge may have it
    }

    // ── Nobody else's to write again ─────────────────────────────────────────

    [Fact]
    public async Task A_held_file_is_no_merges_until_it_is_let_go_or_written_again()
    {
        var one   = await FileAsync(LogLevel.Information, T0, 5, "gateway", "billing");
        var two   = await FileAsync(LogLevel.Information, T0.AddMinutes(10), 5, "billing");
        var three = await FileAsync(LogLevel.Information, T0.AddMinutes(20), 5, "billing");
        static SegmentKey[] Keys(IEnumerable<SegmentInfo>? batch) => [.. (batch ?? []).Select(s => SegmentKey.Of(s)).OrderBy(k => k.Id.Value)];
        SegmentKey[] Batch() => Keys(_engine.SelectMergeBatch(long.MaxValue, null));
        Assert.Equal(Keys([one, two, three]), Batch());   // the premise: unheld, the three are one merge

        // While a preview counts, it holds every file of its range.
        var veil = Gateway(T0, T0.AddHours(1));
        var held = await _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(1));
        Assert.Equal(3, held!.Value.Files.Count);
        Assert.Empty(Batch());

        // Counted, it holds the one with a match: the other two are a merge again, without it.
        Assert.True(_engine.NarrowPreview(held.Value.Token, [HeldFile.Of(one, 5)]));
        Assert.Equal(Keys([two, three]), Batch());
        Assert.True(_engine.IsHeld(one));

        // Let go, it is a merge's again.
        _engine.ReleasePreview(held.Value.Token);
        Assert.False(_engine.IsHeld(one));
        Assert.Equal(Keys([one, two, three]), Batch());

        // Confirmed, it is held until the pass has written it again — and the file that leaves is anybody's.
        var preview = await PreviewAsync(veil, T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");
        Assert.Equal(Keys([two, three]), Batch());
        await _engine.RunDeletionsOnceAsync();
        Assert.False(Listed(one));
        var again = Assert.Single(_engine.ListSegments(), s => s.FilePath != two.FilePath && s.FilePath != three.FilePath);
        Assert.Equal(Keys([again, two, three]), Batch());
    }

    [Fact]
    public async Task A_held_file_is_left_by_the_terms_of_services_until_the_deletion_has_written_it_again()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing", "kiosk");
        _terms.Set([new ServiceTermsRow("billing", InformationDays: 1)]);   // every row of billing is long past it
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");
        var rows = AllRows();

        // The terms' pass comes first: the file is the deletion's, and it is put off.
        var early = await _engine.EnforceServiceTermsAsync(_now, CancellationToken.None);
        Assert.Equal((0, 1), (early.RewrittenFiles, early.PutOff));
        Assert.True(Listed(file));
        Assert.Equal(rows, AllRows());
        // A reader is shown neither what the deletion hides nor what is past its term.
        Assert.Equal(rows.Where(static r => r.Service == "kiosk"), Shown());

        // The deletion writes it again; what it leaves is the terms' like any other file.
        await _engine.RunDeletionsOnceAsync();
        Assert.Equal(rows.Where(static r => r.Service != "gateway"), AllRows());
        var late = await _engine.EnforceServiceTermsAsync(_now, CancellationToken.None);
        Assert.Equal((1, 10L), (late.RewrittenFiles, late.RemovedEvents));
        Assert.Equal(rows.Where(static r => r.Service == "kiosk"), AllRows());
        Assert.Equal(AllRows(), Shown());
    }

    [Fact]
    public async Task A_rewrite_that_fails_gives_the_merge_gate_back_and_the_pass_goes_on_to_the_next_file()
    {
        var older = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        await FileAsync(LogLevel.Warning, T0.AddMinutes(30), 10, "gateway", "billing");   // the newer: written again after it
        var all  = AllRows();
        var veil = Gateway(T0, T0.AddHours(2));
        Confirm(await PreviewAsync(veil, T0, T0.AddHours(2)), "service:gateway");
        _engine.DeletionMergeWait = TimeSpan.FromMilliseconds(40);

        // While a rewrite has the gate nothing else that needs it gets it — and the rewrite of the older file fails there,
        // in the first pass and in the second.
        int  rewrites = 0;
        bool gotIt    = true;
        _engine._afterDeletionGate = () =>
        {
            int nth = rewrites++;
            if (nth is not (0 or 2)) return;
            if (nth == 0) gotIt = _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(2)).GetAwaiter().GetResult() is not null;
            throw new InvalidOperationException("the rewrite stops here");
        };
        var pass = await _engine.RunDeletionsOnceAsync();

        // The failure is that file's, and is said: the gate went back, and the file after it was written again in this pass.
        Assert.False(gotIt);
        Assert.Equal(2, rewrites);
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 0, PutOffFiles: 1, Finished: 0), pass);
        Assert.Single(_log.Warnings("again failed"));
        Assert.Equal(RowsOf(older.FilePath).Count, all.Count(static r => r.Level == LogLevel.Information));
        Assert.True(_engine.DeletionRunning);

        // Failing again, it is put off again — and not said again: once a run of failures.
        var again = await _engine.RunDeletionsOnceAsync();
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 1, Finished: 0), again);
        Assert.Single(_log.Warnings("again failed"));

        // The pass after it does the file, and leaves the gate free again.
        var next = await _engine.RunDeletionsOnceAsync();
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 0, PutOffFiles: 0, Finished: 1), next);
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
        Assert.NotNull(await _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(2)));
    }

    [Fact]
    public async Task A_file_no_pass_could_take_for_a_day_is_left_hidden_and_the_deletion_ends_without_it()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        _engine._allowIndexlessMerge = false;   // as a file whose indexes cannot be written

        // Put off, pass after pass, the deletion runs on — and keeps the next one from beginning.
        for (int i = 0; i < 3; i++)
            Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 1, Finished: 0),
                         await _engine.RunDeletionsOnceAsync());
        Assert.True(_engine.DeletionRunning);
        Assert.Empty(_log.Warnings("could not be written again for"));

        // A day of that — here, any time at all — and the file is left as it is.
        await Task.Delay(40);
        _engine.DeletionGiveUp = TimeSpan.FromMilliseconds(1);
        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 1, PutOffFiles: 0, Finished: 1), pass);
        Assert.Single(_log.Warnings("could not be written again for"));
        Assert.False(_engine.DeletionRunning);
        var ended = Assert.Single(_engine.Deletions());
        Assert.Equal((1, 0, 1, LogDeletionState.Incomplete), (ended.FilesTotal, ended.FilesDone, ended.FilesLeft, ended.State));
        Assert.Equal(all, AllRows());
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());

        // And is not tried again, though it could be taken now.
        _engine._allowIndexlessMerge = true;
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Equal(all, AllRows());
    }

    [Fact]
    public async Task A_deletion_whose_end_cannot_be_recorded_is_ended_by_the_next_pass()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");

        // The file is written again, and the record of the deletion cannot be.
        Sql("ALTER TABLE log_deletions RENAME TO log_deletions_away");
        var pass = await _engine.RunDeletionsOnceAsync();
        Sql("ALTER TABLE log_deletions_away RENAME TO log_deletions");

        // Not ended for anybody: its history says running, and its events are gone.
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 0, PutOffFiles: 0, Finished: 0), pass);
        Assert.Single(_log.Warnings("its record could not be written"));
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
        var running = Assert.Single(_engine.Deletions());
        Assert.Equal((LogDeletionState.Running, (DateTimeOffset?)null), (running.State, running.FinishedAt));
        Assert.False(_engine.DeletionRunning);   // no file is being written again: the next deletion need not wait

        var next = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 0, Finished: 1), next);
        var done = Assert.Single(_engine.Deletions());
        Assert.Equal((LogDeletionState.Done, 1, 1), (done.State, done.FilesTotal, done.FilesDone));
        Assert.NotNull(done.FinishedAt);
        Assert.Empty(_engine.Holds());
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
    }

    // ── What cannot be written again stays hidden ────────────────────────────

    [Fact]
    public async Task A_file_that_holds_another_number_of_matches_than_was_counted_is_left_whole_and_hidden()
    {
        var file    = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var other   = await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var all     = AllRows();
        var veil    = Gateway(T0, T0.AddHours(1));
        var hidden  = all.Where(r => veil.Hides(r.Event())).ToList();
        var held    = await _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(1));
        // The count of the first file is one off: whatever read it, the two readings do not agree.
        Assert.True(_engine.NarrowPreview(held!.Value.Token, [HeldFile.Of(file, 11), HeldFile.Of(other, 10)]));
        _engine.BeginDeletion(held.Value.Token, "tester", "service:gateway", T0.UtcTicks, T0.AddHours(1).UtcTicks, false, 21, _now);
        // Somebody looks at another deletion meanwhile: its preview holds the files too, and hides nothing of them.
        var looking = await _engine.HoldForPreviewAsync(new OfService("billing", T0.UtcTicks, T0.AddHours(1).UtcTicks), T0, T0.AddHours(1));

        var pass = await _engine.RunDeletionsOnceAsync();
        _engine.ReleasePreview(looking!.Value.Token);

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 1, PutOffFiles: 0, Finished: 1), pass);
        // Nothing of it was removed, and nothing of it is shown.
        Assert.True(Listed(file));
        Assert.Equal(all.Where(r => r.Level == LogLevel.Information), RowsOf(file.FilePath).OrderBy(r => r.Ticks).ThenBy(r => r.Id));
        Assert.Equal(all.Except(hidden), Shown());
        Assert.True(_engine.IsHeld(file));
        Assert.NotEmpty(_log.Warnings("10 event(s) to leave out, and 11 were counted"));
        AssertNoLeftovers();

        var incomplete = Assert.Single(_engine.Deletions());
        Assert.Equal((2, 1, 1, LogDeletionState.Incomplete), (incomplete.FilesTotal, incomplete.FilesDone, incomplete.FilesLeft, incomplete.State));
        Assert.NotNull(incomplete.FinishedAt);
        // It is not running: another deletion may begin. And no pass tries the file again.
        Assert.False(_engine.DeletionRunning);
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());

        // Hidden for as long as the file is there — after a restart too — and done when it goes.
        await _engine.DisposeAsync();
        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;
        Assert.Equal(all.Except(hidden), Shown());
        Assert.True(_engine.IsHeld(_engine.ListSegments().Single(s => s.FilePath == file.FilePath)));
        await _engine.DeleteSegmentAsync(SegmentKey.Of(file), CancellationToken.None);
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).Finished);
        var done = Assert.Single(_engine.Deletions());
        Assert.Equal((2, 2, 0, LogDeletionState.Done), (done.FilesTotal, done.FilesDone, done.FilesLeft, done.State));
        Assert.Equal(incomplete.FinishedAt, done.FinishedAt);
    }

    [Fact]
    public async Task A_file_one_deletion_could_not_write_again_loses_both_deletions_events_to_the_next()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing", "kiosk");
        var all  = AllRows();
        var to   = T0.AddHours(1);
        var held = await _engine.HoldForPreviewAsync(Gateway(T0, to), T0, to);
        Assert.True(_engine.NarrowPreview(held!.Value.Token, [HeldFile.Of(file, 9)]));   // one off: left as it is
        _engine.BeginDeletion(held.Value.Token, "tester", "service:gateway", T0.UtcTicks, to.UtcTicks, false, 9, _now);
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).LeftFiles);

        // The next deletion has the same file: the rows of both go with its rewrite.
        var billing = new OfService("billing", T0.UtcTicks, to.UtcTicks);
        var preview = await PreviewAsync(billing, T0, to);
        Assert.Equal(10, preview.Events);
        Confirm(preview, "service:billing");
        Assert.All(Shown(), static r => Assert.Equal("kiosk", r.Service));

        var pass = await _engine.RunDeletionsOnceAsync();

        // The first has no file left to hide anything of, and is done in the same pass.
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 20, LeftFiles: 0, PutOffFiles: 0, Finished: 2), pass);
        Assert.Equal(all.Where(static r => r.Service == "kiosk"), AllRows());
        Assert.All(_engine.Deletions(), static d => Assert.Equal((LogDeletionState.Done, 0), (d.State, d.FilesLeft)));
        Assert.Null(_engine.VeilsOf(_engine.ListSegments()));
    }

    [Fact]
    public async Task A_reader_of_a_file_written_again_is_shown_nothing_either_deletion_hid_of_it()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing", "kiosk");
        var busy = await FileAsync(LogLevel.Warning, T0.AddDays(2), 4, "kiosk");
        var all  = RowsOf(file.FilePath);
        var to   = T0.AddHours(1);
        // One deletion could not write the file again, and keeps what it hides of it hidden.
        var held = await _engine.HoldForPreviewAsync(Gateway(T0, to), T0, to);
        Assert.True(_engine.NarrowPreview(held!.Value.Token, [HeldFile.Of(file, 9)]));
        _engine.BeginDeletion(held.Value.Token, "tester", "service:gateway", T0.UtcTicks, to.UtcTicks, false, 9, _now);
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).LeftFiles);
        await _engine.DisposeAsync();

        // A start that could not open another file: the first deletion lets go of nothing meanwhile.
        using (new FileStream(busy.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _engine = NewEngine(new Compiler());
            await _engine.CatalogLoaded;
            Assert.Equal(QueryAvailability.Degraded, _engine.Availability);
            var listed = _engine.ListSegments().Single();   // what a reader has listed, and goes on to read

            Confirm(await PreviewAsync(new OfService("billing", T0.UtcTicks, to.UtcTicks), T0, to), "service:billing");
            var pass = await _engine.RunDeletionsOnceAsync();
            Assert.Equal((1, 20L), (pass.RewrittenFiles, pass.RemovedEvents));

            // The second deletion has let go of the file it wrote again, the first has not: the
            // reader is still shown neither's events of the file it listed.
            var veil = _engine.DeletionVeilOf(listed);
            Assert.NotNull(veil);
            Assert.Equal(all.Where(static r => r.Service == "kiosk"), all.Where(r => !veil!.Hides(r.Event())));
        }
    }

    [Fact]
    public async Task A_held_file_that_goes_whole_is_done_with()
    {
        var first  = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var second = await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");

        // Its term, the disk limit: a held file goes whole like any other.
        await _engine.DeleteSegmentAsync(SegmentKey.Of(first), CancellationToken.None);
        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 0, PutOffFiles: 0, Finished: 1), pass);
        var done = Assert.Single(_engine.Deletions());
        Assert.Equal((2, 2, 0, LogDeletionState.Done), (done.FilesTotal, done.FilesDone, done.FilesLeft, done.State));
        Assert.False(Listed(second));
    }

    [Fact]
    public async Task A_file_too_large_to_be_written_again_is_left_hidden_and_not_tried_again()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all  = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        _engine._mergeSourcesBudgetBytes = 1;   // no file fits the memory a rewrite may take

        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 1, PutOffFiles: 0, Finished: 1), pass);
        Assert.True(Listed(file));
        Assert.Equal(all, AllRows());
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        Assert.Single(_log.Warnings("too large to be written again"));
        Assert.Equal(LogDeletionState.Incomplete, Assert.Single(_engine.Deletions()).State);

        // Said once: with the memory back, no pass takes the file up again.
        _engine._mergeSourcesBudgetBytes = long.MaxValue;
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Single(_log.Warnings("too large to be written again"));
        Assert.Equal(all, AllRows());
    }

    [Fact]
    public async Task A_file_that_cannot_be_taken_just_now_is_put_off_and_stays_hidden()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        _engine._allowIndexlessMerge = false;   // as a file whose indexes cannot be written yet

        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 1, Finished: 0), pass);
        Assert.Equal(all, AllRows());
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        Assert.True(_engine.DeletionRunning);
        var running = Assert.Single(_engine.Deletions());
        Assert.Equal((1, 0, 0, LogDeletionState.Running), (running.FilesTotal, running.FilesDone, running.FilesLeft, running.State));

        _engine._allowIndexlessMerge = true;
        var next = await _engine.RunDeletionsOnceAsync();
        Assert.Equal((1, 10L, 1), (next.RewrittenFiles, next.RemovedEvents, next.Finished));
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    [Fact]
    public async Task A_pass_that_cannot_have_the_store_puts_off_every_file_it_has_left()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var all = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");

        // One pass has the store and stays in it; another comes meanwhile.
        using var inside = new ManualResetEventSlim();
        using var go     = new ManualResetEventSlim();
        _engine._afterDeletionGate = () => { inside.Set(); go.Wait(TimeSpan.FromSeconds(30)); };
        var first = Task.Run(() => _engine.RunDeletionsOnceAsync());
        Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));
        _engine.DeletionMergeWait = TimeSpan.FromMilliseconds(40);

        var second = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 2, Finished: 0), second);
        Assert.Equal(all, AllRows());
        Assert.True(_engine.DeletionRunning);

        _engine.DeletionMergeWait = TimeSpan.FromSeconds(2);
        go.Set();
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 2, RemovedEvents: 20, LeftFiles: 0, PutOffFiles: 0, Finished: 1), await first);
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    // ── A restart ────────────────────────────────────────────────────────────

    [Fact]
    public async Task After_a_restart_the_events_are_hidden_before_anything_is_read_and_the_deletion_goes_on()
    {
        var newer   = await FileAsync(LogLevel.Information, T0.AddMinutes(30), 10, "gateway", "billing");
        var older   = await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var all     = AllRows();
        var hidden  = all.Where(static r => r.Service == "gateway").ToList();
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");

        // The server stops with one file done and one not: the older one first, whichever was written first.
        int rewrites = 0;
        _engine._afterDeletionGate = () => { if (++rewrites == 2) throw new OperationCanceledException(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.RunDeletionsOnceAsync());
        Assert.False(Listed(older));
        Assert.True(Listed(newer));
        await _engine.DisposeAsync();

        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;

        // The first thing asked of it is a read.
        Assert.Equal(all.Except(hidden), Shown());
        Assert.True(_engine.DeletionRunning);
        var running = Assert.Single(_engine.Deletions());
        Assert.Equal((2, 1, 0, LogDeletionState.Running), (running.FilesTotal, running.FilesDone, running.FilesLeft, running.State));

        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal((1, 10L, 1), (pass.RewrittenFiles, pass.RemovedEvents, pass.Finished));
        Assert.Equal(all.Except(hidden), AllRows());
        Assert.Equal(LogDeletionState.Done, Assert.Single(_engine.Deletions()).State);
    }

    [Fact]
    public async Task After_a_restart_a_filter_that_cannot_be_read_stops_the_deletion_and_removes_nothing()
    {
        var file    = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all     = AllRows();
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "a filter of another version");   // nothing reads it after the restart
        await _engine.DisposeAsync();

        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;

        // Nothing says which events it hid: none is hidden, none removed, and the file is anybody's again.
        Assert.Equal(all, Shown());
        Assert.False(_engine.IsHeld(_engine.ListSegments().Single()));
        Assert.False(_engine.DeletionRunning);
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Equal(all, AllRows());
        var stopped = Assert.Single(_engine.Deletions());
        Assert.Equal(LogDeletionState.Stopped, stopped.State);
        Assert.NotNull(stopped.FinishedAt);
        Assert.NotEmpty(_log.Warnings("its filter cannot be read now"));
        Assert.True(Listed(file));
    }

    [Fact]
    public async Task With_nothing_to_read_a_filter_with_an_unfinished_deletion_waits_for_a_start_that_has()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all     = AllRows();
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");
        await _engine.DisposeAsync();

        // An engine composed without the query layer: it ends nothing it cannot read.
        _engine = NewEngine(compiler: null);
        await _engine.CatalogLoaded;
        Assert.Equal(all, Shown());
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Equal(LogDeletionState.Running, Assert.Single(_engine.Deletions()).State);
        Assert.NotEmpty(_log.Warnings("nothing to read its filter"));
        await _engine.DisposeAsync();

        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).Finished);
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    [Fact]
    public async Task After_a_restart_the_pass_waits_until_the_files_are_listed()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        await _engine.DisposeAsync();

        // The next start is still reading which files it has.
        var scan = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        try { _engine = NewEngine(new Compiler()); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        Assert.Empty(_engine.ListSegments());
        _engine.DeletionMergeWait = TimeSpan.Zero;   // it is the listing the pass waits for, however long: not the store, for a while

        // A pass that did not wait would find no file, and call the deletion done.
        var pass = _engine.RunDeletionsOnceAsync();
        await Task.Delay(150);
        Assert.False(pass.IsCompleted);
        Assert.Equal(LogDeletionState.Running, Assert.Single(_engine.Deletions()).State);

        scan.SetResult();
        await _engine.CatalogLoaded;
        Assert.Equal((1, 10L, 1), ((await pass).RewrittenFiles, (await pass).RemovedEvents, (await pass).Finished));
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    [Fact]
    public async Task A_file_the_server_could_not_open_at_its_start_is_not_a_file_that_has_gone()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all  = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        await _engine.DisposeAsync();

        // Something else has the file open as the server starts: it is on the disk, and not listed.
        using (new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _engine = NewEngine(new Compiler());
            await _engine.CatalogLoaded;
            Assert.Empty(_engine.ListSegments());
            Assert.Equal(QueryAvailability.Degraded, _engine.Availability);

            var pass = await _engine.RunDeletionsOnceAsync();

            Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 1, Finished: 0), pass);
            var running = Assert.Single(_engine.Deletions());
            Assert.Equal((1, 0, 0, LogDeletionState.Running), (running.FilesTotal, running.FilesDone, running.FilesLeft, running.State));
            await _engine.DisposeAsync();
        }

        // The start that reads it hides its events and goes on.
        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        Assert.Equal((1, 10L, 1), await _engine.RunDeletionsOnceAsync() is var next ? (next.RewrittenFiles, next.RemovedEvents, next.Finished) : default);
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    [Fact]
    public async Task A_file_left_hidden_stays_hidden_through_a_start_that_could_not_open_it()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all  = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        _engine._mergeSourcesBudgetBytes = 1;
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).LeftFiles);
        await _engine.DisposeAsync();

        using (new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _engine = NewEngine(new Compiler());
            await _engine.CatalogLoaded;
            Assert.Empty(_engine.ListSegments());

            // Not listed, and not gone: a pass that took it for gone would call the deletion done.
            Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
            var incomplete = Assert.Single(_engine.Deletions());
            Assert.Equal((LogDeletionState.Incomplete, 1), (incomplete.State, incomplete.FilesLeft));
            await _engine.DisposeAsync();
        }

        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;
        Assert.Equal(all, AllRows());
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
    }

    // ── A file that cannot be read ───────────────────────────────────────────

    [Fact]
    public async Task A_file_found_damaged_as_it_is_read_is_left_hidden_and_not_tried_again()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all  = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        _engine._beforeMergeStream = static () => throw new InvalidDataException("Corrupt block at 46");

        var pass = await _engine.RunDeletionsOnceAsync();
        _engine._beforeMergeStream = null;

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 1, PutOffFiles: 0, Finished: 1), pass);
        Assert.True(Listed(file));
        Assert.Equal(all, AllRows());
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        var said = Assert.Single(_log.Warnings("is damaged and is left as it is"));
        Assert.Contains(file.FilePath, said);
        Assert.Equal(LogDeletionState.Incomplete, Assert.Single(_engine.Deletions()).State);

        // Said once: no pass takes the file up again.
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Single(_log.Warnings("is damaged and is left as it is"));
        AssertNoLeftovers();
    }

    [Fact]
    public async Task A_file_that_is_damaged_is_left_hidden_and_no_merge_opens_it()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        // Held and hidden, and then its first bytes are no segment's.
        _engine._afterDeletionGate = () =>
        {
            using var bytes = new FileStream(file.FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            bytes.Write([0, 0, 0, 0]);
        };

        var pass = await _engine.RunDeletionsOnceAsync();
        _engine._afterDeletionGate = null;

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 1, PutOffFiles: 0, Finished: 1), pass);
        Assert.True(Listed(file));
        Assert.Contains(SegmentKey.Of(file), _engine._mergeSkip);
        var said = Assert.Single(_log.Warnings("is damaged and is left as it is"));
        Assert.Contains(file.FilePath, said);
        var incomplete = Assert.Single(_engine.Deletions());
        Assert.Equal((LogDeletionState.Incomplete, 1), (incomplete.State, incomplete.FilesLeft));
        Assert.NotNull(_engine.VeilsOf(_engine.ListSegments())?[0]);   // what it hides of the file stays hidden
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_just_now_is_put_off()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all  = AllRows();
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        // Held by another, as a file an import is moving into place is: nobody else opens it.
        FileStream? held = null;
        _engine._afterDeletionGate = () => held = new FileStream(file.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var pass = await _engine.RunDeletionsOnceAsync();
            Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 1, Finished: 0), pass);
        }
        finally { held?.Dispose(); }
        _engine._afterDeletionGate = null;

        // The moment has passed, and nothing was said of the file that is not so.
        Assert.Empty(_log.Warnings("is damaged"));
        Assert.DoesNotContain(SegmentKey.Of(file), _engine._mergeSkip);
        var next = await _engine.RunDeletionsOnceAsync();
        Assert.Equal((1, 10L, 1), (next.RewrittenFiles, next.RemovedEvents, next.Finished));
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
    }

    [Fact]
    public async Task A_file_nothing_of_which_is_hidden_any_more_is_done_with_as_it_is()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing", "kiosk");
        var all  = AllRows();
        var to   = T0.AddHours(1);
        // One deletion has left the file as it is, so the next one's count of it is not checked.
        var first = new HashSet<Row>(all.Where(static r => r.Service == "gateway"));
        var held  = await _engine.HoldForPreviewAsync(new Exactly(first), T0, to);
        Assert.True(_engine.NarrowPreview(held!.Value.Token, [HeldFile.Of(file, 9)]));
        _engine.BeginDeletion(held.Value.Token, "tester", "service:gateway", T0.UtcTicks, to.UtcTicks, false, 9, _now);
        Assert.Equal(1, (await _engine.RunDeletionsOnceAsync()).LeftFiles);
        var second = new HashSet<Row>(all.Where(static r => r.Service == "billing"));
        Confirm(await PreviewAsync(new Exactly(second), T0, to), "service:billing");

        // Neither hides anything of the file by the time it is taken.
        first.Clear();
        second.Clear();
        var pass = await _engine.RunDeletionsOnceAsync();

        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 0, RemovedEvents: 0, LeftFiles: 0, PutOffFiles: 0, Finished: 1), pass);
        Assert.True(Listed(file));
        Assert.Equal(all, AllRows());
        AssertNoLeftovers();
    }

    // ── A record that cannot be read ─────────────────────────────────────────

    [Fact]
    public async Task While_the_record_of_deletions_cannot_be_read_no_file_is_merged_and_no_deletion_previewed()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var freeOne = await FileAsync(LogLevel.Warning, T0, 5, "billing");
        var freeTwo = await FileAsync(LogLevel.Warning, T0.AddMinutes(10), 5, "billing");
        var all = AllRows();
        var to  = T0.AddHours(1);
        Confirm(await PreviewAsync(Gateway(T0, to), T0, to), "service:gateway");
        Assert.Equal(Keys([freeOne, freeTwo]), Keys(_engine.SelectMergeBatch(long.MaxValue, null)));   // the premise: the two it does not hold are a merge
        await _engine.DisposeAsync();

        // The next start cannot read which files the deletion holds: a row of its record is no file's.
        Sql("UPDATE log_deletion_files SET node = -node - 1");
        _engine = NewEngine(new Compiler());
        await _engine.CatalogLoaded;

        // Not "it holds none": any file may be the deletion's, so none is a merge's, and nothing begins beside it.
        Assert.True(_engine.DeletionsUnread);
        Assert.All(_engine.ListSegments(), seg => Assert.True(_engine.IsHeld(seg)));
        Assert.Empty(Keys(_engine.SelectMergeBatch(long.MaxValue, null)));
        var refused = await Assert.ThrowsAsync<LogDeletionRefusedException>(() => _engine.HoldForPreviewAsync(Gateway(T0, to), T0, to));
        Assert.Equal("The server could not read its record of deletions. Try again in a moment.", refused.Message);
        Assert.Equal(default, await _engine.RunDeletionsOnceAsync());
        Assert.Equal(all, AllRows());

        // Tried again when its time comes; said at once, and after that only from time to time.
        _engine._holdsRetryAt = 0;
        Assert.True(_engine.DeletionsUnread);
        Assert.Single(_log.Warnings("could not be read from the database"));
        _engine.DeletionsUnreadWarnEvery = TimeSpan.Zero;
        _engine._holdsRetryAt = 0;
        Assert.True(_engine.DeletionsUnread);
        Assert.Equal(2, _log.Warnings("could not be read from the database").Count);

        // Readable again — and not looked at before the time for it.
        Sql("UPDATE log_deletion_files SET node = -node - 1");
        Assert.True(_engine.DeletionsUnread);
        _engine._holdsRetryAt = 0;
        Assert.False(_engine.DeletionsUnread);

        // The deletion goes on as after any start: its events hidden, its file held and no other, and the pass writes it again.
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        Assert.Equal(Keys([freeOne, freeTwo]), Keys(_engine.SelectMergeBatch(long.MaxValue, null)));
        var pass = await _engine.RunDeletionsOnceAsync();
        Assert.Equal(new LogDeletionPassResult(RewrittenFiles: 1, RemovedEvents: 10, LeftFiles: 0, PutOffFiles: 0, Finished: 1), pass);
        Assert.Equal(all.Where(static r => r.Service != "gateway"), AllRows());
        Assert.Equal(2, _log.Warnings("could not be read from the database").Count);
    }

    // ── What is still in memory ─────────────────────────────────────────

    [Fact]
    public async Task What_the_server_holds_in_memory_is_in_files_before_a_preview_counts()
    {
        for (int i = 0; i < 10; i++) Write("gateway", LogLevel.Information, T0.AddMinutes(i));
        Assert.Empty(_engine.ListSegments());
        _engine.PreviewDrainWait = TimeSpan.FromSeconds(10);

        Assert.True(await _engine.DrainToFilesAsync());

        Assert.Equal(10, AllRows().Count);
        Assert.True(await _engine.DrainToFilesAsync());   // nothing in memory: nothing to wait for
        Assert.Single(_engine.ListSegments());
    }

    [Fact]
    public async Task A_flush_that_found_the_store_busy_is_asked_again_until_the_events_are_in_a_file()
    {
        for (int i = 0; i < 10; i++) Write("gateway", LogLevel.Information, T0.AddMinutes(i));
        using var inside  = new ManualResetEventSlim();
        using var go      = new ManualResetEventSlim();
        using var writing = new ManualResetEventSlim();
        using var write   = new ManualResetEventSlim();
        _engine._beforeSwap = () => { inside.Set(); go.Wait(TimeSpan.FromSeconds(30)); };
        _engine._beforeLevelWriteForTest = _ => { writing.Set(); write.Wait(TimeSpan.FromSeconds(30)); };
        var flush = Task.Run(() => _engine.FlushHotTierAsync());
        Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));
        _engine._beforeSwap = null;

        // Another flush has the store: this one's own attempt does nothing and says nothing, and the events are in memory still.
        _engine.PreviewDrainWait = TimeSpan.FromSeconds(30);
        var drained = _engine.DrainToFilesAsync();
        await Task.Delay(200);
        Assert.False(drained.IsCompleted);
        Assert.Empty(_engine.ListSegments());

        // Swapped by that flush, the tier is being written — not written: still waited for.
        go.Set();
        Assert.True(writing.Wait(TimeSpan.FromSeconds(30)));
        await Task.Delay(200);
        Assert.False(drained.IsCompleted);
        Assert.Empty(_engine.ListSegments());

        write.Set();
        Assert.True(await drained);
        Assert.Equal(10, AllRows().Count);
        await flush;
    }

    [Fact]
    public async Task A_preview_waits_for_what_is_being_written_to_its_file_and_says_when_it_could_not()
    {
        for (int i = 0; i < 10; i++) Write("gateway", LogLevel.Information, T0.AddMinutes(i));

        // A flush has frozen the tier, and stays in the writing of its file.
        using var inside = new ManualResetEventSlim();
        using var go     = new ManualResetEventSlim();
        _engine._beforeLevelWriteForTest = _ => { inside.Set(); go.Wait(TimeSpan.FromSeconds(30)); };
        var flush = Task.Run(() => _engine.FlushHotTierAsync());
        Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));
        Assert.Empty(_engine.ListSegments());

        // Nothing is being written to, and the events are in no file: said so when its time is up, not passed over.
        _engine.PreviewDrainWait = TimeSpan.FromMilliseconds(100);
        Assert.False(await _engine.DrainToFilesAsync());

        // With time, it waits for the file.
        _engine.PreviewDrainWait = TimeSpan.FromSeconds(30);
        var drained = _engine.DrainToFilesAsync();
        await Task.Delay(200);
        Assert.False(drained.IsCompleted);
        go.Set();
        Assert.True(await drained);
        Assert.Equal(10, AllRows().Count);
        await flush;
    }

    // ── What a confirmation is refused for ───────────────────────────────────

    [Fact]
    public async Task There_is_one_preview_at_a_time_and_it_lasts_only_so_long()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var veil = Gateway(T0, T0.AddHours(1));

        // The next preview lets the one before go.
        var first  = await PreviewAsync(veil, T0, T0.AddHours(1));
        var second = await PreviewAsync(veil, T0, T0.AddHours(1));
        Assert.False(_engine.NarrowPreview(first.Token, first.Files));
        var refused = Assert.Throws<LogDeletionRefusedException>(() => Confirm(first, "service:gateway"));
        Assert.Equal("The preview is no longer kept. Preview again.", refused.Message);

        // One that has not counted yet is not a thing to confirm.
        var counting = await _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(1));
        Assert.Throws<LogDeletionRefusedException>(() =>
            _engine.BeginDeletion(counting!.Value.Token, "tester", "service:gateway", T0.UtcTicks, T0.AddHours(1).UtcTicks, false, 10, _now));
        Assert.Throws<LogDeletionRefusedException>(() => Confirm(second, "service:gateway"));   // and it replaced the second

        // One nobody confirmed in its time holds nothing, and is let go by the pass.
        var late = await PreviewAsync(veil, T0, T0.AddHours(1));
        Assert.True(_engine.IsHeld(file));
        Assert.InRange(_engine.Holds().Single().ExpiresAt - Environment.TickCount64, 14 * 60_000, 15 * 60_000);
        _engine.Holds().Single().ExpiresAt = Environment.TickCount64 - 1;
        Assert.False(_engine.IsHeld(file));
        Assert.Throws<LogDeletionRefusedException>(() => Confirm(late, "service:gateway"));
        Assert.False(_engine.NarrowPreview(late.Token, late.Files));   // and it does not come back to life
        Assert.False(_engine.IsHeld(file));
        await _engine.RunDeletionsOnceAsync();
        Assert.Empty(_engine.Holds());

        // The time is counted from the count, not from the hold before it: a long count does not eat it.
        var slow = await _engine.HoldForPreviewAsync(veil, T0, T0.AddHours(1));
        Assert.InRange(_engine.Holds().Single().ExpiresAt - Environment.TickCount64, 14 * 60_000, 15 * 60_000);   // a count has that long, too
        _engine.Holds().Single().ExpiresAt = Environment.TickCount64 + 1_000;
        Assert.True(_engine.NarrowPreview(slow!.Value.Token, [HeldFile.Of(file, 10)]));
        Assert.InRange(_engine.Holds().Single().ExpiresAt - Environment.TickCount64, 14 * 60_000, 15 * 60_000);
        _engine.ReleasePreview(slow.Value.Token);

        Assert.Empty(_engine.Deletions());
        Assert.Equal(20, Shown().Count);
    }

    [Fact]
    public async Task A_confirmed_previews_token_opens_nothing_of_the_deletion()
    {
        var file    = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var all     = AllRows();
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");

        // The page that asked lets its preview go, or sends its count again: it is a deletion by now.
        _engine.ReleasePreview(preview.Token);
        Assert.False(_engine.NarrowPreview(preview.Token, []));

        Assert.True(_engine.IsHeld(file));
        Assert.Equal(all.Where(static r => r.Service != "gateway"), Shown());
        var pass = await _engine.RunDeletionsOnceAsync();
        Assert.Equal((1, 10L, 1), (pass.RewrittenFiles, pass.RemovedEvents, pass.Finished));
    }

    [Fact]
    public async Task Another_file_under_a_held_files_key_is_not_held_and_nothing_of_it_is_hidden()
    {
        var file = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        Confirm(await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1)), "service:gateway");
        // The key of a file that has gone whole, given to one written since: as many events, a second longer.
        var other = new SegmentInfo
        {
            Id                = file.Id,
            NodeId            = file.NodeId,
            FilePath          = file.FilePath,
            MinTimestampTicks = file.MinTimestampTicks,
            MaxTimestampTicks = file.MaxTimestampTicks + TimeSpan.TicksPerSecond,
            EventCount        = file.EventCount,
            MinLevel          = file.MinLevel,
            CompressedBytes   = file.CompressedBytes,
            UncompressedBytes = file.UncompressedBytes,
        };

        Assert.True(_engine.IsHeld(file));
        Assert.NotNull(_engine.DeletionVeilOf(file));
        Assert.False(_engine.IsHeld(other));
        Assert.Null(_engine.DeletionVeilOf(other));
    }

    [Fact]
    public async Task A_store_that_changed_since_the_preview_refuses_the_confirmation()
    {
        var first  = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        await FileAsync(LogLevel.Warning, T0, 10, "gateway", "billing");
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));

        // A file that was counted goes whole — its term, the limit: what would be removed is not what was shown.
        await _engine.DeleteSegmentAsync(SegmentKey.Of(first), CancellationToken.None);

        var refused = Assert.Throws<LogDeletionRefusedException>(() => Confirm(preview, "service:gateway"));
        Assert.Equal("The stored events have changed since the preview. Preview again.", refused.Message);
        Assert.Empty(_engine.Deletions());
        Assert.Null(_engine.VeilsOf(_engine.ListSegments()));
        Assert.Equal(20, Shown().Count);
    }

    [Fact]
    public async Task One_deletion_writes_files_again_at_a_time()
    {
        await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var to = T0.AddHours(1);
        Confirm(await PreviewAsync(Gateway(T0, to), T0, to), "service:gateway");

        var billing = await PreviewAsync(new OfService("billing", T0.UtcTicks, to.UtcTicks), T0, to);
        var refused = Assert.Throws<LogDeletionRefusedException>(() => Confirm(billing, "service:billing"));
        Assert.Equal("Another deletion is still running. Wait until it is done.", refused.Message);
        Assert.Single(_engine.Deletions());

        // Done, the next may begin — with a preview of what is there now.
        await _engine.RunDeletionsOnceAsync();
        Assert.Throws<LogDeletionRefusedException>(() => Confirm(billing, "service:billing"));   // its file was written again since
        Confirm(await PreviewAsync(new OfService("billing", T0.UtcTicks, to.UtcTicks), T0, to), "service:billing");
        await _engine.RunDeletionsOnceAsync();
        Assert.Empty(AllRows());
        Assert.Equal(2, _engine.Deletions().Count);
        Assert.Equal("service:billing", _engine.Deletions()[0].Filter);   // newest first
    }

    [Fact]
    public async Task A_preview_that_matched_nothing_is_done_as_it_begins()
    {
        await FileAsync(LogLevel.Information, T0, 10, "billing");
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Assert.Empty(preview.Files);

        var deletion = Confirm(preview, "service:gateway");

        // Told as it stands — done — and nothing is asked of the pass.
        Assert.Equal(LogDeletionState.Done, deletion.State);
        Assert.NotNull(deletion.FinishedAt);
        Assert.Equal(0, _engine.DeletionBegun.CurrentCount);
        Assert.False(_engine.DeletionRunning);
        var done = Assert.Single(_engine.Deletions());
        Assert.Equal((deletion.Id, 0, 0, LogDeletionState.Done), (done.Id, done.FilesTotal, done.FilesDone, done.State));
        Assert.Empty(_engine.Holds());
    }

    // ── Readers ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_reader_that_listed_a_file_before_it_was_written_again_is_not_shown_what_was_hidden_of_it()
    {
        var old     = await FileAsync(LogLevel.Information, T0, 10, "gateway", "billing");
        var rows    = RowsOf(old.FilePath);
        var preview = await PreviewAsync(Gateway(T0, T0.AddHours(1)), T0, T0.AddHours(1));
        Confirm(preview, "service:gateway");
        _engine.WrittenAgainMemory = TimeSpan.Zero;   // remembered until the next pass after this instant
        await _engine.RunDeletionsOnceAsync();
        Assert.False(Listed(old));
        Assert.Empty(_engine.Holds());

        // The reader has the file as it listed it; its veils it asks for now.
        var veil = _engine.VeilsOf([old])?[0];
        Assert.NotNull(veil);
        Assert.All(rows, r => Assert.Equal(r.Service == "gateway", veil.Hides(r.Event())));
        // The file that took its place has nothing to hide.
        Assert.Null(_engine.VeilsOf(_engine.ListSegments()));

        // Not for ever: a read does not take that long.
        await Task.Delay(40);
        await _engine.RunDeletionsOnceAsync();
        Assert.Null(_engine.VeilsOf([old]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_chart_counts_no_event_a_deletion_hides(bool totalsOnly)
    {
        await FileAsync(LogLevel.Information, T0, 40, "gateway", "billing");
        await FileAsync(LogLevel.Warning, T0, 40, "gateway", "billing");
        await FileAsync(LogLevel.Information, T0.AddHours(3), 40, "gateway");
        var from = T0.AddMinutes(-30);
        var to   = T0.AddHours(5);
        long min     = from.ToUnixTimeSeconds() / 900;
        int  buckets = (int)(to.ToUnixTimeSeconds() / 900 - min + 1);
        Task<LogVolumeCounts> CountAsync(string? service) =>
            _engine.AggregateLogVolumeAsync(from, to, min, 900, buckets, service, CancellationToken.None, totalsOnly).AsTask();
        Assert.Equal(200, (await CountAsync(null)).Total);

        // Ten minutes of gateway in the first two files.
        var veil    = Gateway(T0.AddMinutes(10), T0.AddMinutes(19));
        var preview = await PreviewAsync(veil, T0.AddMinutes(10), T0.AddMinutes(19));
        Assert.Equal(20, preview.Events);
        Confirm(preview, "service:gateway");

        Assert.Equal(180, (await CountAsync(null)).Total);
        if (!totalsOnly)
        {
            Assert.Equal(100, (await CountAsync("gateway")).Total);
            Assert.Equal(80, (await CountAsync("billing")).Total);
            var bars = (await CountAsync(null)).Services.Single(s => s.Name == "gateway").Points;
            Assert.Equal(100, bars.Sum());
        }
        // A window that cuts the files: minutes 15…24 of the first two, of which gateway's 15…19 are hidden.
        var cut = await _engine.AggregateLogVolumeAsync(
            T0.AddMinutes(15), T0.AddMinutes(24), min, 900, buckets, null, CancellationToken.None, totalsOnly);
        Assert.Equal(2 * (10 + 5), cut.Total);

        // And the same once the files are written again: nothing was counted twice or lost on the way.
        await _engine.RunDeletionsOnceAsync();
        Assert.Equal(180, (await CountAsync(null)).Total);
    }
}
