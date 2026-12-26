using System.Globalization;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;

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
/// <para>The earliest and the latest value are found by the events' own time and id, not by the order
/// the scan delivers them in.</para>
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
        var groups  = new Dictionary<string, Group>(StringComparer.Ordinal);
        var lookup  = groups.GetAlternateLookup<ReadOnlySpan<char>>();
        using var fields = new SelectFieldReader();
        var key     = new KeyBuilder(query);
        var state   = new State { Admits = query.Admits, KeptBy = Shared(query.Values) };
        long scanned = 0;
        bool hitScanCap = false, hitGroupCap = false, hitMemory = false, cancelled = false;

        // One group, even of nothing, when the query has no key: "no such events" is an answer.
        if (query.Keys.Count == 0) groups.Add("", new Group([], query.Values.Count));

        var request = new QueryRequest
        {
            Filter    = query.FilterText,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            Count     = scanBudget + 1,      // one more, to see that there was more (see AggregationExecutor)
            Direction = QueryDirection.Backward,
        };
        try
        {
            await foreach (var ev in executor.ExecuteAsync(request, ct).ConfigureAwait(false))
            {
                if (scanned == scanBudget) { hitScanCap = true; break; }
                scanned++;

                fields.MoveTo(ev);
                key.Read(fields, ev);
                if (!lookup.TryGetValue(key.Composite, out var group))
                {
                    if (groups.Count >= AggregationParser.MaxGroups) { hitGroupCap = true; continue; }
                    group = new Group(key.TakeParts(), query.Values.Count, ev);
                    groups.Add(new string(key.Composite), group);
                    state.Bytes += 200 + 2L * 2 * key.Composite.Length + 96L * query.Values.Count;
                }
                group.Add(ev, fields, query.Values, state);
                if (state.Bytes > stateBudget) { hitMemory = true; break; }
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        cancelled |= ct.IsCancellationRequested;

        string? reason =
            cancelled       ? "the query ran out of time — narrow the window or the filter" :
            hitScanCap      ? string.Create(CultureInfo.InvariantCulture, $"more than {scanBudget:N0} {QuerySources.NameOf(query.Source)} matched — narrow the window or the filter") :
            hitMemory       ? string.Create(CultureInfo.InvariantCulture, $"the groups take more than {stateBudget / (1024 * 1024d):0.#} MB — select smaller values, or narrow the window or the filter") :
            hitGroupCap     ? string.Create(CultureInfo.InvariantCulture, $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser") :
            state.ListIsCut ? $"list() shows the first {MaxListed} values of a group, and a group here has more" :
            null;

        return new GroupResult
        {
            Rows          = Table(query, groups.Values, state.KeptBy),
            Scanned       = scanned,
            GroupsFound   = groups.Count,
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
        // numbers — and a tie by the group's own name, so that the same question has the same answer.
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
                int order = b.Group.Newest.CompareTo(a.Group.Newest);
                if (order != 0) return order;
            }
            int byKey = query.TiesByKey ? string.CompareOrdinal(string.Concat(a.Group.Key), string.Concat(b.Group.Key)) : 0;
            return byKey != 0 ? byKey : a.Met.CompareTo(b.Met);
        });
        return [.. rows.Take(query.Limit).Select(static r => r.Cells)];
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

    /// <summary>What all the groups together have come to.</summary>
    private sealed class State
    {
        public long Bytes;
        public bool ListIsCut;
        public Func<GroupValue, object, bool>? Admits { get; init; }
        public required int[] KeptBy { get; init; }
    }

    private sealed class Group(string?[] key, int values, LogEvent? first = null)
    {
        private readonly bool    _ofSpan  = first is SpanEvent;
        private readonly string? _service = first?.ServiceName;

        public string?[] Key    { get; } = key;
        public Value[]   Values { get; } = new Value[values];
        public long      Newest { get; private set; } = long.MinValue;

        /// <summary>The cell of a key. With the row the group was made for, which stands for all of it (<see cref="GroupQuery.Apart"/>).</summary>
        public object? KeyCell(int index, GroupQuery query) =>
            query.Keys[index].WithRow && Key[index] is { } text ? new FromRow(text, _ofSpan, _service) : Key[index];

        public void Add(LogEvent ev, SelectFieldReader fields, IReadOnlyList<GroupValue> columns, State state)
        {
            Newest = Math.Max(Newest, ev.Timestamp.UtcTicks);
            for (int i = 0; i < columns.Count; i++)
            {
                var column = columns[i];
                if (state.KeptBy[i] != i) continue;
                if (column.Where is { } where && !where.Matches(ev)) continue;
                Values[i].Add(ev, fields, column, state);
            }
        }
    }

    /// <summary>One column of one group. Which fields are in use depends on the column's kind.</summary>
    private struct Value
    {
        private long    _count;
        private double  _sum;
        private object? _value;
        private SortKey _key;
        private (long Ticks, ulong Id) _at;
        private List<((long Ticks, ulong Id) At, object Value)>? _list;
        private Percentiles? _percentiles;

        public void Add(LogEvent ev, SelectFieldReader fields, GroupValue column, State state)
        {
            if (column.Field is not { } field) { _count++; return; }   // count(*)

            var at = (ev.Timestamp.UtcTicks, ev.Id.RawValue);
            // Whether this event's value would be taken is asked before the value is read: reading it
            // may mean parsing a document.
            if (_count > 0 && column.Kind == GroupValueKind.First && at.CompareTo(_at) > 0) return;
            if (_count > 0 && column.Kind == GroupValueKind.Last  && at.CompareTo(_at) < 0) return;

            object? read = fields.Read(field);
            if (read is null) return;     // an event without the field has nothing to say about it
            object value  = read is FromRow row ? row.Value : read;
            bool measures = column.IsMeasure;
            if (measures && state.Admits is { } admits && !admits(column, value)) return;
            bool flag = measures && value is bool;
            if (flag) value = value is true ? 1L : 0L;     // as an AggregationQuery counts them

            switch (column.Kind)
            {
                case GroupValueKind.Count:
                    _count++;
                    return;

                case GroupValueKind.Sum or GroupValueKind.Avg:
                    if (!SortKey.Of(value).TryGetNumber(out double number) || !double.IsFinite(number)) return;
                    _count++;
                    _sum += number;
                    return;

                case >= GroupValueKind.P50 and <= GroupValueKind.P99:
                    if (!SortKey.Of(value).TryGetNumber(out double ranked) || !double.IsFinite(ranked)) return;
                    if (_percentiles is null) { _percentiles = new Percentiles(); state.Bytes += 200; }
                    state.Bytes += _percentiles.Add(ranked);
                    _count++;
                    return;

                case GroupValueKind.First or GroupValueKind.Last:
                    Keep(read, state);
                    _at = at;
                    _count++;
                    return;

                case GroupValueKind.List:
                    Insert(at, read, state);
                    return;

                default:
                {
                    // The least or the greatest number, or text where a group has none: "n/a" beside
                    // the durations is not the longest of them.
                    var key = flag ? SortKey.Of(value) : fields.ReadSortKey(field);
                    if (!key.HasOrder) return;
                    if (_count > 0)
                    {
                        if (_key.IsNumber != key.IsNumber) { if (_key.IsNumber) return; }
                        else if (SortKey.Compare(in key, in _key, descending: column.Kind == GroupValueKind.Max) >= 0) return;
                    }
                    Keep(flag ? value : read, state);
                    _key = key;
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

        private void Insert((long, ulong) at, object value, State state)
        {
            _list ??= [];
            // From the front, where the newest-first scan puts nearly every one.
            int i = 0;
            while (i < _list.Count && _list[i].At.CompareTo(at) < 0) i++;
            if (_list.Count == MaxListed)
            {
                state.ListIsCut = true;
                if (i == MaxListed) return;
                state.Bytes -= CellSize.Of(_list[^1].Value);
                _list.RemoveAt(MaxListed - 1);
            }
            _list.Insert(i, (at, value));
            state.Bytes += 40 + CellSize.Of(value);
        }

        /// <summary>The column's cell. A group with nothing to compute from has no sum and no least value, not a zero.</summary>
        public readonly object? Result(GroupValueKind kind) => kind switch
        {
            GroupValueKind.Count => _count,
            GroupValueKind.List  => _list?.ConvertAll(static v => (object?)v.Value).ToArray(),
            _ when _count == 0   => null,
            GroupValueKind.Sum   => Finite(_sum),
            GroupValueKind.Avg   => Finite(_sum / _count),
            GroupValueKind.P50   => _percentiles!.At(0.50),
            GroupValueKind.P90   => _percentiles!.At(0.90),
            GroupValueKind.P95   => _percentiles!.At(0.95),
            GroupValueKind.P99   => _percentiles!.At(0.99),
            // A number is a number here however it was logged, as sum and avg make of it; the first and
            // the last value are shown as they stand in the event.
            GroupValueKind.Min or GroupValueKind.Max => SortKey.Of(_value).ToNumber() ?? _value,
            _                    => _value,
        };

        private static object? Finite(double value) => double.IsFinite(value) ? value : null;
    }

    /// <summary>
    /// The group an event belongs to, written into storage of its own so that an event of a known group
    /// allocates nothing. The parts are apart by one control character, and another is for a value the
    /// event does not have. A value that holds one of them may read as another key does, which the keys of
    /// <see cref="AggregationExecutor"/>, each part behind its length, cannot.
    /// </summary>
    private sealed class KeyBuilder(GroupQuery query)
    {
        private readonly IReadOnlyList<SelectColumn> keys = query.Keys;
        private readonly string?[] _parts = new string?[query.Keys.Count];
        private char[] _buffer = new char[256];
        private int    _length;

        public ReadOnlySpan<char> Composite => _buffer.AsSpan(0, _length);

        public string?[] TakeParts() => [.. _parts];

        public void Read(SelectFieldReader fields, LogEvent ev)
        {
            _length = 0;
            for (int i = 0; i < _parts.Length; i++)
            {
                object? value = fields.ReadValue(keys[i]);
                _parts[i] = value is JsonElement json
                    ? json.ValueKind == JsonValueKind.Number ? json.GetRawText() : null
                    : FilterScan.TextOf(value);
                if (i > 0) Append(PropertyPath.Separator);
                if (_parts[i] is not { } part) { Append(PropertyPath.IndexMarker); continue; }
                Append(part);
                if (query.Apart?.Invoke(keys[i], part, ev) is not { } apart) continue;
                Append(PropertyPath.IndexMarker);
                Append(apart);
            }
        }

        private void Append(string text)
        {
            Reserve(text.Length);
            text.CopyTo(_buffer.AsSpan(_length));
            _length += text.Length;
        }

        private void Append(char c)
        {
            Reserve(1);
            _buffer[_length++] = c;
        }

        private void Reserve(int more)
        {
            if (_length + more > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_length + more, _buffer.Length * 2));
        }
    }
}
