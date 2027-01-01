using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// How many traces the rows of a walk are of (<see cref="TraceListRead.Count"/>). Parts of a trace that know nothing of each
/// other have a row each: they lie more than a day apart, or some file could not be read when the later one was written. So
/// it is not enough to count rows.
///
/// <para>Of each row it holds eight bytes, its trace's id mixed into them, and no more than <see cref="Most"/> of these: then
/// it counts what it has, and begins anew. Such a trace is counted twice when it has rows before and after that, which takes
/// a window of more traces than it holds.</para>
/// </summary>
internal sealed class TraceTally : IDisposable
{
    /// <summary>A megabyte of them.</summary>
    internal const int Most = 1 << 17;

    private readonly Pooled<ulong> _traces = new();
    private long _before;

    public void Add(TraceId id)
    {
        if (_traces.Count == Most) Settle();
        _traces.Add(FilterBits.Mix(id.High ^ FilterBits.Mix(id.Low)));
    }

    /// <summary>To be asked once, when all rows have come.</summary>
    public long Total()
    {
        Settle();
        return _before;
    }

    private void Settle()
    {
        var traces = _traces.Span;
        traces.Sort();
        for (int i = 0; i < traces.Length; i++)
            if (i == 0 || traces[i] != traces[i - 1]) _before++;
        _traces.Clear();
    }

    public void Dispose() => _traces.Dispose();
}
