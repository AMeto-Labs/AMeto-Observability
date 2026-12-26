namespace Ameto.Query;

/// <summary>
/// The groups of one table, found by the key a row has (<see cref="Key"/>). An event and a row read
/// off columns are looked up here alike, one after the other on the scan's own thread, so a row is
/// in the same group whichever way it came.
/// </summary>
internal sealed class GroupTable<TGroup> where TGroup : class
{
    /// <summary>Characters that may be remembered of the rows: a key may be a whole document. Of what is past it each row is asked again.</summary>
    public const int MostRemembered = 2_000_000;

    /// <summary>What an entry takes beside its text, in characters.</summary>
    private const int EntryOverhead = 40;

    private readonly Func<int, string, bool, string?, string?>? _apart;
    private readonly Func<string?[], bool, string?, TGroup>     _make;

    private readonly Dictionary<string, TGroup>  _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TGroup?> _byRow  = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TGroup>.AlternateLookup<ReadOnlySpan<char>>  _groupOf;
    private readonly Dictionary<string, TGroup?>.AlternateLookup<ReadOnlySpan<char>> _groupOfRow;
    private int _remembered;

    /// <param name="keys">How many parts a key has.</param>
    /// <param name="apart">
    /// What tells a part of a key apart beside its text, by the row it is of — whether that is a span, and its service — or
    /// null where nothing does. It is asked once for each key and kind of row: the group they came to is remembered — none,
    /// for one past the cap on groups — and a row after the first costs one probe, as in a table whose keys nothing tells apart.
    /// </param>
    /// <param name="make">A group of the key and of the row it is made for.</param>
    public GroupTable(int keys, Func<int, string, bool, string?, string?>? apart, Func<string?[], bool, string?, TGroup> make)
    {
        _apart      = apart;
        _make       = make;
        Key         = new GroupKeyBuilder(keys);
        _groupOf    = _groups.GetAlternateLookup<ReadOnlySpan<char>>();
        _groupOfRow = _byRow.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>The key of the row at hand: its parts are given before <see cref="Of"/> is asked.</summary>
    public GroupKeyBuilder Key { get; }

    public IReadOnlyCollection<TGroup> Groups => _groups.Values;

    public int Count => _groups.Count;

    /// <summary>A row was in no group, for there were as many as may be.</summary>
    public bool HitCap { get; private set; }

    /// <summary>
    /// The one group of a table without keys, made before any row is read: a query with no
    /// <c>group by</c> asks one question and must get one answer, even when the answer is zero — the
    /// difference between "no errors" and "no result", and the second reads as a broken query.
    /// </summary>
    public void Seed() => _groups.Add("", _make([], false, null));

    /// <summary>
    /// The group of the key <see cref="Key"/> holds, in a row of <paramref name="service"/>, made if
    /// it is new. Null past the cap on distinct groups: the row was read, and is in no group.
    /// </summary>
    public TGroup? Of(bool ofSpan, string? service)
    {
        if (_apart is null) return _groupOf.TryGetValue(Key.Composite, out var group) ? group : New(null, ofSpan, service);

        var row = Key.InRowOf(ofSpan, service);
        if (_groupOfRow.TryGetValue(row, out var known)) return known;

        int     size = row.Length + EntryOverhead;
        string? kept = size <= MostRemembered - _remembered ? new string(row) : null;     // before the key is written on

        var parts = Key.TakeParts();
        for (int i = 0; i < parts.Length; i++)
            Key.Tell(parts[i] is { } part ? _apart(i, part, ofSpan, service) : null);
        if (!_groupOf.TryGetValue(Key.Composite, out var found)) found = New(parts, ofSpan, service);

        if (kept is not null)
        {
            _byRow.Add(kept, found);
            _remembered += size;
        }
        return found;
    }

    private TGroup? New(string?[]? parts, bool ofSpan, string? service)
    {
        if (_groups.Count >= Filtering.AggregationParser.MaxGroups) { HitCap = true; return null; }

        var group = _make(parts ?? Key.TakeParts(), ofSpan, service);
        _groups.Add(new string(Key.Composite), group);
        return group;
    }
}
