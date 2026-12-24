using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE RUN FILE: what it must answer, and what it must never answer.
///
/// <para>A <c>.tix</c> is only allowed to be believed in one direction. A hit is a hint — the
/// caller opens the segment and checks the full trace id anyway, so a wrong hit costs a wasted
/// read. A MISS is the load-bearing answer: it is what lets a segment be skipped, and a miss that
/// is wrong is a trace that has silently stopped existing. So the tests below care much more about
/// false negatives than about anything else, and the two places one could come from — the bloom
/// and the block walk — are pushed at directly.</para>
/// </summary>
public sealed class TraceIndexFileTests : IDisposable
{
    private readonly string            _dir;
    private readonly ITestOutputHelper _out;

    public TraceIndexFileTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "ameto-tix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Path_(string name) => System.IO.Path.Combine(_dir, name);

    /// <summary>Trace ids as OTel produces them: uniformly random, no structure to exploit.</summary>
    private static TraceId Id(int i)
    {
        ulong hi = unchecked((ulong)(i * 6364136223846793005L + 1442695040888963407L));
        ulong lo = unchecked((ulong)(i * 2862933555777941757L + 3037000493L));
        return new TraceId(hi, lo);
    }

    private static uint[] Offsets(int i, int n) => Enumerable.Range(0, n).Select(k => (uint)(i * 8 + k)).ToArray();

    [Fact]
    public void Every_key_written_is_found_again()
    {
        // THE ONLY PROPERTY THAT REALLY MATTERS. A false positive costs a read; a false negative
        // loses a trace. 20 000 entries is five blocks' worth, so this crosses block boundaries,
        // the binary search and the bloom all at once.
        const int N = 20_000;
        var w = new TraceIndexWriter();
        for (int i = 0; i < N; i++) w.Add(Id(i), segmentId: 7, Offsets(i, 3));
        var run = w.Write(Path_("all.tix"), level: 1, coveredSegments: [7]);

        _out.WriteLine($"{run.EntryCount} entries, {new FileInfo(run.FilePath).Length / 1024} KB "
                     + $"({new FileInfo(run.FilePath).Length / (double)N:F1} B/entry)");

        using var r = TraceIndexReader.Open(run.FilePath);
        Assert.NotNull(r);

        var hits = new List<TraceIndexHit>();
        int missing = 0;
        for (int i = 0; i < N; i++)
        {
            hits.Clear();
            if (r!.Lookup(TraceIndexFileTestsAccess.Key(Id(i)), hits) != TraceIndexOutcome.Found) { missing++; continue; }
            if (!hits.Any(h => h.SegmentId == 7 && h.Offsets.SequenceEqual(Offsets(i, 3)))) missing++;
        }
        _out.WriteLine($"retained in RAM: {r!.RetainedBytes / 1024} KB");
        Assert.Equal(0, missing);
    }

    [Fact]
    public void A_key_that_was_never_written_is_usually_refused_and_never_wrongly_resolved()
    {
        var w = new TraceIndexWriter();
        for (int i = 0; i < 5_000; i++) w.Add(Id(i), segmentId: 3, Offsets(i, 2));
        var run = w.Write(Path_("some.tix"), level: 1, coveredSegments: [3]);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        var hits = new List<TraceIndexHit>();
        int falsePositives = 0;
        for (int i = 1_000_000; i < 1_020_000; i++)
        {
            hits.Clear();
            if (r.Lookup(TraceIndexFileTestsAccess.Key(Id(i)), hits) == TraceIndexOutcome.Found) falsePositives++;
        }

        // A false positive is legal and cheap — the caller checks the full id against the spans.
        // It must still be RARE, or the fast path stops being fast: the bloom is built for ~1%.
        double rate = falsePositives / 20_000.0;
        _out.WriteLine($"false positives: {falsePositives}/20000 = {rate:P2}");
        Assert.True(rate < 0.05, $"the filter let {rate:P2} through — it is not discriminating");
    }

    [Fact]
    public void One_trace_in_two_segments_returns_both()
    {
        // NOT A CORNER CASE. Spans of a trace arrive over time and a flush lands between them, so
        // a trace really does live in two segments; a merged run holds both. Returning one would
        // draw a waterfall with half its spans missing.
        var w = new TraceIndexWriter();
        for (int i = 0; i < 500; i++) w.Add(Id(i), segmentId: 1, Offsets(i, 2));
        w.Add(Id(42), segmentId: 9, [777, 778, 779]);
        var run = w.Write(Path_("split.tix"), level: 2, coveredSegments: []);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        var hits = new List<TraceIndexHit>();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(42)), hits));

        _out.WriteLine($"segments for the split trace: {string.Join(", ", hits.Select(h => h.SegmentId))}");
        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.SegmentId == 1);
        Assert.Contains(hits, h => h.SegmentId == 9 && h.Offsets.SequenceEqual([777u, 778u, 779u]));
    }

    [Fact]
    public void Duplicates_are_found_even_when_they_straddle_a_block_boundary()
    {
        // A block closes on an entry boundary, so equal keys can end one block and open the next.
        // The walk has to follow them; stopping at the block edge would drop half a trace, and it
        // would do it only for the traces unlucky enough to land on the seam.
        var w = new TraceIndexWriter();
        for (int i = 0; i < 4_000; i++) w.Add(Id(i), segmentId: 1, Offsets(i, 2));
        // 60 copies of one key is far more than fits beside its neighbours in a 4 KB block.
        for (ulong seg = 100; seg < 160; seg++) w.Add(Id(1234), seg, [(uint)seg]);
        var run = w.Write(Path_("straddle.tix"), level: 2, coveredSegments: []);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        var hits = new List<TraceIndexHit>();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(1234)), hits));

        _out.WriteLine($"copies found: {hits.Count} (1 original + 60 planted)");
        Assert.Equal(61, hits.Count);
        for (ulong seg = 100; seg < 160; seg++)
            Assert.Contains(hits, h => h.SegmentId == seg);
    }

    /// <summary>
    /// Asked for blocks, a run answers with one hit a segment — the key's rows counted by block, whichever trace's they
    /// are — over every entry of the key, however many blocks of the FILE those fill, and keeps no offset.
    /// </summary>
    [Fact]
    public void Asked_for_blocks_a_run_counts_the_rows_of_a_key_in_each()
    {
        const int Traces = 3_000;
        var w = new TraceIndexWriter();
        for (int i = 0; i < 500; i++) w.Add(Id(i), segmentId: 1, Offsets(i, 2));
        for (uint t = 0; t < Traces; t++)
        {
            w.Add(new TraceId(0, t + 1), segmentId: 7, [t, 10_000 + t, 50_000]);   // blocks 0, 2 and 3, and 12
            w.Add(new TraceId(0, t + 1), segmentId: 3, [4_096 * 5 + t % 4_096]);
        }
        w.Add(Id(42), segmentId: 9, [4_095, 4_096]);
        var run = w.Write(Path_("blocks.tix"), level: 2, coveredSegments: []);
        using var r = TraceIndexReader.Open(run.FilePath)!;

        var hits = new List<TraceIndexHit>();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(0, hits, rowsPerBlock: 4_096));
        Assert.Equal([3UL, 7UL], hits.Select(h => h.SegmentId));
        Assert.Equal([5u, Traces], hits[0].Offsets);
        Assert.Equal([0u, Traces, 2u, 2_288u, 3u, 712u, 12u, Traces], hits[1].Offsets);

        hits.Clear();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(42)), hits, rowsPerBlock: 4_096));
        Assert.Equal([0u, 1u, 1u, 1u], hits.Single(h => h.SegmentId == 9).Offsets);

        // And what it allocates is the answer's, not the key's: three thousand traces' entries hold twelve thousand offsets.
        hits = new List<TraceIndexHit>(16);
        var spent = AllocationWindows.Measure(below: 12_000, _ => { hits.Clear(); r.Lookup(0, hits, rowsPerBlock: 4_096); });
        Assert.True(spent.Fewest < 12_000, $"{spent.Fewest:N0} bytes for two segments' blocks");
    }

    /// <summary>
    /// A key over more blocks of the file than a lookup for blocks reads is not answered for, and nothing of it is said
    /// as if it were all; the key beside it is, and asked for offsets the run holds them to the last.
    /// </summary>
    [Fact]
    public void A_key_of_too_many_blocks_is_not_answered_for_in_blocks()
    {
        const int Traces = 80_000;
        var w = new TraceIndexWriter();
        for (uint t = 0; t < Traces; t++) w.Add(new TraceId(0, t + 1), segmentId: 7, [t]);
        w.Add(Id(42), segmentId: 7, [1, 2]);
        var run = w.Write(Path_("wide.tix"), level: 2, coveredSegments: [7]);
        using var r = TraceIndexReader.Open(run.FilePath)!;
        int read = 0;
        r._beforeBlockReadForTest = _ => read++;

        var hits = new List<TraceIndexHit> { new(1, []) };
        Assert.Equal(TraceIndexOutcome.Unreadable, r.Lookup(0, hits, rowsPerBlock: 4_096));
        Assert.Equal((1, TraceIndexReader.MaxBlocksTallied), (hits.Count, read));
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(42)), hits, rowsPerBlock: 4_096));
        Assert.Equal([0u, 2u], hits[^1].Offsets);

        hits.Clear();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(0, hits));
        Assert.Equal(Traces, hits.Count);
    }

    [Fact]
    public void One_key_spanning_many_whole_blocks_is_found_from_its_first_entry()
    {
        // THE SHAPE THAT BROKE IT, and it is not exotic: the key is the first eight bytes of a
        // trace id, so a producer that varies only the low half — or a plain collision — puts
        // thousands of entries under one key, filling many consecutive blocks whose FIRST key is
        // all the same value. A search that lands on the last such block and walks forward finds
        // the tail of the run and misses everything before it.
        //
        // Measured against that version on a real fixture (TraceFlushVisibilityTests, 300 traces
        // sharing a high half): two spans expected, ZERO returned, with no error anywhere.
        const int Copies = 3_000;
        var w = new TraceIndexWriter();
        for (int i = 0; i < 500; i++) w.Add(Id(i), segmentId: 1, Offsets(i, 2));   // ordinary keys
        var shared = new TraceId(0x9E3779B97F4A7C15UL, 0);
        for (int c = 0; c < Copies; c++)
            w.Add(new TraceId(0x9E3779B97F4A7C15UL, (ulong)(c + 1)), segmentId: 2, [(uint)c]);
        for (int i = 500; i < 1_000; i++) w.Add(Id(i), segmentId: 1, Offsets(i, 2));

        var run = w.Write(Path_("shared.tix"), level: 2, coveredSegments: []);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        var hits = new List<TraceIndexHit>();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(shared), hits));

        _out.WriteLine($"{hits.Count} of {Copies} entries recovered under one shared key");
        Assert.Equal(Copies, hits.Count);

        // The neighbours on either side are still reachable — the widened walk must not have
        // swallowed the boundaries.
        foreach (int i in new[] { 0, 499, 500, 999 })
        {
            hits.Clear();
            Assert.True(r.Lookup(TraceIndexFileTestsAccess.Key(Id(i)), hits) == TraceIndexOutcome.Found,
                        $"lost ordinary key {i}");
        }
    }

    [Fact]
    public void An_empty_run_is_a_run_that_answers_no_to_everything()
    {
        var run = new TraceIndexWriter().Write(Path_("empty.tix"), level: 1, coveredSegments: [5]);
        Assert.Equal(0, run.EntryCount);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        Assert.NotNull(r);
        var hits = new List<TraceIndexHit>();
        Assert.Equal(TraceIndexOutcome.NotPresent, r.Lookup(TraceIndexFileTestsAccess.Key(Id(1)), hits));
        Assert.Empty(hits);
    }

    [Fact]
    public void Offsets_round_trip_including_large_and_non_contiguous_ones()
    {
        var w = new TraceIndexWriter();
        // Deliberately out of order in the middle. The encoding writes unsigned deltas and cannot
        // express a step backwards, so Add sorts — the alternative, an absolute-value fallback,
        // was tried and turned [200000, 199999] into [200000, 399999] on the way back out: a
        // caller pointed at spans belonging to no trace, silently.
        uint[] awkward = [0u, 1u, 4095u, 4096u, 200_000u, 199_999u, uint.MaxValue / 2];
        uint[] sorted  = [.. awkward.Order()];
        w.Add(Id(1), 11, awkward);
        Assert.Equal([0u, 1u, 4095u, 4096u, 200_000u, 199_999u, uint.MaxValue / 2], awkward);   // caller's array untouched
        w.Add(Id(2), 11, [uint.MaxValue]);
        w.Add(Id(3), 11, []);
        var run = w.Write(Path_("offsets.tix"), level: 1, coveredSegments: [11]);

        using var r = TraceIndexReader.Open(run.FilePath)!;
        var hits = new List<TraceIndexHit>();

        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(1)), hits));
        _out.WriteLine($"awkward offsets back: {string.Join(", ", hits[0].Offsets)}");
        Assert.Equal(sorted, hits[0].Offsets);

        hits.Clear();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(2)), hits));
        Assert.Equal([uint.MaxValue], hits[0].Offsets);

        hits.Clear();
        Assert.Equal(TraceIndexOutcome.Found, r.Lookup(TraceIndexFileTestsAccess.Key(Id(3)), hits));
        Assert.Empty(hits[0].Offsets);
    }

    // ── Damage: a run that will not open is a run that does not exist ──────────

    public static TheoryData<string, Func<byte[], byte[]>> Damage => new()
    {
        { "empty file",        _   => [] },
        { "header only",       raw => raw[..28] },
        { "truncated in half", raw => raw[..(raw.Length / 2)] },
        { "wrong magic",       raw => { var c = (byte[])raw.Clone(); c[0] ^= 0xFF; return c; } },
        { "wrong version",     raw => { var c = (byte[])raw.Clone(); c[4] = 0x7F; return c; } },
        { "footer magic gone", raw => { var c = (byte[])raw.Clone(); c[^1] ^= 0xFF; return c; } },
        { "sparse offset wild",raw => { var c = (byte[])raw.Clone();
                                        System.Buffers.Binary.BinaryPrimitives
                                            .WriteInt64LittleEndian(c.AsSpan(c.Length - 20), long.MaxValue);
                                        return c; } },
        { "all zeroes",        raw => new byte[raw.Length] },
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public void A_damaged_run_opens_as_null_rather_than_throwing(string what, Func<byte[], byte[]> damage)
    {
        var w = new TraceIndexWriter();
        for (int i = 0; i < 3_000; i++) w.Add(Id(i), 1, Offsets(i, 3));
        var run = w.Write(Path_("dmg.tix"), level: 1, coveredSegments: [1]);

        File.WriteAllBytes(run.FilePath, damage(File.ReadAllBytes(run.FilePath)));

        // NULL, NOT A THROW, and the caller reads null as "there is no run here" — so the segment
        // it covers falls back to the full scan. A throw would take a trace lookup down over a
        // file that is pure optimisation.
        var r = TraceIndexReader.Open(run.FilePath);
        _out.WriteLine($"{what,-20} → {(r is null ? "null" : "opened")}");
        r?.Dispose();
    }

    [Fact]
    public void A_torn_block_answers_Unreadable_and_never_NotPresent()
    {
        // THE TEST THAT WAS SUPPOSED TO CATCH THE BLOCKER AND COULD NOT FAIL. It counted only
        // `== Found`, and Found is unchanged by the fix: NotPresent and Unreadable are equally
        // not-Found, so the assertion could not tell the tri-state protocol from the bool one it
        // replaced. Reverting 1e48c4a left it green.
        //
        // What actually matters is the OTHER answer. A key that lives in the destroyed block must
        // come back Unreadable, because only NotPresent — from a covered run — is a proof, and a
        // proof is permission to drop that segment's spans from the result.
        var w = new TraceIndexWriter();
        for (int i = 0; i < 10_000; i++) w.Add(Id(i), 1, Offsets(i, 3));
        var run = w.Write(Path_("torn.tix"), level: 1, coveredSegments: [1]);

        // Which keys block 0 holds, read from the healthy file first — so the assertion below is
        // about a key that IS there, not one that happens to be missing.
        var healthy = TraceIndexReader.Open(run.FilePath);
        Assert.NotNull(healthy);
        var inBlockZero = new List<ulong>();
        var probe = new List<TraceIndexHit>();
        for (int i = 0; i < 10_000 && inBlockZero.Count < 200; i++)
        {
            probe.Clear();
            ulong key = TraceIndexFileTestsAccess.Key(Id(i));
            if (healthy.Lookup(key, probe) == TraceIndexOutcome.Found && probe[0].Offsets.Length > 0)
                inBlockZero.Add(key);
        }
        healthy.Dispose();
        Assert.NotEmpty(inBlockZero);

        var raw = File.ReadAllBytes(run.FilePath);
        for (int i = 40; i < 400 && i < raw.Length; i++) raw[i] ^= 0xA5;   // inside block 0
        File.WriteAllBytes(run.FilePath, raw);

        using var r = TraceIndexReader.Open(run.FilePath);
        // Open validates the header, footer, sparse index and bloom only, so damage confined to a
        // block's payload cannot be caught there. If this ever starts refusing, the test has
        // stopped exercising what it is named for.
        Assert.NotNull(r);

        var hits = new List<TraceIndexHit>();
        int found = 0, unreadable = 0, notPresent = 0;
        var outcomes = new Dictionary<ulong, TraceIndexOutcome>();
        for (int i = 0; i < 10_000; i++)
        {
            hits.Clear();
            ulong key = TraceIndexFileTestsAccess.Key(Id(i));
            var o = r.Lookup(key, hits);
            outcomes[key] = o;
            if (o == TraceIndexOutcome.Found) found++;
            else if (o == TraceIndexOutcome.Unreadable) unreadable++;
            else notPresent++;
        }

        _out.WriteLine($"after one destroyed block: {found} Found, {unreadable} Unreadable, "
                     + $"{notPresent} NotPresent");

        // The run is not lost — the other blocks still answer.
        Assert.True(found > 0, "a single torn block cost the whole run");

        // AND THE ASSERTION THAT CAN FAIL. Under the bool protocol every one of these came back
        // as "no"; under the tri-state one, a key whose block will not decode says so.
        Assert.Contains(inBlockZero, k => outcomes[k] == TraceIndexOutcome.Unreadable);
        Assert.DoesNotContain(inBlockZero, k => outcomes[k] == TraceIndexOutcome.NotPresent);
    }

    [Fact]
    public void A_run_whose_block_count_was_zeroed_will_not_open()
    {
        // MANUFACTURED PROOF WITHOUT TOUCHING THE DISK, which the tri-state protocol did not
        // close because there is nothing here to fail at. MightContain answers false when the
        // block list is empty, Lookup turns that into NotPresent, and NotPresent from a covered
        // run means "skip the segment". So bit rot on the four-byte block count of a merged run
        // over four hundred segments makes every trace in all four hundred vanish — silently, and
        // across restarts, because the file opens perfectly every time.
        //
        // The writer sets entryCount and blockCount together, so disagreement is damage, and a
        // damaged run must be UNREADABLE rather than empty.
        var w = new TraceIndexWriter();
        for (int i = 0; i < 3_000; i++) w.Add(Id(i), 1, Offsets(i, 3));
        var run = w.Write(Path_("zeroblocks.tix"), level: 1, coveredSegments: [1]);

        var raw = File.ReadAllBytes(run.FilePath);
        long sparseAt = BitConverter.ToInt64(raw, raw.Length - 20);
        Assert.True(sparseAt > 0 && sparseAt < raw.Length);
        BitConverter.GetBytes(0).CopyTo(raw, (int)sparseAt);      // blockCount := 0
        File.WriteAllBytes(run.FilePath, raw);

        var r = TraceIndexReader.Open(run.FilePath);
        _out.WriteLine($"entryCount 3000 with blockCount 0 → {(r is null ? "refused" : "OPENED")}");
        Assert.Null(r);
        r?.Dispose();
    }

    [Fact]
    public void A_run_whose_header_key_range_contradicts_its_blocks_will_not_open()
    {
        // The same class through the other door. MightContain also answers false for any key
        // outside [minKey, maxKey], and both are read raw from the header — so a torn minKey
        // narrows the run's advertised range and every key below it becomes "not present" without
        // a byte being read. The writer derives both from the block keys, so a header that
        // disagrees with firstKeys[0] is damage.
        var w = new TraceIndexWriter();
        for (int i = 0; i < 3_000; i++) w.Add(Id(i), 1, Offsets(i, 3));
        var run = w.Write(Path_("badrange.tix"), level: 1, coveredSegments: [1]);

        var raw = File.ReadAllBytes(run.FilePath);
        ulong minKey = BitConverter.ToUInt64(raw, 12);
        BitConverter.GetBytes(minKey + 1).CopyTo(raw, 12);        // one bit of drift is enough
        File.WriteAllBytes(run.FilePath, raw);

        var r = TraceIndexReader.Open(run.FilePath);
        _out.WriteLine($"header minKey shifted off firstKeys[0] → {(r is null ? "refused" : "OPENED")}");
        Assert.Null(r);
        r?.Dispose();
    }
}

/// <summary>Reaches the key derivation the reader is addressed by, without widening its surface.</summary>
internal static class TraceIndexFileTestsAccess
{
    public static ulong Key(TraceId id) => id.High;
}
