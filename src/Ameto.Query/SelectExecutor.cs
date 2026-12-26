using System.Globalization;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>The table a <see cref="SelectQuery"/> answers with, plus what it had to leave out.</summary>
public sealed class SelectResult
{
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>
    /// The rows, each with one value per column: null, a string, a bool, a number, a map or an array
    /// of them, or a <see cref="JsonElement"/> for a piece of a JSON document.
    /// </summary>
    public required IReadOnlyList<object?[]> Rows { get; init; }

    /// <summary>Events read. Ordered by anything but time, that is every event that matched.</summary>
    public required long Scanned { get; init; }

    /// <summary>Events matched beyond the limit. Not a fault in the answer, which has the rows asked for.</summary>
    public required bool More { get; init; }

    /// <summary>For <c>select *</c>: properties left out because the table had enough columns already.</summary>
    public int OmittedColumns { get; init; }

    /// <summary>True when rows the query asked for are missing, or may not be the first ones by its order.</summary>
    public required bool Partial { get; init; }

    /// <summary>Why, in a sentence, when <see cref="Partial"/>. Null otherwise.</summary>
    public string? PartialReason { get; init; }
}

/// <summary>
/// Runs a <see cref="SelectQuery"/> over the ordinary scan, as <see cref="AggregationExecutor"/> runs
/// an aggregation: the where-clause goes to <see cref="IQueryExecutor"/> and gets the index hints, the
/// level pruning and the tier merge a search gets.
///
/// <para>Ordered by time — the default — the scan already delivers the rows in order and stops at the
/// limit. Ordered by anything else it has to read every match, and keeps the first rows it has seen
/// so far, never more than the limit.</para>
/// </summary>
/// <param name="scanBudget">Overrides <see cref="AggregationExecutor.MaxScanned"/>, so a test can reach it.</param>
/// <param name="answerBudget">Overrides <see cref="MaxAnswerBytes"/>, for the same reason.</param>
public sealed class SelectExecutor(
    IQueryExecutor executor,
    int  scanBudget   = AggregationExecutor.MaxScanned,
    long answerBudget = SelectExecutor.MaxAnswerBytes)
{
    /// <summary>
    /// Memory one answer's rows may take, about. The rows are held until the last is known, and a
    /// limit counts rows, not their size: ten thousand events with a megabyte of XML each are ten
    /// gigabytes.
    /// </summary>
    public const long MaxAnswerBytes = 8L * 1024 * 1024;

    /// <summary>Property columns <c>select *</c> spreads its rows over; the rest are counted, not shown.</summary>
    public const int MaxStarProperties = 100;

    public async Task<SelectResult> ExecuteAsync(
        SelectQuery       query,
        DateTimeOffset?   fromUtc,
        DateTimeOffset?   toUtc,
        CancellationToken ct = default)
    {
        bool sorted = !IsTimeOrder(query.OrderBy, out var direction);
        if (direction == QueryDirection.Forward && query.Source != QuerySource.Events)
        {
            // Spans are read newest first and no other way.
            sorted    = true;
            direction = QueryDirection.Backward;
        }
        var request = new QueryRequest
        {
            Filter    = query.FilterText,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            // One more than is used, either way, so that the loop can SEE that there was more
            // (see AggregationExecutor, where the budget and the count once disagreed by one).
            Count     = (sorted ? scanBudget : query.Limit) + 1,
            Direction = direction,
            PropertiesRead = QueryReads.By(query),
        };

        using var fields = new SelectFieldReader();
        var  rows    = new RowSet(query, sorted, answerBudget);
        long scanned = 0;
        bool hitScanCap = false, more = false, cancelled = false;

        // Cancellation does not arrive uniformly: most of the scan stops quietly on an expired token
        // and part of it throws. Either way what was read so far is the answer, marked partial.
        try
        {
            await foreach (var ev in executor.ExecuteAsync(request, ct).ConfigureAwait(false))
            {
                if (sorted ? scanned == scanBudget : scanned == query.Limit)
                {
                    hitScanCap = sorted;
                    more       = true;
                    break;
                }
                fields.MoveTo(ev);
                if (!rows.Offer(ev, fields)) break;
                scanned++;
            }
            cancelled = !more && !rows.Full && ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) { cancelled = true; }

        string? reason =
            cancelled && sorted ? string.Create(CultureInfo.InvariantCulture, $"the query ran out of time, and only {scanned:N0} {QuerySources.NameOf(query.Source)} were put in order — narrow the window or the filter") :
            cancelled           ? "the query ran out of time — narrow the window or the filter" :
            hitScanCap          ? string.Create(CultureInfo.InvariantCulture, $"more than {scanBudget:N0} {QuerySources.NameOf(query.Source)} matched, and only that many were put in order — narrow the window or the filter") :
            rows.Full           ? string.Create(CultureInfo.InvariantCulture, $"the rows take more than {answerBudget / (1024 * 1024d):0.#} MB — select fewer fields or set a smaller limit") :
            null;

        var (columns, cells, omitted) = rows.Finish();
        return new SelectResult
        {
            Columns        = columns,
            Rows           = cells,
            Scanned        = scanned,
            More           = more || rows.Full || scanned > cells.Length,
            OmittedColumns = omitted,
            Partial        = reason is not null,
            PartialReason  = reason,
        };
    }

    /// <summary>
    /// Whether the scan's own order is the one asked for. Only with time as the single key: a second
    /// one orders events of the same instant, which the scan orders by id.
    /// </summary>
    private static bool IsTimeOrder(IReadOnlyList<OrderKeySpec> order, out QueryDirection direction)
    {
        direction = QueryDirection.Backward;
        if (order.Count == 0) return true;
        if (order.Count > 1 || order[0].Column.Kind != SelectColumnKind.Property
            || !BuiltinFields.TryResolve(order[0].Column.Property, out var field) || field != BuiltinField.Timestamp)
            return false;
        if (!order[0].Descending) direction = QueryDirection.Forward;
        return true;
    }

    /// <summary>An event's values, taken off it: the event itself, and the block it was read from, are not kept.</summary>
    private sealed class Row(object?[] cells, Dictionary<string, object?>? properties, SortKey[] keys, (long Ticks, ulong Id) at, long bytes)
    {
        public object?[]                    Cells      => cells;
        /// <summary>For <c>select *</c> only: the properties, which are columns once every row is known.</summary>
        public Dictionary<string, object?>? Properties => properties;
        public SortKey[]                    Keys       => keys;
        /// <summary>When the event was logged, and its id: what settles a tie, the newer event first.</summary>
        public (long Ticks, ulong Id)       At         => at;
        public long                         Bytes      => bytes;
    }

    /// <summary>
    /// The first rows by the query's order, of those offered so far: never more than its limit, and
    /// never much more than the answer's budget.
    ///
    /// <para>Over the budget the LAST rows go, and nothing that would come after a row let go is taken
    /// again, however small: the answer is always the first so many rows, never a selection of them.</para>
    /// </summary>
    private sealed class RowSet(SelectQuery query, bool sorted, long budget)
    {
        /// <summary>The columns of <c>select *</c> before the properties, and how many of the first are shown even when no row has a value.</summary>
        private static (SelectColumn[] Columns, int AlwaysShown) StarOf(QuerySource source) => source switch
        {
            QuerySource.Events => EventStar,
            QuerySource.Spans  => SpanStar,
            _                  => BothStar,
        };

        private static readonly (SelectColumn[], int)
            EventStar = (Star("@t", "@l", "@service", "@mt", "@x", "@tr", "@sp"), 4),
            SpanStar  = (Star("@t", "@service", "@name", "@duration", "@status", "@kind", "@tr", "@sp", "@parent"), 5),
            BothStar  = (Star("@t", "@service", "@l", "@mt", "@x", "@name", "@duration", "@status", "@kind", "@tr", "@sp", "@parent"), 2);

        private static SelectColumn[] Star(params ReadOnlySpan<string> names)
        {
            var columns = new SelectColumn[names.Length];
            for (int i = 0; i < names.Length; i++)
                columns[i] = new SelectColumn { Kind = SelectColumnKind.Property, Property = names[i], Alias = names[i] };
            return columns;
        }

        private readonly IReadOnlyList<SelectColumn> _columns = query.IsStar ? StarOf(query.Source).Columns : query.Columns;
        private readonly List<Row> _inOrder = [];
        private readonly PriorityQueue<Row, Row> _heap = new(new LastFirst(query.OrderBy));
        private readonly SortKey[] _keys = new SortKey[query.OrderBy.Count];
        private Row? _letGo;
        private long _bytes;

        /// <summary>The budget is reached: rows the limit allows are missing.</summary>
        public bool Full { get; private set; }

        /// <summary>Takes the event's row if it is among the first. False when no later one can be.</summary>
        public bool Offer(LogEvent ev, SelectFieldReader fields)
        {
            if (!sorted)
            {
                var next = Read(ev, fields, []);
                if (_inOrder.Count > 0 && _bytes + next.Bytes > budget) { Full = true; return false; }
                _inOrder.Add(next);
                _bytes += next.Bytes;
                return true;
            }

            for (int i = 0; i < _keys.Length; i++) _keys[i] = fields.ReadSortKey(query.OrderBy[i].Column);

            // Judged by its keys alone, before the row is read: most events of a long scan end here.
            if (_letGo is not null && !ComesBefore(ev, _letGo)) return true;
            if (_heap.Count == query.Limit)
            {
                if (!ComesBefore(ev, _heap.Peek())) return true;
                _bytes -= _heap.Dequeue().Bytes;
            }

            var row = Read(ev, fields, [.. _keys]);
            _heap.Enqueue(row, row);
            _bytes += row.Bytes;
            while (_bytes > budget && _heap.Count > 1)
            {
                Full   = true;
                _letGo = _heap.Dequeue();
                _bytes -= _letGo.Bytes;
            }
            return true;
        }

        /// <summary>Whether the event at hand precedes a row already read.</summary>
        private bool ComesBefore(LogEvent ev, Row row)
        {
            for (int i = 0; i < _keys.Length; i++)
            {
                int order = SortKey.Compare(in _keys[i], in row.Keys[i], query.OrderBy[i].Descending);
                if (order != 0) return order < 0;
            }
            return (ev.Timestamp.UtcTicks, ev.Id.RawValue).CompareTo(row.At) > 0;
        }

        private Row Read(LogEvent ev, SelectFieldReader fields, SortKey[] keys)
        {
            var  cells = new object?[_columns.Count];
            long bytes = 64 + 8L * cells.Length;
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i] = fields.Read(_columns[i]);
                bytes   += CellSize.Of(cells[i]);
            }
            var properties = query.IsStar ? ev.Properties : null;
            bytes += CellSize.Of(properties);
            foreach (ref readonly var key in keys.AsSpan())
                bytes += 48 + (key.Text is { } text && !IsShown(text, cells, properties) ? CellSize.Of(text) : 0);
            return new Row(cells, properties, keys, (ev.Timestamp.UtcTicks, ev.Id.RawValue), bytes);
        }

        /// <summary>Whether a key's text is the very string a column holds, and so is counted already.</summary>
        private static bool IsShown(string text, object?[] cells, Dictionary<string, object?>? properties)
        {
            foreach (object? cell in cells)
                if (ReferenceEquals(cell is FromRow row ? row.Value : cell, text)) return true;
            if (properties is not null)
                foreach (object? value in properties.Values)
                    if (ReferenceEquals(value, text)) return true;
            return false;
        }

        public (string[] Columns, object?[][] Rows, int Omitted) Finish()
        {
            var rows = _inOrder;
            if (sorted)
            {
                rows = new List<Row>(_heap.Count);
                while (_heap.TryDequeue(out var row, out _)) rows.Add(row);
                rows.Reverse();
            }
            if (!query.IsStar)
                return ([.. query.Columns.Select(static c => c.Alias)], [.. rows.Select(static r => r.Cells)], 0);

            // The table's columns are what its rows have: the event's own fields first, then the
            // properties in the order they turn up.
            var (star, always) = StarOf(query.Source);
            var own = new List<int>(star.Length);
            for (int i = 0; i < star.Length; i++)
                if (i < always || rows.Exists(r => r.Cells[i] is not null)) own.Add(i);

            var names   = own.ConvertAll(i => star[i].Alias);
            var columns = new Dictionary<string, int>(StringComparer.Ordinal);
            var omitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row.Properties is null) continue;
                foreach (string name in row.Properties.Keys)
                {
                    if (columns.ContainsKey(name)) continue;
                    if (columns.Count == MaxStarProperties) { omitted.Add(name); continue; }
                    columns.Add(name, names.Count);
                    names.Add(name);
                }
            }

            var table = new object?[rows.Count][];
            for (int r = 0; r < table.Length; r++)
            {
                var cells = table[r] = new object?[names.Count];
                for (int i = 0; i < own.Count; i++) cells[i] = rows[r].Cells[own[i]];
                if (rows[r].Properties is not { } properties) continue;
                foreach (var (name, value) in properties)
                    if (columns.TryGetValue(name, out int at)) cells[at] = value;
            }
            return ([.. names], table, omitted.Count);
        }

        /// <summary>The query's order backwards: the row to let go first is at the head of the queue.</summary>
        private sealed class LastFirst(IReadOnlyList<OrderKeySpec> order) : IComparer<Row>
        {
            public int Compare(Row? a, Row? b)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    int c = SortKey.Compare(in a!.Keys[i], in b!.Keys[i], order[i].Descending);
                    if (c != 0) return -c;
                }
                return a!.At.CompareTo(b!.At);
            }
        }
    }
}
