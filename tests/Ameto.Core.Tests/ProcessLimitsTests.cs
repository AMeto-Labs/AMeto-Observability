using System.Text.RegularExpressions;
using Ameto.Core;

namespace Ameto.Core.Tests;

/// <summary>
/// The parts of <see cref="ProcessLimits"/> that leave this process as it is: the mask arithmetic,
/// and every setting that has to change nothing. What a limit does to a process is measured in one
/// started for it — <c>ProcessLimitsProcessTests</c> in the storage tests.
/// </summary>
public sealed class ProcessLimitsTests
{
    [Theory]
    [InlineData(0b1111_1111UL, 3, 0b0000_0111UL, true)]
    [InlineData(0b1010_1010UL, 2, 0b0000_1010UL, true)]     // of the processors allowed, not of all
    [InlineData(0b1111UL,      4, 0b1111UL,      false)]    // as many as there are
    [InlineData(0b1111UL,      9, 0b1111UL,      false)]
    [InlineData(ulong.MaxValue, 63, ulong.MaxValue >> 1, true)]
    public void The_lowest_processors_of_the_mask_are_kept(ulong mask, int keep, ulong expected, bool changed)
    {
        ulong[] words = [mask];

        Assert.Equal(changed, ProcessLimits.KeepLowest(words, keep));
        Assert.Equal(expected, words[0]);
    }

    /// <summary>Past 64 processors the mask is several words, and the count runs on across them.</summary>
    [Fact]
    public void The_count_runs_across_the_words_of_a_mask()
    {
        ulong[] words = [0xF0, ulong.MaxValue, 0b11, 0];

        Assert.True(ProcessLimits.KeepLowest(words, 6));
        Assert.Equal([0xF0UL, 0b11UL, 0UL, 0UL], words);
    }

    [Fact]
    public void Nothing_configured_changes_nothing_and_says_so()
    {
        var outcome = ProcessLimits.Apply(new LimitsOptions(), inContainer: false);

        Assert.Empty(outcome.Warnings);
        Assert.Contains("processors: no limit", outcome.Summary, StringComparison.Ordinal);
        Assert.Contains("memory: no limit",     outcome.Summary, StringComparison.Ordinal);
        AssertUntouched();
    }

    [Fact]
    public void In_a_container_both_are_ignored_and_the_log_says_what_to_use()
    {
        var outcome = ProcessLimits.Apply(new LimitsOptions { CpuCores = 1, MemoryMB = 512 }, inContainer: true);

        string warning = Assert.Single(outcome.Warnings);
        Assert.Contains("--memory", warning, StringComparison.Ordinal);
        AssertUntouched();

        Assert.Empty(ProcessLimits.Apply(new LimitsOptions(), inContainer: true).Warnings);
    }

    /// <summary>A mistake in a limit costs the limit and a line in the log, never the server.</summary>
    [Fact]
    public void A_negative_figure_is_a_warning_and_no_limit()
    {
        var outcome = ProcessLimits.Apply(new LimitsOptions { CpuCores = -2, MemoryMB = -1 }, inContainer: false);

        Assert.Equal(2, outcome.Warnings.Count);
        AssertUntouched();
    }

    [Fact]
    public void A_limit_the_machine_is_already_under_is_no_limit()
    {
        var outcome = ProcessLimits.Apply(
            new LimitsOptions { CpuCores = Environment.ProcessorCount, MemoryMB = int.MaxValue }, inContainer: false);

        Assert.Empty(outcome.Warnings);
        AssertUntouched();
    }

    private static void AssertUntouched()
    {
        Assert.Equal(Environment.ProcessorCount, ProcessLimits.ProcessorCount);
        Assert.Equal(0, ProcessLimits.MemoryBytes);
        Assert.Null(AppContext.GetData("GCHeapHardLimit"));
    }

    // ── What the pressure reading is made of ──────────────────────────────────

    /// <summary><c>size resident shared text lib data dt</c>: a mapped segment is resident AND shared.</summary>
    [Theory]
    [InlineData("9000 700 200 10 0 4321 0\n", 500)]
    [InlineData("9000 200 700 10 0 4321 0\n", 0)]
    [InlineData("9000 x 200 10 0 4321 0\n",   0)]
    [InlineData("",                           0)]
    public void Resident_private_memory_leaves_out_the_pages_of_mapped_files(string statm, long pages)
        => Assert.Equal(pages * 4096, ProcessMemoryInfo.ParseStatmResidentPrivateBytes(System.Text.Encoding.ASCII.GetBytes(statm), 4096));

    // ── The rules that make the setting mean anything ─────────────────────────

    private static DirectoryInfo RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Ameto.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        return root;
    }

    /// <summary>
    /// The server hands over the section it bound, and before its first registration: a budget read
    /// earlier is the machine's for the life of the process, and nothing would say so. Read from the
    /// source, because the test host is the process a started server would limit.
    /// </summary>
    [Fact]
    public void The_server_applies_its_configured_limits_before_it_registers_anything_that_reads_them()
    {
        string program = File.ReadAllText(Path.Combine(RepoRoot().FullName, "src", "Ameto.Server", "Program.cs"));

        int applied    = program.IndexOf("ProcessLimits.Apply(serverOptions.Limits, UpdateChecker.IsContainer())", StringComparison.Ordinal);
        int registered = program.IndexOf("builder.Services.AddSingleton(serverOptions)", StringComparison.Ordinal);

        Assert.True(applied > 0,    "Program.cs no longer applies Ameto:Limits as configured");
        Assert.True(registered > 0, "Program.cs no longer registers its options where this test looks");
        Assert.True(applied < registered, "Ameto:Limits is applied after the options that read the budgets are registered");
    }

    /// <summary>
    /// <see cref="Environment.ProcessorCount"/> goes on reporting the machine after the process has
    /// been bound to fewer processors, so one new use of it is a width that ignores the setting, on
    /// the hosts that set it and nowhere else. The code asks <see cref="ProcessLimits.ProcessorCount"/>.
    /// </summary>
    [Fact]
    public void Nothing_in_the_server_asks_the_runtime_for_the_processor_count()
    {
        var root = RepoRoot();

        var  code    = new Regex(@"^(?!\s*//).*\bEnvironment\.ProcessorCount\b", RegexOptions.CultureInvariant);
        var  found   = new List<string>();
        int  scanned = 0;
        foreach (string project in Directory.EnumerateDirectories(Path.Combine(root.FullName, "src"), "Ameto.*"))
            foreach (string file in SourcesOf(project))
            {
                scanned++;
                if (Path.GetFileName(file) == "ProcessLimits.cs") continue;
                int line = 0;
                foreach (string text in File.ReadLines(file))
                {
                    line++;
                    if (code.IsMatch(text)) found.Add($"{Path.GetFileName(file)}:{line}");
                }
            }

        Assert.True(scanned > 100, $"only {scanned} sources were found: the scan looks in the wrong place");
        Assert.True(found.Count == 0, "use ProcessLimits.ProcessorCount in " + string.Join(", ", found));

        // Not into bin, obj or wwwroot: only what is compiled.
        static IEnumerable<string> SourcesOf(string directory)
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.cs")) yield return file;
            foreach (string sub in Directory.EnumerateDirectories(directory))
                if (Path.GetFileName(sub) is not ("bin" or "obj" or "wwwroot"))
                    foreach (string file in SourcesOf(sub)) yield return file;
        }
    }
}
