using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using Ameto.Core;

namespace Ameto.Storage.Tests;

/// <summary>
/// What <c>Ameto:Limits</c> does to a process, measured in one started for it: the limits are for the
/// life of a process, and in the test host they would bind every other test.
/// </summary>
public sealed class ProcessLimitsProcessTests
{
    internal const string Command = "process-limits";

    private const long MB = 1024 * 1024;

    /// <summary>
    /// The whole promise at once: the operating system lets the process run on as many processors as
    /// it was given, the server's own widths follow, the budgets are those of a 512 MB container, the
    /// heap stops at its 384 MB share, and the pressure loop reads this process against its own limit.
    /// </summary>
    [Fact]
    public void Both_limits_hold_in_a_process_that_is_already_running()
    {
        // One processor cannot be limited to fewer.
        if (Environment.ProcessorCount < 2) return;
        int cores = Environment.ProcessorCount > 2 ? 2 : 1;

        var child = RunChild(cores, megabytes: 512);

        Assert.Equal(0,     child["warnings"]);
        Assert.Equal(cores, child["processorCount"]);
        Assert.Equal(cores, child["allowedProcessors"]);
        Assert.Equal(1,     child["allThreadsBound"]);
        Assert.True(child["minWorkers"] <= cores, $"the pool still starts {child["minWorkers"]} workers at once");

        var expected = MemoryBudgets.Derive(384 * MB, 512 * MB);
        Assert.Equal(384 * MB, child["managedLimit"]);
        Assert.Equal(512 * MB, child["physicalLimit"]);
        Assert.Equal(expected.ManagedBuildBytes, child["managedBuild"]);
        Assert.Equal(expected.NativeTierBytes,   child["nativeTier"]);

        // An enforced limit, not a reported one.
        Assert.InRange(child["heapStoppedAtMB"], 256, 384);

        // 256 MB held of 512, and the child itself: measured against its own limit, not the machine.
        Assert.Equal(1, child["pressureIsOurs"]);
        Assert.InRange(child["pressureHolding256MB"], 50, 90);
        // Shared memory with no file behind it, as the code the JIT makes is on Linux. Windows commits
        // it to the section and not to the process, so its figure does not have it.
        if (OperatingSystem.IsLinux())
            Assert.InRange(child["pressureSharing256MB"], 50, 90);
        Assert.Equal(1, child["poolLoadIsOurs"]);
        Assert.Equal(512 * MB, child["poolLoadScale"]);

        // 640 MB touched under a 512 MB cap: Windows keeps the rest out of physical memory.
        if (OperatingSystem.IsWindows())
            Assert.True(child["workingSetMB"] <= 512, $"the working set reached {child["workingSetMB"]} MB");
    }

    /// <summary>2, meant as gigabytes: the server starts, with the least limit it can work in, and says so.</summary>
    [Fact]
    public void A_memory_limit_too_small_to_work_in_is_raised_with_a_warning()
    {
        var child = RunChild(cores: 0, megabytes: 2);

        Assert.Equal(1, child["warnings"]);
        Assert.Equal(ProcessLimits.MinMemoryMB * MB, child["physicalLimit"]);
        Assert.Equal(Environment.ProcessorCount, child["processorCount"]);
    }

    // ── The child ─────────────────────────────────────────────────────────────

    /// <summary>Applies the limits to this process and prints what became of it, as <c>key=value</c> lines.</summary>
    internal static int RunInChild(int cores, int megabytes)
    {
        var outcome = ProcessLimits.Apply(new LimitsOptions { CpuCores = cores, MemoryMB = megabytes }, inContainer: false);
        foreach (string warning in outcome.Warnings) Console.WriteLine(warning);
        Print("warnings", outcome.Warnings.Count);

        Print("processorCount", ProcessLimits.ProcessorCount);
        var (allowed, everyThread) = AllowedProcessors();
        Print("allowedProcessors", allowed);
        Print("allThreadsBound", everyThread ? 1 : 0);
        ThreadPool.GetMinThreads(out int workers, out _);
        Print("minWorkers", workers);

        var budgets = MemoryBudgets.Current();
        Print("managedLimit",  budgets.ManagedLimitBytes);
        Print("physicalLimit", budgets.PhysicalLimitBytes);
        Print("managedBuild",  budgets.ManagedBuildBytes);
        Print("nativeTier",    budgets.NativeTierBytes);

        RamPressureService.GetSystemRamPercent(out bool ours);
        Print("pressureIsOurs", ours ? 1 : 0);
        var load = PoolTrimPolicy.ReadLoad();
        Print("poolLoadIsOurs", load.IsOurs ? 1 : 0);
        Print("poolLoadScale",  load.ScaleBytes);

        if (cores > 0)
        {
            Print("pressureHolding256MB", TouchNative(256 * MB, static () => RamPressureService.GetSystemRamPercent()));
            Print("pressureSharing256MB", TouchShared(256 * MB, static () => RamPressureService.GetSystemRamPercent()));
            Print("heapStoppedAtMB",      FillHeap(upToMB: 1024));
            Print("workingSetMB",         TouchNative(640 * MB, static () => Environment.WorkingSet) / MB);
        }
        return 0;

        static void Print(string key, long value) => Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{key}={value}"));
    }

    private static int FillHeap(int upToMB)
    {
        var held = new List<byte[]>(upToMB);
        try
        {
            while (held.Count < upToMB) held.Add(new byte[MB]);
            return held.Count;
        }
        catch (OutOfMemoryException)
        {
            int stopped = held.Count;
            held.Clear();
            return stopped;
        }
    }

    /// <summary>What <paramref name="reading"/> says while this much native memory is held and touched.</summary>
    private static unsafe long TouchNative(long bytes, Func<long> reading)
    {
        byte* block = (byte*)NativeMemory.Alloc((nuint)bytes);
        try
        {
            for (long i = 0; i < bytes; i += 4096) block[i] = 1;
            return reading();
        }
        finally { NativeMemory.Free(block); }
    }

    /// <summary>The same of shared memory that no file stands behind.</summary>
    private static long TouchShared(long bytes, Func<long> reading)
    {
        using var block = MemoryMappedFile.CreateNew(null, bytes);
        using var view  = block.CreateViewAccessor();
        for (long i = 0; i < bytes; i += 4096) view.Write(i, (byte)1);
        return reading();
    }

    /// <summary>What the OPERATING SYSTEM says this process may run on, and whether every thread of it is told the same.</summary>
    private static (int Count, bool EveryThread) AllowedProcessors()
    {
        if (OperatingSystem.IsWindows())
        {
            using var self = Process.GetCurrentProcess();
            return (BitOperations.PopCount((nuint)self.ProcessorAffinity), true);
        }

        var counts = new HashSet<int>();
        foreach (string task in Directory.EnumerateDirectories("/proc/self/task"))
        {
            string[] status;
            try { status = File.ReadAllLines(Path.Combine(task, "status")); }
            catch (IOException) { continue; }      // the thread ended after it was listed
            foreach (string line in status)
                if (line.StartsWith("Cpus_allowed:", StringComparison.Ordinal))
                    counts.Add(line["Cpus_allowed:".Length..].Where(char.IsAsciiHexDigit)
                                   .Sum(static c => BitOperations.PopCount(Convert.ToUInt32(c.ToString(), 16))));
        }
        return (counts.Max(), counts.Count == 1);
    }

    private static Dictionary<string, long> RunChild(int cores, int megabytes)
    {
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var psi = new ProcessStartInfo(hostPath is { Length: > 0 } && File.Exists(hostPath) ? hostPath : "dotnet")
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(typeof(ProcessLimitsProcessTests).Assembly.Location);
        psi.ArgumentList.Add(Command);
        psi.ArgumentList.Add(cores.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(megabytes.ToString(CultureInfo.InvariantCulture));

        // A GC setting inherited from the shell would be the limit measured instead of ours.
        foreach (string name in psi.Environment.Keys.Where(static k =>
                     k.StartsWith("DOTNET_GC", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("COMPlus_GC", StringComparison.OrdinalIgnoreCase)).ToArray())
            psi.Environment.Remove(name);

        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEndAsync();
        var output = proc.StandardOutput.ReadToEndAsync();      // not awaited first: a hung child never closes it
        if (!proc.WaitForExit(120_000))
        {
            proc.Kill(entireProcessTree: true);
            Assert.Fail("child process did not exit");
        }
        string stdout = output.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
            Assert.Fail($"child exited {proc.ExitCode}: {stderr.GetAwaiter().GetResult()}\n{stdout}");

        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = line.IndexOf('=');
            if (eq > 0 && long.TryParse(line.AsSpan(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                values[line[..eq]] = v;
        }
        return values;
    }
}
