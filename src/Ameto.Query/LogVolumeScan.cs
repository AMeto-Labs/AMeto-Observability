using System.Numerics;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>
/// Counts the events a FILTER matches, a time bucket and a level at a time: the chart above the
/// log list, for a filter the header aggregator cannot answer
/// (<see cref="CompiledFilter.TryGetHeaderOnlyShape"/> is that one's road, and it has the
/// segments' summaries).
///
/// <para>It is the ordinary query with a sink: where a page of a cold segment can say for certain
/// which of its rows match, those rows are counted off the page's timestamp and level columns and
/// are never built; the hot tier's events and the rows no page could vouch for come in the stream
/// and are counted there. Each match is in exactly one of the two
/// (<see cref="QueryExecutor.ExecuteAsync(QueryRequest, PageRowSink, CancellationToken)"/>).</para>
///
/// <para>A WINDOW AT A TIME, WHOLE OR NOT AT ALL. The rows a sink takes come in no order relative
/// to the stream, so a scan stopped half way has counted some of every bucket and all of none —
/// nothing a chart can draw as "counted back to here". <see cref="CountAsync"/> therefore counts
/// one window into a scratch grid and adds it to the totals only when the window was read to its
/// end; a caller that wants bars to appear newest first, and a true edge when the budget runs out,
/// asks for the range in slices from its newest end.</para>
///
/// <para>Not thread-safe: one caller, one window at a time.</para>
/// </summary>
public sealed class LogVolumeScan
{
    /// <summary>The levels of <see cref="LogLevel"/>, Verbose to Fatal.</summary>
    public const int LevelCount = 6;

    private readonly IQueryExecutor _executor;
    private readonly string?        _filterText;
    private readonly CompiledFilter _filter;
    private readonly long           _minBucket;
    private readonly long           _bucketTicks;
    private readonly int            _nBuckets;
    private readonly long[][]       _counts  = new long[LevelCount][];
    private readonly long[][]       _scratch = new long[LevelCount][];
    private readonly long[]         _levelTotals = new long[LevelCount];
    private readonly Columns        _columns;

    /// <param name="filterText">The filter as the caller wrote it; <paramref name="filter"/> is its compiled form.</param>
    /// <param name="minBucket">The first bucket of the axis: its start is <c>minBucket × bucketSeconds</c> seconds after the Unix epoch.</param>
    public LogVolumeScan(
        IQueryExecutor executor, string? filterText, CompiledFilter filter,
        long minBucket, int bucketSeconds, int nBuckets)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(nBuckets, 1);

        _executor    = executor;
        _filterText  = filterText;
        _filter      = filter;
        _minBucket   = minBucket;
        _bucketTicks = bucketSeconds * TimeSpan.TicksPerSecond;
        _nBuckets    = nBuckets;
        for (int l = 0; l < LevelCount; l++)
        {
            _counts[l]  = new long[nBuckets];
            _scratch[l] = new long[nBuckets];
        }
        _columns = new Columns(this);
    }

    /// <summary>The matches counted so far, in the windows that were read to their end.</summary>
    public long Total { get; private set; }

    /// <summary>The matches of one level counted so far.</summary>
    public long LevelTotal(LogLevel level) => _levelTotals[(int)level];

    /// <summary>
    /// One level's count for every bucket of the axis. THE LIVE ARRAY, not a copy: it changes when
    /// the next window is counted, so a caller that hands it on (a response frame) writes it out
    /// before it asks for more.
    /// </summary>
    public long[] Points(LogLevel level) => _counts[(int)level];

    /// <summary>
    /// Counts the matches inside <paramref name="fromUtc"/>…<paramref name="toUtc"/>, both
    /// inclusive, and adds them to the totals. The caller keeps its windows apart: an instant
    /// asked for twice is counted twice.
    /// </summary>
    /// <returns>
    /// False when <paramref name="ct"/> ended the read first: nothing of this window was added,
    /// and the totals are as they were.
    /// </returns>
    public async ValueTask<bool> CountAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        var request = new QueryRequest
        {
            Filter    = _filterText,
            Prepared  = _filter,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            Count     = int.MaxValue,   // bounds the stream alone, and the whole window is asked for
            Direction = QueryDirection.Backward,
        };

        // Cancellation does not arrive one way (see AggregationExecutor): most of the executor ends
        // its stream quietly, the cold prefilter throws. Either way the window was not read whole.
        bool whole = false;
        try
        {
            // This server's own executor hands over the rows a page vouches for as columns. Any
            // other — a test's, a decorator's — has only the stream, which is then all of it.
            var events = _executor is IColumnScan { OffersColumns: true } own
                ? own.ExecuteAsync(request, _columns, ct)
                : _executor.ExecuteAsync(request, ct);

            await foreach (var ev in events.ConfigureAwait(false))
                Add(ev.Timestamp.UtcTicks, (int)ev.Level);

            whole = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            // An exception leaves a half-counted window behind as surely as a cancellation does.
            if (!whole) ClearScratch();
        }
        if (!whole) return false;

        for (int l = 0; l < LevelCount; l++)
        {
            long[] part = _scratch[l], sum = _counts[l];
            long   level = 0;
            for (int b = 0; b < part.Length; b++)
            {
                long n = part[b];
                if (n == 0) continue;
                sum[b] += n;
                level  += n;
                part[b] = 0;
            }
            _levelTotals[l] += level;
            Total           += level;
        }
        return true;
    }

    private void ClearScratch()
    {
        for (int l = 0; l < LevelCount; l++) Array.Clear(_scratch[l]);
    }

    /// <summary>
    /// One match, into the window being counted. An instant off the axis and a level that is none
    /// of the six are left out: neither has a bar to stand in.
    /// </summary>
    private void Add(long utcTicks, int level)
    {
        long bucket = (utcTicks - DateTime.UnixEpoch.Ticks) / _bucketTicks - _minBucket;
        if ((ulong)bucket < (ulong)_nBuckets && (uint)level < LevelCount)
            _scratch[level][bucket]++;
    }

    /// <summary>The rows a page vouches for: all of them are taken, off two columns.</summary>
    private sealed class Columns(LogVolumeScan scan) : PageRowSink
    {
        public override void Take(PageColumns page, Span<ulong> rows)
        {
            ReadOnlySpan<long> timestamps = page.Timestamps;
            ReadOnlySpan<int>  levels     = page.Levels;

            for (int w = 0; w < rows.Length; w++)
            {
                ulong bits = rows[w];
                if (bits == 0) continue;

                int first = w << 6;
                do
                {
                    int row = first + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    scan.Add(timestamps[row], levels[row]);
                }
                while (bits != 0);
                rows[w] = 0;
            }
        }
    }
}
