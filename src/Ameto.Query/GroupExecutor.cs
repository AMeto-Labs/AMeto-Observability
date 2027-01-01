using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>The table a <see cref="GroupQuery"/> answers with, plus what it had to leave out.</summary>
public sealed class GroupResult
{
    /// <summary>The rows, one value per <see cref="GroupQuery.Columns"/> (see <see cref="SelectResult.Rows"/>).</summary>
    public required IReadOnlyList<object?[]> Rows { get; init; }

    /// <summary>Events read. Not a count of anything the query asked.</summary>
    public required long Scanned { get; init; }

    /// <summary>Distinct groups seen, which can exceed <see cref="Rows"/> when a limit applied.</summary>
    public required int GroupsFound { get; init; }

    /// <summary>True when groups, or events of the groups shown, are missing.</summary>
    public required bool Partial { get; init; }

    /// <summary>Why, in a sentence, when <see cref="Partial"/>. Null otherwise.</summary>
    public string? PartialReason { get; init; }
}

/// <summary>
/// Runs a <see cref="GroupQuery"/>: one pass over the events that match, each put to its group.
///
/// <para>The earliest and the latest value are found by where the events stand (<see cref="RowPlace"/>), not by the
/// order the scan delivers them in: spans come in none (<see cref="ISpanSource.FoldAsync"/>).</para>
///
/// <para>Over this server's own executor the rows a page of a cold segment can vouch for come as
/// columns, and the keys and values are read off them with no event built (<see cref="ColumnRows"/>), as
/// in an <see cref="AggregationExecutor"/>. Every other row arrives as an event, and both are put to
/// the same groups by the same code (<see cref="GroupRow"/>).</para>
/// </summary>
/// <param name="scanBudget">Overrides <see cref="AggregationExecutor.MaxScanned"/>, so a test can reach it.</param>
/// <param name="stateBudget">Overrides <see cref="MaxStateBytes"/>, for the same reason.</param>
public sealed class GroupExecutor(
    IQueryExecutor executor,
    int  scanBudget  = AggregationExecutor.MaxScanned,
    long stateBudget = GroupExecutor.MaxStateBytes)
{
    /// <summary>
    /// Memory the groups may take, about, while the scan runs. Every group is kept to its end, as any
    /// of them may be among the first; what they keep are values of any size.
    /// </summary>
    public const long MaxStateBytes = 16L * 1024 * 1024;

    /// <summary>Values one <c>list(…)</c> shows for a group: the earliest ones.</summary>
    public const int MaxListed = 100;

    public async Task<GroupResult> ExecuteAsync(
        GroupQuery query, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken ct = default)
    {
        using var fields = new SelectFieldReader();
        var  state     = new State(query, scanBudget, stateBudget);
        // Each column's condition for this run, and all of them of one query with the filter of the scan.
        var  repeats   = (executor as FilterScan)?.Repeats ?? new RegexRepeats();
        CompiledFilter?[] conditions = [.. query.Values.Select(v => v.Where?.ForOneRead(repeats))];
        var  row       = new EventRow(query, conditions, fields);
        bool cancelled = false;

        var request = new QueryRequest
        {
            Filter    = query.FilterText,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            Count     = scanBudget + 1,      // one more, to see that there was more (see AggregationExecutor)
            Direction = QueryDirection.Backward,
            PropertiesRead = QueryReads.By(query),
        };
        try
        {
            var scan = executor as IColumnScan;
            if (scan is not { OffersColumns: true } || ColumnRows.TryCreate(query, state) is not { } columns)
                await FilterScan.ShowAsync(executor, request, Take, ct).ConfigureAwait(false);
            else
                await foreach (var ev in scan.ExecuteAsync(request, columns, ct).ConfigureAwait(false))
                    if (!Take(ev)) break;
        }
        catch (OperationCanceledException) { cancelled = true; }
        cancelled |= ct.IsCancellationRequested;

        bool Take(LogEvent ev)
        {
            if (!state.TryCount()) return false;
            row.MoveTo(ev);
            state.Put(row);
            return !state.HitMemory;
        }

        string? reason =
            cancelled       ? "the query ran out of time — narrow the window or the filter" :
            state.HitScanCap ? string.Create(CultureInfo.InvariantCulture, $"more than {scanBudget:N0} {QuerySources.NameOf(query.Source)} matched — narrow the window or the filter") :
            state.HitMemory ? string.Create(CultureInfo.InvariantCulture, $"the groups take more than {stateBudget / (1024 * 1024d):0.#} MB — select smaller values, or narrow the window or the filter") :
            state.Groups.HitCap ? string.Create(CultureInfo.InvariantCulture, $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser") :
            // A column's own condition may have left some of its values undecided; the query's filter is the caller's to ask.
            conditions.Select(static c => c?.PartialReason).FirstOrDefault(static r => r is not null)
            ?? (state.ListIsCut ? $"list() shows the first {MaxListed} values of a group, and a group here has more" : null);

        return new GroupResult
        {
            Rows          = Table(query, state.Groups.Groups, state.KeptBy),
            Scanned       = state.Scanned,
            GroupsFound   = state.Groups.Count,
            Partial       = reason is not null,
            PartialReason = reason,
        };
    }

    /// <summary>
    /// For each column, the one that keeps its numbers: <c>p50(D), p95(D), p99(D)</c> are three questions about the same
    /// numbers, which are kept once, by the first of them. Of any other column, itself.
    /// </summary>
    private static int[] Shared(IReadOnlyList<GroupValue> values)
    {
        var kept = new int[values.Count];
        for (int i = 0; i < kept.Length; i++)
        {
            kept[i] = i;
            for (int j = 0; j < i && kept[i] == i && values[i].IsPercentile; j++)
                if (values[j].IsPercentile && values[j].AsksSameAs(values[i])) kept[i] = j;
        }
        return kept;
    }

    private static object?[][] Table(GroupQuery query, IReadOnlyCollection<Group> groups, int[] keptBy)
    {
        var rows = new List<(object?[] Cells, SortKey[] Keys, Group Group, int Met)>(groups.Count);
        foreach (var group in groups)
        {
            var cells = new object?[query.Columns.Count];
            for (int c = 0; c < cells.Length; c++)
                cells[c] = query.Columns[c] is { IsKey: true } column
                    ? group.KeyCell(column.Index, query)
                    : group.Values[keptBy[query.Columns[c].Index]].Result(query.Values[query.Columns[c].Index].Kind);
            var keys = new SortKey[query.OrderBy.Count];
            for (int k = 0; k < keys.Length; k++) keys[k] = KeyOf(query, query.OrderBy[k].Column, cells);
            rows.Add((cells, keys, group, rows.Count));
        }

        // Newest first for rows that read as something that happened, largest first for a table of
        // numbers — and a tie by the group's own name, so that the same question has the same answer
        // whatever order the rows were read in. Where the name may not tell, it is by the newest row.
        bool newestFirst = query.PicksEvents;
        rows.Sort((a, b) =>
        {
            for (int k = 0; k < a.Keys.Length; k++)
            {
                int order = SortKey.Compare(in a.Keys[k], in b.Keys[k], query.OrderBy[k].Descending);
                if (order != 0) return order;
            }
            if (a.Keys.Length == 0 && !newestFirst)
            {
                var kind = query.Values[0].Kind;
                int order = SortKey.Compare(SortKey.Of(a.Group.Values[0].Result(kind)), SortKey.Of(b.Group.Values[0].Result(kind)), descending: true);
                if (order != 0) return order;
            }
            if (newestFirst)
            {
                int order = b.Group.Newest.Ticks.CompareTo(a.Group.Newest.Ticks);
                if (order != 0) return order;
            }
            int tie = query.TiesByKey ? CompareKeys(a.Group.Key, b.Group.Key) : 0;
            if (tie == 0) tie = b.Group.Newest.CompareTo(a.Group.Newest);
            return tie != 0 ? tie : a.Met.CompareTo(b.Met);
        });
        return [.. rows.Take(query.Limit).Select(static r => r.Cells)];
    }

    /// <summary>By the parts read as one text, and where those are the same by the parts: none before an empty one.</summary>
    private static int CompareKeys(string?[] a, string?[] b)
    {
        int order = string.CompareOrdinal(string.Concat(a), string.Concat(b));
        for (int i = 0; i < a.Length && order == 0; i++) order = string.CompareOrdinal(a[i], b[i]);
        return order;
    }

    private static SortKey KeyOf(GroupQuery query, int column, object?[] cells)
    {
        // A level is ordered by severity here as it is among events.
        if (query.Columns[column] is { IsKey: true } key
            && query.Keys[key.Index] is { Kind: SelectColumnKind.Property } field
            && BuiltinFields.TryResolve(field.Property, out var builtin) && builtin == BuiltinField.Level
            && cells[column] is string text && LogLevelExtensions.TryParse(text.AsSpan(), out var level))
            return SortKey.Of((long)level);
        return SortKey.Of(cells[column]);
    }

    /// <summary>
    /// What all the groups together have come to, against the budgets of the query. The stream of events
    /// and the rows taken off columns are both put here, one after the other on the scan's own thread.
    /// </summary>
    private sealed class State
    {
        private readonly IReadOnlyList<GroupValue> _values;
        private readonly int  _scanBudget;
        private readonly long _stateBudget;

        public long Scanned, Bytes;
        public bool HitScanCap, HitMemory, ListIsCut;

        public readonly GroupTable<Group> Groups;
        public readonly Func<GroupValue, object, bool>? Admits;
        public readonly int[] KeptBy;

        public State(GroupQuery query, int scanBudget, long stateBudget)
        {
            _values      = query.Values;
            _scanBudget  = scanBudget;
            _stateBudget = stateBudget;
            Admits       = query.Admits;
            KeptBy       = Shared(query.Values);

            var apart = query.Apart;
            Groups = new GroupTable<Group>(
                query.Keys.Count,
                apart is null ? null : (i, text, ofSpan, service) => apart(query.Keys[i], text, ofSpan, service),
                (key, ofSpan, service) => new Group(key, query.Values.Count, ofSpan, service));
            if (query.Keys.Count == 0) Groups.Seed();
        }

        /// <summary>Counts one more row as read; false, and the cap noted, when a budget is spent.</summary>
        public bool TryCount()
        {
            if (HitMemory) return false;
            if (Scanned == _scanBudget) { HitScanCap = true; return false; }
            Scanned++;
            return true;
        }

        public void Put(GroupRow row)
        {
            Groups.Key.Begin();
            row.ReadKey(Groups.Key);
            int before = Groups.Count;
            if (Groups.Of(row.OfSpan, row.Service) is not { } group) return;
            if (Groups.Count > before) Bytes += 200 + 2L * 2 * Groups.Key.Composite.Length + 96L * _values.Count;

            group.Add(row, _values, this);
            if (Bytes > _stateBudget) HitMemory = true;
        }
    }

    private sealed class Group(string?[] key, int values, bool ofSpan, string? service)
    {
        public string?[] Key    { get; } = key;
        public Value[]   Values { get; } = new Value[values];

        /// <summary>Where the newest of its rows stands.</summary>
        public RowPlace Newest { get; private set; } = RowPlace.None;

        /// <summary>The cell of a key. With the row the group was made for, which stands for all of it (<see cref="GroupQuery.Apart"/>).</summary>
        public object? KeyCell(int index, GroupQuery query) =>
            query.Keys[index].WithRow && Key[index] is { } text ? new FromRow(text, ofSpan, service) : Key[index];

        public void Add(GroupRow row, IReadOnlyList<GroupValue> columns, State state)
        {
            if (row.At.CompareTo(Newest) > 0) Newest = row.At;
            for (int i = 0; i < columns.Count; i++)
                if (state.KeptBy[i] == i && row.IsAsked(i)) Values[i].Add(row, i, columns[i], state);
        }
    }

    /// <summary>
    /// The row at hand, as a group takes it: an event (<see cref="EventRow"/>), or a row of an open page
    /// (<see cref="PageRow"/>). A column is named by its place among <see cref="GroupQuery.Values"/>.
    /// </summary>
    private abstract class GroupRow
    {
        public RowPlace At { get; protected set; }

        public bool    OfSpan  { get; protected set; }
        public string? Service { get; protected set; }

        public abstract void ReadKey(GroupKeyBuilder key);

        /// <summary>Whether the column takes anything of this row (<see cref="GroupValue.Where"/>).</summary>
        public abstract bool IsAsked(int column);

        public abstract bool Has(int column);

        /// <summary>The value alone, or null where there is none.</summary>
        public abstract object? Value(int column);

        /// <summary>The value as a cell shows it (<see cref="SelectFieldReader.Read"/>).</summary>
        public abstract object? Cell(int column);

        /// <summary>
        /// The value as a number or a text to compare, a flag as 1 or 0. Where the least and the greatest are asked for
        /// (<paramref name="ordered"/>), a level and a time are what they mean and not their text.
        /// </summary>
        public abstract SortKey Measure(int column, bool ordered);
    }

    private sealed class EventRow(GroupQuery query, CompiledFilter?[] conditions, SelectFieldReader fields) : GroupRow
    {
        private LogEvent _event = null!;
        private object?  _cell;
        private int      _read = -1;      // the column _cell is of

        public void MoveTo(LogEvent ev)
        {
            fields.MoveTo(ev);
            _event  = ev;
            _read   = -1;
            At      = RowPlace.Of(ev);
            OfSpan  = ev is SpanEvent;
            Service = ev.ServiceName;
        }

        public override void ReadKey(GroupKeyBuilder key)
        {
            for (int i = 0; i < query.Keys.Count; i++)
            {
                var column = query.Keys[i];
                // An attribute's text goes from the bytes of the row into the key.
                var room = key.Room;
                switch (fields.ReadText(column, room, out int length))
                {
                    case FilterEvaluator.ScalarProbe.Value:  key.Part(room[..length]); continue;
                    case FilterEvaluator.ScalarProbe.Absent: key.Absent(); continue;
                }

                object? value = fields.ReadValue(column);
                string? text  = value is JsonElement json
                    ? json.ValueKind == JsonValueKind.Number ? json.GetRawText() : null
                    : FilterScan.TextOf(value);
                if (text is not null) key.Part(text);
                else key.Absent();
            }
        }

        public override bool IsAsked(int column) => conditions[column] is not { } where || where.Matches(_event);

        public override bool Has(int column) => fields.Has(query.Values[column].Field!);

        public override object? Value(int column) => Cell(column) is FromRow row ? row.Value : _cell;

        public override object? Cell(int column)
        {
            if (_read == column) return _cell;
            _cell = fields.Read(query.Values[column].Field!);
            _read = column;
            return _cell;
        }

        public override SortKey Measure(int column, bool ordered)
        {
            // Most measures are of plain numbers, and one is measured with no object made for the row.
            if (_read != column && fields.ReadNumber(query.Values[column].Field!, out var number) != FilterEvaluator.ScalarProbe.Unavailable) return number;
            return Value(column) switch
            {
                bool flag => SortKey.Of(flag ? 1L : 0L),     // as an AggregationQuery counts them
                var value => ordered && value is not null ? fields.ReadSortKey(query.Values[column].Field!) : SortKey.Of(value),
            };
        }
    }

    /// <summary>A row of an open page. What it gives is what the event built from it would (<see cref="ColumnSource"/>).</summary>
    private sealed class PageRow(ColumnSource[] keys, ColumnSource?[] values, bool[] withRow, ColumnSource? service, Conditions conditions) : GroupRow
    {
        private int _row;

        public void MoveTo(int row, long ticks, ulong id)
        {
            _row    = row;
            At      = RowPlace.OfEvent(ticks, id);
            Service = service?.TextOf(row);
        }

        public override void ReadKey(GroupKeyBuilder key)
        {
            foreach (var source in keys) source.AppendKey(_row, key);
        }

        public override bool IsAsked(int column) => conditions.Hold(column, _row);
        public override bool Has(int column) => values[column]!.Has(_row);
        public override object? Value(int column) => values[column]!.ValueOf(_row);
        public override object? Cell(int column) => Value(column) is { } value ? withRow[column] ? new FromRow(value, OfSpan: false, Service) : value : null;
        public override SortKey Measure(int column, bool ordered) => values[column]!.MeasureOf(_row, ordered);
    }

    /// <summary>
    /// The conditions of single columns (<c>count(* where …)</c>) as a page answers them. Of each it is
    /// known which rows it holds of for certain; a row that any of them is not sure of is the event's.
    /// </summary>
    private sealed class Conditions
    {
        private readonly int[] _of;               // for each column its condition, -1 for none
        private readonly PageFilter[] _filters;   // each condition once
        private readonly ulong[][] _holds;
        private ulong[] _left = [];

        private Conditions(int[] of, PageFilter[] filters)
        {
            _of      = of;
            _filters = filters;
            _holds   = new ulong[filters.Length][];
            Array.Fill(_holds, []);
        }

        /// <summary>Null when a condition is one no page can be sure of.</summary>
        public static Conditions? TryCreate(IReadOnlyList<GroupValue> values)
        {
            var texts   = new List<string?>();
            var filters = new List<PageFilter>();
            var of      = new int[values.Count];
            for (int i = 0; i < of.Length; i++)
            {
                of[i] = -1;
                if (values[i].Where is not { } where) continue;
                int known = where.Expression is null ? -1 : texts.IndexOf(where.Expression);
                if (known < 0)
                {
                    if (where.PageVouch is not { } filter) return null;
                    known = filters.Count;
                    texts.Add(where.Expression);
                    filters.Add(filter);
                }
                of[i] = known;
            }
            return new Conditions(of, [.. filters]);
        }

        /// <summary>Asks the page about the rows set in <paramref name="rows"/>, and clears from <paramref name="sure"/> those a condition is not sure of.</summary>
        public void Ask(PageColumns page, ReadOnlySpan<ulong> rows, Span<ulong> sure)
        {
            if (_filters.Length == 0) return;
            if (_left.Length < rows.Length) _left = new ulong[rows.Length];
            var left = _left.AsSpan(0, rows.Length);
            for (int f = 0; f < _filters.Length; f++)
            {
                if (_holds[f].Length < rows.Length) _holds[f] = new ulong[rows.Length];
                var holds = _holds[f].AsSpan(0, rows.Length);
                rows.CopyTo(left);
                _filters[f].Judge(page, left, holds);
                for (int w = 0; w < left.Length; w++) sure[w] &= holds[w] | ~left[w];
            }
        }

        public bool Hold(int column, int row) => _of[column] < 0 || (_holds[_of[column]][row >> 6] >> (row & 63) & 1) != 0;
    }

    /// <summary>
    /// The rows of a page that match the where-clause for certain, put to their groups without one of
    /// them being built. A row with a value the columns do not hand out, or one a condition of a column
    /// cannot be sure of, is LEFT and reaches the stream as an event.
    /// </summary>
    private sealed class ColumnRows(State state, ColumnSources sources, Conditions conditions, PageRow row) : PageRowSink
    {
        private ulong[] _sure = [];
        private bool    _full;

        /// <summary>
        /// Null when the query asks for what no column holds — a place in a document, a position in a
        /// list, a condition of plain words. Such a query reads events, all of them.
        /// </summary>
        public static ColumnRows? TryCreate(GroupQuery query, State state)
        {
            if (Conditions.TryCreate(query.Values) is not { } conditions) return null;

            var sources = new ColumnSources();
            var keys    = new ColumnSource[query.Keys.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                if (Of(query.Keys[i]) is not { } source) return null;
                keys[i] = source;
            }

            var  values  = new ColumnSource?[query.Values.Count];
            var  withRow = new bool[values.Length];
            bool named   = query.Apart is not null || query.Keys.Any(static key => key.WithRow);
            for (int i = 0; i < values.Length; i++)
            {
                if (query.Values[i].Field is not { } field) continue;
                if ((values[i] = Of(field)) is null) return null;
                named |= withRow[i] = field.WithRow;
            }
            var service = named ? sources.Find(ClefFields.ServiceName) : null;
            return new ColumnRows(state, sources, conditions, new PageRow(keys, values, withRow, service, conditions));

            ColumnSource? Of(SelectColumn column) => column.Kind == SelectColumnKind.Property ? sources.Find(column.Property) : null;
        }

        public override bool Full => _full;

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            if (_full) return;

            if (_sure.Length < rows.Length) _sure = new ulong[rows.Length];
            var sure = _sure.AsSpan(0, rows.Length);
            rows.CopyTo(sure);
            conditions.Ask(page, rows, sure);
            sources.Open(page);
            var ticks = page.Timestamps;
            var ids   = page.Ids;

            for (int w = 0; w < rows.Length; w++)
            {
                for (ulong bits = sure[w]; bits != 0; bits &= bits - 1)
                {
                    int at = (w << 6) + BitOperations.TrailingZeroCount(bits);
                    if (!sources.Readable(at)) continue;
                    if (!state.TryCount()) { _full = true; return; }

                    rows[w] &= ~(1UL << (at & 63));
                    row.MoveTo(at, ticks[at], (ulong)ids[at]);
                    state.Put(row);
                    if (state.HitMemory) { _full = true; return; }
                }
            }
        }
    }

    /// <summary>One column of one group. Which fields are in use depends on the column's kind.</summary>
    private struct Value
    {
        private long    _count;
        private RunningSum _sum;
        private object? _value;     // or the values of a list, or the numbers a percentile is of
        private SortKey _key;
        private RowPlace _at;

        private readonly List<(RowPlace At, object Value)>? Listed => (List<(RowPlace, object)>?)_value;
        private readonly Percentiles? Ranked => (Percentiles?)_value;

        /// <param name="i">The place of <paramref name="column"/> among the query's.</param>
        public void Add(GroupRow row, int i, GroupValue column, State state)
        {
            if (column.Field is not { } field) { _count++; return; }   // count(*)

            // An event without the field has nothing to say about it, in any of these.
            switch (column.Kind)
            {
                case GroupValueKind.Count:
                    if (row.Has(i)) _count++;
                    return;

                case GroupValueKind.First or GroupValueKind.Last:
                {
                    // Whether this event's value would be taken is asked before the value is read:
                    // reading it may mean parsing a document.
                    int order = row.At.CompareTo(_at);
                    if (_count > 0 && (column.Kind == GroupValueKind.First ? order > 0 : order < 0)) return;
                    if (row.Cell(i) is not { } cell) return;
                    Keep(cell, state);
                    _at = row.At;
                    _count++;
                    return;
                }

                case GroupValueKind.List:
                    if (Listed is { Count: MaxListed } full && row.At.CompareTo(full[^1].At) > 0)
                    {
                        // Past the last of them: that there is one more is all it says, and its value is not read.
                        if (!state.ListIsCut && row.Has(i)) state.ListIsCut = true;
                        return;
                    }
                    if (row.Cell(i) is { } listed) Insert(row.At, listed, state);
                    return;
            }

            if (state.Admits is { } admits && (row.Value(i) is not { } value || !admits(column, value))) return;
            var key = row.Measure(i, ordered: column.Kind is GroupValueKind.Min or GroupValueKind.Max);
            switch (column.Kind)
            {
                case GroupValueKind.Sum or GroupValueKind.Avg:
                    if (!key.TryGetNumber(out double number) || !double.IsFinite(number)) return;
                    _count++;
                    _sum.Add(number);
                    return;

                case >= GroupValueKind.P50 and <= GroupValueKind.P99:
                    if (!key.TryGetNumber(out double ranked) || !double.IsFinite(ranked)) return;
                    if (_value is null) { _value = new Percentiles(); state.Bytes += 200; }
                    state.Bytes += Ranked!.Add(ranked);
                    _count++;
                    return;

                default:
                {
                    // The least or the greatest number, or text where a group has none: "n/a" beside
                    // the durations is not the longest of them.
                    if (!key.HasOrder) return;
                    if (_count > 0)
                    {
                        if (_key.IsNumber != key.IsNumber) { if (_key.IsNumber) return; }
                        else
                        {
                            int order = SortKey.Compare(in key, in _key, descending: column.Kind == GroupValueKind.Max);
                            // Of values alike the newest event's, where a cell says what row it is of.
                            if (order > 0 || order == 0 && !(field.WithRow && row.At.CompareTo(_at) > 0)) return;
                        }
                    }
                    object kept = row.Cell(i)!;
                    if ((kept is FromRow of ? of.Value : kept) is bool flag) kept = flag ? 1L : 0L;
                    Keep(kept, state);
                    _key = key;
                    _at  = row.At;
                    _count++;
                    return;
                }
            }
        }

        private void Keep(object value, State state)
        {
            state.Bytes += CellSize.Of(value) - CellSize.Of(_value);
            _value = value;
        }

        /// <summary>What a place in a list takes besides its value: taken off again with the value that leaves it.</summary>
        private const int ListedBytes = 40;

        private void Insert(RowPlace at, object value, State state)
        {
            var list = Listed ?? [];
            _value = list;
            // From the front, where the newest-first scan puts nearly every one.
            int i = 0;
            while (i < list.Count && list[i].At.CompareTo(at) < 0) i++;
            if (list.Count == MaxListed)
            {
                state.ListIsCut = true;
                state.Bytes -= ListedBytes + CellSize.Of(list[^1].Value);
                list.RemoveAt(MaxListed - 1);
            }
            list.Insert(i, (at, value));
            state.Bytes += ListedBytes + CellSize.Of(value);
        }

        /// <summary>The column's cell. A group with nothing to compute from has no sum and no least value, not a zero.</summary>
        public readonly object? Result(GroupValueKind kind) => kind switch
        {
            GroupValueKind.Count => _count,
            GroupValueKind.List  => Listed?.ConvertAll(static v => (object?)v.Value).ToArray(),
            _ when _count == 0   => null,
            GroupValueKind.Sum   => Finite(_sum.Value),
            GroupValueKind.Avg   => Finite(_sum.Value / _count),
            GroupValueKind.P50   => Ranked!.At(0.50),
            GroupValueKind.P90   => Ranked!.At(0.90),
            GroupValueKind.P95   => Ranked!.At(0.95),
            GroupValueKind.P99   => Ranked!.At(0.99),
            // A number is a number here however it was logged, as sum and avg make of it; the first and
            // the last value are shown as they stand in the event.
            GroupValueKind.Min or GroupValueKind.Max => SortKey.Of(_value).ToNumber() ?? _value,
            _                    => _value,
        };

        private static object? Finite(double value) => double.IsFinite(value) ? value : null;
    }
}
