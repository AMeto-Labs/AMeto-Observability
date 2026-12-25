using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// Monitors system-wide RAM utilisation and flushes the hot tier when the
/// configured <see cref="ServerOptions.RamTargetPercent"/> threshold is exceeded.
///
/// Behaviour:
/// - Polls every <see cref="_checkInterval"/> (30 s by default).
/// - Uses <see cref="GC.GetGCMemoryInfo"/> to obtain the OS-level memory load
///   without taking a P/Invoke dependency.
/// - After a flush the service backs off for <see cref="_cooldown"/> (5 min)
///   to avoid continuous thrashing when pressure is sustained.
/// </summary>
public sealed class RamPressureService : BackgroundService
{
    private readonly StorageEngine                  _storage;
    private readonly ServerOptions                  _options;
    private readonly ProcessCpuSampler              _cpu;
    private readonly ILogger<RamPressureService>    _logger;

    private static readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _cooldown       = TimeSpan.FromMinutes(5);

    public RamPressureService(
        StorageEngine               storage,
        ServerOptions               options,
        ProcessCpuSampler           cpu,
        ILogger<RamPressureService> logger)
    {
        _storage = storage;
        _options = options;
        _cpu     = cpu;
        _logger  = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the process a moment to settle before we start monitoring.
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        DateTimeOffset lastFlush = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int pct = GetSystemRamPercent(out bool scopedToThisProcess);

                // Memory attribution snapshot — lets us split process RSS into
                // managed heap vs. native hot tier from the journal without
                // hitting the authorized /api/diagnostics endpoint.
                var gc = GC.GetGCMemoryInfo();
                const long MB = 1024 * 1024;

                // This tick is the ONLY place the CPU interval is closed, so the figure below
                // and the one /api/diagnostics reports come from the same 30 s window. Sampled
                // here rather than in the endpoint because a percentage needs two reads, and a
                // dashboard poll re-sampling on its own would cut this window short.
                double cpuPct = _cpu.Sample();

                // gc_pause is the time the GC has had every thread stopped since the process started
                // (GC.GetTotalPauseDuration), cumulative — the counter /api/diagnostics reports as
                // gcPauseTotalMs, in whole milliseconds here where the endpoint keeps a tenth, so the
                // two may differ by under 1 ms. Differenced between two lines it is what the collections
                // of that half-minute cost, which is how the shape a merge or a rollup asks for (#141)
                // shows on a stand without a GC trace.
                _logger.LogInformation(
                    "MEM ws={WS}MB gc_heap={Heap}MB gc_committed={Committed}MB gc_frag={Frag}MB gc_pause={Pause}ms hot_tier={Hot}MB mode={Mode} sys_ram={Pct}% cpu={Cpu}% ({Cores} cores)",
                    Environment.WorkingSet      / MB,
                    gc.HeapSizeBytes            / MB,
                    gc.TotalCommittedBytes      / MB,
                    gc.FragmentedBytes          / MB,
                    (long)GC.GetTotalPauseDuration().TotalMilliseconds,
                    _storage.HotTierAllocatedBytes / MB,
                    System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation",
                    pct,
                    cpuPct < 0 ? 0 : Math.Round(cpuPct, 1),
                    _cpu.Cores);

                if (pct > _options.RamTargetPercent)
                {
                    // Only act if flushing would actually free something. GetSystemRamPercent
                    // falls back to HOST memory load whenever there is no cgroup limit — which
                    // is always on Windows and on any container started without --memory. A
                    // busy host therefore kept this branch permanently true, and the server
                    // would flush its tier, force a blocking compacting gen2 and empty its
                    // working set every cooldown forever, no matter how little it held: a
                    // self-inflicted CPU-and-RSS sawtooth caused entirely by OTHER processes.
                    // Of what the shedders hold, the off-heap part only, deliberately:
                    // gc.HeapSizeBytes already counts the managed part (the metric engine's hot
                    // points), so adding their total would count it twice. An off-heap part is
                    // invisible to every managed instrument in this method. No shedder holds one
                    // today; the term stays for the one that will.
                    long offHeap     = _storage.HotTierAllocatedBytes + MemoryShedRegistry.ShedableNativeBytes;
                    long reclaimable = offHeap + gc.HeapSizeBytes;
                    long floor          = Math.Max(64L * 1024 * 1024, _options.HotTier.MaxSizeBytes);

                    // A tier's worth of reclaimable memory is necessary but nowhere near
                    // sufficient on a host-wide reading: this server's managed heap alone
                    // clears a 64 MB floor almost from startup, so that test passes even when
                    // the process holds a rounding error of the machine's RAM and the flush is
                    // pure waste. When the number we are reacting to describes the WHOLE host,
                    // also require that giving our memory back would move it by at least one
                    // percentage point. Under a cgroup limit the reading is genuinely about
                    // this container, so the floor alone governs.
                    long hostTotal = gc.TotalAvailableMemoryBytes;
                    long needed    = scopedToThisProcess || hostTotal <= 0
                        ? floor
                        : Math.Max(floor, hostTotal / 100);

                    if (reclaimable < needed)
                    {
                        _logger.LogDebug(
                            "RAM pressure at {Pct}% ({Scope}) but only {Reclaimable} MB is reclaimable here " +
                            "(need {Needed} MB to be worth a flush) — the pressure is not ours; skipping.",
                            pct, scopedToThisProcess ? "our own limit" : "whole host",
                            reclaimable / MB, needed / MB);
                    }
                    else if (DateTimeOffset.UtcNow - lastFlush >= _cooldown)
                    {
                        // Shed FIRST: what the registered holders drop (MemoryShedRegistry — the
                        // metric engine's hot tier, in an assembly this one cannot reference) is
                        // garbage before the collection below runs.
                        long shed = MemoryShedRegistry.Shed();

                        _logger.LogWarning(
                            "RAM pressure: system memory at {Pct}% (target {Target}%), " +
                            "{Reclaimable} MB reclaimable ({Native} MB of it off-heap). " +
                            "Shed {Shed} MB held elsewhere in the process; flushing hot tier to release memory.",
                            pct, _options.RamTargetPercent, reclaimable / MB, offHeap / MB, shed / MB);

                        await _storage.FlushHotTierAsync(stoppingToken);

                        // The process's one AGGRESSIVE collection (#141, #144): a blocking
                        // compacting gen2 that also decommits what it frees, then the freed
                        // resident pages go back to the OS (Windows working set, Linux
                        // arenas). The maintenance passes — the log merge and the metric
                        // rollup — ask the gate for a BACKGROUND gen2 instead, and a background
                        // request never stands in this call's way: an aggressive request yields
                        // only to a recent aggressive collection, and this loop is the only one
                        // that asks for it, at least a cooldown apart. So the 30 s interval
                        // skips nothing today. What going through the gate still does is stamp
                        // the aggressive slot, so a merge or a rollup finishing within the next
                        // two minutes skips its own request (nothing left for it to reclaim),
                        // and keep a second aggressive caller, should one ever appear, from
                        // stacking a stop-the-world onto this one. If it ever does skip, this
                        // cycle still spends its full cooldown below — accepted: the expensive
                        // relief (the flush) has already happened, and right after an
                        // aggressive compaction there is nothing left to return, so the trim is
                        // skipped with it.
                        if (AggressiveGcGate.TryCollect(TimeSpan.FromSeconds(30)))
                            WorkingSetTrimmer.TryTrim();

                        lastFlush = DateTimeOffset.UtcNow;
                    }
                }

                // Per-cycle upkeep: return free()'d allocator arenas to the OS so
                // the RSS doesn't drift upward between flushes. Linux-only —
                // Windows manages its own working set and is trimmed only under
                // real pressure above (emptying it every 30 s just churns pages).
                WorkingSetTrimmer.TrimAllocator();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RAM pressure check failed");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Returns current memory utilisation as a percentage (0–100) of the
    /// effective limit. When running under a cgroup memory limit (i.e. in a
    /// container) it reports <c>(memory.current − reclaimable page cache) / memory.max</c>,
    /// so memory-mapped cold segments — which the kernel evicts before OOM — do
    /// not inflate the reading.
    ///
    /// <para>CAVEAT: the cgroup files are Linux-only AND require a finite limit, so on
    /// Windows, on bare metal, and in any container started without <c>--memory</c> /
    /// <c>mem_limit</c>, this falls through to <see cref="GC.GetGCMemoryInfo"/> and reports
    /// the load of the WHOLE MACHINE — including every unrelated process. Callers must not
    /// treat a high reading as evidence that this process is responsible; see the
    /// reclaimable-memory guard in <see cref="ExecuteAsync"/>.</para>
    ///
    /// <para>Unless <c>config.yml</c> gives this process a memory limit (<see cref="ProcessLimits"/>):
    /// then it is this process's own resident private memory against that limit, on every platform.</para>
    /// </summary>
    public static int GetSystemRamPercent() => GetSystemRamPercent(out _);

    /// <inheritdoc cref="GetSystemRamPercent()"/>
    /// <param name="scopedToThisProcess">
    /// <c>true</c> when the figure came from a cgroup limit, or from the one in <c>config.yml</c>,
    /// and therefore describes OUR usage against our own ceiling — pressure this process can relieve.
    /// <c>false</c> when it fell back to whole-machine load, where a high reading may be
    /// entirely someone else's doing. Callers that take corrective action must branch on
    /// this; callers that merely display the number (diagnostics) can ignore it.
    /// </param>
    public static int GetSystemRamPercent(out bool scopedToThisProcess)
    {
        bool cgroup = TryGetCgroupMemoryPercent(out int pct);
        if (ProcessLimits.MemoryBytes is > 0 and var limit)
        {
            // Under both, the nearer ceiling is the one to answer to.
            int own = (int)Math.Round(ProcessMemoryInfo.ResidentPrivateBytes * 100.0 / limit);
            scopedToThisProcess = true;
            return cgroup ? Math.Max(pct, own) : own;
        }
        if (cgroup)
        {
            scopedToThisProcess = true;
            return pct;
        }

        // Fallback: GC's view of physical memory (host RAM when uncontained).
        scopedToThisProcess = false;
        var info  = GC.GetGCMemoryInfo();
        long total = info.TotalAvailableMemoryBytes;
        if (total <= 0) return 0;
        long used = info.MemoryLoadBytes;
        return (int)Math.Round(used * 100.0 / total);
    }

    /// <summary>
    /// Reads the cgroup (v2, then v1) memory limit and current usage, subtracting
    /// reclaimable file-backed cache so the percentage reflects pressure the
    /// engine can actually relieve (anon heap + hot tier), not mmap'd segments.
    /// Returns false when no finite limit is configured. Off the hot path (30 s poll).
    /// </summary>
    private static bool TryGetCgroupMemoryPercent(out int pct)
    {
        pct = 0;
        try
        {
            // ── cgroup v2 (unified hierarchy) ───────────────────────────────
            const string v2 = "/sys/fs/cgroup";
            if (File.Exists($"{v2}/memory.max") && File.Exists($"{v2}/memory.current"))
            {
                string maxRaw = File.ReadAllText($"{v2}/memory.max").Trim();
                if (maxRaw == "max") return false;                       // no limit set
                if (!long.TryParse(maxRaw, out long max) || max <= 0) return false;
                if (!long.TryParse(File.ReadAllText($"{v2}/memory.current").Trim(), out long cur))
                    return false;

                long cache = ReadReclaimableCache($"{v2}/memory.stat");
                pct = Percent(cur - cache, max);
                return true;
            }

            // ── cgroup v1 (legacy memory controller) ────────────────────────
            const string v1 = "/sys/fs/cgroup/memory";
            if (File.Exists($"{v1}/memory.limit_in_bytes") && File.Exists($"{v1}/memory.usage_in_bytes"))
            {
                if (!long.TryParse(File.ReadAllText($"{v1}/memory.limit_in_bytes").Trim(), out long limit)
                    || limit <= 0 || limit > (1L << 62))                 // huge sentinel == unlimited
                    return false;
                if (!long.TryParse(File.ReadAllText($"{v1}/memory.usage_in_bytes").Trim(), out long usage))
                    return false;

                long cache = ReadReclaimableCache($"{v1}/memory.stat");
                pct = Percent(usage - cache, limit);
                return true;
            }
        }
        catch { /* unreadable/inaccessible — use the GC fallback */ }
        return false;

        static int Percent(long used, long total)
        {
            if (used < 0) used = 0;
            return total <= 0 ? 0 : (int)Math.Round(used * 100.0 / total);
        }
    }

    /// <summary>
    /// Sums reclaimable file-backed page cache (active_file + inactive_file)
    /// from a cgroup <c>memory.stat</c>. Common to v1 and v2 (both expose these keys).
    /// </summary>
    private static long ReadReclaimableCache(string statPath)
    {
        long sum = 0;
        foreach (var line in File.ReadLines(statPath))
        {
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            ReadOnlySpan<char> key = line.AsSpan(0, sp);
            if ((key.SequenceEqual("active_file") || key.SequenceEqual("inactive_file"))
                && long.TryParse(line.AsSpan(sp + 1).Trim(), out long v))
                sum += v;
        }
        return sum;
    }
}
