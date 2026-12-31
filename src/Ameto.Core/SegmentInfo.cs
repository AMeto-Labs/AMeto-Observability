namespace Ameto.Core;

/// <summary>
/// Metadata about a cold-tier segment file.
/// </summary>
public sealed class SegmentInfo
{
    public required SegmentId  Id               { get; init; }
    public required NodeId     NodeId           { get; init; }
    public required string     FilePath         { get; init; }
    public required long       MinTimestampTicks { get; init; }
    public required long       MaxTimestampTicks { get; init; }
    public required uint       EventCount        { get; init; }
    public required LogLevel   MinLevel          { get; init; }
    public required long       CompressedBytes   { get; init; }
    public required long       UncompressedBytes { get; init; }

    /// <summary>
    /// Of the file's pages, the most one stands for in bytes as its writer staged its rows. With
    /// <see cref="WidestPageChunks"/> it says what a reader holds of the file while it reads it a page
    /// at a time, which is what a merge of the file is planned by. Zero where nobody walked the
    /// file's pages to learn it: a file opened to be read, not to be listed.
    /// </summary>
    public int LargestPageStagedBytes { get; init; }

    /// <summary>Of the file's pages, the most chunks one has: its columns, and the few every page has. See <see cref="LargestPageStagedBytes"/>.</summary>
    public int WidestPageChunks { get; init; }

    public DateTimeOffset MinTimestamp => new(MinTimestampTicks, TimeSpan.Zero);
    public DateTimeOffset MaxTimestamp => new(MaxTimestampTicks, TimeSpan.Zero);

    /// <summary>
    /// True when all events in this segment are past their retention deadline: the newest is older
    /// than the level's TTL. Tick arithmetic rather than <c>DateTimeOffset.Add</c>, which throws for a
    /// TTL reaching past year 9999 — and threw out of the whole retention run, metric and trace prunes
    /// included (#130).
    /// </summary>
    public bool IsExpired(RetentionPolicy policy, DateTimeOffset now) =>
        now.UtcTicks - MaxTimestampTicks > policy.GetTtl(MinLevel).Ticks;

    /// <summary>
    /// The same file under another path: what its writer says of it, once the file is moved from
    /// the name it was written under. Every field is carried here, in one place, so that one
    /// added later is not left behind by a copy written out somewhere else.
    /// </summary>
    public SegmentInfo At(string filePath) => new()
    {
        Id                     = Id,
        NodeId                 = NodeId,
        FilePath               = filePath,
        MinTimestampTicks      = MinTimestampTicks,
        MaxTimestampTicks      = MaxTimestampTicks,
        EventCount             = EventCount,
        MinLevel               = MinLevel,
        CompressedBytes        = CompressedBytes,
        UncompressedBytes      = UncompressedBytes,
        LargestPageStagedBytes = LargestPageStagedBytes,
        WidestPageChunks       = WidestPageChunks,
    };
}

/// <summary>
/// Describes the query range for retrieving events.
/// </summary>
public sealed class QueryRequest
{
    public string?         Filter        { get; init; }  // Seq Filter Expression
    public DateTimeOffset? FromUtc       { get; init; }
    public DateTimeOffset? ToUtc         { get; init; }
    public int             Count         { get; init; } = 100;
    public QueryDirection  Direction     { get; init; } = QueryDirection.Backward;
    public EventId?        AfterEventId  { get; init; }  // cursor: tiebreaker EventId (paired with AfterTimestampTicks)
    /// <summary>
    /// Cursor: timestamp of the last delivered event (UtcTicks). Combined with
    /// <see cref="AfterEventId"/> as a lexicographic <c>(ts, id)</c> pair, which is the
    /// only ordering that is consistent across hot tier, late-arriving events, and
    /// k-way merge across overlapping cold-tier segments.
    /// </summary>
    public long?           AfterTimestampTicks { get; init; }
    /// <summary>Optional allow-list of log levels. Null = all levels.</summary>
    public HashSet<LogLevel>? Levels      { get; init; }
    /// <summary>
    /// <see cref="Filter"/> compiled ahead of time by a caller that reuses the request shape
    /// across many executions (the live tail). Optional; see <see cref="IPreparedFilter"/>.
    /// </summary>
    public IPreparedFilter?   Prepared    { get; init; }
    /// <summary>
    /// The properties the caller looks at of the events it is given, as a filter names them; null, any of them. A
    /// source may leave out the others. What <see cref="Filter"/> looks at is the source's own affair and not named here.
    /// </summary>
    public IReadOnlyCollection<string>? PropertiesRead { get; init; }
}

public enum QueryDirection
{
    Backward,   // newest first (default, like Seq)
    Forward,    // oldest first (for live tail / streaming)
}
