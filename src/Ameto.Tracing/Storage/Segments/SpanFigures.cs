using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>Some spans in numbers: how many, how many failed, and how long they took.</summary>
internal struct SpanFigure
{
    public long Count, Errors, Shortest, Longest;

    /// <summary>The durations together. In 128 bits: two spans of the longest duration one can have do not fit in 64.</summary>
    public Int128 Total;

    public Histogram Durations;

    /// <summary>How many of the spans lasted as long as each of <see cref="HistogramBuckets"/> says.</summary>
    [InlineArray(HistogramBuckets.Count)]
    public struct Histogram { private long _first; }

    public void Add(long duration, bool failed)
    {
        if (Count == 0) Shortest = Longest = duration;
        else if (duration < Shortest) Shortest = duration;
        else if (duration > Longest) Longest = duration;
        Total += duration;
        Count++;
        if (failed) Errors++;
        Durations[HistogramBuckets.IndexOf(duration)]++;
    }

    public void Add(in SpanFigure other)
    {
        if (other.Count == 0) return;
        Shortest = Count == 0 ? other.Shortest : Math.Min(Shortest, other.Shortest);
        Longest  = Count == 0 ? other.Longest : Math.Max(Longest, other.Longest);
        Total   += other.Total;
        Count   += other.Count;
        Errors  += other.Errors;
        for (int i = 0; i < HistogramBuckets.Count; i++) Durations[i] += other.Durations[i];
    }
}

/// <summary>
/// The figures of each service, and of each pair of services where a span of the one called the
/// other: what the statistics of a window and the service map are made of.
///
/// <para>A page keeps its own, a file those of all its pages; they add up in any order, and so do
/// the spans that are not in a file yet. A CALL is a span whose parent is known and is of another
/// service; it is counted where the span it made starts, and lasts as long as that span.</para>
/// </summary>
internal sealed class SpanFigures : IDisposable
{
    private readonly ByteStringSet      _services = new();
    private readonly Pooled<SpanFigure> _figures  = new();
    private readonly Pooled<(int From, int To)> _between = new();   // whose each figure is; a service's own is from it to itself

    // Where a service's own figure is, and where a pair's: an index and one, 0 for none.
    private readonly Pooled<int>           _own   = new();
    private readonly Dictionary<long, int> _calls = [];

    private readonly PooledBytes        _utf8    = new();
    private readonly Pooled<int>        _numbers = new();
    private readonly Pooled<long>       _values  = new();
    private readonly Pooled<int>        _codes   = new(), _codesTo = new();
    private readonly Pooled<SpanFigure> _read    = new();

    /// <summary>How many figures there are, and whose the one at an index is.</summary>
    public int Count => _figures.Count;

    public ref SpanFigure this[int index] => ref _figures[index];

    public (int From, int To) Between(int index) => _between[index];

    /// <summary>The distinct services. Two that differ only in case are two.</summary>
    public int ServiceCount => _services.Count;

    public ReadOnlySpan<byte> ServiceAt(int service) => _services[service];

    // ── Counting spans ─────────────────────────────────────────────────

    public int ServiceOf(ReadOnlySpan<byte> utf8)
    {
        int service = _services.GetOrAdd(utf8);
        if (service == _own.Count) _own.Add(0);
        return service;
    }

    public int ServiceOf(string name)
    {
        _utf8.Clear();
        _utf8.Advance(Encoding.UTF8.GetBytes(name, _utf8.GetSpan(Encoding.UTF8.GetMaxByteCount(name.Length))));
        return ServiceOf(_utf8.Written);
    }

    /// <summary>
    /// The figure of the calls from one service to another; the same service twice, of its spans.
    /// Good until the next one is asked for.
    /// </summary>
    public ref SpanFigure Of(int from, int to)
    {
        ref int at = ref from == to
            ? ref _own[from]
            : ref CollectionsMarshal.GetValueRefOrAddDefault(_calls, (long)from << 32 | (uint)to, out _);
        if (at == 0)
        {
            _figures.Add(default);
            _between.Add((from, to));
            at = _figures.Count;
        }
        return ref _figures[at - 1];
    }

    /// <summary>
    /// Counts the rows of a page that start from <paramref name="from"/> to <paramref name="to"/>,
    /// both inclusive, each with its call when its parent is in the page. A parent is looked at
    /// wherever it starts.
    /// </summary>
    /// <param name="services">Which of the page's own services each row is of.</param>
    /// <param name="serviceOf">The number here of each of those (<see cref="ServiceOf(ReadOnlySpan{byte})"/>).</param>
    /// <param name="parents">As <see cref="SpanPage.Parents"/> has them.</param>
    public void AddRows(ReadOnlySpan<int> services, ReadOnlySpan<int> serviceOf, ReadOnlySpan<int> parents,
                        ReadOnlySpan<long> starts, ReadOnlySpan<long> durations, ReadOnlySpan<int> statuses,
                        long from = long.MinValue, long to = long.MaxValue)
    {
        for (int row = 0; row < services.Length; row++)
        {
            if (starts[row] < from || starts[row] > to) continue;
            int  service = services[row];
            bool failed  = statuses[row] == (int)SpanStatusCode.Error;
            Of(serviceOf[service], serviceOf[service]).Add(durations[row], failed);

            if (parents[row] < 2) continue;
            int caller = services[SpanPage.ParentRow(row, parents[row])];
            if (caller != service) Of(serviceOf[caller], serviceOf[service]).Add(durations[row], failed);
        }
    }

    /// <summary>Counts the page being built, whole.</summary>
    public void AddPage(SpanPageBuilder page)
    {
        var texts = page.Services.Texts;
        var here  = _numbers.Resize(texts.Count);
        for (int i = 0; i < here.Length; i++) here[i] = ServiceOf(texts[i]);
        AddRows(page.Services.Codes, here, page.Parents, page.Starts, page.Durations, page.Statuses);
    }

    /// <summary>Counts the spans of an open page that start from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public void AddPage(SpanPage page, long from, long to)
    {
        var slots = page.SlotsOf(SpanPage.ServiceText);
        var here  = _numbers.Resize(page.TextSlots(SpanPage.ServiceText));
        for (int i = 0; i < here.Length; i++) here[i] = ServiceOf(page.Text(SpanPage.ServiceText, i));
        AddRows(slots, here, page.Parents, page.Starts, page.Durations, page.Statuses, from, to);
    }

    public void Add(SpanFigures other)
    {
        var here = _numbers.Resize(other.ServiceCount);
        for (int i = 0; i < here.Length; i++) here[i] = ServiceOf(other.ServiceAt(i));
        for (int i = 0; i < other.Count; i++)
        {
            var (from, to) = other.Between(i);
            Of(here[from], here[to]).Add(in other[i]);
        }
    }

    // ── Storing them ──────────────────────────────────────────────────

    private const int Services = 0, From = 1, To = 2, Counts = 3, Failed = 4, Shortest = 5, Longest = 6, TotalLow = 7, TotalHigh = 8, Buckets = 9;

    /// <summary>Appends the figures to <paramref name="output"/> as a table and returns its length.</summary>
    public int WriteTo(PageAssembler table, PooledBytes output)
    {
        table.Begin();
        var codes = _codes.Resize(ServiceCount);
        for (int i = 0; i < codes.Length; i++) codes[i] = i;
        StringColumnBuilder.EncodeDictionary(table, ChunkKind.TableColumn, Services, _services, codes);

        var between = _between.Span;
        codes = _codes.Resize(Count);
        for (int i = 0; i < codes.Length; i++) codes[i] = between[i].From;
        table.CodeChunk(ChunkKind.TableColumn, From, codes);
        for (int i = 0; i < codes.Length; i++) codes[i] = between[i].To;
        table.CodeChunk(ChunkKind.TableColumn, To, codes);

        var figures = _figures.Span;
        var values  = _values.Resize(Count);
        for (int i = 0; i < values.Length; i++) values[i] = figures[i].Count;
        table.IntChunk(ChunkKind.TableColumn, Counts, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = figures[i].Errors;
        table.IntChunk(ChunkKind.TableColumn, Failed, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = figures[i].Shortest;
        table.IntChunk(ChunkKind.TableColumn, Shortest, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = figures[i].Longest;
        table.IntChunk(ChunkKind.TableColumn, Longest, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = unchecked((long)(ulong)figures[i].Total);
        table.IntChunk(ChunkKind.TableColumn, TotalLow, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = (long)(figures[i].Total >> 64);
        table.IntChunk(ChunkKind.TableColumn, TotalHigh, values, tryDelta: false);

        // A bucket after another, not a figure after another: most buckets are empty in every figure.
        values = _values.Resize(checked(Count * HistogramBuckets.Count));
        for (int b = 0, v = 0; b < HistogramBuckets.Count; b++)
            for (int i = 0; i < figures.Length; i++) values[v++] = figures[i].Durations[b];
        table.IntChunk(ChunkKind.TableColumn, Buckets, values, tryDelta: false);
        return table.Finish(1, 0, 0, output);
    }

    /// <summary>Adds the figures of a table <see cref="WriteTo"/> wrote.</summary>
    public void Add(SpanTable table)
    {
        int services = table.Texts(Services);
        var here     = _numbers.Resize(services);
        for (int i = 0; i < here.Length; i++) here[i] = ServiceOf(table.Text(i));

        int count = table.Count(Counts);
        var read  = _read.Resize(count);
        read.Clear();
        var values = table.Ints(Counts, count, _values);
        for (int i = 0; i < count; i++) read[i].Count = values[i];
        values = table.Ints(Failed, count, _values);
        for (int i = 0; i < count; i++) read[i].Errors = values[i];
        values = table.Ints(Shortest, count, _values);
        for (int i = 0; i < count; i++) read[i].Shortest = values[i];
        values = table.Ints(Longest, count, _values);
        for (int i = 0; i < count; i++) read[i].Longest = values[i];
        values = table.Ints(TotalHigh, count, _values);
        for (int i = 0; i < count; i++) read[i].Total = (Int128)values[i] << 64;
        values = table.Ints(TotalLow, count, _values);
        for (int i = 0; i < count; i++) read[i].Total += unchecked((ulong)values[i]);
        values = table.Ints(Buckets, checked(count * HistogramBuckets.Count), _values);
        for (int b = 0, v = 0; b < HistogramBuckets.Count; b++)
            for (int i = 0; i < count; i++) read[i].Durations[b] = values[v++];

        var from = table.Codes(From, count, services, _codes);
        var to   = table.Codes(To, count, services, _codesTo);
        for (int i = 0; i < count; i++) Of(here[from[i]], here[to[i]]).Add(in read[i]);
    }

    public void Clear()
    {
        _services.Clear();
        _figures.Clear();
        _between.Clear();
        _own.Clear();
        _calls.Clear();
    }

    public void Dispose()
    {
        _services.Dispose();
        _figures.Dispose();
        _between.Dispose();
        _own.Dispose();
        _utf8.Dispose();
        _numbers.Dispose();
        _values.Dispose();
        _codes.Dispose();
        _codesTo.Dispose();
        _read.Dispose();
    }
}
