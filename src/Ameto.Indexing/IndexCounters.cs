namespace Ameto.Indexing;

/// <summary>
/// What the index builders of one process count for an operator to read. One instance is shared
/// by every builder the sink factory creates — flushes on several threads, and merges — and is
/// reported by <c>/api/diagnostics</c>.
/// </summary>
public sealed class IndexCounters
{
    private long _malformedExceptions;

    /// <summary>
    /// Rows whose exception column no builder could read as an exception map, since the process
    /// started. The row is written and <c>has(@x)</c> finds it where the payload opens as a map or
    /// a non-empty string; its exception type and the text of its message are not indexed, so a
    /// filter on <c>@x.type</c> and a search of the text pass it by.
    ///
    /// <para>Encounters, not distinct rows: a row is counted when a builder walks it, which is at
    /// its flush and again at every merge that builds its page anew. A page a merge moves as it
    /// is, is not walked and not counted again.</para>
    /// </summary>
    public long MalformedExceptionPayloads => Volatile.Read(ref _malformedExceptions);

    internal void NoteMalformedException() => Interlocked.Increment(ref _malformedExceptions);
}
