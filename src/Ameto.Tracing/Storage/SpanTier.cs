using System.Buffers.Binary;
using System.Security.Cryptography;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage;

/// <summary>
/// THE SPANS IN MEMORY THAT BECOME ONE FILE: those that came since the flush before, in the order they came, with an index
/// of their traces and one of their starts. One tier is live and takes in what comes. A flush has another take its place,
/// and writes it; it is read from memory until there is a file of it that is listed, however many tries that takes.
///
/// <para><b>A tier only grows, and only while it is the live one</b>, under the engine's write lock. So what a reader takes of it
/// under the read lock (<see cref="View"/>) stays as it is when the lock is gone, for what <see cref="SpanRows"/> and
/// <see cref="SpanStartIndex"/> say of themselves.</para>
/// </summary>
/// <param name="before">The tier whose place this one takes.</param>
internal sealed class SpanTier(SpanTier? before = null)
{
    private readonly SpanRows       _rows   = new();
    private readonly SpanStartIndex _starts = new(before?._starts);

    // THE TRACES, WITHOUT AN OBJECT FOR ANY. Each span knows the one before it in its bucket (SpanRow.Before), and here is the last
    // of each, its number and one. A trace is found by going back over its bucket. With as many spans as a tier may have
    // there are six in one, and those of the trace.
    private const int BucketBits = 14;
    private readonly int[] _lastOf = new int[1 << BucketBits];

    // Which traces meet in a bucket is not for a sender to choose: the factors are this process's.
    private static readonly ulong s_high = RandomFactor(), s_low = RandomFactor();

    private static ulong RandomFactor() => BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(ulong))) | 1;

    private static int BucketOf(TraceId trace) => (int)((trace.High * s_high + trace.Low * s_low) >> (64 - BucketBits));

    public int Count => _rows.Count;

    /// <summary>What it weighs (<see cref="SpanRows.Bytes"/>).</summary>
    public long Bytes => _rows.Bytes;

    /// <summary>What the pool's names of its spans weigh (<see cref="SpanStringPools.NameBytes"/>). Known when a flush takes it: the pool goes then, and the names stay for as long as the tier.</summary>
    public long NameBytes { get; set; }

    /// <summary>How many traces its spans are of, or some more: for who makes room for as many.</summary>
    public int Traces { get; private set; }

    /// <summary>When the oldest of its spans came. Null while there is none.</summary>
    public DateTime? Since { get; set; }

    /// <summary>The last file of the log that has spans of it. Known when a flush takes it.</summary>
    public long Logged { get; set; }

    /// <summary>Its spans so far. To be taken under the engine's lock, or of a tier that is not live any more.</summary>
    public SpanTierView View => new(this, _rows.All, _starts.View(_rows.Count));

    /// <summary>
    /// Takes in a span: the ONE insert, shared by the ingest, whichever door the span came through, and by the log's replay.
    ///
    /// <para>WHOLE OR NOT AT ALL. All that can run out of memory comes first, and only then is anything changed: a span that was
    /// half taken in is offered again by who holds it, and would be here twice for good.</para>
    /// </summary>
    /// <param name="name">ONE STRING FOR EACH NAME THERE IS (TI#5): the pool's. A full pool hands the span's own string back; it is kept all the same, and weighs then. So for the service.</param>
    /// <param name="attributes">
    /// THE BYTES AS THEY CAME, AND NO DICTIONARY: to make one here cost 3.5 µs and 1,496 B a span, inside the lock every read waits for,
    /// of a map nothing on this path reads. They are copied: they may lie in the ring's arena, which is used again the moment its
    /// last span is taken in.
    /// </param>
    /// <param name="more">What it has besides them (<see cref="SpanMore"/>), copied likewise.</param>
    public void Add(in SpanHeader span, string name, bool isNamePooled, string service, bool isServicePooled, ReadOnlySpan<byte> attributes, ReadOnlySpan<byte> more)
    {
        var resource = _rows.MakeRoom(service, isServicePooled, attributes, span.ResourceByteLength, more);
        _starts.Append(span.StartTimeUnixNano);             // throws before it changes anything, or not at all

        ref int last = ref _lastOf[BucketOf(span.TraceId)];
        if (last == 0 || !_rows[last - 1].TraceId.Equals(span.TraceId)) Traces++;
        _rows.Add(in span, name, isNamePooled, resource, attributes, more, before: last);
        Volatile.Write(ref last, _rows.Count);              // who finds it here finds all of it
        Since ??= DateTime.UtcNow;
    }

    /// <summary>Finds the spans of a trace among the first <paramref name="count"/>, in the order they came. It needs no lock.</summary>
    public void Find(TraceId trace, int count, Pooled<int> into)
    {
        into.Clear();
        for (int span = Volatile.Read(ref _lastOf[BucketOf(trace)]) - 1; span >= 0;)
        {
            ref readonly var row = ref _rows[span];
            if (span < count && row.TraceId.Equals(trace)) into.Add(span);
            span = row.Before - 1;
        }
        into.Span.Reverse();
    }
}

/// <summary>The spans of a tier at one moment, to be read without a lock.</summary>
internal readonly struct SpanTierView(SpanTier tier, SpanRun spans, SpanStartView starts)
{
    public readonly SpanRun       Spans  = spans;
    public readonly SpanStartView Starts = starts;

    public int Count => Spans.Count;

    /// <summary><see cref="SpanTier.Find"/> among these.</summary>
    public void Find(TraceId trace, Pooled<int> into)
    {
        if (Count > 0) tier.Find(trace, Count, into);
        else into.Clear();
    }
}
