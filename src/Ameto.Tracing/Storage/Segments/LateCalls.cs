using System.Buffers.Binary;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>One call whose two spans are not in one page: the span that was called for, and the services on either side.</summary>
internal struct LateCall
{
    /// <summary>The span that was called for (<see cref="LateCalls.KeyOf"/>), and when it started: where the call is counted.</summary>
    public ulong Child;
    public long  Start, Duration;
    public bool  Failed;

    /// <summary>A page counts the call now (<see cref="LateCalls.Take"/>).</summary>
    public bool Taken;

    /// <summary>The numbers of the two services in the list the call is in.</summary>
    public int From, To;
}

/// <summary>
/// The calls no page can count for itself, because the caller's span is in one page and the called
/// one's in another: of a trace that two files have parts of, or that is longer than a page. Of the
/// two files the one written later keeps them.
///
/// <para>They are few: a trace is cut where one file ends and the next begins. When a merge brings
/// the two spans into one page, that page may count the call, and it is taken off the list for it
/// (<see cref="Take"/>). A CALL THAT IS NOT ON A LIST OF THE FILES THAT ARE MERGED is on another's, or
/// on none, and is not for the page to count: so a merge changes no figure, whatever was sent twice
/// and whichever files it is made of.</para>
/// </summary>
internal sealed class LateCalls : IDisposable
{
    private const int Services = 0, Children = 1, Starts = 2, Durations = 3, Failed = 4, From = 5, To = 6;

    private readonly TextTable        _services = new();
    private readonly Pooled<LateCall> _calls    = new();
    private readonly Pooled<long>     _values   = new();
    private readonly Pooled<int>      _codes    = new();
    private readonly PooledBytes      _bytes    = new();
    private int _sorted;                    // so many of the calls, the first of them, are in the order Take looks in

    /// <summary>
    /// What a span is known by here: its id mixed with its trace's, for a sender may number the spans
    /// of each trace from one. PART OF THE FORMAT.
    /// </summary>
    public static ulong KeyOf(TraceId trace, ulong span) => FilterBits.Mix(trace.High ^ FilterBits.Mix(trace.Low ^ FilterBits.Mix(span)));

    public int Count => _calls.Count;

    public ReadOnlySpan<LateCall> Calls => _calls.Span;

    public ReadOnlySpan<byte> ServiceAt(int service) => _services.Texts[service];

    public int ServiceCount => _services.Texts.Count;

    public void Add(ulong child, long start, long duration, bool failed, string from, string to) =>
        _calls.Add(new LateCall { Child = child, Start = start, Duration = duration, Failed = failed, From = _services.CodeOf(from), To = _services.CodeOf(to) });

    /// <summary>Makes the calls that are on the list by now ones that <see cref="Take"/> finds.</summary>
    public void LetTake()
    {
        _calls.Span.Sort(static (a, b) => a.Child.CompareTo(b.Child));
        _sorted = _calls.Count;
    }

    /// <summary>
    /// Takes a call off the list, by the span that was called for. False when it is not on it, or not
    /// any more: a span that was sent twice is on it twice, and is taken off it twice.
    /// </summary>
    public bool Take(ulong child, long start, long duration, bool failed)
    {
        var calls = _calls.Span[.._sorted];
        int low = 0, high = calls.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (calls[middle].Child < child) low = middle + 1;
            else high = middle;
        }
        for (; low < calls.Length && calls[low].Child == child; low++)
        {
            ref var call = ref calls[low];
            if (call.Taken || call.Start != start || call.Duration != duration || call.Failed != failed) continue;
            return call.Taken = true;
        }
        return false;
    }

    private void ForgetTaken()
    {
        var calls = _calls.Span;
        int kept  = 0;
        foreach (ref readonly var call in calls)
            if (!call.Taken) calls[kept++] = call;
        _calls.Truncate(kept);
        _sorted = 0;
    }

    /// <summary>Counts into <paramref name="figures"/> the calls that started from <paramref name="from"/> to <paramref name="to"/>, both inclusive.</summary>
    public void CountInto(SpanFigures figures, long from, long to)
    {
        var numbers = _codes.Resize(ServiceCount);
        numbers.Fill(-1);
        foreach (ref readonly var call in _calls.Span)
        {
            if (call.Start < from || call.Start > to) continue;
            if (numbers[call.From] < 0) numbers[call.From] = figures.ServiceOf(ServiceAt(call.From));
            if (numbers[call.To] < 0) numbers[call.To] = figures.ServiceOf(ServiceAt(call.To));
            figures.Of(numbers[call.From], numbers[call.To]).Add(call.Duration, call.Failed);
        }
    }

    // ── Storing them ──────────────────────────────────────────────────

    /// <summary>
    /// Appends the calls to <paramref name="output"/> as a table and returns its length, 0 for none:
    /// those that were not taken, and the list has no others from here on. Their starts widen <paramref name="reach"/>.
    /// </summary>
    public int WriteTo(PageAssembler table, PooledBytes output, ref TimeRange reach)
    {
        ForgetTaken();
        if (_calls.Count == 0) return 0;
        var calls = _calls.Span;
        calls.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Child.CompareTo(b.Child));
        reach.Cover(calls[0].Start);
        reach.Cover(calls[^1].Start);

        table.Begin();
        var codes = _codes.Resize(ServiceCount);
        for (int i = 0; i < codes.Length; i++) codes[i] = i;
        StringColumnBuilder.EncodeDictionary(table, ChunkKind.TableColumn, Services, _services.Texts, codes);

        _bytes.Clear();
        foreach (ref readonly var call in calls)
        {
            BinaryPrimitives.WriteUInt64BigEndian(_bytes.GetSpan(sizeof(ulong)), call.Child);
            _bytes.Advance(sizeof(ulong));
        }
        table.OpaqueChunk(ChunkKind.TableColumn, Children, calls.Length, _bytes.Written);

        var values = _values.Resize(calls.Length);
        for (int i = 0; i < values.Length; i++) values[i] = calls[i].Start;
        table.IntChunk(ChunkKind.TableColumn, Starts, values, tryDelta: true);
        for (int i = 0; i < values.Length; i++) values[i] = calls[i].Duration;
        table.IntChunk(ChunkKind.TableColumn, Durations, values, tryDelta: false);

        codes = _codes.Resize(calls.Length);
        for (int i = 0; i < codes.Length; i++) codes[i] = calls[i].Failed ? 1 : 0;
        table.CodeChunk(ChunkKind.TableColumn, Failed, codes);
        for (int i = 0; i < codes.Length; i++) codes[i] = calls[i].From;
        table.CodeChunk(ChunkKind.TableColumn, From, codes);
        for (int i = 0; i < codes.Length; i++) codes[i] = calls[i].To;
        table.CodeChunk(ChunkKind.TableColumn, To, codes);
        return table.Finish(1, 0, 0, output);
    }

    /// <summary>Adds the calls of a table <see cref="WriteTo"/> wrote.</summary>
    public void Add(SpanTable table)
    {
        var services = new int[table.Texts(Services)];
        for (int i = 0; i < services.Length; i++) services[i] = _services.CodeOf(table.Text(i));

        int count  = table.Count(Starts), had = _calls.Count;
        var calls  = _calls.Resize(had + count).Slice(had);
        var ids    = table.Fixed(Children, count, sizeof(ulong), _bytes);
        for (int i = 0; i < count; i++) calls[i] = new LateCall { Child = BinaryPrimitives.ReadUInt64BigEndian(ids.Slice(i * sizeof(ulong))) };
        var values = table.Ints(Starts, count, _values);
        for (int i = 0; i < count; i++) calls[i].Start = values[i];
        values = table.Ints(Durations, count, _values);
        for (int i = 0; i < count; i++) calls[i].Duration = values[i];
        var codes = table.Codes(Failed, count, 2, _codes);
        for (int i = 0; i < count; i++) calls[i].Failed = codes[i] != 0;
        codes = table.Codes(From, count, services.Length, _codes);
        for (int i = 0; i < count; i++) calls[i].From = services[codes[i]];
        codes = table.Codes(To, count, services.Length, _codes);
        for (int i = 0; i < count; i++) calls[i].To = services[codes[i]];
    }

    public void Clear()
    {
        _services.Clear();
        _calls.Clear();
        _sorted = 0;
    }

    public void Dispose()
    {
        _services.Dispose();
        _calls.Dispose();
        _values.Dispose();
        _codes.Dispose();
        _bytes.Dispose();
    }
}
