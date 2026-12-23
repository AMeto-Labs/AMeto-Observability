namespace Ameto.Indexing;

/// <summary>
/// What the index builders of one process count for an operator to read. One instance is shared
/// by every builder the sink factory creates — flushes on several threads, and merges — and is
/// reported by <c>/api/diagnostics</c>.
/// </summary>
public sealed class IndexCounters
{
    private long _malformedExceptions, _overfullPages, _cutLists;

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

    /// <summary>
    /// Pages a builder ended with more entries than a page's filters are sized for
    /// (<see cref="PageIndexBuilder.PageEntries"/>), since the process started: a page of one
    /// event of megabytes, as a rule. Nothing of such a page is lost — every one of its entries
    /// is in its filters — but the filters say yes more often to what the page does not hold,
    /// so a search reads the page more often than it need. Counted when a page is built, at a
    /// flush or a merge; a page a merge moves as it is, is not counted again.
    /// </summary>
    public long OverfullPages => Volatile.Read(ref _overfullPages);

    internal void NoteOverfullPage() => Interlocked.Increment(ref _overfullPages);

    /// <summary>
    /// Groups written whose list of properties, or of the buckets their values were filed in,
    /// was cut short (<see cref="PageIndexFormat.MaxListed"/>), since the process started: the
    /// rows of the group bring more property names than a list holds. Such a group is never
    /// ruled out by a property its list does not have, so a filter on a property nothing has
    /// reads its pages' filters where it would have read nothing. Counted when a group's index
    /// is written, at a flush and again at every merge that writes the group anew.
    /// </summary>
    public long GroupsWithCutLists => Volatile.Read(ref _cutLists);

    internal void NoteCutLists() => Interlocked.Increment(ref _cutLists);
}
