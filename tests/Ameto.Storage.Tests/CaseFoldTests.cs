using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE INDEX OF A SPAN FILE FOLDS A TEXT WITH THE BUILD'S TABLE, AND A FILTER COMPARES IT WITH THE HOST'S
/// LETTERS. Where the two part, the index's silence would be taken for an answer and rows would be lost.
///
/// <list type="bullet">
///   <item>The table is what the runtime folds to without ICU, over every letter it knows.</item>
///   <item>Two texts <c>OrdinalIgnoreCase</c> calls equal are one entry of an index: every pair there is, found
///     through the comparer's own hash and not through a list of letters somebody thought of.</item>
///   <item>A file written in the other globalization mode, or by a build with another table, answers in full.</item>
///   <item>So does one read by a host whose letters are not the table's.</item>
/// </list>
///
/// <para>CI runs this class under invariant globalization too, the mode of the Docker image.</para>
/// </summary>
public sealed class CaseFoldTests(ITestOutputHelper log) : IDisposable
{
    private const int Page = 512;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-fold-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_root);

    // ── The table ─────────────────────────────────────────────────────────

    /// <summary>
    /// The table's fingerprint, pinned. It is in every file, and a build with another one asks this build's files
    /// for ASCII texts alone: a change here is a decision, and the table is then made anew.
    /// </summary>
    private const ulong Fingerprint = 0xE8EC_90FE_163C_9514UL;

    private static bool IsInvariant =>
        Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT") is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every letter's upper case of its lower case, as the runtime has it without ICU, U+017F excepted: the
    /// comparer does not fold that one. The day a runtime brings new letters this goes red, and that is the day to
    /// make the table anew; until then a host that has them is asked page by page
    /// (<see cref="CaseFold.HostDisagrees"/>). <c>AMETO_REQUIRE_INVARIANT_GLOBALIZATION=1</c>, which CI's Linux job
    /// sets, makes a process that is not invariant a failure instead of half a check.
    /// </summary>
    [Fact]
    public void The_embedded_fold_is_the_runtimes_invariant_fold()
    {
        log.WriteLine($"fingerprint 0x{CaseFold.Fingerprint:X16}, {CaseFold.HostDisagreementCount} letters this host folds otherwise");
        Assert.Equal(Fingerprint, CaseFold.Fingerprint);

        if (!IsInvariant)
        {
            Assert.True(Environment.GetEnvironmentVariable("AMETO_REQUIRE_INVARIANT_GLOBALIZATION") != "1", "AMETO_REQUIRE_INVARIANT_GLOBALIZATION=1, and this process runs under ICU");
            log.WriteLine("ICU: the table is held against the runtime under invariant globalization");
            return;
        }

        var different = new List<string>();
        for (int c = 0; c <= char.MaxValue; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF) continue;
            var letter   = new Rune(c);
            int expected = c == 0x017F ? c : Rune.ToUpperInvariant(Rune.ToLowerInvariant(letter)).Value;
            if (expected != CaseFold.Scalar(letter)) different.Add($"U+{c:X4}: the runtime has {expected:X4}, the table {(int)CaseFold.Scalar(letter):X4}");
        }
        Assert.Empty(different);
        Assert.Equal(0, CaseFold.HostDisagreementCount);
    }

    /// <summary>
    /// Letters are put together by the comparer's hash (equal texts have equal ones) and every two of a bucket are
    /// asked, so no pair can hide. None is excused for the host comparing it otherwise than the table: that set is
    /// computed against the table, and a wrong table would excuse its own mistakes.
    /// </summary>
    [Fact]
    public void Every_two_texts_the_comparer_calls_equal_are_one_entry()
    {
        var  keyed = new List<ulong>(1_112_064);                // the hash, and the letter below it
        Span<char> units = stackalloc char[2];
        for (int c = 0; c <= 0x10FFFF; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF) continue;
            int n = new Rune(c).EncodeToUtf16(units);
            keyed.Add((ulong)(uint)string.GetHashCode(units[..n], StringComparison.OrdinalIgnoreCase) << 32 | (uint)c);
        }
        keyed.Sort();

        using var room = new PooledBytes();
        ulong bucket = SpanTerms.Key("place"u8);
        int   pairs  = 0;
        var   apart  = new List<string>();
        for (int i = 0, end; i < keyed.Count; i = end)
        {
            end = i + 1;
            while (end < keyed.Count && keyed[end] >> 32 == keyed[i] >> 32) end++;
            for (int a = i; a < end; a++)
            for (int b = a + 1; b < end; b++)
            {
                string x = char.ConvertFromUtf32((int)(uint)keyed[a]), y = char.ConvertFromUtf32((int)(uint)keyed[b]);
                if (!string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) continue;
                pairs++;
                if (SpanTerms.Text(bucket, Encoding.UTF8.GetBytes(x), room) != SpanTerms.Text(bucket, Encoding.UTF8.GetBytes(y), room))
                    apart.Add($"U+{(uint)keyed[a]:X4} and U+{(uint)keyed[b]:X4}");
            }
        }
        log.WriteLine($"{keyed.Count:N0} letters, {pairs:N0} pairs of equal ones");
        Assert.True(pairs > 1_200, $"only {pairs} pairs: the buckets do not find them");
        Assert.Empty(apart);
    }

    // ── A file written elsewhere ─────────────────────────────────────────────

    /// <summary>
    /// Three pages. The spans of the first have <c>x</c>, <c>y</c> and <c>db</c> the questions below ask for, the
    /// others other texts under the same keys. The same whoever makes it: a child process does.
    /// </summary>
    private static SpanRecord[] Corpus() =>
    [.. Enumerable.Range(0, 3 * Page).Select(static i => new SpanRecord
    {
        TraceId = new TraceId(0xF1, (ulong)i + 1), SpanId = new SpanId((ulong)i + 1),
        StartTimeUnixNano = TraceReadStore.BaseNano + i * 1_000L, DurationNanos = 1_000_000, Name = "op", ServiceName = "svc",
        AttributesBytes = i < Page ? TraceReadStore.Attrs(("x", "ɤ-report"), ("y", "ёлка"), ("db", "mssql"))
                                   : TraceReadStore.Attrs(("x", "other-report"), ("y", "сосна"), ("db", "pgsql")),
    })];

    /// <summary>Writes the corpus as the one file of <paramref name="dir"/>: what the child process is started for.</summary>
    internal static string WriteCorpus(string dir)
    {
        using var store = new SpanSegmentStore(dir, pools: null, new UnreadableRegionLog(), NullLogger.Instance) { PageSize = new PageSize(Page, 1 << 20) };
        store.Load();
        var file = store.Write(Corpus().InMemory());
        store.Add(file);
        Assert.Equal(3, file.Pages.Length);
        return file.FilePath;
    }

    private string NewDir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    /// <summary>Holds that <paramref name="query"/> finds in the file of <paramref name="dir"/> every span a walk over all of them finds, and says how many pages it read.</summary>
    private int PagesReadFor(string dir, string query)
    {
        using var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        engine.LoadColdSegments();
        var (found, truth, pages) = TraceReadStore.Selects(engine, TraceQLParser.Parse(query));
        log.WriteLine($"{query,-28} {truth} spans, found {found}, {pages} of 3 pages read");
        Assert.True(truth > 0, $"{query}: the file holds no answer");
        Assert.True(found == truth, $"{query}: {truth - found} of {truth} spans are lost");
        return pages;
    }

    /// <summary>
    /// The Docker image runs without ICU and a Windows host with it, and the two disagree on the letters Unicode 16
    /// brought (<c>ɤ</c> has a capital only without ICU, on the hosts of today). With one table on both sides a file
    /// written by the one is asked by the other as its own.
    /// </summary>
    [Fact]
    public void A_file_written_under_the_other_globalization_mode_answers_in_full()
    {
        string dir = NewDir("other-mode");
        RunChild(dir, invariant: !IsInvariant);
        foreach (string query in new[] { "{ .x = \"ɤ-report\" }", "{ .y = \"ЁЛКА\" }", "{ .y = \"ёлка\" }", "{ .db = \"MSSQL\" }" })
        {
            int pages = PagesReadFor(dir, query);
            if (CaseFold.HostDisagreementCount == 0) Assert.Equal(1, pages);
        }
    }

    /// <summary>
    /// The writer's table knows no capital of <c>ɤ</c> and <c>ё</c>, as one from an older Unicode. This build cannot
    /// know what that one made of a text, so it reads every page for a literal with a letter past ASCII, and for one
    /// without goes by the index as ever.
    /// </summary>
    [Fact]
    public void A_file_folded_by_another_table_answers_in_full()
    {
        var other = CaseFold.CopyOfTable();
        foreach (char c in "ɤ\uA7CBёЁ") other[c] = c;
        string dir = NewDir("other-table");
        using (CaseFold.UseTableForTest(other)) WriteCorpus(dir);

        Assert.Equal(3, PagesReadFor(dir, "{ .x = \"ɤ-report\" }"));
        Assert.Equal(3, PagesReadFor(dir, "{ .y = \"ЁЛКА\" }"));
        Assert.Equal(3, PagesReadFor(dir, "{ .y = \"ёлка\" }"));
        Assert.Equal(1, PagesReadFor(dir, "{ .db = \"MSSQL\" }"));
    }

    // ── A host with letters of its own ─────────────────────────────────────────────

    /// <summary>
    /// What this host folds otherwise than the table is found once in a process and held against the table that is
    /// compiled in, also when the first to ask has another one in force.
    /// </summary>
    [Fact]
    public void The_host_is_held_against_the_compiled_table_whoever_asks_first()
    {
        int compiled = CaseFold.HostDisagreementCount;
        var other    = CaseFold.CopyOfTable();
        foreach (char c in "ёЁ") other[c] = c;

        CaseFold.ForgetHostDriftForTest();
        try
        {
            using (CaseFold.UseTableForTest(other))
            {
                Assert.Equal(compiled, CaseFold.HostDisagreementCount);
                Assert.False(CaseFold.HostDisagrees('ё'));
            }
            Assert.Equal(compiled, CaseFold.HostDisagreementCount);
            Assert.False(CaseFold.HostDisagrees('ё'));
        }
        finally
        {
            CaseFold.ForgetHostDriftForTest();
        }
    }

    /// <summary>
    /// ASCII is asked without a look at the letters, which is right while no letter past it equals one of its own. A
    /// host that took <c>ſ</c> for <c>s</c> — none does — would have to read every page for every text.
    /// </summary>
    [Fact]
    public void A_host_that_folds_into_ASCII_goes_by_no_index()
    {
        string dir = NewDir("ascii");
        WriteCorpus(dir);
        Assert.Equal(1, PagesReadFor(dir, "{ .db = \"mssql\" }"));
        using (CaseFold.UseHostDriftForTest("sſ"))
        {
            Assert.True(CaseFold.HostDisagreesOnAscii);
            Assert.Equal(3, PagesReadFor(dir, "{ .db = \"mssql\" }"));
            Assert.Equal(3, PagesReadFor(dir, "{ .y = \"ёлка\" }"));
        }
        Assert.False(CaseFold.HostDisagreesOnAscii);
        Assert.Equal(1, PagesReadFor(dir, "{ .db = \"mssql\" }"));
    }

    /// <summary>Starts this assembly in the other mode (<see cref="ChildProcessEntry"/>) to write the corpus.</summary>
    private static void RunChild(string dir, bool invariant)
    {
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var start = new ProcessStartInfo(host is { Length: > 0 } && File.Exists(host) ? host : "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList    = { "exec", typeof(CaseFoldTests).Assembly.Location, ChildProcessEntry.WriteFoldCorpusCommand, dir },
        };
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = invariant ? "1" : "0";
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY"] = "false";

        using var child = Process.Start(start)!;
        var    errors = child.StandardError.ReadToEndAsync();
        string output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(60_000), "the child process did not end");
        Assert.True(child.ExitCode == 0, $"the child process ended with {child.ExitCode}: {errors.GetAwaiter().GetResult()}");
        Assert.Equal($"invariant={invariant}", output.Trim());
        Assert.Single(Directory.GetFiles(dir, "*.trc"));
    }

    /// <summary>What the child says of itself: whether it knows a culture's own way to write a number.</summary>
    internal static bool RunsInvariant() => CultureInfo.GetCultureInfo("ru-KZ").NumberFormat.NumberDecimalSeparator == ".";
}
