using System.Diagnostics;
using System.Text;
using Ameto.Core;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// WHAT THE RULES OF #138 COST A MISS, and that they cost a hit nothing. One thread and eight interleaved on 70-character
/// templates, each a text the pool has never seen — the noisy service's road — with no word of whose it is (the road
/// before) and with a service; and the same template over and over, the road of every ordinary event.
///
/// <para>A miss builds its string on either road; what the rules add is the service's account and one hash of the text.
/// Both pools hold what others logged — the one before all its 65 536 texts, the other just under half, as full as noise
/// leaves it — for a lookup in a small table is the quicker, and that is no merit of the rules.
/// Asserts pin the answers alone: wall time on a shared machine is for reading, not for failing.</para>
/// </summary>
public sealed class InternPoolRulesProbe(ITestOutputHelper output)
{
    private const int Texts = 200_000, Rounds = 7, TemplateChars = 70, Others = 30_000;

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Probe_a_miss_and_a_hit_with_the_rules_and_without(int threads)
    {
        byte[][][] texts = [.. Enumerable.Range(0, threads).Select(t => Enumerable.Range(0, Texts)
            .Select(i => Encoding.UTF8.GetBytes($"order {t}-{i} was paid by card, the receipt is on its way to ".PadRight(TemplateChars, '.'))).ToArray())];
        byte[] one = Encoding.UTF8.GetBytes("GET /api/v1/orders/{OrderId} responded {StatusCode} in {Elapsed} ms".PadRight(TemplateChars, '.'));

        double full = double.MaxValue, noisy = double.MaxValue, hitBefore = double.MaxValue, hitNow = double.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            // Before: the pool is full after its first 65 536 texts, and every miss after is this one.
            var spent = new StringInternPool();
            for (int i = 0; i < StringInternPool.DefaultMaxPoolSize; i++) spent.Intern("filler " + i);
            full = Math.Min(full, Ns(threads, t => { foreach (var text in texts[t]) { var s = InternShare.Unlimited; if (spent.Intern(text, out _, ref s) >= 0) throw new InvalidOperationException(); } }));

            var ruled = new StringInternPool();
            for (int i = 0; i < Others; i++) ruled.Intern("filler " + i);
            int[] services = new int[threads];
            for (int t = 0; t < threads; t++) { var s = InternShare.Unlimited; services[t] = ruled.InternService("noisy-" + t, out _, ref s); }
            var own = InternShare.Unlimited;
            Assert.True(ruled.Intern(one, out _, ref own, services[0]) >= 0);          // among the service's first, taken at once
            // The texts each service takes at once, and the table they grow, before the clock: a miss is what comes after.
            for (int t = 0; t < threads; t++) for (int i = 0; i < 300; i++) { var s = InternShare.Unlimited; ruled.Intern($"first {t} {i}", out _, ref s, services[t]); }
            noisy = Math.Min(noisy, Ns(threads, t => { foreach (var text in texts[t]) { var s = InternShare.Unlimited; ruled.Intern(text, out _, ref s, services[t]); } }));
            Assert.True(ruled.ClaimedCount < Others + threads * 300, $"the noise holds {ruled.ClaimedCount - Others} places");

            hitBefore = Math.Min(hitBefore, Ns(threads, t => { var s = InternShare.Unlimited; for (int i = 0; i < Texts; i++) if (ruled.Intern(one, out _, ref s) < 0) throw new InvalidOperationException(); }));
            hitNow    = Math.Min(hitNow,    Ns(threads, t => { var s = InternShare.Unlimited; for (int i = 0; i < Texts; i++) if (ruled.Intern(one, out _, ref s, services[t]) < 0) throw new InvalidOperationException(); }));
        }
        output.WriteLine($"{threads} thread(s), {TemplateChars}-character templates, ns a text, the best of {Rounds}: " +
                         $"a miss on a full pool {full:F0}, a miss the rules turn away {noisy:F0}; a hit with no service {hitBefore:F0}, with one {hitNow:F0}");
    }

    /// <summary>The slowest of <paramref name="threads"/> threads running <paramref name="work"/> at once, in ns a text.</summary>
    private static double Ns(int threads, Action<int> work)
    {
        GC.Collect();                                        // the pools just built are settled before the clock, not under it
        var took  = new double[threads];
        using var start = new Barrier(threads);
        var all = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            start.SignalAndWait();
            long from = Stopwatch.GetTimestamp();
            work(t);
            took[t] = Stopwatch.GetElapsedTime(from).TotalNanoseconds / Texts;
        })).ToArray();
        foreach (var thread in all) thread.Start();
        foreach (var thread in all) thread.Join();
        return took.Max();
    }
}
