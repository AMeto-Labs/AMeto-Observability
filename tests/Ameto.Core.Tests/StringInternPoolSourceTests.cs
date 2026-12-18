using System.Text;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Core.Tests;

/// <summary>
/// #138 items 4 and 6: one source does not take an intern pool from the rest. The pool gives no place back, and a
/// service that wrote ids into its messages took every one of them, 256 a request; from then on each new template and
/// service of every other source rode with its every event, until a restart. A service now holds less than a quarter of
/// what is free, and past its first texts — or past half the pool — a text is taken when it comes again.
///
/// <para>The scenarios are the plan's, on a pool of 4 096: 16 texts of a service at once, half at 2 048.</para>
/// </summary>
public sealed class StringInternPoolSourceTests
{
    private const int Size = 4_096, AtOnce = Size / StringInternPool.AtOnceDivisor, Half = Size / StringInternPool.AtOncePoolDivisor;

    private readonly ManualTimeProvider _clock = new();
    private readonly StringInternPool   _pool;

    public StringInternPoolSourceTests() => _pool = new StringInternPool(Size) { SightsClockForTest = _clock };

    /// <summary>One text of a service, in a request of its own: its index, or -1.</summary>
    private int Take(string text, int service)
    {
        var share = _pool.NewRequestShare();
        int index = _pool.Intern(Encoding.UTF8.GetBytes(text), out string canonical, ref share, service);
        Assert.Equal(text, canonical);                                          // whatever the answer, the text is the text
        Assert.Equal(index >= 0 ? text : "", _pool.Get(index));
        return index;
    }

    private int Name(string service)
    {
        var share = _pool.NewRequestShare();
        return _pool.InternService(Encoding.UTF8.GetBytes(service), out _, ref share);
    }

    /// <summary>
    /// A service nobody has seen, pooled a minute after its first event — or two, where the slot its sight goes into is
    /// another name's for the first of them — and its templates by their second event.
    /// </summary>
    private void AnOrdinaryServiceIsPooled(string name)
    {
        int service = Name(name);
        for (int minute = 0; service < 0 && minute < 2; minute++) { _clock.Advance(StringInternPool.NameSightsApart); service = Name(name); }
        Assert.True(service >= 0, $"the service {name} is not pooled two minutes after its first event");
        for (int i = 0; i < 2 * AtOnce; i++)
            if (Take($"{name} template {i}", service) < 0)
                Assert.True(Take($"{name} template {i}", service) >= 0, $"{name}: template {i} is not pooled at its second event");
    }

    // ── The scenarios ─────────────────────────────────────────────────────────

    [Fact]
    public void A_service_whose_every_text_is_new_takes_its_first_ones_and_no_more()
    {
        int noisy = Name("noisy");
        for (int i = 0; i < 10 * Size; i++) Take($"order {i} paid", noisy);

        Assert.Equal(AtOnce, _pool.HeldForTest(noisy));
        AnOrdinaryServiceIsPooled("quiet");
    }

    /// <summary>Texts that come again — ids that recur, a batch sent again after a 503 — are let in by the second sight, and held by the part.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_service_whose_texts_come_again_stops_at_a_fifth_of_the_pool(bool eachAtOnceAgain)
    {
        int noisy = Name("noisy");
        for (int pass = 0; pass < 4; pass++)
            for (int i = 0; i < 2 * Size; i++)
            {
                Take($"user {i} logged in", noisy);
                if (eachAtOnceAgain) Take($"user {i} logged in", noisy);
            }

        Assert.InRange(_pool.HeldForTest(noisy), eachAtOnceAgain ? Size / 5 - 1 : AtOnce + 1, Size / 5 + 1);
        Assert.True(_pool.ClaimedCount < Half);
        AnOrdinaryServiceIsPooled("quiet");
    }

    [Fact]
    public void Fifty_such_services_leave_room_for_the_next()
    {
        // Pooled at a second sight, a minute on: the names take AtOnce of the pool at once, and the rest of them were one
        // service of none — sixteen such services, and not fifty.
        for (int sight = 0; sight < 3; sight++, _clock.Advance(StringInternPool.NameSightsApart))
            for (int s = 0; s < 50; s++) Name("noisy-" + s);
        int[] noisy = [.. Enumerable.Range(0, 50).Select(s => Name("noisy-" + s))];
        Assert.DoesNotContain(StringInternPool.NoService, noisy);
        for (int i = 0; i < Size; i++)
            foreach (int s in noisy) { Take($"user {i} of {s}", s); Take($"user {i} of {s}", s); }

        Assert.InRange(_pool.ClaimedCount, Half, Size - Size / 20);                 // 4/54 stays free
        Assert.All(noisy, s => Assert.InRange(_pool.HeldForTest(s), AtOnce, Size / 20));
        AnOrdinaryServiceIsPooled("quiet");
    }

    /// <summary>
    /// The scenario the first rule alone does not hold: a name of its own in every batch, a part of its own with it. And
    /// the one the second alone does not: each batch sent again. Names are then taken a minute apart at the soonest, and
    /// what their events say is nobody's, one part for all of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Noise_under_a_name_of_its_own_in_every_batch_leaves_room_for_the_next(bool sentAgain)
    {
        for (int batch = 0; batch < 2 * Size; batch++)
        {
            for (int sent = 0; sent < (sentAgain ? 2 : 1); sent++)
            {
                int service = Name("run-" + batch);
                if (service < 0) service = Name("run-" + batch);                    // the block's lookup, then the record's
                for (int i = 0; i < 4; i++) Take($"run {batch} step {i}", service);
                _clock.Advance(TimeSpan.FromMilliseconds(100));
            }
        }

        Assert.True(_pool.ClaimedCount < Size * 3 / 4, $"the noise holds {_pool.ClaimedCount} of {Size} places");
        Assert.True(_pool.HeldForTest(StringInternPool.NoService) <= Size / 4);
        AnOrdinaryServiceIsPooled("quiet");
    }

    /// <summary>What a noisy service says over and over is pooled, whatever it holds besides.</summary>
    [Fact]
    public void A_noisy_services_own_templates_are_pooled_at_their_second_event()
    {
        int noisy = Name("noisy");
        for (int i = 0; i < 10 * Size; i++)
        {
            Take($"order {i} paid", noisy);
            if (i % 100 == 0) { Take($"template {i / 100 % 50}", noisy); Take($"template {i / 100 % 50}", noisy); }
        }
        for (int t = 0; t < 50; t++) Assert.True(_pool.TryGet($"template {t}", out _, out _), $"template {t}");
    }

    /// <summary>The bound of the rules: events with no service.name share one part, so a template of one may find it spent — and a named service beside them does not.</summary>
    [Fact]
    public void Events_with_no_service_share_one_part_and_a_named_service_is_not_touched_by_it()
    {
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < Size; i++) { Take($"user {i} logged in", StringInternPool.NoService); Take($"user {i} logged in", StringInternPool.NoService); }

        Assert.InRange(_pool.HeldForTest(StringInternPool.NoService), Size / 5 - 1, Size / 5 + 1);
        Assert.Equal(-1, Take("a template", StringInternPool.NoService));
        Assert.Equal(-1, Take("a template", StringInternPool.NoService));
        AnOrdinaryServiceIsPooled("quiet");
    }

    /// <summary>The part is of the pool's text as well as of its places: a few long texts of one service do not spend the budget of all.</summary>
    [Fact]
    public void A_service_of_long_texts_stops_at_a_fifth_of_the_pools_text()
    {
        const int Budget = 100_000, Long = 1_000;
        var pool  = new StringInternPool(Size, maxPooledChars: Budget);
        var share = InternShare.Unlimited;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < 200; i++)
            {
                string text = i.ToString("D8").PadRight(Long, 'x');
                pool.Intern(text, out _, ref share, service: 7);
                pool.Intern(text, out _, ref share, service: 7);
            }
        Assert.InRange(pool.PooledChars, Budget / 5 - Long, Budget / 5 + Long);
    }

    /// <summary>Half the pool gone in text is half the pool gone: many services of a few long texts each are past taking anything at once too.</summary>
    [Fact]
    public void Past_half_of_its_text_a_pool_takes_what_comes_again()
    {
        const int Budget = 100_000, Long = 1_000;
        var pool  = new StringInternPool(Size, maxPooledChars: Budget);
        var share = InternShare.Unlimited;
        for (int service = 0; service < 200; service++) pool.Intern(service.ToString("D8").PadRight(Long, 'x'), out _, ref share, service);
        Assert.Equal(Budget / 2, pool.PooledChars);
        Assert.True(pool.Intern(199.ToString("D8").PadRight(Long, 'x'), out _, ref share, service: 199) >= 0);
    }

    // ── A service name ────────────────────────────────────────────────────────

    /// <summary>However often a request asks for a name, and the request sent again with it, it is one sight: the second is a minute later.</summary>
    [Fact]
    public void A_names_second_sight_is_a_minute_after_its_first()
    {
        for (int i = 0; i < AtOnce; i++) Assert.True(Name("svc-" + i) >= 0);        // at once

        for (int s = 0; s < 59; s++) { Assert.Equal(-1, Name("late")); _clock.Advance(TimeSpan.FromSeconds(1)); }
        Assert.Equal(-1, Name("late"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Name("late") >= 0);

        Assert.True(Take("a text waits for no clock", service: 0) >= 0);            // the minute is a name's alone
    }

    /// <summary>
    /// Names that share a slot are all pooled, however often each is asked for: the slot is one name's for its minute, then
    /// the next one's. They took it from each other at every request, and neither was pooled until a restart — nor was
    /// the pool far from saying it was spent, with each of those requests counted as a text turned away.
    /// </summary>
    [Fact]
    public void Names_that_share_a_slot_are_all_pooled_within_minutes()
    {
        const int Waiting = 3;
        int signalled = 0;
        var pool = new StringInternPool(Size, new TextSights(1, StringInternPool.NameSightsApart, _clock));
        pool.PoolExhausted += _ => signalled++;
        for (int i = 0; i < Half; i++) pool.Intern("name " + i);

        for (int second = 0; second < Waiting * 60; second++)
        {
            for (int n = 0; n < Waiting; n++) pool.Intern("waits " + n);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        for (int n = 0; n < Waiting; n++) Assert.True(pool.Intern("waits " + n) >= 0, $"name {n} is not pooled after {Waiting} minutes");
        Assert.Equal((Waiting, 0), (pool.RefusedCount, signalled));
    }

    /// <summary>The same through a log pool's own table, whose slots are as many as its places: of this many names some share one.</summary>
    [Fact]
    public void Every_service_asked_for_each_second_is_pooled_within_minutes()
    {
        const int Places = 1_024, Waiting = 150;                                    // a dozen pairs of them in one slot, by the birthday rule
        var pool  = new StringInternPool(Places) { SightsClockForTest = _clock };
        var share = InternShare.Unlimited;
        for (int i = 0; i < Places / StringInternPool.AtOnceDivisor; i++) Assert.True(pool.InternService("svc-" + i, out _, ref share) >= 0);

        for (int second = 0; second < 10 * 60; second++)
        {
            for (int n = 0; n < Waiting; n++) pool.InternService("waits " + n, out _, ref share);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        string[] left = [.. Enumerable.Range(0, Waiting).Select(n => "waits " + n).Where(n => pool.InternService(n, out _, ref share) < 0)];
        Assert.True(left.Length == 0, $"not pooled after ten minutes: {string.Join(", ", left)}");
        Assert.InRange(pool.RefusedCount, Waiting, 2 * Waiting);                    // one a name, and not one a request
    }

    // ── What is under no rule ─────────────────────────────────────────────────

    /// <summary>A text interned with no word of whose it is — the server's own, a metric label — is taken as ever, to the last place.</summary>
    [Fact]
    public void A_pool_that_is_not_told_whose_its_texts_are_fills_as_before()
    {
        int signalled = 0;
        _pool.PoolExhausted += _ => signalled++;
        for (int i = 0; i < Size; i++) Assert.Equal(i, _pool.Intern("label " + i));
        Assert.Equal((0, 0L), (signalled, _pool.RefusedCount));
        Assert.Equal(-1, _pool.Intern("one more"));
        Assert.Equal(1, signalled);
        Assert.Equal(0, _pool.HeldByAllForTest());
    }

    /// <summary>What recovery restored is on nobody's account — a pool row names no owner — and takes room all the same.</summary>
    [Fact]
    public void Restored_texts_are_nobodys_and_their_places_are_not_free()
    {
        for (int i = 0; i < Size - 100; i++) _pool.ForceIntern(i, "restored " + i);
        Assert.Equal(0, _pool.HeldByAllForTest());

        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < 200; i++) Take($"new {i}", service: 3);
        Assert.Equal(20, _pool.HeldForTest(3));                                     // a fifth of the hundred that were free

        Assert.True(Take("restored 5", service: 4) == 5 && _pool.HeldForTest(4) == 0);   // a hit: it stays nobody's
    }

    // ── The hit, the counts, the signal ───────────────────────────────────────

    [Fact]
    public void A_hit_allocates_nothing_and_changes_no_account()
    {
        int service = Name("svc"), index = Take("GET /orders/{Id}", service);
        var share   = _pool.NewRequestShare();
        byte[] text = Encoding.UTF8.GetBytes("GET /orders/{Id}");
        int held    = _pool.HeldByAllForTest();

        var read = AllocationWindows.Measure(64, _ =>
        {
            for (int i = 0; i < 1_000; i++)
                if (_pool.Intern(text, out string _, ref share, service) != index) throw new InvalidOperationException("not a hit");
        });
        Assert.True(read.Fewest < 64, $"a thousand hits allocated {read}");
        Assert.Equal(held, _pool.HeldByAllForTest());
    }

    /// <summary>Threads race for the same texts and for their own: every text in the pool is on one account, once, and a part is passed by no more than the threads that asked at once.</summary>
    [Fact]
    public void Racing_threads_leave_accounts_that_add_up()
    {
        const int Threads = 8, Texts = 2_000;
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, t =>
        {
            for (int pass = 0; pass < 3; pass++)
                for (int i = 0; i < Texts; i++)
                {
                    var share = InternShare.Unlimited;
                    _pool.Intern($"shared {i}", out _, ref share, service: t % 2);
                    _pool.Intern($"own {t} {i}", out _, ref share, service: 2 + t);
                }
        });

        int pooled = 0;
        for (int i = 0; i < Texts; i++)
        {
            if (_pool.TryGet($"shared {i}", out _, out _)) pooled++;
            for (int t = 0; t < Threads; t++) if (_pool.TryGet($"own {t} {i}", out _, out _)) pooled++;
        }
        Assert.Equal(pooled, _pool.HeldByAllForTest());
        for (int s = 0; s < 2 + Threads; s++) Assert.InRange(_pool.HeldForTest(s), AtOnce, Size / 5 + Threads);
    }

    /// <summary>The pool no longer fills, so it says it is spent at the text that would have filled it, once — and whose most of it is.</summary>
    [Fact]
    public void The_pool_says_it_is_spent_when_it_would_have_been_and_names_who_took_most()
    {
        var signals = new List<(int Size, long Of, (string, int) Most)>();
        _pool.PoolExhausted += size => signals.Add((size, _pool.ClaimedCount + _pool.RefusedCount, _pool.LargestSource()));

        int quiet = Name("quiet"), noisy = Name("noisy");
        for (int i = 0; i < 5; i++) Take("template " + i, quiet);
        for (int i = 0; i < Size - 7; i++) Take($"order {i} paid", noisy);
        Assert.Equal((Size, (long)Size, ("noisy", AtOnce)), Assert.Single(signals));

        for (int i = 0; i < 2 * Size; i++) Take($"order {i} refunded", noisy);
        Assert.Single(signals);
    }

    /// <summary>A new service's name asked for at each of its events is one text turned away, not one an event: a busy service's first minute is no word of a pool spent.</summary>
    [Fact]
    public void A_name_asked_for_again_within_its_minute_is_counted_once()
    {
        int signalled = 0;
        _pool.PoolExhausted += _ => signalled++;
        for (int i = 0; i < AtOnce; i++) Name("svc-" + i);
        for (int i = 0; i < 2 * Size; i++) Assert.Equal(-1, Name("busy"));
        Assert.Equal((1L, 0), (_pool.RefusedCount, signalled));
    }

    /// <summary>The pool of a tier's span names and that of their services: the second half by what comes again, and the same count and the same signal.</summary>
    [Fact]
    public void A_pool_with_the_second_rule_alone_fills_by_what_comes_again()
    {
        int signalled = 0;
        var pool = new StringInternPool(Size, new TextSights(Size, StringInternPool.NameSightsApart, _clock));
        pool.PoolExhausted += _ => signalled++;
        for (int i = 0; i < Half; i++) Assert.Equal(i, pool.Intern("name " + i));
        for (int again = 0; again < Size; again++) Assert.Equal(-1, pool.Intern("late"));
        Assert.Equal((1L, 0), (pool.RefusedCount, signalled));

        // Names once each, until with the ones counted the pool would be full. One whose slot is another's is not counted.
        for (int i = 0; i < 2 * Size && signalled == 0; i++) pool.Intern("once " + i);
        Assert.Equal((Half, 1), (pool.RefusedCount, signalled));

        _clock.Advance(StringInternPool.NameSightsApart);
        pool.Intern("late again");                                                  // a slot of its own, whatever took the other
        _clock.Advance(StringInternPool.NameSightsApart);
        Assert.Equal(Half, pool.Intern("late again"));
    }

    /// <summary>A text longer than the pool ever takes is turned away as before: no account, no sight, no count, whichever rules the pool has.</summary>
    [Fact]
    public void A_text_too_long_to_pool_is_under_no_rule()
    {
        byte[] tooLong = Encoding.UTF8.GetBytes(new string('x', StringInternPool.DefaultMaxPooledTextChars + 1));
        var past = new StringInternPool(4, new TextSights(4));
        for (int i = 0; i < 2; i++) past.Intern("name " + i);
        for (int i = 0; i < 10; i++)
        {
            var share = InternShare.Unlimited;
            Assert.Equal(-1, _pool.Intern(tooLong, out string kept, ref share, service: 1));
            Assert.Equal(tooLong.Length, kept.Length);
            Assert.Equal(-1, past.Intern(tooLong, out _));
        }
        Assert.Equal((0L, 0L, 0), (_pool.RefusedCount, past.RefusedCount, _pool.HeldByAllForTest()));
    }

    /// <summary>Half the places gone is half the pool gone: services of a hundred short texts each are past taking anything at once there too.</summary>
    [Fact]
    public void Past_half_of_its_places_a_pool_takes_what_comes_again()
    {
        int taken = 0;
        for (int service = 0; service < Size; service++) if (Take("text of " + service, service) >= 0) taken++;
        Assert.Equal(Half, taken);
        Assert.True(Take("text of " + (Size - 1), Size - 1) >= 0);
    }

    [Fact]
    public void A_cleared_pool_starts_its_accounts_over()
    {
        int noisy = Name("noisy");
        for (int i = 0; i < Size / 2; i++) Take($"order {i} paid", noisy);
        _pool.Clear();
        Assert.Equal((0, 0L, 0), (_pool.HeldByAllForTest(), _pool.RefusedCount, _pool.ClaimedCount));
        Assert.Equal(("(none)", 0), _pool.LargestSource());
        Assert.True(Take("order 1 paid", Name("noisy")) >= 0);
    }
}
