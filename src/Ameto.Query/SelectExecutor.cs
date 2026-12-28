using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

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
///
/// <para>Over this server's own executor it need not build every match for that. The rows a page of a
/// cold segment can vouch for are asked for their keys alone, off its columns
/// (<see cref="KeysOffColumns"/>), and one that comes after as many others as the limit allows is
/// counted and never built.</para>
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
        using var fields = new SelectFieldReader();
        var rows = new RowSet(query, sorted, answerBudget);
        var read = new Reading(sorted ? scanBudget : query.Limit);
        var scan = sorted ? executor as IColumnScan : null;
        var keys = scan is { OffersColumns: true } ? KeysOffColumns.TryCreate(query, rows, read) : null;

        var request = new QueryRequest
        {
            Filter    = query.FilterText,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            // One more than is used, either way, so that the loop can SEE that there was more
            // (see AggregationExecutor, where the budget and the count once disagreed by one). Off columns
            // the read goes on past the budget for the rows it has counted, and ends itself (KeysOffColumns.Full).
            Count     = keys is not null ? int.MaxValue : (sorted ? scanBudget : query.Limit) + 1,
            Direction = direction,
            PropertiesRead = QueryReads.By(query),
        };

        bool cancelled = false;

        // Cancellation does not arrive uniformly: most of the scan stops quietly on an expired token
        // and part of it throws. Either way what was read so far is the answer, marked partial.
        try
        {
            if (sorted && keys is null) await FilterScan.ShowAsync(executor, request, Take, ct).ConfigureAwait(false);
            else
            {
                var events = keys is not null
                    ? scan!.ExecuteAsync(request, keys, ct)
                    : executor.ExecuteAsync(request, ct);
                await foreach (var ev in events.ConfigureAwait(false))
                    if (!Take(ev)) break;
            }
            cancelled = !read.IsOver && !rows.Full && ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) { cancelled = true; }

        bool Take(LogEvent ev)
        {
            if (!read.TryCount(ev.Id.RawValue)) return !read.IsOver;
            fields.MoveTo(ev);
            if (rows.Offer(ev, fields)) return !read.IsOver;
            read.Uncount();
            return false;
        }

        // Out of time a read ends where it is, and rows a page left may not have come: those are not counted,
        // though others were passed over for them. Such an answer is partial, and says so.
        long scanned    = read.Rows - read.Awaited;
        bool more       = read.HitCap;
        bool hitScanCap = read.HitCap && sorted;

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
    /// one orders rows of the same instant, which the scan orders by id.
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

    /// <summary>The rows read, against how many may be: the stream's, and those a page was asked for their keys alone.</summary>
    private sealed class Reading(long budget)
    {
        // Rows a page left, which are counted and on their way as events. What a page took was judged against
        // them: once the budget is spent the read does not end before the last of them has come.
        private readonly HashSet<ulong> _awaited = [];

        public long Rows { get; private set; }

        public int Awaited => _awaited.Count;

        /// <summary>There were more than the budget.</summary>
        public bool HitCap { get; private set; }

        /// <summary>There were more than the budget, and all that were counted are here.</summary>
        public bool IsOver => HitCap && _awaited.Count == 0;

        /// <summary>Counts a row; false, and it is not one of the rows read, when the budget is spent.</summary>
        public bool TryCount()
        {
            if (HitCap || Rows == budget) return !(HitCap = true);
            Rows++;
            return true;
        }

        /// <summary>The row counted last is not shown, and the read ends with it.</summary>
        public void Uncount() => Rows--;

        /// <summary>The same of an event, which a page may have counted.</summary>
        public bool TryCount(ulong id) => _awaited.Remove(id) || TryCount();

        /// <summary>A row a page has counted comes as an event. Should two rows have one id, the second is counted when it comes.</summary>
        public void Await(ulong id)
        {
            if (!_awaited.Add(id)) Rows--;
        }
    }

    /// <summary>
    /// The matching rows of a page, asked for what the query orders them by. A row that comes after as
    /// many others as the query's limit cannot be one of its rows whatever is read later: it is TAKEN,
    /// which is to say counted and forgotten. Any other is left, and reaches the stream as an event; so is
    /// one with a key the columns do not hand out.
    ///
    /// <para>What comes first is judged by the same keys, compared the same way (<see cref="RowSet"/>). The
    /// rows left are remembered here by their keys, for a page is asked before the rows it left are
    /// read: without that nothing could be taken of the first pages at all. Of one page they are judged
    /// twice, against those before them and then against all of it.</para>
    ///
    /// <para>Every row a page answers for is counted here, taken or left (<see cref="Reading"/>). When the
    /// budget is spent the rest are taken uncounted, and the read ends with the rows left of the pages open then.</para>
    /// </summary>
    private sealed class KeysOffColumns(SelectQuery query, RowSet rows, Reading read, ColumnSources sources, ColumnSource[] keys) : PageRowSink
    {
        /// <summary>Characters the remembered keys may hold. A text past it is not worth it: the rows read so far are compared with all the same.</summary>
        private const long MostRemembered = 1_000_000;

        private readonly SortKey[] _keys = new SortKey[keys.Length];
        private PriorityQueue<Place, Place>? _first = new(new LastFirst(query.OrderBy));
        private long _remembered;

        /// <summary>Null when the order asks for what no column holds: such a query reads events, all of them.</summary>
        public static KeysOffColumns? TryCreate(SelectQuery query, RowSet rows, Reading read)
        {
            var sources = new ColumnSources();
            var keys    = new ColumnSource[query.OrderBy.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                var column = query.OrderBy[i].Column;
                if (column.Kind != SelectColumnKind.Property || sources.Find(column.Property) is not { } source) return null;
                keys[i] = source;
            }
            return new KeysOffColumns(query, rows, read, sources, keys);
        }

        /// <summary>No page is opened past the budget; the rows left of those open now are still to come.</summary>
        public override bool Full          => read.HitCap;
        public override bool WantsRowsLeft => true;

        public override void Take(PageColumns page, Span<ulong> matching)
        {
            sources.Open(page);
            var ticks = page.Timestamps;
            var ids   = page.Ids;
            for (int w = 0; w < matching.Length; w++)
            {
                for (ulong bits = matching[w]; bits != 0; bits &= bits - 1)
                {
                    int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                    if (!sources.Readable(row)) continue;

                    ReadKeys(row);
                    var at = RowPlace.OfEvent(ticks[row], (ulong)ids[row]);
                    if (!read.TryCount() || !MayBeFirst(at) || !rows.MayTake(_keys, at)) matching[w] &= ~(1UL << (row & 63));
                }
            }

            for (int w = 0; w < matching.Length; w++)
            {
                for (ulong bits = matching[w]; bits != 0; bits &= bits - 1)
                {
                    int row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                    if (!sources.Readable(row)) continue;

                    ReadKeys(row);
                    if (IsFirst(RowPlace.OfEvent(ticks[row], (ulong)ids[row]))) read.Await((ulong)ids[row]);
                    else matching[w] &= ~(1UL << (row & 63));
                }
            }
        }

        private void ReadKeys(int row)
        {
            for (int i = 0; i < _keys.Length; i++) _keys[i] = keys[i].SortKeyOf(row);
        }

        /// <summary>Whether the row at hand, remembered before, is among the first still.</summary>
        private bool IsFirst(in RowPlace at) =>
            _first is null || _first.Count < query.Limit || !Precedes(query.OrderBy, _first.Peek().Keys, _first.Peek().At, _keys, at);

        /// <summary>Whether the row at hand is among the first of those seen here; remembers one that is.</summary>
        private bool MayBeFirst(in RowPlace at)
        {
            if (_first is null) return true;
            SortKey[] kept;
            if (_first.Count == query.Limit)
            {
                var last = _first.Peek();
                if (!Precedes(query.OrderBy, _keys, at, last.Keys, last.At)) return false;
                _first.Dequeue();
                kept = last.Keys;
                foreach (ref readonly var key in kept.AsSpan()) _remembered -= key.Text?.Length ?? 0;
            }
            else kept = new SortKey[_keys.Length];

            _keys.CopyTo(kept, 0);
            foreach (ref readonly var key in kept.AsSpan()) _remembered += key.Text?.Length ?? 0;
            if (_remembered > MostRemembered) { _first = null; return true; }
            var place = new Place(kept, at);
            _first.Enqueue(place, place);
            return true;
        }
    }

    /// <summary>Where a row stands in the query's order: its keys, and what settles a tie, the newer event first.</summary>
    private readonly record struct Place(SortKey[] Keys, RowPlace At);

    private static bool Precedes(
        IReadOnlyList<OrderKeySpec> order, SortKey[] keys, in RowPlace at, SortKey[] otherKeys, in RowPlace otherAt)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            int c = SortKey.Compare(in keys[i], in otherKeys[i], order[i].Descending);
            if (c != 0) return c < 0;
        }
        return at.CompareTo(otherAt) > 0;
    }

    /// <summary>The query's order backwards: the row to let go first is at the head of the queue.</summary>
    private sealed class LastFirst(IReadOnlyList<OrderKeySpec> order) : IComparer<Place>
    {
        public int Compare(Place a, Place b)
        {
            for (int i = 0; i < order.Count; i++)
            {
                int c = SortKey.Compare(in a.Keys[i], in b.Keys[i], order[i].Descending);
                if (c != 0) return -c;
            }
            return a.At.CompareTo(b.At);
        }
    }

    /// <summary>An event's values, taken off it: the event itself, and the block it was read from, are not kept.</summary>
    private sealed class Row(object?[] cells, Dictionary<string, object?>? properties, SortKey[] keys, RowPlace at, long bytes)
    {
        public object?[]                    Cells      => cells;
        /// <summary>For <c>select *</c> only: the properties, which are columns once every row is known.</summary>
        public Dictionary<string, object?>? Properties => properties;
        public SortKey[]                    Keys       => keys;
        /// <summary>What settles a tie, the newer event first.</summary>
        public RowPlace                     At         => at;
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
        private readonly PriorityQueue<Row, Place> _heap = new(new LastFirst(query.OrderBy));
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
            if (!MayTake(_keys, RowPlace.Of(ev))) return true;
            if (_heap.Count == query.Limit) _bytes -= _heap.Dequeue().Bytes;

            var row = Read(ev, fields, [.. _keys]);
            _heap.Enqueue(row, new Place(row.Keys, row.At));
            _bytes += row.Bytes;
            while (_bytes > budget && _heap.Count > 1)
            {
                Full   = true;
                _letGo = _heap.Dequeue();
                _bytes -= _letGo.Bytes;
            }
            return true;
        }

        /// <summary>Whether a row with these keys would be among the first of those read so far. One that is not now will not be later.</summary>
        public bool MayTake(SortKey[] keys, in RowPlace at) =>
            (_letGo is null || Precedes(query.OrderBy, keys, at, _letGo.Keys, _letGo.At))
            && (_heap.Count < query.Limit || Precedes(query.OrderBy, keys, at, _heap.Peek().Keys, _heap.Peek().At));

        private Row Read(LogEvent ev, SelectFieldReader fields, SortKey[] keys)
        {
            var  cells = new object?[_columns.Count];
            long bytes = 112 + 8L * cells.Length;
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i] = fields.Read(_columns[i]);
                bytes   += CellSize.Of(cells[i]);
            }
            var properties = query.IsStar ? ev.Properties : null;
            bytes += CellSize.Of(properties);
            foreach (ref readonly var key in keys.AsSpan())
                bytes += 48 + (key.Text is { } text && !IsShown(text, cells, properties) ? CellSize.Of(text) : 0);
            return new Row(cells, properties, keys, RowPlace.Of(ev), bytes);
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
    }
}
