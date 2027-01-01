using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>What a column of a <see cref="QueryTable"/> is.</summary>
public enum TableColumnRole
{
    /// <summary>A field of an event or a span.</summary>
    Field,
    /// <summary>What the rows are grouped by.</summary>
    Key,
    /// <summary>What a group came to.</summary>
    Value,
}

public readonly record struct TableColumn(string Name, TableColumnRole Role);

/// <summary>The one shape every query answers with, whichever kind it is.</summary>
public sealed class QueryTable
{
    /// <summary>True when a row is a group of events or spans, false when it is one of them.</summary>
    public required bool Grouped { get; init; }

    public required IReadOnlyList<TableColumn> Columns { get; init; }

    /// <summary>See <see cref="SelectResult.Rows"/> for what a value can be.</summary>
    public required IReadOnlyList<object?[]> Rows { get; init; }

    public required long Scanned { get; init; }

    /// <summary>The limit left rows out: there are more events, or groups, than these.</summary>
    public required bool More { get; init; }

    /// <summary>For a grouped table, the distinct groups seen.</summary>
    public int GroupsFound { get; init; }

    /// <summary>For <c>select *</c>, see <see cref="SelectResult.OmittedColumns"/>.</summary>
    public int OmittedColumns { get; init; }

    /// <summary>Why the table is only a part of the answer, in a sentence; null when it is the whole of it.</summary>
    public string? PartialReason { get; init; }
}

/// <summary>
/// Runs a query as written, of any kind: answers its subqueries, hands it to the executor of its kind,
/// and puts the result into one shape.
/// </summary>
/// <param name="headerScan">See <see cref="AggregationExecutor"/>: the road through the headers alone.</param>
/// <param name="spans">Where spans come from. Without it a query that reads them (<see cref="QueryStatement.Reads"/>) is not one to run here.</param>
public sealed class StatementExecutor(IQueryExecutor executor, Ameto.Storage.StorageEngine? headerScan = null, ISpanSource? spans = null)
{
    public async Task<QueryTable> ExecuteAsync(
        QueryStatement statement, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken ct = default)
    {
        var scan = await FilterScan.PrepareAsync(
            executor, statement.FilterText, fromUtc, toUtc, ct, source: statement.Source, spans: spans).ConfigureAwait(false);

        if (statement.Rows is { } rows)
        {
            var result = await new SelectExecutor(scan).ExecuteAsync(rows, fromUtc, toUtc, ct).ConfigureAwait(false);
            return new QueryTable
            {
                Grouped        = false,
                Columns        = [.. result.Columns.Select(static name => new TableColumn(name, TableColumnRole.Field))],
                Rows           = result.Rows,
                Scanned        = result.Scanned,
                More           = result.More,
                OmittedColumns = result.OmittedColumns,
                PartialReason  = scan.Unread ?? result.PartialReason ?? scan.Filter.PartialReason,
            };
        }

        if (statement.Groups is { } groups)
        {
            var result = await new GroupExecutor(scan).ExecuteAsync(groups, fromUtc, toUtc, ct).ConfigureAwait(false);
            return new QueryTable
            {
                Grouped       = true,
                Columns       = [.. groups.Columns.Select(c => new TableColumn(groups.NameOf(c), c.IsKey ? TableColumnRole.Key : TableColumnRole.Value))],
                Rows          = result.Rows,
                Scanned       = result.Scanned,
                More          = result.GroupsFound > result.Rows.Count,
                GroupsFound   = result.GroupsFound,
                PartialReason = scan.Unread ?? result.PartialReason ?? scan.Filter.PartialReason,
            };
        }

        var aggregation = statement.Aggregation!;
        var counted = await new AggregationExecutor(scan, headerScan: headerScan)
            .ExecuteAsync(aggregation, scan.Filter, fromUtc, toUtc, ct).ConfigureAwait(false);
        var columns = statement.AggregationColumns;
        return new QueryTable
        {
            Grouped       = true,
            Columns       = [.. columns.Select(c => c.IsKey
                ? new TableColumn(counted.KeyColumns[c.Index], TableColumnRole.Key)
                : new TableColumn(counted.ValueColumns[c.Index], TableColumnRole.Value))],
            Rows          = [.. counted.Rows.Select(r => columns.Select(c => c.IsKey ? Key(r, c.Index) : r.Values[c.Index]).ToArray())],
            Scanned       = counted.Scanned,
            More          = counted.GroupsFound > counted.Rows.Count,
            GroupsFound   = counted.GroupsFound,
            PartialReason = scan.Unread ?? counted.PartialReason,   // the filter's own is in the count's
        };

        object? Key(AggregationRow row, int index) =>
            aggregation.Apart is not null && row.Key[index] is { } text ? new FromRow(text, OfSpan: false, row.Service) : row.Key[index];
    }
}
