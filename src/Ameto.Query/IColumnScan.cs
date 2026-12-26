using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>
/// An executor that can hand over matching rows as the columns of their pages, with no event built
/// for them: this server's own (<see cref="QueryExecutor"/>), and a filter with its subqueries
/// answered that is put to one (<see cref="FilterScan"/>). Any other — a test's, a decorator's —
/// has its stream of events and nothing else.
/// </summary>
internal interface IColumnScan : IQueryExecutor
{
    /// <summary>
    /// Whether what this reads is offered as columns at all. Where it is not, the stream is all
    /// there is, and a caller asks for that.
    /// </summary>
    bool OffersColumns { get; }

    /// <summary>
    /// The matches as the rows <paramref name="sink"/> takes together with the events enumerated,
    /// each exactly once. See <see cref="QueryExecutor.ExecuteAsync(QueryRequest, PageRowSink, CancellationToken)"/>.
    /// </summary>
    IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, PageRowSink? sink, CancellationToken ct = default);
}
