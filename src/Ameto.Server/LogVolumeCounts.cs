using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Ameto.Server;

// ── Wire DTOs (source-generated JSON) ──────────────────────────────────────────

/// <summary>One time series in the counts response: a service or a level plus its per-bucket points.</summary>
internal sealed class CountSeriesDto
{
    /// <summary>Service name — omitted for level series.</summary>
    public string? Service { get; init; }
    /// <summary>Level name — omitted for service series.</summary>
    public string? Level   { get; init; }
    public long    Count   { get; init; }
    /// <summary>One value per bucket, aligned with <see cref="EventCountsResponse.Buckets"/>.</summary>
    public long[]  Points  { get; init; } = [];
}

/// <summary>
/// Response body for <c>GET /api/events/counts</c>. Backward compatible with the previous shape;
/// <see cref="Levels"/> is the new per-level breakdown.
/// </summary>
internal sealed class EventCountsResponse
{
    public string From          { get; init; } = "";
    public string To            { get; init; } = "";
    public int    BucketSeconds { get; init; }
    public long   Total         { get; init; }
    public long   Sampled       { get; init; }
    public bool   Truncated     { get; init; }
    /// <summary>Bucket start timestamps (unix milliseconds).</summary>
    public long[] Buckets       { get; init; } = [];
    public CountSeriesDto[] Services { get; init; } = [];
    public CountSeriesDto[] Levels   { get; init; } = [];
}

/// <summary>
/// One frame of <c>GET /api/events/counts/stream</c>: the counts as far as they are known. Every
/// frame is the whole answer so far, so a reader keeps the last one and nothing else.
/// </summary>
internal sealed class EventCountsFrame
{
    public int    BucketSeconds { get; init; }
    /// <summary>Bucket start timestamps (unix milliseconds).</summary>
    public long[] Buckets       { get; init; } = [];
    /// <summary>
    /// The start (unix milliseconds) of the oldest bucket that is counted: every bucket from it to
    /// the end of the axis is whole, every bucket before it is not counted yet — or, on a frame
    /// that carries <see cref="Partial"/>, will not be. The end of the axis when nothing is.
    /// </summary>
    public long   CountedFrom   { get; init; }
    /// <summary>The events counted so far.</summary>
    public long   Total         { get; init; }
    /// <summary>The levels that have an event so far, each with a point for every bucket.</summary>
    public CountSeriesDto[] Levels { get; init; } = [];
    /// <summary>Why the count stopped before the start of the window; the frame is then the last one.</summary>
    public string? Partial      { get; init; }
}

/// <summary>Reflection-free serialization metadata for the counts endpoints.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy   = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EventCountsResponse))]
[JsonSerializable(typeof(EventCountsFrame))]
internal partial class EventCountsJsonContext : JsonSerializerContext;

// ── Short-TTL response cache ────────────────────────────────────────────────────

/// <summary>Cache key for a counts query. The window is quantised to the bucket grid so repeated
/// "last N hours" requests (whose absolute <c>to</c>=now drifts every second) still hit while the
/// bucketed answer is effectively unchanged.</summary>
internal readonly record struct CountsCacheKey(long MinBucket, long MaxBucket, int BucketSeconds, string? Service);

/// <summary>
/// Tiny in-memory cache for <c>GET /api/events/counts</c> responses, keyed by
/// <see cref="CountsCacheKey"/> with a short TTL. Absorbs the burst of identical requests that a
/// range-tab toggle or periodic client refresh produces, so the header scan runs at most once per
/// window per TTL window. Thread-safe.
///
/// <para>An answer past its time is let go with the next one that comes, at the latest a TTL later. It
/// used to stay until there were <see cref="MaxEntries"/> of them: a page that asks for its counts every
/// few seconds asks for a new window each time, so a server held 256 answers, 4 MB, of which it would
/// never give one again.</para>
/// </summary>
public sealed class LogVolumeCountsCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private static readonly TimeSpan Ttl        = TimeSpan.FromSeconds(20);
    private const           int      MaxEntries = 256;

    private readonly record struct Entry(long ExpiresTicks, EventCountsResponse Payload);

    private readonly ConcurrentDictionary<CountsCacheKey, Entry> _entries = new();

    internal bool TryGet(in CountsCacheKey key, out EventCountsResponse payload)
    {
        if (_entries.TryGetValue(key, out var e) && e.ExpiresTicks > Now())
        {
            payload = e.Payload;
            return true;
        }
        payload = null!;
        return false;
    }

    private int  _generation;
    private long _nextPrune;

    private long Now() => _time.GetUtcNow().UtcTicks;

    /// <summary>Answers held, past their time or not.</summary>
    internal int Count => _entries.Count;

    /// <summary>
    /// Read before an answer is counted and given to <see cref="Set"/> with it: an answer counted
    /// before a <see cref="Clear"/> is not kept after it.
    /// </summary>
    internal int Generation => Volatile.Read(ref _generation);

    internal void Set(in CountsCacheKey key, EventCountsResponse payload, int generation)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        long now = Now();
        if (now >= Volatile.Read(ref _nextPrune) || _entries.Count >= MaxEntries)
        {
            Volatile.Write(ref _nextPrune, now + Ttl.Ticks);
            PruneExpired(now);
        }
        _entries[key] = new Entry(now + Ttl.Ticks, payload);
        // Cleared between the look and the store: the entry went in after the clearing.
        if (generation != Volatile.Read(ref _generation)) _entries.TryRemove(key, out _);
    }

    /// <summary>
    /// Forgets every answer, and takes none that is being counted now: what they count has just
    /// changed (a deletion by a filter hid events).
    /// </summary>
    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _entries.Clear();
    }

    private void PruneExpired(long now)
    {
        foreach (var kv in _entries)
            if (kv.Value.ExpiresTicks <= now)
                _entries.TryRemove(kv.Key, out _);

        // Still oversized ⇒ many live entries; drop everything rather than grow unbounded.
        if (_entries.Count >= MaxEntries) _entries.Clear();
    }
}
