using Ameto.Core;

namespace Ameto.Storage.Tests;

/// <summary>
/// Entry point of this test assembly when it is started as a CHILD process:
/// <c>dotnet exec Ameto.Storage.Tests.dll &lt;command&gt;</c>.
///
/// <para>Some behaviour can only be observed in a process that was STARTED under a setting — the
/// GC reads its memory limits once, at startup, so a heap hard limit or a container-sized physical
/// limit cannot be applied to the test host after the fact without destabilising every other test
/// running in it. A test starts this assembly again under the setting and reads what it prints.</para>
///
/// <para>The test SDK normally generates an empty <c>Main</c>; it is switched off in the project
/// file (<c>GenerateProgramFile</c>) so this one is used. The test runner never calls it.</para>
/// </summary>
internal static class ChildProcessEntry
{
    /// <summary>Prints <see cref="MemoryBudgets.Current"/> as <c>key=value</c> lines.</summary>
    internal const string MemoryBudgetsCommand = "memory-budgets";

    /// <summary>Writes the bloom fold probe's segment into a directory and prints its path.</summary>
    internal const string WriteFoldSegmentCommand = "write-fold-segment";

    public static int Main(string[] args)
    {
        // Rewrites one metric's sources under whatever GC limits the parent started this process
        // with, and prints what happened (MetricRewriteUnderStandLimitsTests, #125).
        if (args.Length is 4 or 5 && args[0] == MetricRewriteUnderStandLimitsTests.Command)
            return MetricRewriteUnderStandLimitsTests.RunChild(args[1], args[2], int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
                                                               rollup: args.Length == 5 && args[4] == "rollup");

        // Puts the limits of Ameto:Limits on this process and prints what became of it.
        if (args.Length == 3 && args[0] == ProcessLimitsProcessTests.Command)
            return ProcessLimitsProcessTests.RunInChild(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture),
                                                        int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));

        if (args.Length == 1 && args[0] == MemoryBudgetsCommand)
        {
            var b = MemoryBudgets.Current();
            Console.WriteLine($"managedLimit={b.ManagedLimitBytes}");
            Console.WriteLine($"physicalLimit={b.PhysicalLimitBytes}");
            Console.WriteLine($"managedBuild={b.ManagedBuildBytes}");
            Console.WriteLine($"nativeTier={b.NativeTierBytes}");
            // One managed share beside the builds', so a child shows which base each kind was taken of.
            Console.WriteLine($"regexCache={b.RegexCacheBytes}");
            return 0;
        }

        // Writes SpanBloomCanonicalTests.FoldProbeCorpus as a segment and prints its path — so a test
        // can read, in its own globalization mode, a segment flushed under the other one.
        if (args.Length == 2 && args[0] == WriteFoldSegmentCommand)
        {
            var info = Ameto.Tracing.Storage.SpanWriter.Write(args[1], SpanBloomCanonicalTests.FoldProbeCorpus());
            Console.WriteLine(info.FilePath);
            return 0;
        }

        Console.Error.WriteLine($"usage: {MemoryBudgetsCommand} | {WriteFoldSegmentCommand} <dir> | "
                              + $"{ProcessLimitsProcessTests.Command} <cores> <megabytes> | "
                              + $"{MetricRewriteUnderStandLimitsTests.Command} <sources> <engine dir> <ballast MiB> [rollup]");
        return 2;
    }
}
