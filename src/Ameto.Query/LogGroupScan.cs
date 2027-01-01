using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>One message template of a <see cref="LogGroupScan"/>'s answer: the events of it that the filter matches.</summary>
public sealed class LogGroup
{
    internal LogGroup(UInt128 key, string template, bool templateCut, int bars)
    {
        Key         = key;
        Template    = template;
        TemplateCut = templateCut;
        Trend       = new long[bars];
    }

    /// <summary>The template's key in a <see cref="TemplateJournal"/> (<see cref="TemplateJournal.KeyOf(ReadOnlySpan{byte})"/>).</summary>
    public UInt128 Key { get; }

    /// <summary>The template, or its first <see cref="LogGroupScan.MaxTemplateChars"/> characters (<see cref="TemplateCut"/>).</summary>
    public string Template { get; }

    /// <summary>True when the template is longer than <see cref="Template"/> shows.</summary>
    public bool TemplateCut { get; }

    /// <summary>The events counted.</summary>
    public long Count { get; internal set; }

    /// <summary>The events of each bar of the range, the oldest bar first. A bar the scan did not reach is 0.</summary>
    public long[] Trend { get; }

    /// <summary>The earliest of the events counted, in UTC ticks.</summary>
    public long FirstTicks { get; internal set; } = long.MaxValue;

    /// <summary>The latest of the events counted, in UTC ticks.</summary>
    public long LastTicks { get; internal set; } = long.MinValue;

    /// <summary>The level most of the events have; of two that have as many, the more severe.</summary>
    public LogLevel Level { get; internal set; }

    /// <summary>
    /// The services the events came from, the one with most events first: every one of them when
    /// there are at most <see cref="LogGroupScan.MaxServices"/>, else the first that many the scan
    /// met (<see cref="MoreServices"/>). An event with no service names none.
    /// </summary>
    public IReadOnlyList<string> Services { get; internal set; } = [];

    /// <summary>True when the events came from more services than <see cref="Services"/> names.</summary>
    public bool MoreServices { get; internal set; }
}

/// <summary>
/// Counts the events a filter matches by their MESSAGE TEMPLATE: for each template how many, in
/// which bar of the range, of which level, from which services, the earliest and the latest.
///
/// <para>It is the ordinary query with a sink, as <see cref="LogVolumeScan"/> is: the rows a page of
/// a cold segment vouches for are counted off four of its columns and are never built — a template
/// is looked up once for each slot of a page, not once a row — and the hot tier's events and the
/// rows no page could vouch for come in the stream.</para>
///
/// <para>A BAR AT A TIME, WHOLE OR NOT AT ALL, THE NEWEST FIRST. The rows a sink takes come in no
/// order relative to the stream, so a scan stopped half way has counted some of every template and
/// all of none. <see cref="RunAsync"/> reads the range as its bars from the newest end, each into a
/// place of its own that is added to the answer only when the bar was read to its end. An answer
/// that is not the whole range is therefore every matching event from <see cref="CountedFromBar"/>
/// on — which is what its caller can say of it.</para>
///
/// <para>It keeps at most <see cref="MaxGroups"/> templates in at most <see cref="MaxStateBytes"/>;
/// the events of the templates past either are counted together (<see cref="OtherEvents"/>), so the
/// total stays the total. Not thread-safe: one caller, one run.</para>
/// </summary>
public sealed class LogGroupScan
{
    /// <summary>The bars a range is read as, by default: the bars of a row's trend.</summary>
    public const int DefaultBars = 24;

    /// <summary>The templates kept apart at the most: the groups an aggregation keeps.</summary>
    public const int MaxGroups = AggregationParser.MaxGroups;

    /// <summary>The events after which no further bar is begun: the events an aggregation reads.</summary>
    public const int MaxScanned = AggregationExecutor.MaxScanned;

    /// <summary>The memory the groups may take, about.</summary>
    public const long MaxStateBytes = 16L * 1024 * 1024;

    /// <summary>The characters of a template an answer shows.</summary>
    public const int MaxTemplateChars = 2048;

    /// <summary>The services a group names.</summary>
    public const int MaxServices = 8;

    private const int  EntryBytes  = 640;   // an entry, its group and the group's trend, about
    private const int  CachedBytes = 64;    // a place in the table of texts

    private readonly IQueryExecutor _executor;
    private readonly string?        _filterText;
    private readonly CompiledFilter _filter;
    private readonly long           _fromTicks;
    private readonly long           _toTicks;
    private readonly long           _barTicks;
    private readonly int            _bars;
    private readonly int            _maxGroups;
    private readonly long           _maxScanned;
    private readonly long           _stateBudget;

    private readonly Dictionary<UInt128, Entry> _groups  = new();
    private readonly Dictionary<string, Entry>  _byText  = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int>    _serviceIds = new(StringComparer.Ordinal);
    private readonly List<string>               _serviceNames = [];
    private readonly List<Entry>                _touched = [];
    private readonly Entry                      _other;
    private readonly Columns                    _columns;
    private readonly char[]                     _chars = new char[MaxTemplateChars];
    private readonly long[]                     _totalTrend;
    private long _stateBytes;   // the groups
    private long _tableBytes;   // the table of texts
    private int  _slice = -1;
    private bool _sliceGroupsCut, _sliceStateCut;

    /// <param name="filterText">The filter as the caller wrote it; <paramref name="filter"/> is its compiled form.</param>
    /// <param name="fromUtc">The range's first instant.</param>
    /// <param name="toUtc">Its last instant, inclusive.</param>
    /// <param name="maxGroups">Overrides <see cref="MaxGroups"/>, so a test can reach it.</param>
    /// <param name="maxScanned">Overrides <see cref="MaxScanned"/>, for the same reason.</param>
    /// <param name="stateBudget">Overrides <see cref="MaxStateBytes"/>, for the same reason.</param>
    public LogGroupScan(
        IQueryExecutor executor, string? filterText, CompiledFilter filter,
        DateTimeOffset fromUtc, DateTimeOffset toUtc,
        int bars = DefaultBars, int maxGroups = MaxGroups, long maxScanned = MaxScanned, long stateBudget = MaxStateBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bars, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGroups, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxScanned, 1);
        if (fromUtc > toUtc) throw new ArgumentException("The range begins after it ends.", nameof(fromUtc));

        _executor    = executor;
        _filterText  = filterText;
        _filter      = filter;
        _fromTicks   = fromUtc.UtcTicks;
        _toTicks     = toUtc.UtcTicks;
        _bars        = bars;
        _maxGroups   = maxGroups;
        _maxScanned  = maxScanned;
        _stateBudget = stateBudget;

        // Whole ticks, rounded up: the bars cover the range, and the last may be the shorter one
        // (or, of a range of fewer ticks than bars, empty).
        long span = _toTicks - _fromTicks + 1;
        _barTicks = Math.Max(1, (span + bars - 1) / bars);

        CountedFromBar = bars;
        _totalTrend    = new long[bars];
        _other   = new Entry(new LogGroup(default, "", templateCut: false, bars));
        _columns = new Columns(this);
    }

    /// <summary>The bars the range is read as.</summary>
    public int Bars => _bars;

    /// <summary>The events counted, of every template.</summary>
    public long Total { get; private set; }

    /// <summary>The events of each bar, of every template, the oldest bar first.</summary>
    public long[] Trend => _totalTrend;

    /// <summary>
    /// The events counted that are of no group: their template is one of those past
    /// <see cref="MaxGroups"/> or <see cref="MaxStateBytes"/>. They are in <see cref="Total"/>.
    /// </summary>
    public long OtherEvents => _other.Group.Count;

    /// <summary>True when there were more templates than <see cref="MaxGroups"/>.</summary>
    public bool HitGroupLimit { get; private set; }

    /// <summary>True when the groups came to more than <see cref="MaxStateBytes"/>.</summary>
    public bool HitStateLimit { get; private set; }

    /// <summary>True when the run stopped before a bar because <see cref="MaxScanned"/> events were counted.</summary>
    public bool HitScanLimit { get; private set; }

    /// <summary>Why events may be missing from the bars that were counted, or null (<see cref="CompiledFilter.PartialReason"/>).</summary>
    public string? FilterReason => _filter.PartialReason;

    /// <summary>
    /// The oldest bar that was counted: every bar from it on is whole, and none before it is in the
    /// answer. 0 when the whole range was counted; <see cref="Bars"/> while no bar was.
    /// </summary>
    public int CountedFromBar { get; private set; }

    /// <summary>The first instant of <paramref name="bar"/>.</summary>
    public DateTimeOffset BarStart(int bar) => new(Math.Min(_fromTicks + bar * _barTicks, _toTicks), TimeSpan.Zero);

    /// <summary>The templates counted, in no order. A group has at least one event.</summary>
    public IEnumerable<LogGroup> Groups
    {
        get
        {
            foreach (var entry in _groups.Values)
                if (entry.Group.Count > 0) yield return entry.Group;
        }
    }

    /// <summary>The templates counted (<see cref="Groups"/>).</summary>
    public int GroupCount
    {
        get
        {
            int n = 0;
            foreach (var entry in _groups.Values)
                if (entry.Group.Count > 0) n++;
            return n;
        }
    }

    /// <summary>
    /// Counts the range, a bar at a time from the newest. It returns when the range is counted, when
    /// <see cref="MaxScanned"/> events were (<see cref="HitScanLimit"/>), or when
    /// <paramref name="ct"/> ended a read — then with the bars it had read whole
    /// (<see cref="CountedFromBar"/>) and nothing of the one it was reading.
    /// </summary>
    public async ValueTask RunAsync(CancellationToken ct)
    {
        try
        {
            for (int bar = _bars - 1; bar >= 0; bar--)
            {
                if (Total >= _maxScanned) { HitScanLimit = true; return; }
                if (!await CountBarAsync(bar, ct).ConfigureAwait(false)) return;
                CountedFromBar = bar;
            }
        }
        finally
        {
            // Once, of what the bars read whole came to: a group's level and services are of all its events.
            foreach (var entry in _groups.Values) Describe(entry);
        }
    }

    private async ValueTask<bool> CountBarAsync(int bar, CancellationToken ct)
    {
        long from = _fromTicks + bar * _barTicks;
        if (from > _toTicks) return true;   // a range of fewer ticks than bars: nothing is in this one
        long to = Math.Min(from + _barTicks - 1, _toTicks);

        var request = new QueryRequest
        {
            Filter    = _filterText,
            Prepared  = _filter,
            FromUtc   = new DateTimeOffset(from, TimeSpan.Zero),
            ToUtc     = new DateTimeOffset(to, TimeSpan.Zero),
            Count     = int.MaxValue,   // bounds the stream alone, and the whole bar is asked for
            Direction = QueryDirection.Backward,
        };

        _slice = bar;
        _touched.Clear();
        _sliceGroupsCut = _sliceStateCut = false;
        long stateAtStart = _stateBytes;

        // Cancellation does not arrive one way (see LogVolumeScan): either way the bar was not read whole.
        bool whole = false;
        try
        {
            var events = _executor is IColumnScan { OffersColumns: true } own
                ? own.ExecuteAsync(request, _columns, ct)
                : _executor.ExecuteAsync(request, ct);

            await foreach (var ev in events.ConfigureAwait(false))
                Add(EntryOf(ev.MessageTemplate), ev.Timestamp.UtcTicks, (int)ev.Level, ServiceOf(ev.ServiceName));

            whole = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!whole) Abandon(stateAtStart);
        }
        if (!whole) return false;

        Commit(bar);
        return true;
    }

    /// <summary>Adds what the bar's read put aside to the answer.</summary>
    private void Commit(int bar)
    {
        long inBar = 0;
        foreach (var entry in _touched)
        {
            var group = entry.Group;
            group.Count     += entry.SliceCount;
            group.Trend[bar] = entry.SliceCount;
            group.FirstTicks = Math.Min(group.FirstTicks, entry.SliceFirst);
            group.LastTicks  = Math.Max(group.LastTicks, entry.SliceLast);
            inBar           += entry.SliceCount;

            for (int l = 0; l < LogVolumeScan.LevelCount; l++) entry.Levels[l] += entry.SliceLevels[l];
            for (int i = 0; i < entry.SliceServiceCount; i++)
                entry.MoreServices |= !AddService(ref entry.ServiceIds, ref entry.ServiceEvents, ref entry.ServiceCount, entry.SliceServiceIds[i], entry.SliceServiceEvents[i]);
            entry.MoreServices |= entry.SliceMoreServices;
        }
        Total += inBar;
        _totalTrend[bar] = inBar;
        HitGroupLimit |= _sliceGroupsCut;
        HitStateLimit |= _sliceStateCut;
        _touched.Clear();
    }

    /// <summary>The group's level and services, from what the entry has counted.</summary>
    private void Describe(Entry entry)
    {
        // Of two levels that have as many events, the more severe. A group none of whose events
        // has a level this server knows is described as the list writes such an event: Information.
        int level = (int)LogLevel.Information;
        for (int l = 0; l < LogVolumeScan.LevelCount; l++)
            if (entry.Levels[l] > 0 && (entry.Levels[l] > entry.Levels[level] || (entry.Levels[l] == entry.Levels[level] && l > level))) level = l;
        entry.Group.Level = (LogLevel)level;

        int n = entry.ServiceCount;
        if (n == 0)
        {
            entry.Group.Services = [];
        }
        else
        {
            var order = new (long Events, string Name)[n];
            for (int i = 0; i < n; i++) order[i] = (entry.ServiceEvents[i], _serviceNames[entry.ServiceIds[i]]);
            Array.Sort(order, static (a, b) =>
            {
                int byEvents = b.Events.CompareTo(a.Events);
                return byEvents != 0 ? byEvents : string.CompareOrdinal(a.Name, b.Name);
            });
            var names = new string[n];
            for (int i = 0; i < n; i++) names[i] = order[i].Name;
            entry.Group.Services = names;
        }
        entry.Group.MoreServices = entry.MoreServices;
    }

    /// <summary>
    /// Drops what the bar's read put aside. The templates it met for the first time go with it:
    /// they have no event in the answer, and the table of texts may name them.
    /// </summary>
    private void Abandon(long stateAtStart)
    {
        // Every group an earlier bar made has an event of that bar; one with none is this bar's.
        List<UInt128>? made = null;
        foreach (var (key, entry) in _groups)
            if (entry.Group.Count == 0) (made ??= []).Add(key);
        if (made is not null)
            foreach (var key in made) _groups.Remove(key);

        _touched.Clear();
        _byText.Clear();
        _tableBytes = 0;
        _stateBytes = stateAtStart;
        _slice      = -1;
    }

    // ── One match ─────────────────────────────────────────────────────────────────────

    private void Add(Entry entry, long utcTicks, int level, int service)
    {
        if (entry.Slice != _slice)
        {
            entry.Slice = _slice;
            entry.ResetSlice();
            _touched.Add(entry);
        }
        entry.SliceCount++;
        if (utcTicks < entry.SliceFirst) entry.SliceFirst = utcTicks;
        if (utcTicks > entry.SliceLast)  entry.SliceLast  = utcTicks;
        if ((uint)level < LogVolumeScan.LevelCount) entry.SliceLevels[level]++;
        if (service >= 0 && !AddService(ref entry.SliceServiceIds, ref entry.SliceServiceEvents, ref entry.SliceServiceCount, service, 1))
            entry.SliceMoreServices = true;
    }

    /// <summary>Counts <paramref name="events"/> for a service of a set; false when the set is full and the service is not in it.</summary>
    private static bool AddService(ref ServiceIdSet ids, ref ServiceEventSet counts, ref int n, int service, long events)
    {
        for (int i = 0; i < n; i++)
        {
            if (ids[i] != service) continue;
            counts[i] += events;
            return true;
        }
        if (n == MaxServices) return false;
        ids[n]    = service;
        counts[n] = events;
        n++;
        return true;
    }

    // ── Templates and services, by their text ─────────────────────────────────────────

    /// <summary>The entry of an event's template: from the table of texts, where the text was met in this bar or an earlier one.</summary>
    private Entry EntryOf(string template)
    {
        if (_byText.TryGetValue(template, out var entry)) return entry;

        entry = EntryOf(TemplateJournal.KeyOf(template.AsSpan()), template, default);

        // The table holds the event's own string. One of the pool is shared and costs its place; one
        // made for its event alone is kept by the table, and is counted.
        long cost = CachedBytes + 2L * template.Length;
        if (_stateBytes + _tableBytes + cost <= _stateBudget)
        {
            _byText.Add(template, entry);
            _tableBytes += cost;
        }
        return entry;
    }

    /// <summary>The entry of a page's template.</summary>
    private Entry EntryOf(ReadOnlySpan<byte> templateUtf8) => EntryOf(TemplateJournal.KeyOf(templateUtf8), null, templateUtf8);

    private Entry EntryOf(UInt128 key, string? text, ReadOnlySpan<byte> utf8)
    {
        if (_groups.TryGetValue(key, out var entry)) return entry;

        if (_groups.Count >= _maxGroups)
        {
            _sliceGroupsCut = true;
            return _other;
        }

        // The text is measured before it is made: past the state's limit every row of a template
        // it has no group for comes here, and none of them is to cost a string.
        string? shown = null;
        bool    cut;
        int     length;
        if (text is not null)
        {
            // Cut between two characters, never between the halves of one.
            length = text.Length <= MaxTemplateChars ? text.Length
                   : char.IsHighSurrogate(text[MaxTemplateChars - 1]) ? MaxTemplateChars - 1 : MaxTemplateChars;
            cut    = length < text.Length;
        }
        else
        {
            // Whole characters only, as the cut of a string above; bytes that are no UTF-8 read as U+FFFD.
            var status = Utf8.ToUtf16(utf8, _chars, out _, out length);
            cut = status == System.Buffers.OperationStatus.DestinationTooSmall;
        }

        long cost = EntryBytes + 2L * length;
        if (_stateBytes + _tableBytes + cost > _stateBudget)
        {
            _sliceStateCut = true;
            return _other;
        }
        _stateBytes += cost;
        shown = text is null ? new string(_chars, 0, length) : cut ? text[..length] : text;

        entry = new Entry(new LogGroup(key, shown, cut, _bars));
        _groups.Add(key, entry);
        return entry;
    }

    /// <summary>The number of a service's name in this scan; -1 for an event that has none.</summary>
    private int ServiceOf(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        if (_serviceIds.TryGetValue(name, out int id)) return id;
        id = _serviceNames.Count;
        _serviceNames.Add(name);
        _serviceIds.Add(name, id);
        return id;
    }

    private int ServiceOf(ReadOnlySpan<byte> nameUtf8)
    {
        if (nameUtf8.IsEmpty) return -1;

        Span<char> buffer = stackalloc char[256];
        if (nameUtf8.Length <= buffer.Length
            && Utf8.ToUtf16(nameUtf8, buffer, out _, out int written) == System.Buffers.OperationStatus.Done)
        {
            // Without a string for a name the scan has met: nearly every page's.
            return _serviceIds.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(buffer[..written], out int id)
                ? id
                : ServiceOf(new string(buffer[..written]));
        }
        return ServiceOf(Encoding.UTF8.GetString(nameUtf8));
    }

    // ── Storage ───────────────────────────────────────────────────────────────────────

    [InlineArray(LogVolumeScan.LevelCount)]
    private struct LevelCounts { private long _first; }

    [InlineArray(MaxServices)]
    private struct ServiceIdSet { private int _first; }

    [InlineArray(MaxServices)]
    private struct ServiceEventSet { private long _first; }

    /// <summary>A group, what it has counted that the group does not show as it is, and what the bar being read put aside for it.</summary>
    private sealed class Entry(LogGroup group)
    {
        public readonly LogGroup Group = group;

        public LevelCounts     Levels;
        public ServiceIdSet    ServiceIds;
        public ServiceEventSet ServiceEvents;
        public int             ServiceCount;
        public bool            MoreServices;

        /// <summary>The bar whose read last touched the entry; what follows is that bar's.</summary>
        public int             Slice = -1;
        public long            SliceCount;
        public long            SliceFirst;
        public long            SliceLast;
        public LevelCounts     SliceLevels;
        public ServiceIdSet    SliceServiceIds;
        public ServiceEventSet SliceServiceEvents;
        public int             SliceServiceCount;
        public bool            SliceMoreServices;

        public void ResetSlice()
        {
            SliceCount        = 0;
            SliceFirst        = long.MaxValue;
            SliceLast         = long.MinValue;
            SliceLevels       = default;
            SliceServiceCount = 0;
            SliceMoreServices = false;
        }
    }

    /// <summary>The rows a page vouches for: all of them are taken, off four columns.</summary>
    private sealed class Columns(LogGroupScan scan) : PageRowSink
    {
        // A page's slots, each resolved when a row first names it: a template to its entry, a service to its number + 1.
        private Entry?[] _entryOfSlot   = new Entry?[256];
        private int[]    _serviceOfSlot = new int[64];

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            ReadOnlySpan<long> timestamps = page.Timestamps;
            ReadOnlySpan<int>  levels     = page.Levels;
            PageText           templates  = page.Templates;
            PageText           services   = page.Services;

            int templateSlots = templates.Slots, serviceSlots = services.Slots;
            if (_entryOfSlot.Length   < templateSlots) _entryOfSlot   = new Entry?[Math.Max(templateSlots, 2 * _entryOfSlot.Length)];
            if (_serviceOfSlot.Length < serviceSlots)  _serviceOfSlot = new int[Math.Max(serviceSlots, 2 * _serviceOfSlot.Length)];
            Span<Entry?> entryOfSlot   = _entryOfSlot.AsSpan(0, templateSlots);
            Span<int>    serviceOfSlot = _serviceOfSlot.AsSpan(0, serviceSlots);
            entryOfSlot.Clear();
            serviceOfSlot.Clear();

            for (int w = 0; w < rows.Length; w++)
            {
                ulong bits = rows[w];
                if (bits == 0) continue;

                int first = w << 6;
                do
                {
                    int row = first + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;

                    int templateSlot = templates.SlotOf(row);
                    Entry entry = entryOfSlot[templateSlot] ??= scan.EntryOf(templates.Utf8(templateSlot));

                    int serviceSlot = services.SlotOf(row);
                    int service     = serviceOfSlot[serviceSlot];
                    if (service == 0) serviceOfSlot[serviceSlot] = service = scan.ServiceOf(services.Utf8(serviceSlot)) + 2;

                    scan.Add(entry, timestamps[row], levels[row], service - 2);
                }
                while (bits != 0);
                rows[w] = 0;
            }
        }
    }
}
