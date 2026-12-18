using System.Buffers.Binary;
using System.Text;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE FILES A MERGE OR RETENTION LET GO OF. The delete of a segment the catalog had just taken out was one try,
/// its refusal swallowed: a handle that did not share delete kept the file, and the next start read it again — set
/// aside when it could prove the catalogued segments held every span of it, taken in beside them otherwise — and a
/// sidecar whose delete was refused stayed for good beside no <c>.trc</c>.
///
/// <para>The catalog now names them: the generation that takes a segment out puts its file name on the manifest's
/// list of files let go of, the delete is tried again on the index worker's tick until the file system says the
/// <c>.trc</c> and every sidecar are gone, and a start deletes a listed file instead of reading it. A refusal is
/// made here by a seam that throws for chosen paths, on every system: Linux removes a file under an open handle. One
/// test holds a file as <c>main</c>'s own code can be made to meet it — a handle that does not share delete, which
/// Windows alone refuses — and runs on Windows only.</para>
///
/// <para>A removal the catalog refused to write is kept and written again — by the index worker before it adopts
/// anything, by a merge of the unnamed output, at the stop — and what a start lets go of itself (a damaged
/// segment, a sidecar the set-aside could not move) is listed the same way. The double count the kept removal
/// closes is shown on <c>main</c>'s own seams in <see cref="RefusedCatalogWriteTests"/>.</para>
/// </summary>
public sealed class LetGoFileTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base     = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;
    private static readonly DateTimeOffset From     = Base.AddMinutes(-1);
    private static readonly DateTimeOffset To       = Base.AddMinutes(1);

    private readonly string                   _root = Path.Combine(Path.GetTempPath(), "ameto-letgo-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public LetGoFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_root);
    }

    // ── A merge's sources ──────────────────────────────────────────────────────

    /// <summary>
    /// A SOURCE WHOSE DELETE IS REFUSED IS LISTED, AND DELETED ON THE TICK. Another program holds the first source's
    /// <c>.trc</c> when the merge deletes it: its sidecars go, the <c>.trc</c> stays, and the catalog lists its name
    /// in the write that took it out. A Warning says so. The tick passes it over until it is due — ten seconds —
    /// tries it then and doubles the pause when it is still held, and once it is let go deletes it, takes it off
    /// the list on disk, and says so. The window counts each span once throughout.
    /// </summary>
    [Fact]
    public async Task A_source_whose_delete_is_refused_is_listed_and_deleted_on_the_tick()
    {
        string dir = Dir("tick");
        var    log = new Lines();
        var    e   = Open(dir, log);   // loaded: an engine that has not loaded its catalog reads no window out
        long   now = 1_000_000;
        e._clockMsForTest = () => now;
        WriteTwoSources(e);
        string[] sources = Sources(e);
        string   held    = sources[0], name = Path.GetFileName(held);
        bool     refuse  = true;
        e._beforeRetiredDeleteForTest = p => { if (refuse && p == held) throw new IOException("held by another program"); };

        e.CompactSmallSegments();
        Assert.Single(e.ColdSegmentsForTest);
        Assert.True(File.Exists(held), "the seam did not hold the source");
        Assert.False(File.Exists(Path.ChangeExtension(held, ".stats")), "a refused .trc kept its sidecars");
        Assert.All(AllFilesOf(sources[1]), f => Assert.False(File.Exists(f), $"{Path.GetFileName(f)} was not deleted"));
        Assert.Equal(new[] { name }, e.RetiredListedForTest);
        Assert.Equal(new[] { name }, TraceManifest.Load(dir, NullLogger.Instance).Retired);
        Assert.Equal(new[] { name }, e.RetiredRetryForTest);
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains(name,                     StringComparison.Ordinal)
                                 && l.Message.Contains("by a merge",             StringComparison.Ordinal)
                                 && l.Message.Contains("could not be deleted",   StringComparison.Ordinal)
                                 && l.Message.Contains("They are not read again", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(e));

        Assert.Equal(TimeSpan.FromSeconds(10), e.NextRetiredDeleteIn());
        Assert.False(e.RetryRetiredDeletes());                                   // not due yet
        Assert.True(File.Exists(held));
        now += 10_000;
        Assert.False(e.RetryRetiredDeletes());                                   // due, and still held
        Assert.True(File.Exists(held));
        Assert.Equal(TimeSpan.FromSeconds(20), e.NextRetiredDeleteIn());          // the pause doubled
        Assert.Single(log.All, l => l.Level == MsLogLevel.Debug
                                 && l.Message.Contains(name,                 StringComparison.Ordinal)
                                 && l.Message.Contains("on this try either", StringComparison.Ordinal));

        refuse = false;
        now += 19_999;
        e.RetryRetiredDeletes();
        Assert.True(File.Exists(held), "a file was tried again before it was due");
        now += 1;
        e.RetryRetiredDeletes();
        Assert.False(File.Exists(held), "the tick did not delete a file let go of");
        Assert.Empty(e.RetiredListedForTest);
        Assert.Empty(TraceManifest.Load(dir, NullLogger.Instance).Retired);
        Assert.Empty(e.RetiredRetryForTest);
        Assert.Null(e.NextRetiredDeleteIn());
        Assert.Single(log.All, l => l.Level == MsLogLevel.Information
                                 && l.Message.Contains(name,              StringComparison.Ordinal)
                                 && l.Message.Contains("are deleted now", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(e));
    }

    /// <summary>
    /// WHAT A MERGE COULD NOT DELETE, THE NEXT START DELETES INSTEAD OF READING IT. The server stops while another
    /// program holds "every file" of both sources — the stop between the catalog's move and the deletes looks the
    /// same — or only "the .trc" of one, or only "a sidecar" of one: its <c>.trc</c> gone, its <c>.stats</c> kept,
    /// which no listing would find. The next start deletes what is left, with nothing in <c>redundant/</c> and no
    /// comparison, takes the names off the list, says so, and counts each span once.
    /// </summary>
    [Theory]
    [InlineData("every file")]
    [InlineData("the .trc")]
    [InlineData("a sidecar")]
    public async Task What_a_merge_could_not_delete_the_next_start_deletes_instead_of_reading(string what)
    {
        string dir = Dir("start-" + what.Replace(' ', '-').Replace(".", ""));
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = Sources(e);
        string[] refused = what switch
        {
            // The index's run file is the index store's: the merge hands it over (_index.Remove), and its delete is
            // not the one another program's handle stands in for here.
            "every file" => [.. sources.SelectMany(FilesOf).Where(static f => !f.EndsWith(".tix", StringComparison.Ordinal))],
            "the .trc"   => [sources[0]],
            _            => [Path.ChangeExtension(sources[0], ".stats")],
        };
        Assert.All(refused, f => Assert.True(File.Exists(f), $"{Path.GetFileName(f)} was never written"));
        e._beforeRetiredDeleteForTest = p => { if (refused.Contains(p)) throw new IOException("held by another program"); };
        e.CompactSmallSegments();
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.All(refused, f => Assert.True(File.Exists(f), $"{Path.GetFileName(f)} was deleted under the seam"));
        string[] listed = what == "every file" ? [.. sources.Select(static s => Path.GetFileName(s))] : [Path.GetFileName(sources[0])];
        Assert.Equal(listed.Order(StringComparer.Ordinal), e.RetiredListedForTest.Order(StringComparer.Ordinal));
        e.Dispose();

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.All(sources.SelectMany(AllFilesOf), f => Assert.False(File.Exists(f), $"{Path.GetFileName(f)} is still in the data directory"));
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)), "the start set a listed file aside");
        Assert.Empty(reopened.RetiredListedForTest);
        Assert.Empty(TraceManifest.Load(dir, NullLogger.Instance).Retired);
        Assert.DoesNotContain(log.All, static l => l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Single(log.All, l => l.Level == MsLogLevel.Information
                                 && l.Message.Contains($"what was left of {listed.Length} trace segment(s)", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.Equal(200,  (await reopened.GetTraceVolumeAsync(From, To, 10)).TotalTraces);
    }

    /// <summary>
    /// A LISTED FILE THE START CANNOT DELETE IS NOT READ, AND IS TRIED AGAIN. The program that held a merge's source
    /// still holds it at the next start: the file stays and stays listed, a Warning says so, nothing reads it — the
    /// merged segment alone is served, each span once — and the tick deletes it when it is let go.
    /// </summary>
    [Fact]
    public async Task A_listed_file_the_start_cannot_delete_is_not_read_and_is_tried_again()
    {
        string dir = Dir("still-held");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string held = Sources(e)[0], name = Path.GetFileName(held);
        e._beforeRetiredDeleteForTest = p => { if (p == held) throw new IOException("held by another program"); };
        e.CompactSmallSegments();
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();

        var  log      = new Lines();
        var  reopened = Open(dir, log, load: false);
        long now      = 0;
        bool refuse   = true;
        reopened._clockMsForTest             = () => now;
        reopened._beforeRetiredDeleteForTest = p => { if (refuse && p == held) throw new IOException("still held"); };
        reopened.LoadColdSegments();

        Assert.True(File.Exists(held));
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(new[] { name }, reopened.RetiredListedForTest);
        Assert.Equal(new[] { name }, reopened.RetiredRetryForTest);
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains(name,             StringComparison.Ordinal)
                                 && l.Message.Contains("an earlier run", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(reopened));

        refuse = false;
        now   += 10_000;
        reopened.RetryRetiredDeletes();
        Assert.False(File.Exists(held));
        Assert.Empty(reopened.RetiredListedForTest);
    }

    // ── Retention ──────────────────────────────────────────────────────────────

    /// <summary>
    /// WHAT RETENTION COULD NOT DELETE, THE NEXT START DELETES. A segment months past the cutoff is held when
    /// retention deletes it: it leaves the snapshot and the catalog, its name goes on the list, and a Warning says
    /// so. The next start deletes it rather than take it in for an hour until the next pass.
    /// </summary>
    [Fact]
    public async Task What_retention_could_not_delete_the_next_start_deletes()
    {
        string dir = Dir("retention");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        for (int k = 0; k < 10; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        string old = Assert.Single(e.ColdSegmentsForTest).FilePath, name = Path.GetFileName(old);
        e._beforeRetiredDeleteForTest = p => { if (p == old) throw new IOException("held by another program"); };

        Assert.Equal(1, await e.PruneAsync(TimeSpan.FromDays(1)));
        Assert.Empty(e.ColdSegmentsForTest);
        Assert.True(File.Exists(old));
        Assert.Equal(new[] { name }, e.RetiredListedForTest);
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains(name,           StringComparison.Ordinal)
                                 && l.Message.Contains("by retention", StringComparison.Ordinal));
        e.Dispose();

        var reopened = Open(dir);
        Assert.All(AllFilesOf(old), f => Assert.False(File.Exists(f), $"{Path.GetFileName(f)} is still in the data directory"));
        Assert.Empty(reopened.ColdSegmentsForTest);
        Assert.Empty(reopened.RetiredListedForTest);
    }

    // ── What the list does not name ────────────────────────────────────────────

    /// <summary>
    /// A FILE PUT BACK BY HAND, ONCE ITS NAME IS OFF THE LIST, IS NOT DELETED. A merge deleted both sources and took
    /// their names off; then one is put back from a copy. The next start reads it as a file the catalog does not
    /// name — compared, and set aside, since the merged segment holds its spans — and deletes nothing.
    /// </summary>
    [Fact]
    public async Task A_file_put_back_by_hand_whose_name_is_off_the_list_is_not_deleted()
    {
        string dir = Dir("put-back"), kept = Dir("put-back-kept");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string source = Sources(e)[0], name = Path.GetFileName(source);
        string[] files = [.. FilesOf(source)];
        foreach (string f in files) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        Assert.Empty(e.RetiredListedForTest);
        e.Dispose();
        foreach (string f in files) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.True(File.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName, name)), "the file put back was deleted");
        Assert.Single(log.All, l => l.Message.Contains(name, StringComparison.Ordinal)
                                 && l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(reopened));
    }

    // ── The tick's pass ────────────────────────────────────────────────────────

    /// <summary>
    /// A PASS TAKES AT MOST ITS LIMIT, THE LONGEST WAITING FIRST, AND SAYS WHEN MORE WAS DUE: the name due last, one
    /// past the limit, stays for the next pass, which takes it and says nothing more is due.
    /// </summary>
    [Fact]
    public void A_pass_takes_at_most_its_limit_and_says_more_was_due()
    {
        var  e   = Open(Dir("limit"));
        long now = 0;
        e._clockMsForTest = () => now;
        for (int i = 0; i < TraceStorageEngine.RetiredPassLimit; i++) e.ScheduleRetiredForTest($"spans-{i:D4}.trc");
        now = 1;
        e.ScheduleRetiredForTest("spans-last.trc");                              // due a millisecond after the rest
        now = 1_000_000;

        Assert.True(e.RetryRetiredDeletes());
        Assert.Equal(new[] { "spans-last.trc" }, e.RetiredRetryForTest);
        Assert.False(e.RetryRetiredDeletes());
        Assert.Empty(e.RetiredRetryForTest);
    }

    /// <summary>
    /// A PASS STOPS WHEN THE ENGINE CLOSES. A teardown that begins while the pass deletes the first of two files
    /// waits for the pass, and the pass does not go on to the second: its name stays listed for the next start.
    /// </summary>
    [Fact]
    public async Task A_pass_stops_when_the_engine_closes()
    {
        string dir = Dir("closing");
        var e = Open(dir, load: false);
        long now = 0;
        e._clockMsForTest = () => now;
        WriteTwoSources(e);
        string[] sources = Sources(e);
        e._beforeRetiredDeleteForTest = static _ => throw new IOException("held by another program");
        e.CompactSmallSegments();
        Assert.Equal(2, e.RetiredListedForTest.Length);

        Task? closing = null;
        bool  closed  = false;
        var   tried   = new List<string>();
        e._beforeRetiredDeleteForTest = p =>
        {
            lock (tried) tried.Add(p);
            if (closing is not null) return;
            closing = Task.Run(e.Dispose);
            closed  = SpinWait.SpinUntil(() => e.WritesClosedForTest, TimeSpan.FromSeconds(30));
        };
        now += 10_000;
        e.RetryRetiredDeletes();
        Assert.NotNull(closing);
        await closing;

        Assert.True(closed, "the teardown never began");
        string first = Path.ChangeExtension(Assert.Single(tried, static p => p.EndsWith(".trc", StringComparison.Ordinal)), ".trc");
        string other = Assert.Single(sources, s => s != first);
        Assert.True(File.Exists(other), "the pass deleted the second file after the teardown began");
        Assert.Contains(Path.GetFileName(other), TraceManifest.Load(dir, NullLogger.Instance).Retired);
    }

    // ── The index worker ───────────────────────────────────────────────────────

    /// <summary>
    /// THE WORKER SLEEPS UNTIL A FILE LET GO OF IS DUE: quiet with nothing waiting; once a merge's delete is refused,
    /// the ten seconds until its next try, shortening as the clock goes on.
    /// </summary>
    [Fact]
    public void The_worker_s_idle_wait_ends_when_a_file_let_go_of_is_due()
    {
        var  e   = Open(Dir("idle"));
        long now = 0;
        e._clockMsForTest = () => now;
        using var worker = Worker(e, idlePause: TimeSpan.FromSeconds(5));
        WriteTwoSources(e);
        Assert.Equal(TimeSpan.FromMinutes(5), worker.IdleWaitForTest);

        e._beforeRetiredDeleteForTest = static p => { if (p.EndsWith(".trc", StringComparison.Ordinal)) throw new IOException("held"); };
        e.CompactSmallSegments();
        Assert.Equal(TimeSpan.FromSeconds(10), worker.IdleWaitForTest);
        now += 4_000;
        Assert.Equal(TimeSpan.FromSeconds(6), worker.IdleWaitForTest);
    }

    /// <summary>
    /// THE WORKER'S TICK DELETES A FILE LET GO OF, AND A REFUSAL WAKES IT. The worker sleeps quiet — five minutes,
    /// nothing to do — when a merge's delete is refused: it wakes at once to reckon its wait (a pause of its own
    /// would have ticked within the half second it was watched), and once the file is let go and due, a tick
    /// deletes it — this one, or the next, ten seconds on.
    /// </summary>
    [Fact]
    public async Task The_worker_s_tick_deletes_a_file_let_go_of_and_a_refusal_wakes_it()
    {
        var  e   = Open(Dir("worker"));
        long now = 0;
        e._clockMsForTest = () => Volatile.Read(ref now);
        WriteTwoSources(e);
        string held = Sources(e)[0];
        using var worker = Worker(e, idlePause: TimeSpan.FromMilliseconds(100));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => worker.TicksForTest >= 1, TimeSpan.FromSeconds(30)), "the worker never ticked");
            int ticks = Settled(worker);

            bool refuse = true;
            e._beforeRetiredDeleteForTest = p => { if (Volatile.Read(ref refuse) && p == held) throw new IOException("held"); };
            e.CompactSmallSegments();
            Volatile.Write(ref refuse, false);
            Interlocked.Add(ref now, 10_000);
            Assert.True(SpinWait.SpinUntil(() => worker.TicksForTest > ticks, TimeSpan.FromSeconds(5)), "a refusal did not wake the worker");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(held), TimeSpan.FromSeconds(30)), "the worker's tick did not delete the file");
            Assert.True(SpinWait.SpinUntil(() => e.RetiredListedForTest.Length == 0, TimeSpan.FromSeconds(5)), "the name stayed on the list");
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    // ── A removal the catalog refused ──────────────────────────────────────────

    /// <summary>
    /// A REMOVAL THE CATALOG STILL REFUSES AT THE STOP IS SAID. A merge's catalog write is refused, and so is the
    /// delete of a source; the stop tries the removal once more and is refused too. A Warning says what the next
    /// start does — reads the source again, beside the output — and the catalog on disk still names both sources:
    /// what is left of the double count, said in the release note.
    /// </summary>
    [Fact]
    public void A_removal_the_catalog_still_refuses_at_the_stop_is_said()
    {
        string dir = Dir("stop-refused");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        WriteTwoSources(e);
        string[] sources = Sources(e);
        e._beforeRetiredDeleteForTest       = p => { if (p == sources[0]) throw new IOException("held by another program"); };
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(1, e.PendingRemovalsForTest);
        Assert.Single(log.All, static l => l.Level == MsLogLevel.Warning
                                        && l.Message.Contains("could not be deleted", StringComparison.Ordinal)
                                        && l.Message.Contains("still names them",     StringComparison.Ordinal));
        Assert.DoesNotContain(log.All, static l => l.Message.Contains("They are not read again", StringComparison.Ordinal));

        e._beforeCatalogRemovalForTest = static () => throw new IOException("injected: still refused");
        e.Dispose();

        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains("before the stop", StringComparison.Ordinal)
                                 && sources.Any(s => l.Message.Contains(Path.GetFileName(s), StringComparison.Ordinal)));
        var onDisk = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(2, onDisk.Segments.Count);
        Assert.Empty(onDisk.Retired);
        Assert.True(File.Exists(sources[0]));
    }

    /// <summary>
    /// THE STOP'S WRITE IS WAITED FOR WHEN ITS WAIT CANNOT BE SET UP. A merge's catalog write is refused and a source
    /// is held, as above; at the stop the catalog accepts, but no wait of the teardown can be set up (out of memory).
    /// The write, which had not begun, is polled for before the close — not skipped there for a closed engine — and
    /// the line says how the stop waited: the next start reads 200 spans, not 300.
    /// </summary>
    [Fact]
    public async Task The_stops_write_is_waited_for_when_its_wait_cannot_be_set_up()
    {
        string dir = Dir("stop-not-set-up");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        WriteTwoSources(e);
        string held = Sources(e)[0];
        e._beforeRetiredDeleteForTest       = p => { if (p == held) throw new IOException("held by another program"); };
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(1, e.PendingRemovalsForTest);

        using var began = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        bool closedFirst = false;
        e._beforeStopRemovalsForTest = () => { began.Set(); letGo.Wait(TimeSpan.FromSeconds(30)); };
        e._onWritesClosedForTest     = () => closedFirst = !letGo.IsSet;
        static bool Fails(Type stateMachine) =>
            stateMachine.DeclaringType == typeof(TraceStorageEngine)
            && stateMachine.Name.Contains("<DisposeCoreAsync>", StringComparison.Ordinal);
        var stop = Task.Run(() =>
        {
            Ameto.Core.OwnerAsync.FirstSuspensionFailsForTest.Value = Fails;
            Ameto.Core.OwnerAsync.LaterSuspensionFailsForTest.Value = static (t, _) => Fails(t);
            e.Dispose();
        });
        Assert.True(began.Wait(TimeSpan.FromSeconds(30)), "the stop did not try the refused removal");
        await Task.Delay(200);   // a pause in which a stop that does not wait for the write closes the engine
        letGo.Set();
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(closedFirst, "the stop closed the engine before its write of the refused removal ran");
        Assert.Single(log.All, static l => l.Message.Contains("could not set up its wait for the catalog's last try",
                                                              StringComparison.Ordinal));
        var reopened = Open(dir);
        Assert.False(File.Exists(held), "the start read the held source again");
        Assert.Equal(200L, await SpansCounted(reopened));
    }

    /// <summary>
    /// WHAT RETENTION COULD NOT WRITE, THE TICK WRITES. Retention's catalog write is refused and so is the delete
    /// of the segment it expired: the catalog on disk still names it, and the removal waits. A tick still refused
    /// leaves it waiting; the next writes it — the segment out, its name on the list — and the retry deletes the
    /// file and takes the name off.
    /// </summary>
    [Fact]
    public async Task What_retention_could_not_write_the_tick_writes()
    {
        string dir = Dir("retention-refused");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        long   now = 0;
        e._clockMsForTest = () => now;
        for (int k = 0; k < 10; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        string old = Assert.Single(e.ColdSegmentsForTest).FilePath, name = Path.GetFileName(old);
        e._beforeRetiredDeleteForTest  = p => { if (p == old) throw new IOException("held by another program"); };
        e._beforeCatalogRemovalForTest = static () => throw new IOException("injected: the manifest write failed");

        Assert.Equal(1, await e.PruneAsync(TimeSpan.FromDays(1)));
        Assert.Equal(1, e.PendingRemovalsForTest);
        Assert.Single(TraceManifest.Load(dir, NullLogger.Instance).Segments);    // still named on disk
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains("by retention",     StringComparison.Ordinal)
                                 && l.Message.Contains(name,               StringComparison.Ordinal)
                                 && l.Message.Contains("still names them", StringComparison.Ordinal));
        e.AdoptUnnamedSegments();                                                 // the tick, still refused
        Assert.Equal(1, e.PendingRemovalsForTest);

        e._beforeCatalogRemovalForTest = null;
        e.AdoptUnnamedSegments();                                                 // the next tick
        Assert.Equal(0, e.PendingRemovalsForTest);
        var onDisk = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Empty(onDisk.Segments);
        Assert.Equal(new[] { name }, onDisk.Retired);

        e._beforeRetiredDeleteForTest = null;
        now += 10_000;
        e.RetryRetiredDeletes();
        Assert.All(AllFilesOf(old), f => Assert.False(File.Exists(f), $"{Path.GetFileName(f)} is still in the data directory"));
        Assert.Empty(TraceManifest.Load(dir, NullLogger.Instance).Retired);
    }

    /// <summary>
    /// A MERGE WHOSE CATALOG WRITE IS REFUSED CLOSES ITS SOURCES' INDEX RUNS, as one that is written does: nothing in
    /// the snapshot is theirs once the output is in, and the output's own run goes with the refusal. Left open, each
    /// held its bloom bits in native memory until the restart.
    /// </summary>
    [Fact]
    public void A_merge_whose_catalog_write_is_refused_closes_its_sources_index_runs()
    {
        string dir = Dir("runs");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        Assert.Equal(2, e.IndexStatsForTest.Runs);
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        Assert.Equal(1, e.PendingRemovalsForTest);
        Assert.Equal(0, e.IndexStatsForTest.Runs);
    }

    /// <summary>
    /// AN OUTPUT WHOSE SOURCES THE CATALOG STILL NAMES IS NOT ADOPTED. The tick finds the removal still refused:
    /// the output stays unnamed and queued, and the catalog never names it beside its sources. The next tick
    /// writes the removal, then adopts it.
    /// </summary>
    [Fact]
    public void An_output_whose_sources_the_catalog_still_names_is_not_adopted()
    {
        string dir = Dir("adoption-waits");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        long   now = 0;
        e._clockMsForTest = () => now;
        WriteTwoSources(e);
        string[] names = [.. Sources(e).Select(static s => Path.GetFileName(s))];
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        e._beforeCatalogRegistrationForTest = null;
        string output = Assert.Single(e.ColdSegmentsForTest).FilePath;

        e._beforeCatalogRemovalForTest = static () => throw new IOException("injected: still refused");
        e.AdoptUnnamedSegments();
        Assert.Equal(0UL, Assert.Single(e.ColdSegmentsForTest).SegmentId);
        Assert.Contains(output, e.UnnamedSegmentsForTest);
        var onDisk = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(2, onDisk.Segments.Count);
        Assert.DoesNotContain(output, onDisk.Segments.Values.Select(static s => s.FilePath));

        e._beforeCatalogRemovalForTest = null;
        e.AdoptUnnamedSegments();
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest).SegmentId);
        Assert.Equal(output, Assert.Single(TraceManifest.Load(dir, NullLogger.Instance).Segments.Values).FilePath);

        // The sources' names the write listed are looked at, and taken off: their files went with the merge, and no
        // line says they were deleted now.
        Assert.Equal(names.Order(StringComparer.Ordinal), e.RetiredListedForTest.Order(StringComparer.Ordinal));
        now += 10_000;
        e.RetryRetiredDeletes();
        Assert.Empty(e.RetiredListedForTest);
        Assert.Empty(e.RetiredRetryForTest);
        Assert.DoesNotContain(log.All, static l => l.Message.Contains("are deleted now", StringComparison.Ordinal));
    }

    /// <summary>
    /// AN OUTPUT QUEUED WHILE ADOPTION RUNS WAITS FOR ITS REMOVAL. Adoption has copied its queue when a merge's catalog
    /// write is refused: the merge keeps its removal and queues its output, and adoption, which writes the removals the
    /// catalog refused only after its copy, writes this one too. It does not name the output: that waits for the next
    /// pass, once its sources are out. Written before the copy, the removal went unseen, the copy held the output, and
    /// the catalog named it beside its sources.
    /// </summary>
    [Fact]
    public async Task An_output_queued_while_adoption_runs_waits_for_its_removal()
    {
        string dir = Dir("adoption-race");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        using var claimed  = new ManualResetEventSlim();
        using var goMerge  = new ManualResetEventSlim();
        using var copied   = new ManualResetEventSlim();
        using var goAdopt  = new ManualResetEventSlim();
        using var deleting = new ManualResetEventSlim();
        e._compactionStageForTest = s =>
        {
            if (s != TraceStorageEngine.CompactionStage.Claimed) return;
            claimed.Set();
            goMerge.Wait(TimeSpan.FromSeconds(30));
        };
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e._beforeRetiredDeleteForTest       = _ => deleting.Set();   // the merge has kept its removal and queued its output
        e._adoptionQueueCopiedForTest       = () => { copied.Set(); goAdopt.Wait(TimeSpan.FromSeconds(30)); };
        e.QueueForAdoptionForTest(Path.Combine(dir, "spans-none.trc"));   // something queued, or adoption has nothing to do

        var merge = Task.Run(e.CompactSmallSegments);
        Assert.True(claimed.Wait(TimeSpan.FromSeconds(30)), "the merge did not claim its sources");
        var adopt = Task.Run(e.AdoptUnnamedSegments);
        Assert.True(copied.Wait(TimeSpan.FromSeconds(30)), "adoption did not copy its queue");
        goMerge.Set();
        Assert.True(deleting.Wait(TimeSpan.FromSeconds(30)), "the merge did not reach its deletes");
        goAdopt.Set();
        await adopt.WaitAsync(TimeSpan.FromSeconds(30));
        await merge.WaitAsync(TimeSpan.FromSeconds(30));
        e._adoptionQueueCopiedForTest = null;

        string output = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.Equal(0, e.PendingRemovalsForTest);
        Assert.Empty(TraceManifest.Load(dir, NullLogger.Instance).Segments);     // the sources out, the output not yet in
        e.AdoptUnnamedSegments();
        Assert.Equal(output, Assert.Single(TraceManifest.Load(dir, NullLogger.Instance).Segments.Values).FilePath);
    }

    /// <summary>
    /// A MERGE OF THE UNNAMED OUTPUT WRITES WHAT ITS OWN MERGE COULD NOT, in its own generation. The first merge's
    /// write is refused and a source is held; before any tick, a second merge takes the output and a new segment.
    /// Its write takes the first merge's sources out with its own — or the catalog would name the second output
    /// and, beside it, a held source whose spans it holds — and lists the held one, which the next start deletes.
    /// </summary>
    [Fact]
    public async Task A_merge_of_the_unnamed_output_writes_the_removal_its_own_merge_could_not()
    {
        string dir = Dir("fold");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        string held = Sources(e)[0];
        e._beforeRetiredDeleteForTest       = p => { if (p == held) throw new IOException("held by another program"); };
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        e._beforeCatalogRegistrationForTest = null;
        string first = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.Equal(1, e.PendingRemovalsForTest);

        for (int k = 0; k < 100; k++) Write(e, 201 + (ulong)k, BaseNano + (400 + k) * Ms);
        Flush(e);
        e.CompactSmallSegments();                                                 // the output and the new segment

        string second = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.NotEqual(first, second);
        Assert.Equal(0, e.PendingRemovalsForTest);
        var onDisk = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(second, Assert.Single(onDisk.Segments.Values).FilePath);
        Assert.Contains(Path.GetFileName(held), onDisk.Retired);
        e.Dispose();

        var reopened = Open(dir);
        Assert.False(File.Exists(held), "the start read the held source again");
        Assert.Equal(300L, await SpansCounted(reopened));
    }

    /// <summary>
    /// A MERGE OF THE UNNAMED OUTPUT REFUSED AGAIN KEEPS ONE REMOVAL FOR BOTH: its own, holding the first merge's, in
    /// that one's place. The tick writes it and adopts the second output, and the next start counts each span once.
    /// </summary>
    [Fact]
    public async Task A_merge_of_the_unnamed_output_refused_again_keeps_one_removal_for_both()
    {
        string dir = Dir("fold-refused");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        Assert.Equal(1, e.PendingRemovalsForTest);

        for (int k = 0; k < 100; k++) Write(e, 201 + (ulong)k, BaseNano + (400 + k) * Ms);
        Flush(e);
        e.CompactSmallSegments();                                                 // the output and the new segment, refused again
        e._beforeCatalogRegistrationForTest = null;
        string second = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.Equal(1, e.PendingRemovalsForTest);

        e.AdoptUnnamedSegments();
        Assert.Equal(0, e.PendingRemovalsForTest);
        Assert.Equal(second, Assert.Single(TraceManifest.Load(dir, NullLogger.Instance).Segments.Values).FilePath);
        e.Dispose();
        Assert.Equal(300L, await SpansCounted(Open(dir)));
    }

    /// <summary>
    /// A MERGE THAT ENDS IN AN EXCEPTION KEEPS THE REMOVAL IT TOOK IN. The second merge takes in the first one's refused
    /// removal, is refused itself, and ends in an exception before it keeps its own (out of memory, here a seam). The
    /// first merge's removal still waits: the tick writes it and adopts the first output, and the next start counts each
    /// span once. Taken out of the list before the write, it was lost, and the catalog named the first merge's sources
    /// for good.
    /// </summary>
    [Fact]
    public async Task A_merge_that_ends_in_an_exception_keeps_the_removal_it_took_in()
    {
        string dir = Dir("fold-throws");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        string first = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.Equal(1, e.PendingRemovalsForTest);

        for (int k = 0; k < 100; k++) Write(e, 201 + (ulong)k, BaseNano + (400 + k) * Ms);
        Flush(e);
        e._compactionStageForTest = static s =>
        {
            if (s == TraceStorageEngine.CompactionStage.Catalogued) throw new InvalidOperationException("injected: the pass ends here");
        };
        e.CompactSmallSegments();
        e._compactionStageForTest           = null;
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(2, e.ColdSegmentsForTest.Length);                            // the pass ended before its swap
        Assert.Equal(1, e.PendingRemovalsForTest);

        e.AdoptUnnamedSegments();
        Assert.Equal(0, e.PendingRemovalsForTest);
        var named = TraceManifest.Load(dir, NullLogger.Instance).Segments.Values.Select(static s => s.FilePath).ToList();
        Assert.Equal(2, named.Count);                                             // the first output and the new segment
        Assert.Contains(first, named);
        e.Dispose();
        Assert.Equal(300L, await SpansCounted(Open(dir)));
    }

    /// <summary>
    /// A REMOVAL KEPT AFTER THE STOP'S TRY IS SAID. A merge is at work when the stop begins, and nothing waits to be
    /// written then: the stop's try has nothing to do, and the door closes with the merge still inside. Its catalog
    /// write is refused there; the removal it keeps is not written — the door is closed — and the stop says so, as it
    /// says a refusal of its own try.
    /// </summary>
    [Fact]
    public async Task A_removal_kept_after_the_stops_try_is_said()
    {
        string dir = Dir("kept-after-stop");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        WriteTwoSources(e);
        string[] sources = Sources(e);
        using var claimed = new ManualResetEventSlim();
        using var go      = new ManualResetEventSlim();
        e._compactionStageForTest = s =>
        {
            if (s != TraceStorageEngine.CompactionStage.Claimed) return;
            claimed.Set();
            go.Wait(TimeSpan.FromSeconds(30));
        };
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        var merge = Task.Run(e.CompactSmallSegments);
        Assert.True(claimed.Wait(TimeSpan.FromSeconds(30)), "the merge did not claim its sources");

        e._onWaitingForHeavyPhases = () => go.Set();   // the door is closed, and the stop waits for the merge
        var stop = Task.Run(e.Dispose);
        await merge.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, e.PendingRemovalsForTest);
        Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                 && l.Message.Contains("before the stop", StringComparison.Ordinal)
                                 && sources.Any(s => l.Message.Contains(Path.GetFileName(s), StringComparison.Ordinal)));
    }

    /// <summary>
    /// A REMOVAL KEPT AS THE STOP BEGINS ITS TRY IS SAID ONCE. One merge's removal waits when the stop begins; another merge
    /// is refused as the stop's try begins, and keeps its own in that one's place. The try takes it in its list, is refused,
    /// and says it; the stop does not say it a second time once the phases have ended.
    /// </summary>
    [Fact]
    public void A_removal_kept_as_the_stops_try_begins_is_said_once()
    {
        string dir = Dir("kept-as-stop-begins");
        var    log = new Lines();
        var    e   = Open(dir, log, load: false);
        WriteTwoSources(e);
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        Assert.Equal(1, e.PendingRemovalsForTest);
        for (int k = 0; k < 100; k++) Write(e, 201 + (ulong)k, BaseNano + (400 + k) * Ms);
        Flush(e);

        e._beforeStopRemovalsForTest   = e.CompactSmallSegments;   // refused too: its removal, kept as the try begins
        e._beforeCatalogRemovalForTest = static () => throw new IOException("injected: still refused");
        e.Dispose();

        Assert.Equal(1, e.PendingRemovalsForTest);
        Assert.Single(log.All, static l => l.Level == MsLogLevel.Warning && l.Message.Contains("before the stop", StringComparison.Ordinal));
    }

    /// <summary>
    /// A NAME LEAVES THE LIST ONLY WHEN THE FILE SYSTEM SAYS ITS FILES ARE GONE — not when it could not look. The tick
    /// deletes a held source once it is let go, but the look at its <c>.trc</c> fails: the name stays listed and on the
    /// retry, and goes on the next try, when the look answers.
    /// </summary>
    [Fact]
    public void A_name_whose_look_fails_stays_listed()
    {
        string dir = Dir("look-fails");
        var    e   = Open(dir, load: false);
        long   now = 0;
        e._clockMsForTest = () => now;
        WriteTwoSources(e);
        string held = Sources(e)[0], name = Path.GetFileName(held);
        e._beforeRetiredDeleteForTest = p => { if (p == held) throw new IOException("held by another program"); };
        e.CompactSmallSegments();
        Assert.Equal(new[] { name }, e.RetiredListedForTest);

        e._beforeRetiredDeleteForTest = null;
        now += 10_000;
        Ameto.Core.FileRefusal.ForTest.Value = (p, a) =>
            a == Ameto.Core.FileRefusal.Access.Look && p == held ? new IOException("injected: the share did not answer") : null;
        try { e.RetryRetiredDeletes(); }
        finally { Ameto.Core.FileRefusal.ForTest.Value = null; }
        Assert.False(File.Exists(held), "the retry did not delete the file");     // gone, and the look could not say so
        Assert.Equal(new[] { name }, e.RetiredListedForTest);
        Assert.Equal(new[] { name }, e.RetiredRetryForTest);

        now += 20_000;
        e.RetryRetiredDeletes();
        Assert.Empty(e.RetiredListedForTest);
        Assert.Empty(e.RetiredRetryForTest);
    }

    // ── What a start lets go of itself ────────────────────────────────────────

    /// <summary>
    /// A SIDECAR OF A DAMAGED SEGMENT THE START COULD NOT DELETE IS LISTED, AND DELETED. The start deletes a segment
    /// whose bytes it refuses, with its sidecars; another program holds the <c>.stats</c>. It stayed beside no
    /// <c>.trc</c> for good — the start lists <c>.trc</c> files only — and is now listed, said, and deleted by the
    /// retry once let go.
    /// </summary>
    [Fact]
    public void A_sidecar_of_a_damaged_segment_the_start_could_not_delete_is_listed_and_deleted()
    {
        string dir = Dir("damaged");
        var    e   = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        string trc = Assert.Single(e.ColdSegmentsForTest).FilePath, stats = Path.ChangeExtension(trc, ".stats");
        Assert.True(File.Exists(stats), "the flush wrote no .stats");
        e.Dispose();
        using (var fs = new FileStream(trc, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(-4, SeekOrigin.End);
            fs.Write([0xDE, 0xAD, 0xBE, 0xEF]);   // the footer's magic: damaged, its header intact
        }

        var  log      = new Lines();
        var  reopened = Open(dir, log, load: false);
        long now      = 0;
        bool refuse   = true;
        reopened._clockMsForTest             = () => now;
        reopened._beforeRetiredDeleteForTest = p => { if (refuse && p == stats) throw new IOException("held by another program"); };
        reopened.LoadColdSegments();

        Assert.False(File.Exists(trc), "the damaged segment was kept");
        Assert.True(File.Exists(stats));
        Assert.Equal(new[] { Path.GetFileName(trc) }, reopened.RetiredListedForTest);
        Assert.Single(log.All, static l => l.Level == MsLogLevel.Warning
                                        && l.Message.Contains("the start, as unreadable", StringComparison.Ordinal));

        refuse = false;
        now   += 10_000;
        reopened.RetryRetiredDeletes();
        Assert.False(File.Exists(stats), "the retry did not delete the sidecar");
        Assert.Empty(reopened.RetiredListedForTest);
    }

    /// <summary>
    /// A SIDECAR THE SET-ASIDE COULD NOT MOVE IS LISTED, AND DELETED FROM THE DATA DIRECTORY ONLY. A merge's source
    /// put back by hand is set aside at the start, while another program holds its <c>.stats</c>: the <c>.trc</c>
    /// goes into <c>redundant/</c>, the <c>.stats</c> stays beside nothing. Its name is listed and said; the retry
    /// deletes the <c>.stats</c> and leaves what was set aside.
    /// </summary>
    [Fact]
    public async Task A_sidecar_the_set_aside_could_not_move_is_listed_and_deleted()
    {
        if (!OperatingSystem.IsWindows()) return;   // a move under a handle that does not share delete is refused on Windows alone

        string dir = Dir("left-beside"), kept = Dir("left-beside-kept");
        var    e   = Open(dir, load: false);
        WriteTwoSources(e);
        string source = Sources(e)[0], name = Path.GetFileName(source), stats = Path.ChangeExtension(source, ".stats");
        string[] files = [.. FilesOf(source)];
        Assert.Contains(stats, files);
        foreach (string f in files) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        e.Dispose();
        foreach (string f in files) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);   // put back by hand

        var  log      = new Lines();
        var  reopened = Open(dir, log, load: false);
        long now      = 0;
        reopened._clockMsForTest = () => now;
        using (new FileStream(stats, FileMode.Open, FileAccess.Read, FileShare.Read))         // a move needs delete
            reopened.LoadColdSegments();

        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName, name);
        Assert.True(File.Exists(aside), "the .trc was not set aside");
        Assert.True(File.Exists(stats));
        Assert.Equal(new[] { name }, reopened.RetiredListedForTest);
        Assert.Single(log.All, static l => l.Level == MsLogLevel.Warning
                                        && l.Message.Contains("could not be moved with it", StringComparison.Ordinal));
        Assert.Equal(200L, await SpansCounted(reopened));

        now += 10_000;
        reopened.RetryRetiredDeletes();
        Assert.False(File.Exists(stats), "the retry did not delete the sidecar left beside");
        Assert.True(File.Exists(aside), "the retry deleted what was set aside");
        Assert.Empty(reopened.RetiredListedForTest);
    }

    /// <summary>
    /// A SIDECAR IN <c>redundant/</c> GOES ONLY WHEN ITS <c>.trc</c> IS IN NEITHER PLACE. Retention deletes the sidecar
    /// whose <c>.trc</c> is "nowhere" — what a refused delete of a set-aside segment leaves, undatable, read by
    /// nothing — and keeps one whose <c>.trc</c> is "aside" beside it or "in place" in the data directory, where a
    /// set-aside may still be under way for it. A look at either place that fails — "unseen aside", "unseen in place" —
    /// keeps it too: gone is only what the file system says is gone.
    /// </summary>
    [Theory]
    [InlineData("nowhere",         false)]
    [InlineData("aside",           true)]
    [InlineData("in place",        true)]
    [InlineData("unseen aside",    true)]
    [InlineData("unseen in place", true)]
    public async Task A_sidecar_in_redundant_goes_only_when_its_trc_is_in_neither_place(string trcIs, bool kept)
    {
        string dir   = Dir("orphan-" + trcIs.Replace(' ', '-'));
        var    e     = Open(dir);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Directory.CreateDirectory(aside);
        const string Stem = "spans-1-2-3-0badc0de";
        string sidecar = Path.Combine(aside, Stem + ".stats");
        File.WriteAllBytes(sidecar, [1, 2, 3]);
        if (trcIs == "aside")    File.WriteAllBytes(Path.Combine(aside, Stem + ".trc"), [1, 2, 3]);   // undated: kept
        if (trcIs == "in place") File.WriteAllBytes(Path.Combine(dir,   Stem + ".trc"), [1, 2, 3]);   // after the load: not read
        string? unseen = trcIs switch
        {
            "unseen aside"    => Path.Combine(aside, Stem + ".trc"),
            "unseen in place" => Path.Combine(dir,   Stem + ".trc"),
            _                 => null,
        };
        if (unseen is not null)
            Ameto.Core.FileRefusal.ForTest.Value = (p, a) =>
                a == Ameto.Core.FileRefusal.Access.Look && p == unseen ? new IOException("injected: the share did not answer") : null;

        try { await e.PruneAsync(TimeSpan.FromDays(1)); }
        finally { Ameto.Core.FileRefusal.ForTest.Value = null; }
        Assert.Equal(kept, File.Exists(sidecar));
    }

    // ── The manifest's list ────────────────────────────────────────────────────

    /// <summary>
    /// THE LIST SURVIVES A RESTART, AND A NAME LEAVES IT ONLY WHEN TAKEN OFF. Retention's and a merge's names are
    /// written in the generation that takes their segments out; taking off a name the list does not hold writes
    /// nothing.
    /// </summary>
    [Fact]
    public void The_list_survives_a_restart_and_a_name_leaves_only_when_taken_off()
    {
        string dir = Dir("manifest");
        var m = TraceManifest.Load(dir, NullLogger.Instance);
        ulong a = m.AllocateSegmentId(), b = m.AllocateSegmentId();
        m.AddSegment(new TraceSegmentEntry(a, "a.trc", 1, 2, 10));
        m.AddSegment(new TraceSegmentEntry(b, "b.trc", 1, 2, 10));

        m.RemoveSegments([a], ["spans-a.trc"]);
        ulong c = m.AllocateSegmentId();
        m.ReplaceSegments([b], new TraceSegmentEntry(c, "c.trc", 1, 2, 20), null, ["spans-b.trc"]);
        var reopened = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(new[] { "spans-a.trc", "spans-b.trc" }, reopened.Retired.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { c }, reopened.Segments.Keys);

        ulong generation = reopened.Generation;
        reopened.ForgetRetired(["spans-x.trc"]);
        Assert.Equal(generation, reopened.Generation);                         // nothing to take off: nothing written
        reopened.ForgetRetired(["spans-a.trc", "spans-x.trc"]);
        Assert.Equal(new[] { "spans-b.trc" }, TraceManifest.Load(dir, NullLogger.Instance).Retired);

        m.RemoveSegments([], ["spans-d.trc"]);                                 // no segment, still a write
        Assert.Contains("spans-d.trc", TraceManifest.Load(dir, NullLogger.Instance).Retired);
    }

    /// <summary>
    /// A MANIFEST WRITTEN BEFORE THE LIST EXISTED loads whole, with an empty list: the file as such a build writes
    /// it — nothing after the coverage — keeps its segments and its coverage, and the next write adds the section.
    /// </summary>
    [Fact]
    public void A_manifest_written_before_the_list_loads_with_an_empty_one()
    {
        string dir = Dir("older");
        var m = TraceManifest.Load(dir, NullLogger.Instance);
        ulong a = m.AllocateSegmentId();
        m.AddSegment(new TraceSegmentEntry(a, "a.trc", 1, 2, 10), new TraceIndexRun(1, "a.tix", 1, 9, 5, [a]));
        string path = Path.Combine(dir, TraceManifest.FileName);
        byte[] raw  = File.ReadAllBytes(path);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(raw.Length - 8)));   // the empty list's count
        File.WriteAllBytes(path, Checksummed([.. raw.AsSpan(0, raw.Length - 8), .. new byte[4]]));

        var older = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(new[] { a }, older.Segments.Keys);
        Assert.True(older.IsCovered(a));
        Assert.Empty(older.Retired);
        older.RemoveSegments([], ["spans-a.trc"]);
        Assert.Equal(new[] { "spans-a.trc" }, TraceManifest.Load(dir, NullLogger.Instance).Retired);
    }

    /// <summary>
    /// A NAME A START MAY NOT DELETE IS NEVER LISTED: only a segment's own file name, a <c>.trc</c> with no directory,
    /// drive or stream in it. Anything else could reach the manifest, the span log or a file outside the directory.
    /// </summary>
    [Theory]
    [InlineData("spans-1-2-3-0badc0de.trc", true)]
    [InlineData("SPANS.TRC",                true)]
    [InlineData("traces.manifest",          false)]
    [InlineData("spans.wal",                false)]
    [InlineData("x.stats",                  false)]
    [InlineData(".trc",                     false)]
    [InlineData("../x.trc",                 false)]
    [InlineData("..\\x.trc",                false)]
    [InlineData("redundant/x.trc",          false)]
    [InlineData("C:x.trc",                  false)]
    [InlineData("x.trc:stream.trc",         false)]
    public void A_name_a_start_may_not_delete_is_never_listed(string name, bool listed)
    {
        Assert.Equal(listed, TraceManifest.IsRetirableName(name));
        var m = TraceManifest.Load(Dir("names-" + Guid.NewGuid().ToString("N")[..8]), NullLogger.Instance);
        m.RemoveSegments([], [name]);
        Assert.Equal(listed, m.IsRetired(name));
    }

    /// <summary>
    /// A NAME IN THE FILE THAT A START MAY NOT DELETE IS DROPPED ON LOAD, not trusted — the checksum passes, as
    /// damage it missed or a bug would leave it — and the other names, the segments and the coverage load as written.
    /// </summary>
    [Fact]
    public void A_name_in_the_file_a_start_may_not_delete_is_dropped_on_load()
    {
        string dir = Dir("bad-name");
        var m = TraceManifest.Load(dir, NullLogger.Instance);
        ulong a = m.AllocateSegmentId();
        m.AddSegment(new TraceSegmentEntry(a, "a.trc", 1, 2, 10));
        m.RemoveSegments([], ["abcdefghij.trc", "spans-kept.trc"]);

        string path = Path.Combine(dir, TraceManifest.FileName);
        byte[] raw  = File.ReadAllBytes(path);
        byte[] good = Encoding.UTF8.GetBytes("abcdefghij.trc"), bad = Encoding.UTF8.GetBytes("..\\..\\..\\x.trc");
        Assert.Equal(good.Length, bad.Length);
        int at = raw.AsSpan().IndexOf(good);
        Assert.True(at > 0);
        bad.CopyTo(raw, at);
        File.WriteAllBytes(path, Checksummed(raw));

        var reopened = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Equal(new[] { "spans-kept.trc" }, reopened.Retired);
        Assert.Equal(new[] { a }, reopened.Segments.Keys);
    }

    /// <summary>
    /// A COUNT PAST THE BYTES LEFT is damage like any other section's: the manifest is not believed — an empty
    /// catalog, and nothing reserved for the count it claims.
    /// </summary>
    [Fact]
    public void A_list_count_past_the_bytes_left_is_damage()
    {
        string dir = Dir("count");
        var m = TraceManifest.Load(dir, NullLogger.Instance);
        m.AddSegment(new TraceSegmentEntry(m.AllocateSegmentId(), "a.trc", 1, 2, 10));
        m.RemoveSegments([], ["abcdefghij.trc"]);
        string path = Path.Combine(dir, TraceManifest.FileName);
        byte[] raw  = File.ReadAllBytes(path);
        int    at   = raw.Length - 4 - (4 + 2 + 14);                          // the count, before one name and the checksum
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(at)));
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(at), int.MaxValue);
        File.WriteAllBytes(path, Checksummed(raw));

        var reopened = TraceManifest.Load(dir, NullLogger.Instance);
        Assert.Empty(reopened.Segments);
        Assert.Empty(reopened.Retired);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private TraceStorageEngine Open(string dir, Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>? log = null, bool load = true)
    {
        var e = new TraceStorageEngine(dir, log ?? NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        if (load) e.LoadColdSegments();
        return e;
    }

    private static TraceIndexBackfillWorker Worker(TraceStorageEngine e, TimeSpan idlePause)
    {
        var pace = new TraceWorkerPacing(StartDelay: TimeSpan.Zero, IdlePause: idlePause,
                                         EagerPause: TimeSpan.FromMilliseconds(100), Quiet: TimeSpan.FromMinutes(5),
                                         DeferredMin: TimeSpan.FromSeconds(1), DeferredMax: TimeSpan.FromMinutes(5));
        return new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Idle) { Pacing = pace }, NullLogger<TraceIndexBackfillWorker>.Instance);
    }

    /// <summary>The worker's tick count once it has stopped moving for half a second: it is asleep.</summary>
    private static int Settled(TraceIndexBackfillWorker worker)
    {
        int seen = worker.TicksForTest;
        for (int calm = 0; calm < 5; )
        {
            Thread.Sleep(100);
            int now = worker.TicksForTest;
            if (now == seen) calm++;
            else { seen = now; calm = 0; }
        }
        return seen;
    }

    /// <summary>Two sources one merge takes: a hundred spans each, two hundred milliseconds apart, one trace a span.</summary>
    private static void WriteTwoSources(TraceStorageEngine e)
    {
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        for (int k = 0; k < 100; k++) Write(e, 101 + (ulong)k, BaseNano + (200 + k) * Ms);
        Flush(e);
    }

    private static string[] Sources(TraceStorageEngine e) =>
        [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];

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

    private static readonly string[] Extensions = [".trc", ".stats", ".svcgraph", ".tracesum", ".tix"];

    /// <summary>A segment's <c>.trc</c> and each sidecar it has.</summary>
    private static IEnumerable<string> FilesOf(string trc) => AllFilesOf(trc).Where(File.Exists);

    /// <summary>A segment's <c>.trc</c> and each sidecar it may have, there or not.</summary>
    private static IEnumerable<string> AllFilesOf(string trc) => Extensions.Select(ext => Path.ChangeExtension(trc, ext));

    /// <summary><paramref name="raw"/> with its last four bytes the checksum of the rest, as the manifest writes it.</summary>
    private static byte[] Checksummed(byte[] raw)
    {
        uint crc = Ameto.Core.Crc32c.Append(0, raw.AsSpan(0, raw.Length - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(raw.Length - 4), crc);
        return raw;
    }

    /// <summary>
    /// The spans the window statistics count over the whole window — read once, every sidecar the read queued
    /// rebuilt, and read again.
    /// </summary>
    private static async Task<long> SpansCounted(TraceStorageEngine e)
    {
        await e.GetWindowStatsAsync(From, To);
        while (e.RebuildNextStatsSidecar()) { }
        var read = await e.GetWindowStatsAsync(From, To);
        Assert.False(read.Unreadable);
        return read.Services.Sum(static s => (long)s.SpanCount);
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
