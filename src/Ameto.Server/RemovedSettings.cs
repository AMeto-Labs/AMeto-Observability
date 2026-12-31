namespace Ameto.Server;

/// <summary>
/// Settings of earlier releases that nothing reads any more. A server whose configuration still has one starts as if it were not
/// there; and says so, for whoever set it counts on a limit that nobody keeps now.
/// </summary>
internal static class RemovedSettings
{
    private static readonly string[] s_keys =
    [
        "Query:IndexCacheBytes", "Query:IndexCacheIdleEvict",
        "Traces:IndexEnabled", "Traces:IndexBackfill", "Traces:SegmentFormatV4", "Traces:StreamingCompaction", "Traces:MergeBudgetBytes", "Traces:CompactionMinAge",
    ];

    /// <summary>Those the configuration has, by their whole names.</summary>
    /// <param name="ameto">The section all settings of the server are in.</param>
    public static List<string> StillIn(IConfigurationSection ameto) =>
        [.. s_keys.Where(key => ameto.GetSection(key).Exists()).Select(key => $"{ameto.Path}:{key}")];
}
