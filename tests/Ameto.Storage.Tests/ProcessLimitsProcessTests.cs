using System.Diagnostics;
using System.Globalization;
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
    /// The whole promise at once: the operating system lets the process run on two processors, the
    /// server's own widths follow, the budgets are those of a 512 MB container, the heap stops at its
    /// 384 MB share, and the pressure loop reads this process against its own limit.
    /// </summary>
    [Fact]
    public void Both_limits_hold_in_a_process_that_is_already_running()
    {
        // Fewer than three processors, and two is not a limit.
        if (Environment.ProcessorCount < 3) return;

        var child = RunChild(cores: 2, megabytes: 512);

        Assert.Equal(0, child["warnings"]);
        Assert.Equal(2, child["processorCount"]);
        Assert.Equal(2, child["allowedProcessors"]);
        Assert.Equal(1, child["allThreadsBound"]);
        Assert.True(child["minWorkers"] <= 2, $"the pool still starts {child["minWorkers"]} workers at once");

        var expected = MemoryBudgets.Derive(384 * MB, 512 * MB);
        Assert.Equal(384 * MB, child["managedLimit"]);
        Assert.Equal(512 * MB, child["physicalLimit"]);
        Assert.Equal(expected.ManagedBuildBytes, child["managedBuild"]);
        Assert.Equal(expected.NativeTierBytes,   child["nativeTier"]);

        // An enforced limit, not a reported one.
        Assert.InRange(child["heapStoppedAtMB"], 256, 384);

        Assert.Equal(1, child["pressureIsOurs"]);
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
            Print("heapStoppedAtMB", FillHeap(upToMB: 1024));
            Print("workingSetMB",    TouchNative(640 * MB) / MB);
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

    private static unsafe long TouchNative(long bytes)
    {
        byte* block = (byte*)NativeMemory.Alloc((nuint)bytes);
        try
        {
            for (long i = 0; i < bytes; i += 4096) block[i] = 1;
            return Environment.WorkingSet;
        }
        finally { NativeMemory.Free(block); }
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
            foreach (string line in File.ReadLines(Path.Combine(task, "status")))
                if (line.StartsWith("Cpus_allowed:", StringComparison.Ordinal))
                    counts.Add(line["Cpus_allowed:".Length..].Where(char.IsAsciiHexDigit)
                                   .Sum(static c => BitOperations.PopCount(Convert.ToUInt32(c.ToString(), 16))));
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
        string stdout = proc.StandardOutput.ReadToEnd();
        Assert.True(proc.WaitForExit(60_000), "child process did not exit");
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
