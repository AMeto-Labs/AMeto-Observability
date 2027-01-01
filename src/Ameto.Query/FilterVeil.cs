using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>
/// The veil of a deletion by a filter: the events the filter matches inside a time range. It is
/// what hides them from readers while their files are written again, and — asked of the same rows
/// by the rewrite — what is left out of those files, so that what is removed is what was hidden.
///
/// <para>A filter that a deletion takes is one that can be asked of an event alone, and gives the
/// same answer whenever it is asked: no subquery (its answer changes as events go), and no
/// comparison of the time (the range says when; a time written without its date means another
/// moment after midnight, and <c>now()</c> another every tick).</para>
/// </summary>
public sealed class FilterVeil : EventVeil
{
    private readonly long _fromTicks;
    private readonly long _toTicks;

    private FilterVeil(CompiledFilter filter, long fromTicks, long toTicks)
    {
        Filter     = filter;
        _fromTicks = fromTicks;
        _toTicks   = toTicks;
    }

    /// <summary>The filter, compiled: a query that counts what the veil hides carries it.</summary>
    public CompiledFilter Filter { get; }

    public override bool Hides(LogEvent ev)
    {
        long ticks = ev.Timestamp.UtcTicks;
        return ticks >= _fromTicks && ticks <= _toTicks && Filter.Matches(ev);
    }

    /// <summary>
    /// The veil of <paramref name="filter"/> from <paramref name="fromTicks"/> to
    /// <paramref name="toTicks"/>, both inclusive — a query's own window.
    /// </summary>
    /// <exception cref="FormatException">The filter does not parse, or is not one a deletion takes; the message says which.</exception>
    public static FilterVeil Of(string? filter, long fromTicks, long toTicks)
    {
        if (fromTicks > toTicks)
            throw new FormatException("The range ends before it begins.");
        bool statement;
        try { statement = AggregationParser.TryParse(filter, out _); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { statement = true; }
        if (statement)
            throw new FormatException("A statement cannot be used to delete events: write the filter alone.");
        if (FilterScan.HasSubquery(filter))
            throw new FormatException("A filter with a subquery cannot be used to delete events: what it matches changes as events are removed.");

        var compiled = CompiledFilter.Compile(filter);
        // No filter, or one that says nothing — a blank, punctuation alone, a lone * — matches every event there is.
        if (compiled.IsMatchAll)
            throw new FormatException("A deletion needs a filter: the events to remove are the ones it matches.");
        if (compiled.ComparesTheTimeToALiteral || compiled.ReadsTheClock)
            throw new FormatException("A filter that compares the time cannot be used to delete events: the range says when.");
        return new FilterVeil(compiled, fromTicks, toTicks);
    }

    internal FilterVeil AsBegun() => Filter.MayRunOutOfTime ? new FilterVeil(Filter.ReadOnce(), _fromTicks, _toTicks) : this;
}

/// <summary>The storage layer's way to a <see cref="FilterVeil"/>: it keeps a deletion's filter as text, and asks for its veil again after a restart.
/// A deletion confirmed before a filter that may run out of time was refused counted its events by the rule of its day, a
/// value a pattern ran out of time on being one it does not match: its veil goes on by that rule.</summary>
public sealed class FilterVeilCompiler : IEventVeilCompiler
{
    public EventVeil Compile(string filter, long fromTicks, long toTicks) => FilterVeil.Of(filter, fromTicks, toTicks).AsBegun();
}
