using System.Runtime.ExceptionServices;
using Ameto.Columnar;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

/// <summary>
/// ONE FOLD AS IT RUNS (<see cref="ISpanFold"/>): a span scan's state (<see cref="SpanScanRun"/>) whose spans are shown to
/// the reader and not kept, and what is known of the traces that lie in more than one place (<see cref="Elsewhere"/>).
/// </summary>
internal sealed class SpanFoldRun(SpanFold fold, SpanServiceScope services, SpanTake take, long traces, CancellationToken ct)
    : SpanScanRun(AsScan(fold), new SpanPredicateEvaluator(fold.Predicate), services, TraceQLExecutor.ExtractHints(fold.Predicate), int.MaxValue, ct), IDisposable
{
    private static SpanScan AsScan(SpanFold fold) => new()
    {
        FromNano = fold.FromNano, ToNano = fold.ToNano, Predicate = fold.Predicate, Limit = 1,
        AttributesRead = fold.AttributesRead, Stop = fold.Stop,
    };

    /// <summary>
    /// The traces of which a span may be shown twice: here those that have spans no file has yet, and those the files have
    /// cut (<see cref="PageFold"/>).
    /// </summary>
    public readonly TraceMarks Elsewhere = new(traces);

    /// <summary>Those the reader has taken of the ones it may be shown twice.</summary>
    public SpanCopies Copies { get; init; } = new();

    /// <summary>How many spans the reader was shown.</summary>
    public long Shown { get; private set; }

    /// <summary>The reader has seen enough, or knows as many spans as it may (<see cref="SpanCopies.IsFull"/>).</summary>
    public bool Done { get; private set; }

    private ExceptionDispatchInfo? _failure;

    /// <summary>
    /// Shows the reader a span, one that is not <see cref="Done"/>. What it throws is kept for <see cref="ThrowIfFailed"/>:
    /// thrown through the reading of a page it would pass for damage of the file.
    /// </summary>
    public void Show(SpanRecord span, bool mayBeCopy)
    {
        Shown++;
        try { Done = !take(span, mayBeCopy ? Copies : null) || Copies.IsFull; }
        catch (Exception fault)
        {
            Done     = true;
            _failure = ExceptionDispatchInfo.Capture(fault);
        }
    }

    public void ThrowIfFailed() => _failure?.Throw();

    /// <summary>Whether the reader wants more, and there is time for it. Asked between one block or page and the next.</summary>
    public bool GoesOn(TraceReadReport report)
    {
        if (Done) return false;
        Ct.ThrowIfCancellationRequested();
        if (Stop.IsCancellationRequested) report.WasStopped();
        return !report.Stopped;
    }

    // The unflushed spans come through these (TraceStorageEngine.OfferHot): what the filter was asked is what the reader is shown.

    public override bool AsksWithAttributes => ReadsAttributes || base.AsksWithAttributes;

    public override Verdict Judge(TraceId trace, SpanId span, long start) => Done ? Verdict.TurnedAway : Verdict.Keep;

    public override void Add(SpanRows spans, in SpanRow span, SpanRecord asked)
    {
        Elsewhere.Add(span.TraceId);
        Show(asked, mayBeCopy: true);
    }

    public void Dispose()
    {
        Elsewhere.Dispose();
        Copies.Dispose();
    }
}

/// <summary>
/// Some traces, as bits: whether one is among them is answered "maybe", never wrongly "no", and wrongly "maybe" of one in four
/// hundred. A megabyte is the most it takes, and past half a million traces it is wrong more often.
/// </summary>
internal sealed class TraceMarks(long traces) : IDisposable
{
    private const int BitsEach = 16, Probes = 4, LeastBytes = 1024, MostBytes = 1 << 20;

    private readonly Pooled<byte> _bits = new();
    private bool _all;

    public void Add(TraceId trace)
    {
        if (_bits.Count == 0) _bits.Resize((int)Math.Clamp(traces * BitsEach / 8, LeastBytes, MostBytes) & ~7).Clear();
        FilterBits.Set(_bits.Span, HashOf(trace), Probes);
    }

    /// <summary>Nothing is known of which traces they are: any may be.</summary>
    public void AddAll() => _all = true;

    public bool MayHave(TraceId trace) => _all || FilterBits.MayHold(_bits.Span, HashOf(trace), Probes);

    private static ulong HashOf(TraceId trace) => FilterBits.Mix(trace.High ^ FilterBits.Mix(trace.Low));

    public void Dispose() => _bits.Dispose();
}
