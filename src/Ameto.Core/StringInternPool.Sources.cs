using System.Collections.Concurrent;

namespace Ameto.Core;

/// <summary>
/// WHOSE TEXT A POOL TAKES (#138 items 4 and 6). A pool never gives a place back, and one request's share bounds only
/// that request: a service that writes its ids into its messages took every place there was, 256 a request, in some
/// 143 000 events, and from then on every new template and service of every other source was carried by each event of
/// its own, in memory and in the WAL, until a restart.
///
/// <para>Two rules, on a miss alone — a text the pool holds is found as ever:</para>
/// <list type="bullet">
///   <item><b>A service's part.</b> It takes a new text while it holds less than a quarter of what is still free
///   (<see cref="ServicePartDivisor"/>). One noisy service stops at a fifth of the pool, fifty of them at some 1 200
///   places each, and something is always free for the next.</item>
///   <item><b>A second sight.</b> Its first 256 texts are taken at once (<see cref="AtOnceDivisor"/>), as every text was;
///   past them, and for every service once the pool is half full, a text is taken when it comes again
///   (<see cref="TextSights"/>).</item>
/// </list>
/// <para>Neither is enough alone. A noisy text does come again — an id that recurs, a batch sent again after a 503 — and
/// the second rule lets it in; a service name of its own in every batch gets each of them a part of its own, and the
/// first rule lets them in.</para>
///
/// <para>The account is the pool index of the service the text is under. Service names have one account between them, and
/// so have the texts of events with no service, or with one this pool did not take: a source that names no
/// <c>service.name</c> shares its part with every other such source, and is promised no place.</para>
///
/// <para>The rules are for <see cref="Intern(ReadOnlySpan{byte}, out string, ref InternShare, int)"/> and
/// <see cref="InternService(ReadOnlySpan{byte}, out string, ref InternShare)"/> alone. A text interned with no word of
/// whose it is — the server's own constant ones, a metric label — is taken as ever. What recovery restored
/// (<see cref="ForceIntern"/>) is nobody's: it is on no account, and its places are not free.</para>
/// </summary>
public sealed partial class StringInternPool
{
    /// <summary>The service of a text whose event names none, or one that is not in this pool.</summary>
    public const int NoService = -1;

    /// <summary>The account service names share, as the <c>service</c> of the name itself.</summary>
    private const int ServiceNames = -2;

    /// <summary>A text interned with no word of whose it is: no rule but the pool's bounds.</summary>
    private const int Anyones = -3;

    /// <summary>
    /// A service holds less than one part in this many of what is free. A quarter: one noisy service then stops at 1/5 of
    /// the pool, n of them at 1/(n + 4) each, and 4/(n + 4) stays free.
    /// </summary>
    internal const int ServicePartDivisor = 4;

    /// <summary>
    /// The pool's size over this is what a service takes at once: 256 texts of 65 536, the most one request may add
    /// (<see cref="RequestShareDivisorTexts"/>) — more templates than most services have, so most never meet the rule.
    /// </summary>
    internal const int AtOnceDivisor = 256;

    /// <summary>Past one part in this many of the pool, places or text, taken, nothing is taken at once: what is left is for what comes again.</summary>
    internal const int AtOncePoolDivisor = 2;

    /// <summary>The most texts remembered at their first sight: 16 Ki, 64 KiB a pool. Four times as many took hardly a text more in the model.</summary>
    internal const int MostTextSights = 16 * 1024;

    /// <summary>The most service names remembered at their first sight: 4 Ki, 32 KiB with their times.</summary>
    internal const int MostNameSights = 4 * 1024;

    /// <summary>
    /// How long after its first sight a service name's second one counts. A request asks for its service at its block and
    /// again at each record, and a sender repeats a request it was answered 503 for within seconds; counted each time,
    /// names of one batch apiece took the whole of their account, and a new ordinary service was not pooled again until a
    /// restart. The price is a minute of a new service's own name beside its events, once the names have their
    /// <see cref="AtOnceDivisor"/> places or the pool is half full.
    /// </summary>
    internal static readonly TimeSpan NameSightsApart = TimeSpan.FromMinutes(1);

    /// <summary>What one service took: texts, and their UTF-16 units.</summary>
    private sealed class Account
    {
        public int  Texts;
        public long Chars;
    }

    /// <summary>The accounts and the first sights, made with the first text that comes with a service: a pool that takes none holds neither.</summary>
    private sealed class Sources(int maxPoolSize, TimeProvider clock)
    {
        public readonly ConcurrentDictionary<int, Account> ByService = new();
        public readonly Account    None  = new();
        public readonly Account    Names = new();
        public readonly TextSights TextsSeen = new(TextSights.SlotsFor(maxPoolSize, MostTextSights));
        public readonly TextSights NamesSeen = new(TextSights.SlotsFor(maxPoolSize, MostNameSights), NameSightsApart, clock);

        public Account Of(int service) => service switch
        {
            ServiceNames => Names,
            < 0          => None,
            _            => ByService.TryGetValue(service, out var account) ? account : ByService.GetOrAdd(service, static _ => new Account()),
        };
    }

    private Sources? _sources;
    private readonly TextSights? _secondHalf;
    private long     _refused;
    private long     _refusedChars;

    /// <summary>The clock a service name's two sights are measured on; a test sets its own before the pool's first text.</summary>
    internal TimeProvider SightsClockForTest { private get; set; } = TimeProvider.System;

    /// <summary>
    /// A pool with the second rule alone, for texts whose source it is not told (<c>SpanStringPools</c>): its first half
    /// is taken at once, the rest by what <paramref name="secondHalf"/> sees again. The sights are the caller's, and may
    /// outlive the pool: a name of the last tier's pool is then taken at once into the next one's.
    /// </summary>
    internal StringInternPool(int maxPoolSize, TextSights secondHalf) : this(maxPoolSize) => _secondHalf = secondHalf;

    /// <summary>
    /// New texts the rules turned away, until the pool said so (<see cref="PoolExhausted"/>); not counted after. A text a
    /// service brings again past its part is counted again: nothing remembers it, and each event carries it again. A
    /// service name that waits for another's slot (<see cref="TextSights"/>) is counted when it gets it.
    /// </summary>
    public long RefusedCount => Interlocked.Read(ref _refused);

    /// <summary>
    /// As <see cref="Intern(ReadOnlySpan{byte}, out string, ref InternShare)"/>, for the service name itself: on the
    /// account all names share, and taken at a second sight only <see cref="NameSightsApart"/> after the first — so
    /// however often one request asks for a name, it is one sight of it.
    /// </summary>
    public int InternService(ReadOnlySpan<byte> utf8, out string canonical, ref InternShare share) =>
        Intern(utf8, out canonical, ref share, ServiceNames);

    /// <inheritdoc cref="InternService(ReadOnlySpan{byte}, out string, ref InternShare)"/>
    public int InternService(string name, out string canonical, ref InternShare share) =>
        Intern(name, out canonical, ref share, ServiceNames);

    /// <summary>
    /// <see cref="Claim(string, out string)"/> for a text of <paramref name="service"/>: past its rules the text itself,
    /// unpooled. The count is read and the place taken with no lock between them, so a service may hold a place more for
    /// every thread that asks at once.
    /// </summary>
    private int ClaimFor(string text, out string canonical, int service)
    {
        canonical   = text;
        var sources = Volatile.Read(ref _sources) ?? MakeSources();
        var account = sources.Of(service);
        if (!MayTake(account, text, service == ServiceNames ? sources.NamesSeen : sources.TextsSeen, out bool isNew))
            return isNew ? Refused(text.Length) : -1;

        int index = Claim(text, out canonical, out bool kept);
        if (kept)
        {
            Interlocked.Increment(ref account.Texts);
            Interlocked.Add(ref account.Chars, text.Length);
        }
        return index;
    }

    private Sources MakeSources()
    {
        var made = new Sources(_maxPoolSize, SightsClockForTest);
        return Interlocked.CompareExchange(ref _sources, made, null) ?? made;
    }

    /// <summary>
    /// Whether <paramref name="account"/> may take <paramref name="text"/> now. Only a text inside the account's part is
    /// remembered: one past it is turned away whatever it was before. <paramref name="isNew"/>: not a text that is
    /// remembered and came again too soon — a service name each event of its first minute asks for is one text — nor one
    /// that waits for its slot, as each of its events would be new.
    /// </summary>
    private bool MayTake(Account account, string text, TextSights seen, out bool isNew)
    {
        isNew = true;
        int  held      = Volatile.Read(ref account.Texts);
        int  free      = _maxPoolSize - ClaimedCount;
        long freeChars = _maxPooledChars - PooledChars;
        if (held >= Math.Max(1, free / ServicePartDivisor)
            || Volatile.Read(ref account.Chars) >= Math.Max(1, freeChars / ServicePartDivisor)) return false;

        bool atOnce = held < Math.Max(1, _maxPoolSize / AtOnceDivisor) && !PastItsHalf();
        return atOnce || seen.Again(text, out isNew);
    }

    /// <summary>The second rule alone, for a pool made with the caller's sights: <see cref="MayTake"/> with no account.</summary>
    private int ClaimPastHalf(string text, out string canonical, TextSights seen)
    {
        if (PastItsHalf() && !seen.Again(text, out bool isNew))
        {
            canonical = text;
            return isNew ? Refused(text.Length) : -1;
        }
        return Claim(text, out canonical);
    }

    /// <summary>Whether the part of the pool that is taken at once is gone, in places or in text.</summary>
    private bool PastItsHalf() =>
        ClaimedCount >= _maxPoolSize / AtOncePoolDivisor || PooledChars >= _maxPooledChars / AtOncePoolDivisor;

    /// <summary>
    /// A text the rules turned away. The pool no longer fills, so <see cref="PoolExhausted"/> is raised when what it took
    /// and what it turned away make up its size, in places or in text: at the text that would have filled it. Counted
    /// until then and not after, as <see cref="Exhausted"/> only reads after its signal: every thread that ingests noise
    /// passes here.
    /// </summary>
    private int Refused(int length)
    {
        if (Volatile.Read(ref _exhaustedSignalled) == 0)
        {
            long texts = ClaimedCount + Interlocked.Increment(ref _refused);
            long chars = PooledChars + Interlocked.Add(ref _refusedChars, length);
            if (texts >= _maxPoolSize || chars >= _maxPooledChars) return Exhausted();
        }
        return -1;
    }

    /// <summary>
    /// The service that took most of the pool, for the line that says the pool turns texts away; "(service names)" and
    /// "(no service)" for the two accounts that are no one service's, "(none)" when nothing came with one.
    /// </summary>
    public (string Service, int Texts) LargestSource()
    {
        if (Volatile.Read(ref _sources) is not { } sources) return ("(none)", 0);
        (string Service, int Texts) most = ("(none)", 0);
        if (sources.None.Texts  > most.Texts) most = ("(no service)", sources.None.Texts);
        if (sources.Names.Texts > most.Texts) most = ("(service names)", sources.Names.Texts);
        foreach (var (index, account) in sources.ByService)
            if (account.Texts > most.Texts) most = (Get(index), account.Texts);
        return most;
    }

    /// <summary>Test hook: what <paramref name="service"/> holds of the pool, in texts.</summary>
    internal int HeldForTest(int service) => Volatile.Read(ref _sources)?.Of(service).Texts ?? 0;

    /// <summary>Test hook: what all the accounts hold together.</summary>
    internal int HeldByAllForTest()
    {
        if (Volatile.Read(ref _sources) is not { } sources) return 0;
        int all = sources.None.Texts + sources.Names.Texts;
        foreach (var (_, account) in sources.ByService) all += account.Texts;
        return all;
    }
}
