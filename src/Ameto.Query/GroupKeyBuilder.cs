namespace Ameto.Query;

/// <summary>
/// The group's identity, built ONCE per event into reusable storage, and used by every executor
/// that groups (<see cref="AggregationExecutor"/>, <see cref="GroupExecutor"/>).
///
/// <para>The parts land in a buffer owned by the scan, which is the composite as it stands, and the
/// dictionary is probed through its span alternate lookup; nothing is allocated until a group is
/// genuinely NEW, and then exactly once.</para>
///
/// <para>Every text stands behind its own length (<see cref="Put"/>), so <c>['a','b']</c> and
/// <c>['ab']</c> are different groups, and so are a value the event did not carry and the empty
/// string. There is no character between the parts for a value to hold: nothing keeps a control
/// character out of an event, and one that stood for a border or for an absent value would
/// put two groups into one.</para>
/// </summary>
internal sealed class GroupKeyBuilder(int keys)
{
    private readonly int[] _starts  = new int[keys];     // where each part begins in the buffer; -1 for an absent one
    private readonly int[] _lengths = new int[keys];
    private char[] _buffer = new char[256];
    private int    _length, _count;

    /// <summary>The composite key of the parts given since <see cref="Begin"/>, and of what <see cref="Tell"/> put behind them.</summary>
    public ReadOnlySpan<char> Composite => _buffer.AsSpan(0, _length);

    /// <summary>
    /// The current key in a row of <paramref name="service"/>: the service behind the parts, and what the row
    /// is. The key itself stays as it was, and what is given is good until the key is written on.
    /// </summary>
    public ReadOnlySpan<char> InRowOf(bool ofSpan, string? service)
    {
        int end = Put(_length, service, none: service is null);     // before the buffer is read: it may be another after
        if (ofSpan) end = Put(end, default);
        return _buffer.AsSpan(0, end);
    }

    /// <summary>
    /// Starts a key whose parts are given one at a time, in <c>group by</c> order, by
    /// <see cref="Part"/> and <see cref="Absent"/>.
    /// </summary>
    public void Begin() => _length = _count = 0;

    /// <summary>
    /// Where the text of the next part is going to stand, as far as there is room: one that is written
    /// here is given to <see cref="Part"/> like any other, and is in its place already.
    /// </summary>
    public Span<char> Room => _buffer.AsSpan(Math.Min(_length + 2, _buffer.Length));

    public void Part(ReadOnlySpan<char> text)
    {
        _length            = Put(_length, text);
        _starts[_count]    = _length - text.Length;
        _lengths[_count++] = text.Length;
    }

    /// <summary>A part the event did not carry.</summary>
    public void Absent()
    {
        _length           = Put(_length, default, none: true);
        _starts[_count++] = -1;
    }

    /// <summary>
    /// After all the parts, what else tells one of them apart, or null for nothing: given for each of
    /// them, in their order. The parts a group is named by are not touched.
    /// </summary>
    public void Tell(string? apart) => _length = Put(_length, apart, none: apart is null);

    /// <summary>
    /// Writes a text at <paramref name="at"/> behind its length, and gives where it ends. The length is one more
    /// than it is, in two characters, and zero for no text at all, which is not the empty one.
    /// </summary>
    private int Put(int at, ReadOnlySpan<char> text, bool none = false)
    {
        int length = none ? 0 : text.Length + 1, end = at + 2 + text.Length;
        if (end > _buffer.Length) Array.Resize(ref _buffer, Math.Max(end, _buffer.Length * 2));
        _buffer[at]     = (char)(length >> 16);
        _buffer[at + 1] = (char)length;
        text.CopyTo(_buffer.AsSpan(at + 2));
        return end;
    }

    /// <summary>
    /// The parts of the current key, copied out for a group that is being created: the
    /// buffer is reused for the next key, so the group cannot hold it.
    /// </summary>
    public string?[] TakeParts()
    {
        if (_count == 0) return [];
        var parts = new string?[_count];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = _starts[i] < 0 ? null : new string(_buffer, _starts[i], _lengths[i]);
        return parts;
    }
}
