namespace Ameto.Query.Filtering;

/// <summary>What a column of a <see cref="GroupQuery"/> takes from the events of its group.</summary>
public enum GroupValueKind
{
    // The first five are AggregateKind's own, in its order. All before First are made of the values of the
    // whole group, and those from First on are values of its events.
    Count, Sum, Min, Max, Avg,
    /// <summary>The value that half of them do not exceed, to within a part of <see cref="Percentiles.Width"/>.</summary>
    P50,
    P90,
    P95,
    P99,
    /// <summary>The earliest event's value, of those that have one.</summary>
    First,
    /// <summary>The latest event's value, of those that have one.</summary>
    Last,
    /// <summary>Every value, earliest first.</summary>
    List,
}

/// <summary>
/// One computed column: <c>max(duration)</c>, <c>first(Body where has(Url))</c>,
/// <c>first(fromXml(Body, '/Reply/ErrorCode'))</c>.
/// </summary>
public sealed class GroupValue
{
    public required GroupValueKind Kind { get; init; }

    /// <summary>What is read off each event. Null for <c>count(*)</c>.</summary>
    public SelectColumn? Field { get; init; }

    /// <summary>Which events of the group are asked, or null for all of them.</summary>
    public CompiledFilter? Where { get; init; }

    public required string Alias { get; init; }

    /// <summary>Whether it is a number made of the numbers of a group: a sum, an average, a least or a greatest one, a percentile.</summary>
    internal bool IsMeasure => Kind is > GroupValueKind.Count and < GroupValueKind.First;

    internal bool IsPercentile => Kind is >= GroupValueKind.P50 and <= GroupValueKind.P99;

    internal bool ReadsSameAs(GroupValue other) => Kind == other.Kind && AsksSameAs(other);

    /// <summary>Whether the two take the same values of the same events, whatever each makes of them.</summary>
    internal bool AsksSameAs(GroupValue other) =>
        (Field is null ? other.Field is null : other.Field is not null && Field.ReadsSameAs(other.Field))
        && string.Equals(Where?.Expression, other.Where?.Expression, StringComparison.Ordinal);

    /// <summary>The same column as an <see cref="AggregateSpec"/>, when it is no more than one.</summary>
    internal AggregateSpec? AsAggregate() =>
        Kind <= GroupValueKind.Avg && Where is null && Field is null or { Kind: SelectColumnKind.Property }
            ? new AggregateSpec((AggregateKind)Kind, Field?.Property, Alias)
            : null;
}

/// <summary>A column of the table a <see cref="GroupQuery"/> makes: one of its keys, or one of its values.</summary>
public readonly record struct GroupColumn(bool IsKey, int Index);

/// <summary>One key of a <see cref="GroupQuery"/>'s <c>order by</c>: a position in <see cref="GroupQuery.Columns"/>.</summary>
public readonly record struct GroupOrder(int Column, bool Descending);

/// <summary>
/// A query that answers with one row per GROUP of events, and takes for each what it asks from
/// whichever events of the group have it:
/// <c>select @tr, first(Body where has(Url)) as request, max(duration) as ms from events
/// where @tr in (select @tr where ['1'].ServiceId = 9) group by @tr</c>.
///
/// <para>An <see cref="AggregationQuery"/> is the narrower question — numbers over plain properties,
/// largest first — and stays a query of its own: alert rules and the MCP tools are built on it, and it
/// has a road through the headers this one has not.</para>
/// </summary>
public sealed class GroupQuery
{
    public required IReadOnlyList<SelectColumn> Keys    { get; init; }
    public required IReadOnlyList<GroupValue>   Values  { get; init; }

    /// <summary>The table's columns: the keys the select list leaves out, then the list as written.</summary>
    public required IReadOnlyList<GroupColumn>  Columns { get; init; }

    /// <summary>The <c>where</c> clause verbatim, or null.</summary>
    public string? FilterText { get; init; }

    public QuerySource Source { get; init; } = QuerySource.Events;

    /// <summary>
    /// Empty when the query does not say. Then the group with the newest event comes first if any
    /// column takes a value from one event, and the one with the largest first value if none does, as
    /// in an <see cref="AggregationQuery"/>.
    /// </summary>
    public IReadOnlyList<GroupOrder> OrderBy { get; init; } = [];

    public int Limit { get; init; } = AggregationQuery.DefaultLimit;

    /// <summary>See <see cref="AggregationQuery.Admits"/>: the same question, asked by a column of this table.</summary>
    public Func<GroupValue, object, bool>? Admits { get; init; }

    /// <summary>
    /// What else a row has to agree in, beside the value of a key, to be of one group with another; null for nothing. For a
    /// caller that shows one value in more than one way, by the row it is of — whether that is a span, and its service: rows
    /// shown differently are different groups. Asked once for each key and kind of row.
    /// </summary>
    internal Func<SelectColumn, string, bool, string?, string?>? Apart { get; init; }

    /// <summary>See <see cref="AggregationQuery.TiesByKey"/>. Without it groups that are alike come by the newest row of each, the newest first.</summary>
    public bool TiesByKey { get; init; } = true;

    /// <summary>Whether a column takes its value from one event, so that a row reads as something that happened.</summary>
    internal bool PicksEvents
    {
        get
        {
            foreach (var value in Values)
                if (value.Kind >= GroupValueKind.First) return true;
            return false;
        }
    }

    internal string NameOf(GroupColumn column) => column.IsKey ? Keys[column.Index].Alias : Values[column.Index].Alias;
}
