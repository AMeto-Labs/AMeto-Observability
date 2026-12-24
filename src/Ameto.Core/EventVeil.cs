namespace Ameto.Core;

/// <summary>
/// What a reader must leave out of a segment's rows: events that are stored still and are no
/// longer to be shown — past their service's own term, in a file the pass that removes them has
/// not written again yet. A veil is asked of every row of its segment; a segment without one is
/// read as ever.
///
/// <para>One veil serves many segments and many readers at once, so an implementation keeps no
/// state of a read.</para>
/// </summary>
public abstract class EventVeil
{
    /// <summary>Whether <paramref name="ev"/> is not to be shown.</summary>
    public abstract bool Hides(LogEvent ev);
}

/// <summary>
/// Makes the veil of a filter in a time range. The storage layer keeps a deletion by a filter as
/// the filter's text, and the query layer is the one that reads filters: this is how the first
/// asks the second, after a restart, for the veil of a deletion that was not finished.
/// </summary>
public interface IEventVeilCompiler
{
    /// <summary>The veil of <paramref name="filter"/> from <paramref name="fromTicks"/> to <paramref name="toTicks"/>, both inclusive.</summary>
    /// <exception cref="FormatException">The filter cannot be read, or is not one a deletion takes.</exception>
    EventVeil Compile(string filter, long fromTicks, long toTicks);
}
