namespace Ameto.Query.Filtering;

/// <summary>Where a selected column takes its value from.</summary>
public enum SelectColumnKind
{
    /// <summary>A property of the event, read as a predicate reads it.</summary>
    Property,
    /// <summary><c>fromJson(P).a.b</c>: a place in the JSON document a property holds as text.</summary>
    Json,
    /// <summary><c>fromXml(P, 'xpath')</c>: the first node an XPath finds in the XML a property holds as text.</summary>
    Xml,
}

/// <summary>One column of a <see cref="SelectQuery"/>, or one key its rows are ordered by.</summary>
public sealed class SelectColumn
{
    public required SelectColumnKind Kind { get; init; }

    /// <summary>Encoded path of the property (see <see cref="PropertyPath.Separator"/>), resolved as a predicate resolves it.</summary>
    public required string Property { get; init; }

    /// <summary>For <see cref="SelectColumnKind.Json"/>: the keys and positions to follow; empty for the whole document.</summary>
    public string[] JsonPath { get; init; } = [];

    /// <summary>For <see cref="SelectColumnKind.Xml"/>: the XPath, already known to be one a document can answer.</summary>
    public string XPath { get; init; } = "";

    /// <summary>Column name on the wire: the source spelling, or whatever <c>as</c> renamed it to.</summary>
    public required string Alias { get; init; }

    /// <summary>
    /// For <see cref="SelectColumnKind.Xml"/>: read a node as a <see cref="FoundInXml"/>, which says where in the document
    /// it stood. For a caller that judges a value by its place, as <c>//Card</c> does not name one.
    /// </summary>
    internal bool WithPlace { get; init; }

    /// <summary>
    /// Read a value as a <see cref="FromRow"/>, which says what row it was in. For a caller that judges a value by its row,
    /// as a table of events and spans does not say which of the two a cell is of.
    /// </summary>
    internal bool WithRow { get; init; }

    private string? _key;

    /// <summary>
    /// The one key the property may lie under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>). Null for a column that
    /// is no such property.
    /// </summary>
    internal string? Key
    {
        get
        {
            _key ??= (Kind == SelectColumnKind.Property ? FilterEvaluator.KeyOf(Property) : null) ?? "";
            return _key.Length > 0 ? _key : null;
        }
    }

    /// <summary>Whether the two read the same value, whatever each is called.</summary>
    internal bool ReadsSameAs(SelectColumn other) =>
        Kind == other.Kind
        && string.Equals(Property, other.Property, StringComparison.Ordinal)
        && string.Equals(XPath, other.XPath, StringComparison.Ordinal)
        && JsonPath.AsSpan().SequenceEqual(other.JsonPath);
}

/// <summary>One key of <c>order by</c>. A row without a value for it comes last, whichever way the key runs.</summary>
public sealed class OrderKeySpec(SelectColumn column, bool descending)
{
    public SelectColumn Column     { get; } = column;
    public bool         Descending { get; } = descending;
}

/// <summary>
/// A query that answers with one row per EVENT, or per span where it reads those:
/// <c>select @t, UserId, fromJson(Payload).order.id as orderId from events where @l = 'Error' limit 100</c>.
///
/// <para>The <c>where</c> clause is kept as its original text, for the reason
/// <see cref="AggregationQuery"/> keeps it: the scan it drives is the ordinary one.</para>
/// </summary>
public sealed class SelectQuery
{
    /// <summary>Cap on rows returned when the query does not say.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The most rows a query may ask for.</summary>
    public const int MaxLimit = 10_000;

    /// <summary>The columns in the order written. Empty for <c>select *</c> (see <see cref="IsStar"/>).</summary>
    public required IReadOnlyList<SelectColumn> Columns { get; init; }

    /// <summary>The <c>where</c> clause verbatim, or null.</summary>
    public string? FilterText { get; init; }

    public QuerySource Source { get; init; } = QuerySource.Events;

    /// <summary>Empty when the query does not say: newest first, as a search lists its events.</summary>
    public IReadOnlyList<OrderKeySpec> OrderBy { get; init; } = [];

    public int Limit { get; init; } = DefaultLimit;

    /// <summary><c>select *</c>, or a query that starts with <c>from</c>: the columns are whatever the rows have.</summary>
    public bool IsStar => Columns.Count == 0;
}

/// <summary>
/// One query as written: exactly one of <see cref="Rows"/>, <see cref="Aggregation"/> and
/// <see cref="Groups"/>. All three answer with a table.
/// </summary>
public sealed class QueryStatement
{
    private QueryStatement() { }

    public SelectQuery?      Rows        { get; private init; }
    public AggregationQuery? Aggregation { get; private init; }
    public GroupQuery?       Groups      { get; private init; }

    /// <summary>For an <see cref="Aggregation"/>, the table's columns in the order written (see <see cref="GroupQuery.Columns"/>).</summary>
    public IReadOnlyList<GroupColumn> AggregationColumns { get; private init; } = [];

    /// <summary>The <c>where</c> clause verbatim, or null.</summary>
    public string? FilterText => Rows is not null ? Rows.FilterText : Aggregation is not null ? Aggregation.FilterText : Groups?.FilterText;

    /// <summary>What the rows are made of. An <see cref="Aggregation"/> is of the events alone.</summary>
    public QuerySource Source => Rows?.Source ?? Groups?.Source ?? QuerySource.Events;

    /// <summary>All that the query reads, its subqueries too: what whoever asks it has to be allowed.</summary>
    public QuerySource Reads { get; private init; }

    internal static QueryStatement Of(SelectQuery query, QuerySource subqueries = 0) =>
        new() { Rows = query, Reads = query.Source | subqueries };
    internal static QueryStatement Of(GroupQuery query, QuerySource subqueries = 0) =>
        new() { Groups = query, Reads = query.Source | subqueries };
    internal static QueryStatement Of(AggregationQuery query, IReadOnlyList<GroupColumn> columns, QuerySource subqueries = 0) =>
        new() { Aggregation = query, AggregationColumns = columns, Reads = QuerySource.Events | subqueries };
}
