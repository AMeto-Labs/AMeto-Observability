using System.Collections.Concurrent;

namespace Ameto.Core;

/// <summary>
/// Interns message template strings to avoid storing the same string for every event
/// in the hot-tier. The index (int) is stored in LogEventHeader.MessageTemplatePoolIndex.
///
/// Thread-safe. Lock-free for reads: string → index is a ConcurrentDictionary; index →
/// string is a plain array indexed by the id — a bounds check and a load, where the
/// dictionary lookup cost a hash, a bucket walk and a compare per resolved event (twice
/// per materialised hot event, once per header the scan's service memo misses). The
/// array grows under a lock and every slot store happens under that same lock, so a
/// growth can never lose a store; readers take the reference once and index it, and a
/// slot holds either its string or null (not yet interned in that copy).
/// Maximum pool size is capped to prevent unbounded growth (eviction is not implemented —
/// templates are typically low-cardinality).
///
/// <para>The cap is per instance. <see cref="Shared"/> keeps the 65 536 the logs tier has
/// always had; a caller interning a different population — metric label keys and values —
/// builds its own pool with its own bound, so a high-cardinality label cannot saturate the
/// pool log templates are indexed in (every event past that point would carry its own
/// template string, permanently).</para>
/// </summary>
public sealed partial class StringInternPool
{
    /// <summary>The cap <see cref="Shared"/> and the parameterless constructor use.</summary>
    public const int DefaultMaxPoolSize = 65536;

    /// <summary>
    /// How many UTF-16 units of text a pool claims at the most, by default: 16 Mi, 32 MiB (what recovery
    /// restores is held on top of it: <see cref="RestoredChars"/>). The cap on
    /// the COUNT of strings bounded nothing in bytes, and a pool keeps every string for the life of
    /// the process: 26 distinct templates of 4 M characters pinned 206 MiB (the 27th ran the heap
    /// out), and 65 536 distinct 10 KB stack traces would be ~1.3 GB — left behind by batches refused
    /// 413 or 503 as well. Past it a miss is answered as on a full pool: a fresh string, unpooled
    /// (index -1), which the batch that holds it is charged for.
    /// </summary>
    public const long DefaultMaxPooledChars = 16L << 20;

    /// <summary>
    /// The longest text a pool takes, by default, in UTF-16 units: 16 Ki (round-5 review M-E). The text
    /// budget had no cap per text, so two or three long ones — a pair of 8 MB single-record requests
    /// took 94 % of it — spent it for every tenant for the life of the process, and every new template
    /// and service after them stayed unpooled: carried in each WAL entry, a string per event. A longer
    /// text is answered as on a full pool (index -1, the string itself), without spending anything or
    /// signalling <see cref="PoolExhausted"/>; spending the budget now takes a thousand distinct texts
    /// of this length. It also keeps every poolable text within <see cref="DecodeInPlaceBytes"/> as UTF-8
    /// (three bytes a unit at the most), so a hit never decodes a string of its own (round-5 L-11).
    /// </summary>
    public const int DefaultMaxPooledTextChars = 16 * 1024;

    private const int InitialSlots = 1024;

    /// <summary>
    /// UTF-8 input longer than this is decoded straight into its own string for the lookup: a pooled
    /// char buffer that long would stay with the shared array pool after the call. No text a pool of
    /// the default cap takes is that long (<see cref="DefaultMaxPooledTextChars"/>).
    /// </summary>
    internal const int DecodeInPlaceBytes = 64 * 1024;

    private readonly int                               _maxPoolSize;
    private readonly long                              _maxPooledChars;
    private readonly int                               _maxTextChars;
    private readonly int                               _initialSlots;
    private readonly ConcurrentDictionary<string, int> _stringToIndex = new(StringComparer.Ordinal);
    private volatile string?[]                         _indexToString;
    private readonly Lock                              _slotLock       = new();
    private          int                               _nextIndex      = 0;
    private          long                              _pooledChars;
    private          long                              _restoredChars;

    public static readonly StringInternPool Shared = new();

    /// <summary>
    /// Test seam fired right after a claim's <c>TryAdd</c> linked its string → index mapping, before the
    /// claim counts the string as kept — where the dictionary's own <c>GrowTable</c> throws, out of
    /// <c>TryAdd</c> itself, when the heap is out (#126 review F5, round-5 L-14). Null in production.
    /// </summary>
    internal Action? OnClaimedForTest;

    /// <summary>
    /// Test seam fired by <see cref="ForceIntern"/> between storing the slot and mapping the string —
    /// where the second of the two runs out of memory (round-5 L-14). Null in production.
    /// </summary>
    internal Action? OnRestoredSlotStoredForTest;

    public StringInternPool() : this(DefaultMaxPoolSize) { }

    /// <param name="maxPoolSize">How many distinct strings this pool will ever hold. Past it
    /// every miss is answered with a fresh, unpooled string (index -1) and
    /// <see cref="PoolExhausted"/> fires once.</param>
    /// <param name="maxPooledChars">How much text it holds, in UTF-16 units (<see cref="DefaultMaxPooledChars"/>);
    /// past it a miss is answered the same way.</param>
    /// <param name="maxTextChars">The longest text it takes, in UTF-16 units (<see cref="DefaultMaxPooledTextChars"/>);
    /// a longer one is answered as on a full pool, without spending anything.</param>
    public StringInternPool(int maxPoolSize, long maxPooledChars = DefaultMaxPooledChars, int maxTextChars = DefaultMaxPooledTextChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPooledChars, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTextChars, 1);
        _maxPoolSize    = maxPoolSize;
        _maxPooledChars = maxPooledChars;
        _maxTextChars   = maxTextChars;
        _initialSlots   = Math.Min(InitialSlots, maxPoolSize);
        _indexToString  = new string?[_initialSlots];
    }

    /// <summary>The most distinct strings this pool holds before it stops pooling.</summary>
    public int MaxPoolSize => _maxPoolSize;

    /// <summary>The most text this pool holds, in UTF-16 units.</summary>
    public long MaxPooledChars => _maxPooledChars;

    /// <summary>The longest text this pool takes, in UTF-16 units.</summary>
    public int MaxTextChars => _maxTextChars;

    /// <summary>The text this pool claimed, in UTF-16 units — at most its budget (see <see cref="DefaultMaxPooledChars"/>). What recovery restored is <see cref="RestoredChars"/>, on top.</summary>
    /// <remarks>A volatile read, whole on any platform: <c>Interlocked.Read</c> is an exchange, a write to the line every
    /// ingest thread reads the pool's fields from, and the rules of #138 read this on each miss.</remarks>
    public long PooledChars => Volatile.Read(ref _pooledChars);

    /// <summary>
    /// The text recovery restored (<see cref="ForceIntern"/>), in UTF-16 units: held outside the budget, which bounds
    /// what this process claims. A replay restores every row a log needs, and a log an earlier version wrote can
    /// hold more than today's budget; counted against it, that left every new text unpooled for the life of the
    /// process (round-5 L-14).
    /// </summary>
    public long RestoredChars => Interlocked.Read(ref _restoredChars);

    /// <summary>
    /// Raised once, the first time the pool saturates. Past that point every event carries
    /// its own template string in the hot tier instead of a 2-byte pool index, so memory per
    /// event rises permanently and never recovers (there is no eviction). That used to happen
    /// in complete silence; the storage layer subscribes so it reaches the operator. A pool that
    /// is told whose its texts are does not fill: there it is raised once the texts it took and
    /// the ones it turned away would have filled it (#138).
    /// </summary>
    public event Action<int>? PoolExhausted;

    private int _exhaustedSignalled;

    public int Intern(string template) => Intern(template, out _);

    /// <summary>
    /// The one place an index is claimed. Everything else routes through it, so the
    /// index→string publication order is reasoned about once.
    ///
    /// <para><paramref name="canonical"/> is NEVER resolved through <see cref="Get"/>. When
    /// <c>TryAdd</c> published the key — and therefore the index — BEFORE
    /// <see cref="SetSlot"/> stored the index→string slot, a thread that lost the race and read
    /// the winner's index in that window saw <see cref="Get"/> return
    /// <see cref="string.Empty"/> (the slot still null). The caller stored that empty string as
    /// the event's template, the hot tier prefers an attached string over the pool (a <c>??</c>
    /// does not catch <c>""</c>), and the event was served with no template at all while the
    /// WAL pool row was skipped as empty. Measured at 4 875 events out of 8 threads × 64 fresh
    /// names × 200 rounds.</para>
    ///
    /// <para>So: the winner returns the very instance it stored, and a loser re-probes the
    /// dictionary, whose KEY is the winner's instance and is present by the time
    /// <c>TryAdd</c> failed. Since #126 review F5 the slot is stored BEFORE the mapping is
    /// published (see the claim itself), which closes that window for every reader of
    /// <see cref="Get"/> as well, and an OutOfMemoryException between the two can no longer
    /// leave a published index with an empty slot.</para>
    /// </summary>
    private int Claim(string template, out string canonical) => Claim(template, out canonical, out _);

    /// <summary><see cref="Claim(string, out string)"/>; <paramref name="kept"/>: this very string is the one the pool keeps now.</summary>
    private int Claim(string template, out string canonical, out bool kept)
    {
        canonical = template;
        kept      = false;

        // Longer than one text may be (DefaultMaxPooledTextChars): its own string, unpooled, nothing spent.
        if (template.Length > _maxTextChars) return -1;

        // Fast reject once saturated, so a saturated pool's misses do not keep incrementing
        // the counter (a stream of new templates could carry it round to negative ids).
        if (_nextIndex >= _maxPoolSize)
            return Exhausted();

        // The text budget (DefaultMaxPooledChars): taken before the claim, given back by every way
        // out of it that does not keep the string.
        long length = template.Length;
        if (Interlocked.Add(ref _pooledChars, length) > _maxPooledChars)
        {
            Interlocked.Add(ref _pooledChars, -length);
            return Exhausted();
        }
        try
        {
            return ClaimIndex(template, out canonical, ref kept);
        }
        finally
        {
            if (!kept) Interlocked.Add(ref _pooledChars, -length);
        }
    }

    /// <summary><see cref="Claim"/> past its budget check: the index, and the slot and the mapping. <paramref name="kept"/> is set once this string is the one the pool keeps.</summary>
    private int ClaimIndex(string template, out string canonical, ref bool kept)
    {
        canonical = template;

        // The cap is checked AGAIN on the index actually claimed: two threads missing
        // together at 65535 both pass the check above and one of them claims 65536, an id
        // beyond every slot the pool can hold. The counter overshoots the cap by at most
        // the number of threads racing at the boundary; each overshooter answers -1 and
        // never touches the map.
        int newIdx = System.Threading.Interlocked.Increment(ref _nextIndex) - 1;
        if (newIdx >= _maxPoolSize)
            return Exhausted();

        // THE SLOT BEFORE THE MAPPING (#126 review F5). TryAdd links the key and only then grows
        // its table, and SetSlot may double the slot array: an OutOfMemoryException between the
        // two, with the mapping first, left the string mapped to an index whose slot stayed null,
        // and Get answered "" for it for the life of the pool — a log event carries its service
        // only as this index, so a new service's first batch, answered 503 during a heap peak,
        // left every later event of that service unattributed until a restart. Stored first, a
        // failure leaves either an unreferenced slot (this claim lost, or never published) or
        // the mapping with its slot; and no reader can see a published index with an empty slot.
        SetSlot(newIdx, template);
        bool added;
        try
        {
            added = _stringToIndex.TryAdd(template, newIdx);
            if (added) OnClaimedForTest?.Invoke();
        }
        catch
        {
            // TryAdd links the key and only then grows its table: a growth that throws (the heap is out)
            // leaves the string pooled under this index all the same, and its text stays counted (round-5
            // L-14). Given back, it was text the pool held outside its budget, for the life of the pool.
            // A failure before the link maps nothing, and the claim gives its text back as on any failure.
            kept = _stringToIndex.TryGetValue(template, out int mapped) && mapped == newIdx;
            throw;
        }
        if (added)
        {
            kept = true;
            return newIdx;          // canonical is `template` — the instance just stored
        }

        // Another thread beat us: accept their index AND their instance, from the one
        // structure that is guaranteed to hold both. Our own slot is unreferenced: it is
        // emptied, so the pool does not keep our duplicate of the string alive.
        SetSlot(newIdx, null);
        var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(template.AsSpan(), out string? winner, out int winnerIdx))
        {
            canonical = winner;
            return winnerIdx;
        }

        // Only reachable if Clear() ran between the failed TryAdd and this probe. The old
        // code indexed the dictionary here and would have thrown KeyNotFoundException;
        // answering "not pooled" is the same outcome the caller already handles.
        return -1;
    }

    /// <summary>
    /// Interns a UTF-8 template/name without allocating a <see cref="string"/> on a cache
    /// hit (the common case — templates/service names are low-cardinality and repeat). A
    /// string is materialised only the first time a value is seen. Powers the zero-alloc
    /// OTLP streaming ingest path. Returns -1 for empty input or when the pool is full.
    /// </summary>
    public int Intern(ReadOnlySpan<byte> utf8) => Intern(utf8, out _);

    /// <summary>
    /// As <see cref="Intern(ReadOnlySpan{byte})"/>, but also hands back the pool's OWN
    /// instance of the string (<paramref name="canonical"/>) — the same object
    /// <see cref="Get"/> would return for the returned index.
    ///
    /// <para>Folding the <c>Get</c> into the lookup pays twice: it saves the second
    /// dictionary probe per event, and it lets a caller store the shared instance instead
    /// of a fresh per-event duplicate. A tier that keeps one duplicate template string per
    /// event retains ~100 B/event for the life of the tier, all of it gen2 garbage at
    /// flush.</para>
    ///
    /// <para>When the pool is full (index -1) the value is still materialised once and
    /// returned, since there is no pooled instance to share.</para>
    /// </summary>
    public int Intern(ReadOnlySpan<byte> utf8, out string canonical)
    {
        var unlimited = InternShare.Unlimited;
        return Intern(utf8, out canonical, ref unlimited, Anyones);
    }

    /// <summary>
    /// As <see cref="Intern(ReadOnlySpan{byte}, out string)"/>, within what one caller — one ingest request — may
    /// still add to the pool (<paramref name="share"/>, from <see cref="NewRequestShare"/>; round-6 review R5-M9). A
    /// hit costs nothing of it. A miss past it is answered as on a full pool — a fresh string, unpooled (index -1) —
    /// without spending anything or signalling <see cref="PoolExhausted"/>; a miss within it takes the text from the
    /// share as the pool takes it.
    /// </summary>
    public int Intern(ReadOnlySpan<byte> utf8, out string canonical, ref InternShare share) =>
        Intern(utf8, out canonical, ref share, Anyones);

    /// <summary>
    /// As <see cref="Intern(ReadOnlySpan{byte}, out string, ref InternShare)"/>, for a text an event of
    /// <paramref name="service"/> came with — the service's index in this pool, <see cref="NoService"/> when it has none
    /// here — within what one service may hold of the pool (#138; the rules are in StringInternPool.Sources.cs). A hit
    /// knows no service; a miss past the service's part, or at its first sight, is answered as on a full pool.
    /// </summary>
    public int Intern(ReadOnlySpan<byte> utf8, out string canonical, ref InternShare share, int service)
    {
        if (utf8.IsEmpty) { canonical = string.Empty; return -1; }

        // Too long to be pooled whatever it decodes to — a UTF-16 unit takes three UTF-8 bytes at the
        // most — so it is not looked up: decoded once, into the string its caller keeps (round-5 M-E, L-11).
        if (utf8.Length > 3L * _maxTextChars) { canonical = Decode(utf8); return -1; }

        // Decode UTF-8 → chars for the ordinal lookup. Short by nature ⇒ stack; pool the rare long one,
        // and a very long one is decoded into its own string (see DecodeInPlaceBytes).
        if (utf8.Length > DecodeInPlaceBytes) return Intern(Decode(utf8), out canonical, ref share, service);
        char[]? rented = utf8.Length > 512 ? System.Buffers.ArrayPool<char>.Shared.Rent(utf8.Length) : null;
        Span<char> chars = rented ?? stackalloc char[utf8.Length];
        int charCount = DecodeInto(utf8, chars);
        var key = chars[..charCount];
        try
        {
            // Alternate lookup matches an existing key by span — no string allocation on hit,
            // and the STORED key is the canonical instance, so no follow-up Get is needed.
            var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(key, out string? existing, out int idx))
            {
                canonical = existing;
                return idx;
            }

            // Miss: materialise once and claim. Claim answers with the pooled instance —
            // its own on a win, the winner's on a loss — never through Get() — or with this one,
            // unpooled, for a text longer than the pool takes, past its caller's share or past its service's.
            return ClaimWithin(new string(key), out canonical, ref share, service);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary><c>carriedFrom</c> of <see cref="InternOrCarry(ReadOnlySpan{byte}, out string, StringInternPool, out int)"/>: the text was already here.</summary>
    public const int FoundHere = -1;

    /// <summary><c>carriedFrom</c> of <see cref="InternOrCarry(ReadOnlySpan{byte}, out string, StringInternPool, out int)"/>: the text was in neither pool.</summary>
    public const int FoundNowhere = -2;

    /// <summary>
    /// <see cref="Intern(ReadOnlySpan{byte}, out string)"/> for a pool that REPLACED <paramref name="carryFrom"/>
    /// (the metric label pool's reset): on a miss here, <paramref name="carryFrom"/>'s instance of the text —
    /// when it holds one — is claimed instead of a new string, so a caller still holding that instance keeps
    /// matching it by reference. <paramref name="carriedFrom"/> is the text's index in
    /// <paramref name="carryFrom"/> when it was carried, else <see cref="FoundHere"/> or
    /// <see cref="FoundNowhere"/>.
    ///
    /// <para>A copy of <see cref="Intern(ReadOnlySpan{byte}, out string)"/>'s body, not a layer over it: the
    /// hit — the path every call takes but the first — must cost what that one costs, and that one is the
    /// log ingest path's, which must not gain a parameter or a call to pay for this.</para>
    /// </summary>
    public int InternOrCarry(ReadOnlySpan<byte> utf8, out string canonical, StringInternPool carryFrom, out int carriedFrom)
    {
        carriedFrom = FoundHere;
        if (utf8.IsEmpty) { canonical = string.Empty; return -1; }

        if (utf8.Length > DecodeInPlaceBytes) return InternOrCarry(Decode(utf8), out canonical, carryFrom, out carriedFrom);
        char[]? rented = utf8.Length > 512 ? System.Buffers.ArrayPool<char>.Shared.Rent(utf8.Length) : null;
        Span<char> chars = rented ?? stackalloc char[utf8.Length];
        int charCount = DecodeInto(utf8, chars);
        var key = chars[..charCount];
        try
        {
            var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(key, out string? existing, out int idx))
            {
                canonical = existing;
                return idx;
            }

            if (carryFrom.TryGet(key, out string? carried, out int oldIdx))
            {
                carriedFrom = oldIdx;
                return Claim(carried, out canonical);
            }
            carriedFrom = FoundNowhere;
            return Claim(new string(key), out canonical);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>The string overload of <see cref="InternOrCarry(ReadOnlySpan{byte}, out string, StringInternPool, out int)"/>.</summary>
    public int InternOrCarry(string template, out string canonical, StringInternPool carryFrom, out int carriedFrom)
    {
        carriedFrom = FoundHere;
        var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(template.AsSpan(), out string? existing, out int idx))
        {
            canonical = existing;
            return idx;
        }

        if (carryFrom.TryGet(template.AsSpan(), out string? carried, out int oldIdx))
        {
            carriedFrom = oldIdx;
            return Claim(carried, out canonical);
        }
        carriedFrom = FoundNowhere;
        return Claim(template, out canonical);
    }

    /// <summary>
    /// String overload of <see cref="Intern(ReadOnlySpan{byte}, out string)"/>: interns
    /// <paramref name="template"/> and hands back the pool's own instance, so a caller that
    /// keeps the string alive (the hot tier does, for the life of the tier) keeps the shared
    /// one rather than a per-event duplicate. Falls back to the argument itself when the
    /// pool is full.
    /// </summary>
    public int Intern(string template, out string canonical)
    {
        var unlimited = InternShare.Unlimited;
        return Intern(template, out canonical, ref unlimited, Anyones);
    }

    /// <summary>As <see cref="Intern(string, out string)"/>, within <paramref name="share"/> (see <see cref="Intern(ReadOnlySpan{byte}, out string, ref InternShare)"/>).</summary>
    public int Intern(string template, out string canonical, ref InternShare share) =>
        Intern(template, out canonical, ref share, Anyones);

    /// <summary>As <see cref="Intern(string, out string)"/>, for a text of <paramref name="service"/> (see <see cref="Intern(ReadOnlySpan{byte}, out string, ref InternShare, int)"/>).</summary>
    public int Intern(string template, out string canonical, ref InternShare share, int service)
    {
        if (template.Length > _maxTextChars) { canonical = template; return -1; }   // never pooled: not looked up
        var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(template.AsSpan(), out string? existing, out int idx))
        {
            canonical = existing;
            return idx;
        }

        return ClaimWithin(template, out canonical, ref share, service);
    }

    /// <summary>
    /// <see cref="Claim"/>, for a text its caller's <paramref name="share"/> still covers: past it, the text itself,
    /// unpooled (index -1), nothing spent and nothing signalled. A claim takes the text from the share — one that
    /// lost its race to another caller's claim of the same text too, which over-counts by that text at the most.
    /// </summary>
    private int ClaimWithin(string template, out string canonical, ref InternShare share, int service)
    {
        // Too long to be pooled (bytes can reach here with one): no rule looks at it, nothing remembers or counts it.
        if (share.Texts <= 0 || template.Length > share.Chars || template.Length > _maxTextChars) { canonical = template; return -1; }
        int index = service != Anyones      ? ClaimFor(template, out canonical, service)
                  : _secondHalf is { } seen ? ClaimPastHalf(template, out canonical, seen)
                  :                           Claim(template, out canonical);

        if (index >= 0)
        {
            share.Texts--;
            share.Chars -= template.Length;
        }
        return index;
    }

    /// <summary>
    /// What one ingest request may add to this pool (round-6 review R5-M9): <see cref="RequestShareTexts"/> texts and
    /// <see cref="RequestShareChars"/> UTF-16 units of them. The pool keeps every text for the life of the process,
    /// and its budget was the whole pool's to spend for any request: three requests of distinct 16 000-character
    /// bodies took it all, and every new template and service after them, for every source, stayed unpooled —
    /// carried in each WAL entry, a string per event. A request's share lets spending it take
    /// <see cref="RequestShareDivisorTexts"/> requests of new texts, or <see cref="RequestShareDivisorChars"/> of new
    /// text; a request of templates the pool already holds spends none of it.
    /// </summary>
    public InternShare NewRequestShare() => new(RequestShareTexts, RequestShareChars);

    /// <summary>How many requests' shares make up the pool's count of texts.</summary>
    public const int RequestShareDivisorTexts = 256;

    /// <summary>How many requests' shares make up the pool's text budget: one share is one longest text at the default budget.</summary>
    public const int RequestShareDivisorChars = 1024;

    /// <summary>The new texts one request may add: <see cref="MaxPoolSize"/> / <see cref="RequestShareDivisorTexts"/>, at least one.</summary>
    public int RequestShareTexts => Math.Max(1, _maxPoolSize / RequestShareDivisorTexts);

    /// <summary>The new text one request may add, in UTF-16 units: <see cref="MaxPooledChars"/> / <see cref="RequestShareDivisorChars"/>, at least one longest text.</summary>
    public long RequestShareChars => Math.Max(Math.Min(_maxTextChars, _maxPooledChars), _maxPooledChars / RequestShareDivisorChars);

    /// <summary>
    /// LOOKUP ONLY: the pool's instance of <paramref name="chars"/> and its index when the pool
    /// already holds that text, else false. Nothing is claimed, added or signalled on a miss —
    /// for a reader of text that may not be live (a cold file, where every dead value ever
    /// written would otherwise take a slot this never-evicting pool keeps for the life of the
    /// process). Allocation-free either way.
    /// </summary>
    public bool TryGet(ReadOnlySpan<char> chars, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? canonical, out int index)
    {
        var lookup = _stringToIndex.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(chars, out string? existing, out index))
        {
            canonical = existing;
            return true;
        }
        canonical = null;
        index     = -1;
        return false;
    }

    /// <summary>
    /// As <see cref="TryGet(ReadOnlySpan{char}, out string?, out int)"/>, for UTF-8 — decoded
    /// exactly as <see cref="Intern(ReadOnlySpan{byte}, out string)"/> decodes it. Empty input
    /// is not in the pool (<see cref="Intern(ReadOnlySpan{byte}, out string)"/> never pools it).
    /// </summary>
    public bool TryGet(ReadOnlySpan<byte> utf8, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? canonical, out int index)
    {
        if (utf8.IsEmpty) { canonical = null; index = -1; return false; }

        if (utf8.Length > DecodeInPlaceBytes) return TryGet(Decode(utf8).AsSpan(), out canonical, out index);
        char[]? rented = utf8.Length > 512 ? System.Buffers.ArrayPool<char>.Shared.Rent(utf8.Length) : null;
        Span<char> chars = rented ?? stackalloc char[utf8.Length];
        int charCount = DecodeInto(utf8, chars);
        try { return TryGet(chars[..charCount], out canonical, out index); }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Decodes <paramref name="utf8"/> into <paramref name="chars"/> (at least as long as it: no
    /// UTF-8 sequence decodes to more UTF-16 units than its bytes), U+FFFD for each invalid sequence,
    /// and returns the units written. <see cref="System.Text.Unicode.Utf8.ToUtf16"/>, not the
    /// encoding's GetCharCount and GetChars: their fallback for invalid input allocated as it went —
    /// ~285 MB of garbage interning one body of such bytes.
    /// </summary>
    private static int DecodeInto(ReadOnlySpan<byte> utf8, Span<char> chars)
    {
        System.Text.Unicode.Utf8.ToUtf16(utf8, chars, out _, out int written, replaceInvalidSequences: true);
        return written;
    }

    /// <summary>
    /// A UTF-8 text decoded straight into its own string, as <see cref="DecodeInto"/> decodes — U+FFFD for each
    /// invalid sequence, as <see cref="System.Text.Encoding.UTF8"/> makes it, allocating nothing but the string.
    /// Internal for the ingest path's drop markers (round-5 review L-13), whose GetString allocated ~35 B for
    /// each byte that is not UTF-8 — 140 MB for one record of a 4 MB body.
    /// </summary>
    internal static string Decode(ReadOnlySpan<byte> utf8)
    {
        int length;
        if (System.Text.Unicode.Utf8.IsValid(utf8)) length = System.Text.Encoding.UTF8.GetCharCount(utf8);
        else
        {
            length = 0;
            for (var rest = utf8; !rest.IsEmpty;)
            {
                var status = System.Text.Rune.DecodeFromUtf8(rest, out var rune, out int consumed);
                length += status == System.Buffers.OperationStatus.Done ? rune.Utf16SequenceLength : 1;
                rest = rest[consumed..];
            }
        }
        return string.Create(length, utf8, static (dest, src) => DecodeInto(src, dest));
    }

    /// <summary>Indices claimed so far, capped at <see cref="MaxPoolSize"/> — how full the pool is.</summary>
    public int ClaimedCount => Math.Min(Volatile.Read(ref _nextIndex), _maxPoolSize);

    public string Get(int index)
    {
        var slots = _indexToString;            // one volatile read; index the copy taken
        return (uint)index < (uint)slots.Length ? slots[index] ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// Every miss on a full pool comes here, for the life of the process — and a pool that
    /// never evicts stays full once it gets there (the metric label pool does, on a cluster whose
    /// pods and containers churn their ids into it). The exchange that claims the one
    /// <see cref="PoolExhausted"/> signal is a WRITE, even when it writes the 1 already there: it
    /// takes the cache line exclusive, and the line is the one every other ingest thread reads
    /// <c>_nextIndex</c> and the dictionary reference from on its own way through. So it is
    /// asked only while the answer can still be "first": a plain read once signalled.
    /// </summary>
    private int Exhausted()
    {
        if (Volatile.Read(ref _exhaustedSignalled) == 0
            && Interlocked.Exchange(ref _exhaustedSignalled, 1) == 0)
            PoolExhausted?.Invoke(_maxPoolSize);
        return -1; // pool full — caller stores -1, template resolved differently
    }

    /// <summary>
    /// Stores <paramref name="template"/> at <paramref name="index"/>, growing the array as
    /// needed. Under the lock so that a growth (copy old → new, then publish new) cannot
    /// race a store into the old array and drop it. Null empties a slot a lost claim filled.
    /// </summary>
    private void SetSlot(int index, string? template)
    {
        // The growth loop below is bounded by the cap; an index at or past it would
        // spin it for ever — under the lock, with ingest behind it. No such id is ever
        // handed out (Claim re-checks the cap on the claimed index), so this is a guard,
        // not a path.
        if ((uint)index >= (uint)_maxPoolSize) return;

        lock (_slotLock)
        {
            var slots = _indexToString;
            if (index >= slots.Length)
            {
                int newLen = slots.Length;
                while (newLen <= index) newLen = Math.Min(newLen * 2, _maxPoolSize);
                var bigger = new string?[newLen];
                slots.AsSpan().CopyTo(bigger);
                bigger[index]  = template;
                _indexToString = bigger;       // volatile store: contents above are visible first
            }
            else
            {
                slots[index] = template;
            }
        }
    }

    /// <summary>
    /// Restores a known index→string mapping during WAL recovery — a template's or a service's.
    ///
    /// <para>The slot may already hold ANOTHER string: two orphaned WALs left by different
    /// processes number their strings independently, and the replay restores one after the other.
    /// That string's reverse entry would still name this index, and the next Intern of it — a live
    /// event — would be handed an index that now resolves to <paramref name="template"/>. For a
    /// service, which travels as the index alone, that files every such event under the other
    /// WAL's service until the process restarts. So the stale entry goes, and a later Intern of the
    /// string claims a fresh index. (Only the replay calls this, before ingest starts, and it
    /// flushes each WAL's events before the next WAL's rows arrive: nothing still holds the index
    /// for the old string.)</para>
    ///
    /// <para>Restored text is counted apart (<see cref="RestoredChars"/>), outside the budget: not refused,
    /// since recovery restores what a log needs, and not charged to what this process may claim, or a log an
    /// earlier version wrote — over today's budget — left every new text unpooled for good (round-5 L-14).
    /// The replay runs before anything claims, so a slot it overwrites held restored text too.</para>
    ///
    /// <para>And restored text is nobody's (#138): a pool row does not say whose it was, so it is on no service's
    /// account — but its place is not free, and what each service may take shrinks with what is free.</para>
    ///
    /// <para>The slot is stored before the string is mapped, as a claim does (#126 review F5): mapped first,
    /// a slot array's doubling that ran out of memory left the string mapped to a slot that still held the
    /// other WAL's string, and every live event of the string after the start was filed under that one.</para>
    /// </summary>
    public void ForceIntern(int index, string template)
    {
        var slots = _indexToString;
        string? held = (uint)index < (uint)slots.Length ? slots[index] : null;
        if (held is { } previous
            && !string.Equals(previous, template, StringComparison.Ordinal))
            _stringToIndex.TryRemove(new KeyValuePair<string, int>(previous, index));   // only while it still names this slot

        // The array is bounded by the cap; an id beyond it was never handed out by this
        // pool (Intern stops at the cap), so only the reverse map is kept for it.
        SetSlot(index, template);   // guarded inside for an id beyond the cap
        if (!string.Equals(held, template, StringComparison.Ordinal))
            Interlocked.Add(ref _restoredChars, template.Length - (held?.Length ?? 0));   // a slot overwritten gives its text back
        OnRestoredSlotStoredForTest?.Invoke();
        _stringToIndex[template] = index;
        int expected = _nextIndex;
        while (index + 1 > expected)
        {
            int prev = Interlocked.CompareExchange(ref _nextIndex, index + 1, expected);
            if (prev == expected) break;
            expected = prev;
        }
    }

    public void Clear()
    {
        _stringToIndex.Clear();
        lock (_slotLock) _indexToString = new string?[_initialSlots];
        System.Threading.Interlocked.Exchange(ref _nextIndex, 0);
        System.Threading.Interlocked.Exchange(ref _exhaustedSignalled, 0);
        System.Threading.Interlocked.Exchange(ref _pooledChars, 0);
        System.Threading.Interlocked.Exchange(ref _restoredChars, 0);
        System.Threading.Interlocked.Exchange(ref _refused, 0);
        System.Threading.Interlocked.Exchange(ref _refusedChars, 0);
        System.Threading.Volatile.Write(ref _sources, null);
    }
}

/// <summary>
/// What one caller — one ingest request — may still add to a <see cref="StringInternPool"/>: texts, and their UTF-16
/// units (<see cref="StringInternPool.NewRequestShare"/>, round-6 review R5-M9). Taken from as the pool takes a new text
/// for it; a text the pool already holds costs nothing. A value, held by its caller: a log batch keeps its own.
/// </summary>
public struct InternShare(int texts, long chars)
{
    /// <summary>New texts it may still add.</summary>
    public int Texts = texts;

    /// <summary>UTF-16 units of new text it may still add.</summary>
    public long Chars = chars;

    /// <summary>No share at all: the pool's own bounds alone, for a caller that is not a request.</summary>
    public static InternShare Unlimited => new(int.MaxValue, long.MaxValue);
}
