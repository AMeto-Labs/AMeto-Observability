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
