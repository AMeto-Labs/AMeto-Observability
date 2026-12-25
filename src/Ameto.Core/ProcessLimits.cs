using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ameto.Core;

/// <summary>
/// The processors and the memory THIS process may use, as set in <c>config.yml</c>
/// (<see cref="LimitsOptions"/>) — what <c>--cpus</c> and <c>--memory</c> are to a container, for a
/// server installed as a Windows service or a systemd unit, which has nobody else to say it.
///
/// <para><b>Why inside the process.</b> The runtime reads its own limits once, before a line of our
/// code runs, from the environment and the operating system — never from <c>config.yml</c>. So a
/// setting there has to be applied to a process that is already up, and both halves can be:</para>
/// <list type="bullet">
/// <item><b>Processors</b> — the process is bound to that many of the logical processors it may
/// already run on, the lowest-numbered ones: the affinity mask on Windows, every thread's mask on
/// Linux. Threads started later inherit it. Binding, not a rate cap: a Windows job object's hard cap
/// holds the same number of cores, but stops the WHOLE process for the rest of its interval when it
/// is reached — 230 to 420 ms measured, live tail and ingest with it.</item>
/// <item><b>Memory</b> — the managed heap gets a hard limit of 75 % of the figure, the share the
/// runtime itself takes of a container's limit, and <see cref="MemoryBudgets"/> takes the native
/// shares of the figure, so the server sizes itself as it does in a container of that size. On
/// Windows the working set is capped at the figure as well, by the operating system. On Linux an
/// unprivileged process cannot set such a cap for itself: there the figure is what the server keeps
/// itself to, and <c>MemoryMax=</c> in the unit is what the kernel would enforce.</item>
/// </list>
///
/// <para><b>Call <see cref="Apply"/> before anything reads a budget or a width.</b> The ceilings are
/// startup decisions, many of them static fields, so one read earlier keeps the machine's
/// figure for the life of the process.</para>
/// </summary>
public static class ProcessLimits
{
    /// <summary>
    /// The smallest memory limit taken, in MB. The budgets are shares with floors under them, and
    /// 512 MB is the smallest size the server is load-tested at. A smaller figure is raised to this,
    /// with a warning.
    /// </summary>
    public const int MinMemoryMB = 512;

    private const long MB = 1024 * 1024;

    /// <summary>
    /// Logical processors this server sizes its concurrency by. Use it wherever
    /// <see cref="Environment.ProcessorCount"/> would be: the runtime settles that one at startup and
    /// goes on reporting the machine's figure after the process has been bound to fewer.
    /// </summary>
    public static int ProcessorCount { get; private set; } = Environment.ProcessorCount;

    /// <summary>The configured memory limit in bytes; 0 when there is none.</summary>
    public static long MemoryBytes { get; private set; }

    /// <summary>The managed heap's share of a memory limit: 75 %, as the runtime takes of a container's.</summary>
    public static long HeapBytesOf(long memoryBytes) => memoryBytes / 4 * 3;

    /// <summary>What <see cref="Apply"/> did, for the startup log, which does not exist yet when it runs.</summary>
    /// <param name="Summary">One line naming both limits in effect, or that there are none.</param>
    /// <param name="Warnings">What was asked for and not done as asked. Empty when all is well.</param>
    public sealed record Outcome(string Summary, IReadOnlyList<string> Warnings);

    /// <summary>
    /// Applies the configured limits to this process. Never throws: a limit that cannot be applied
    /// is a warning and a server that runs without it, not a server that collects no logs.
    /// </summary>
    /// <param name="options">The <c>Ameto:Limits</c> section.</param>
    /// <param name="inContainer">
    /// True in a container, where both settings are ignored: the container has limits of its own,
    /// which the runtime has already read, and a second set under them would only disagree.
    /// </param>
    public static Outcome Apply(LimitsOptions options, bool inContainer)
    {
        var warnings = new List<string>();

        if (inContainer)
        {
            if (options.CpuCores != 0 || options.MemoryMB != 0)
                warnings.Add("Ameto:Limits is ignored in a container. Limit the container instead: "
                           + "--cpus and --memory, or cpus and mem_limit in a compose file.");
            return new Outcome("set by the container", warnings);
        }

        string cpu    = ApplyProcessors(options.CpuCores, warnings);
        string memory = ApplyMemory(options.MemoryMB, warnings);
        return new Outcome($"{cpu}; {memory}", warnings);
    }

    // ── Processors ────────────────────────────────────────────────────────────

    private static string ApplyProcessors(int cores, List<string> warnings)
    {
        int available = Environment.ProcessorCount;

        if (cores < 0)
            warnings.Add(Invariant($"Ameto:Limits:CpuCores is {cores}: a number of logical processors is expected, or 0 for no limit. No limit is applied."));
        if (cores <= 0)
            return Invariant($"processors: no limit ({available} available)");
        if (cores >= available)
            return Invariant($"processors: no limit (CpuCores is {cores}, {available} available)");

        // The server's own widths follow the setting whatever the operating system says below: fewer
        // workers is most of what the limit is for.
        ProcessorCount = cores;
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Min(workers, cores), Math.Min(io, cores));

        string? refused = BindToProcessors(cores);
        if (refused is not null)
            warnings.Add(Invariant($"Ameto:Limits:CpuCores is {cores}, but the process could not be bound to that many processors ({refused}). ")
                       + "The server sizes its work for them, which is not a hard limit.");

        return Invariant($"processors: {cores} of {available}");
    }

    /// <summary>Binds the process to <paramref name="cores"/> of its processors. Null on success, else the reason.</summary>
    private static string? BindToProcessors(int cores)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return BindOnWindows(cores);
            if (OperatingSystem.IsLinux())   return BindOnLinux(cores);
            return "not supported on this operating system";
        }
        catch (Exception ex) { return ex.Message; }
    }

    [SupportedOSPlatform("windows")]
    private static string? BindOnWindows(int cores)
    {
        using var self = Process.GetCurrentProcess();

        // A mask holds one processor group, 64 processors. For a process that spans several, Windows
        // answers zero or, from 11 and Server 2022 on, the mask of its main group alone.
        Span<ulong> mask = [(nuint)self.ProcessorAffinity];
        if (mask[0] == 0) return "it spans more than one processor group";

        int named = BitOperations.PopCount(mask[0]);
        if (KeepLowest(mask, cores)) self.ProcessorAffinity = (nint)(nuint)mask[0];
        // Nothing to narrow in a mask that leaves processors out: the ones it leaves out stay in use.
        else if (named < Environment.ProcessorCount && named < cores)
            return Invariant($"an affinity mask reaches {named} of its processors, one processor group");
        return null;
    }

    [SupportedOSPlatform("linux")]
    private static unsafe string? BindOnLinux(int cores)
    {
        // 8192 processors, the most a kernel is built for. A shorter buffer is refused by a kernel
        // that knows more processors than it can hold; the rest of a longer one is ignored.
        const int Words = 128;
        ulong* mask = stackalloc ulong[Words];
        nuint  size = Words * sizeof(ulong);
        new Span<ulong>(mask, Words).Clear();

        if (sched_getaffinity(0, size, mask) != 0)
            return new Win32Exception(Marshal.GetLastPInvokeError()).Message;
        if (!KeepLowest(new Span<ulong>(mask, Words), cores)) return null;

        // The mask belongs to a THREAD, and a new thread takes its creator's: every thread that is
        // already here has to be told. Until a pass finds no thread the last one had not, because
        // one not told yet may have started another meanwhile. The bound is for a process that starts
        // threads without a pause: after a pass or two they are all children of threads told already.
        const int MostPasses = 32;
        var  told  = new HashSet<int>();
        bool found = true;
        for (int pass = 0; found && pass < MostPasses; pass++)
        {
            found = false;
            foreach (string path in Directory.EnumerateDirectories("/proc/self/task"))
            {
                if (!int.TryParse(Path.GetFileName(path.AsSpan()), NumberStyles.None, CultureInfo.InvariantCulture, out int thread)
                    || !told.Add(thread)) continue;
                found = true;

                const int NoSuchThread = 3;    // ESRCH: it ended between the listing and the call
                if (sched_setaffinity(thread, size, mask) != 0 && Marshal.GetLastPInvokeError() is var error && error != NoSuchThread)
                    return new Win32Exception(error).Message;
            }
        }
        return null;
    }

    /// <summary>
    /// Clears every set bit of <paramref name="mask"/> past the first <paramref name="keep"/>, lowest
    /// first. False when there were no more than that, so there is nothing to change.
    ///
    /// <para>The lowest, because that is what <c>taskset -c 0-3</c> would be and what an operator
    /// expects to see. Of the bits already set, so a mask narrowed from outside
    /// (<c>CPUAffinity=</c> in the unit) is only ever narrowed further.</para>
    /// </summary>
    internal static bool KeepLowest(Span<ulong> mask, int keep)
    {
        bool changed = false;
        for (int i = 0; i < mask.Length; i++)
        {
            ulong rest = mask[i], kept = 0;
            for (; rest != 0 && keep > 0; keep--)
            {
                kept |= rest & (~rest + 1);
                rest &= rest - 1;
            }
            changed |= rest != 0;
            mask[i]  = kept;
        }
        return changed;
    }

    // ── Memory ────────────────────────────────────────────────────────────────

    private static string ApplyMemory(int megabytes, List<string> warnings)
    {
        if (megabytes < 0)
            warnings.Add(Invariant($"Ameto:Limits:MemoryMB is {megabytes}: a number of megabytes is expected, or 0 for no limit. No limit is applied."));
        if (megabytes <= 0)
            return "memory: no limit";

        if (megabytes < MinMemoryMB)
        {
            warnings.Add(Invariant($"Ameto:Limits:MemoryMB is {megabytes}, less than the {MinMemoryMB} MB the server needs to work: {MinMemoryMB} is used. The figure is in megabytes, so 2 GB is 2048."));
            megabytes = MinMemoryMB;
        }

        long limit   = megabytes * MB;
        long machine = MemoryBudgets.Current().PhysicalLimitBytes;
        if (machine > 0 && limit >= machine)
            return Invariant($"memory: no limit (MemoryMB is {megabytes}, {machine / MB} MB available)");

        // From here on the budgets, the pressure loop and the pools answer to the limit, whichever of
        // the two caps below the platform accepts.
        MemoryBytes = limit;
        long heap = HeapBytesOf(limit);

        string? heapRefused = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > heap ? LimitHeap(heap) : null;
        if (heapRefused is not null)
            warnings.Add(Invariant($"Ameto:Limits:MemoryMB is {megabytes}, but the managed heap could not be limited to {heap / MB} MB ({heapRefused}). ")
                       + "The server sizes its buffers for the limit, which is not a hard one.");

        if (OperatingSystem.IsWindows() && CapWorkingSet(limit) is { } capRefused)
            warnings.Add(Invariant($"Ameto:Limits:MemoryMB is {megabytes}, but Windows did not cap the working set at it ({capRefused})."));

        // The limit in effect, which a lower DOTNET_GCHeapHardLimit or MemoryMax= may have set.
        return heapRefused is null
            ? Invariant($"memory: {megabytes} MB (managed heap: {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / MB} MB)")
            : Invariant($"memory: {megabytes} MB");
    }

    /// <summary>Gives the running garbage collector a hard limit. Null on success, else the reason.</summary>
    private static string? LimitHeap(long heapBytes)
    {
        const string Key = "GCHeapHardLimit";
        try
        {
            AppContext.SetData(Key, (ulong)heapBytes);
            GC.RefreshMemoryLimit();
        }
        catch (Exception ex)
        {
            AppContext.SetData(Key, null);
            return ex.Message;
        }

        // Asked, not assumed: a 32-bit runtime takes the call and changes nothing.
        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= heapBytes
            ? null
            : Environment.Is64BitProcess ? "the runtime did not take the limit" : "a 32-bit runtime has no such limit";
    }

    /// <summary>
    /// Caps the physical memory Windows lets this process keep. Pages over the cap leave for the
    /// standby list or the page file, so reaching it costs time and never an allocation — where a job
    /// object's memory limit fails the allocation instead. <c>WorkingSetTrimmer</c> empties the
    /// working set without lifting the cap. Null on success, else the reason.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string? CapWorkingSet(long bytes)
    {
        const uint HardMinDisable = 0x2, HardMaxEnable = 0x4;
        try
        {
            // The minimum is not a reservation here; it only has to be a valid one below the maximum.
            return SetProcessWorkingSetSizeEx(-1, (nint)MB, (nint)bytes, HardMinDisable | HardMaxEnable)
                ? null
                : new Win32Exception(Marshal.GetLastPInvokeError()).Message;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    [DllImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nint minimum, nint maximum, uint flags);

    [DllImport("libc", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern unsafe int sched_getaffinity(int thread, nuint size, ulong* mask);

    [DllImport("libc", SetLastError = true)]
    [SupportedOSPlatform("linux")]
    private static extern unsafe int sched_setaffinity(int thread, nuint size, ulong* mask);
}
