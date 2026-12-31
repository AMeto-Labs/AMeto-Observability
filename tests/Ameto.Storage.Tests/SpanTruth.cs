using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// A plain list of spans and what every count of a store must come to over it, each worked out from
/// the spans themselves, the slow way. What a file says, however its spans were flushed, cut and
/// merged, is held against this.
/// </summary>
internal sealed class SpanTruth(IEnumerable<SpanRecord> spans)
{
    public readonly List<SpanRecord> Spans = [.. spans];

    /// <summary>What a service's spans, or the calls from one service to another, come to.</summary>
    public readonly record struct Figure(long Count, long Errors, Int128 Total, long Shortest, long Longest, string Buckets);

    /// <summary>The spans that started from <paramref name="from"/> to <paramref name="to"/>: each under its service twice, and under the caller's and its own when it is a call.</summary>
    public Dictionary<(string From, string To), Figure> Figures(long from = long.MinValue, long to = long.MaxValue)
    {
        var counted = new Dictionary<(string, string), List<SpanRecord>>();
        foreach (var trace in Spans.GroupBy(static s => s.TraceId))
        {
            var services = new Dictionary<ulong, string>();
            foreach (var span in trace) services.TryAdd(span.SpanId.RawValue, span.ServiceName);
            foreach (var span in trace)
            {
                if (span.StartTimeUnixNano < from || span.StartTimeUnixNano > to) continue;
                Add(span.ServiceName, span);
                if (!span.ParentSpanId.IsEmpty && services.TryGetValue(span.ParentSpanId.RawValue, out string? caller) && caller != span.ServiceName) Add(caller, span);
            }
        }
        return counted.ToDictionary(static f => f.Key, static f => Of(f.Value));

        void Add(string caller, SpanRecord span)
        {
            if (!counted.TryGetValue((caller, span.ServiceName), out var list)) counted.Add((caller, span.ServiceName), list = []);
            list.Add(span);
        }
    }

    private static Figure Of(List<SpanRecord> spans)
    {
        Int128 total = 0;
        var buckets  = new long[HistogramBuckets.Count];
        foreach (var span in spans)
        {
            total += span.DurationNanos;
            buckets[HistogramBuckets.IndexOf(span.DurationNanos)]++;
        }
        return new Figure(spans.Count, spans.Count(static s => s.Status == SpanStatusCode.Error), total,
                          spans.Min(static s => s.DurationNanos), spans.Max(static s => s.DurationNanos), string.Join(' ', buckets));
    }

    // ── As the statistics and the graph of services put it ───────────────────

    /// <summary>
    /// The figures of a window by service, a call under the caller and the called. Spellings that differ
    /// in case alone are one service, under the first of those that something counted has; a call between
    /// two of them is none.
    /// </summary>
    private Dictionary<(string From, string To), Figure> ByService(long from, long to, bool withCalls)
    {
        var figures = Figures(from, to).Where(f => withCalls || f.Key.From == f.Key.To).ToDictionary();
        var names   = figures.Keys.SelectMany(static k => new[] { k.From, k.To }).GroupBy(static n => n, StringComparer.OrdinalIgnoreCase)
                             .ToDictionary(static g => g.Key, static g => g.Min(StringComparer.Ordinal)!, StringComparer.OrdinalIgnoreCase);
        return figures.Where(f => f.Key.From == f.Key.To || names[f.Key.From] != names[f.Key.To])
                      .GroupBy(f => (names[f.Key.From], names[f.Key.To]), static f => f.Value)
                      .ToDictionary(static g => g.Key, static g => Sum([.. g]));
    }

    private static Figure Sum(List<Figure> parts) => new(
        parts.Sum(static f => f.Count), parts.Sum(static f => f.Errors), parts.Aggregate((Int128)0, static (sum, f) => sum + f.Total), parts.Min(static f => f.Shortest), parts.Max(static f => f.Longest),
        string.Join(' ', Enumerable.Range(0, HistogramBuckets.Count).Select(b => parts.Sum(f => long.Parse(f.Buckets.Split(' ')[b])))));

    private static double P95(Figure f) => HistogramBuckets.Percentile([.. f.Buckets.Split(' ').Select(uint.Parse)], 0.95, f.Shortest, f.Longest);

    /// <summary>What <c>GetWindowStatsAsync</c> must answer, a line a service.</summary>
    public string[] Statistics(long from, long to) =>
        [.. ByService(from, to, withCalls: false).Select(static f => Line(f.Key.To, f.Value.Count, f.Value.Errors, f.Value.Shortest, f.Value.Longest, f.Value.Total, f.Value.Buckets)).Order(StringComparer.Ordinal)];

    public static string[] Lines(IEnumerable<ServiceSegmentStats> services) =>
        [.. services.Select(static s => Line(s.ServiceName, s.SpanCount, s.ErrorCount, s.MinDurationNanos, s.MaxDurationNanos, s.DurationSumNanos, string.Join(' ', s.Buckets))).Order(StringComparer.Ordinal)];

    private static string Line(string service, long count, long errors, long shortest, long longest, Int128? total, string buckets) =>
        $"{service}: {count} spans, {errors} failed, {shortest} to {longest}, {total} in all, {buckets}";

    /// <summary>What <c>GetServiceGraphAsync</c> must answer, a line a node and a line an edge.</summary>
    public string[] Graph(long from, long to)
    {
        var figures = ByService(from, to, withCalls: true);
        var calls   = figures.Where(static f => f.Key.From != f.Key.To).ToList();
        return [.. calls.Select(static c => Edge(c.Key.From, c.Key.To, c.Value.Count, c.Value.Errors, c.Value.Errors / (double)c.Value.Count, P95(c.Value)))
                        .Concat(calls.SelectMany(static c => new[] { c.Key.From, c.Key.To }).Distinct()
                                     .Select(n => figures.TryGetValue((n, n), out var own) ? Node(n, own.Count, own.Errors / (double)own.Count, P95(own)) : Node(n, 0, 0, 0)))
                        .Order(StringComparer.Ordinal)];
    }

    public static string[] Lines(ServiceGraphDto graph) =>
        [.. graph.Edges.Select(static e => Edge(e.From, e.To, e.CallCount, e.ErrorCount, e.ErrorRate, e.P95Ms))
                       .Concat(graph.Nodes.Select(static n => Node(n.ServiceName, n.SpanCount, n.ErrorRate, n.P95Ms))).Order(StringComparer.Ordinal)];

    private static string Edge(string from, string to, long calls, long errors, double rate, double p95) => $"{from} calls {to}: {calls}, {errors} failed ({rate:R}), p95 {p95:R}";

    private static string Node(string service, long spans, double rate, double p95) => $"{service}: {spans} spans, {rate:R} failed, p95 {p95:R}";

    /// <summary>What <paramref name="figures"/> has, put as <see cref="Figures"/> puts it.</summary>
    public static Dictionary<(string From, string To), Figure> Said(SpanFigures figures)
    {
        var said = new Dictionary<(string, string), Figure>();
        for (int i = 0; i < figures.Count; i++)
        {
            var (from, to) = figures.Between(i);
            ref var f = ref figures[i];
            if (f.Count == 0) continue;
            var buckets = new long[HistogramBuckets.Count];
            for (int b = 0; b < buckets.Length; b++) buckets[b] = f.Durations[b];
            said.Add((Utf8(figures.ServiceAt(from)), Utf8(figures.ServiceAt(to))), new Figure(f.Count, f.Errors, f.Total, f.Shortest, f.Longest, string.Join(' ', buckets)));
        }
        return said;

        static string Utf8(ReadOnlySpan<byte> text) => System.Text.Encoding.UTF8.GetString(text);
    }

    /// <summary>The traces by the ten seconds their rows are in, and how many of them failed.</summary>
    public SortedDictionary<long, (long Traces, long Failed)> Grid()
    {
        var cells = new SortedDictionary<long, (long, long)>();
        foreach (var trace in Spans.GroupBy(static s => s.TraceId))
        {
            long cell = TraceGrid.CellOf(RowStart(trace));
            cells.TryGetValue(cell, out var at);
            cells[cell] = (at.Item1 + 1, at.Item2 + (trace.Any(static s => s.Status == SpanStatusCode.Error) ? 1 : 0));
        }
        return cells;
    }

    /// <summary>The cells of <paramref name="grid"/> that came to something, put as <see cref="Grid"/> puts them.</summary>
    public static SortedDictionary<long, (long Traces, long Failed)> Said(TraceGrid grid)
    {
        var cells = new SortedDictionary<long, (long, long)>();
        foreach (var (cell, at) in grid)
            if (at != (0, 0)) cells.Add(cell, at);
        return cells;
    }

    private static SpanRecord? Root(IEnumerable<SpanRecord> trace) =>
        trace.Where(static s => s.ParentSpanId.IsEmpty).OrderBy(static s => s.StartTimeUnixNano).ThenByDescending(static s => s.DurationNanos).ThenBy(static s => s.SpanId.RawValue).FirstOrDefault();

    public static long RowStart(IEnumerable<SpanRecord> trace) => Root(trace)?.StartTimeUnixNano ?? trace.Min(static s => s.StartTimeUnixNano);

    /// <summary>The row of the trace list <paramref name="trace"/> makes, as a line of text; its services in the order of their names.</summary>
    public string Row(TraceId trace) => RowOf([.. Spans.Where(s => s.TraceId.Equals(trace))]).Line;

    /// <summary>A row of the trace list: what it is found by, and what it says.</summary>
    public readonly record struct ListRow(TraceId Id, long Start, bool Rooted, long Duration, SpanStatusCode Status, short Http, string Name, string[] Services, string Line);

    /// <summary>The rows of all traces, the newest first; of those at one time that of the greater id.</summary>
    public List<ListRow> Rows() =>
        [.. Spans.GroupBy(static s => s.TraceId).Select(static t => RowOf([.. t])).OrderByDescending(static r => r.Start).ThenByDescending(static r => r.Id.High).ThenByDescending(static r => r.Id.Low)];

    private static ListRow RowOf(List<SpanRecord> all)
    {
        var    root     = Root(all);
        var    trace    = all[0].TraceId;
        long   start    = RowStart(all);
        bool   failed   = all.Any(static s => s.Status == SpanStatusCode.Error);
        var    services = all.Select(static s => s.ServiceName).Distinct().ToArray();
        string method   = "", path = "";
        if (root is not null) HttpSemconvKeys.Resolve(root, out method, out path);
        return new ListRow(trace, start, root is not null, root?.DurationNanos ?? 0, failed ? SpanStatusCode.Error : root?.Status ?? default, root?.HttpStatusCode ?? 0, root?.Name ?? "", services,
                           Line(trace, root?.SpanId ?? default, start, root?.DurationNanos ?? 0, all.Count, root is not null, failed,
                                root?.Status ?? default, root?.HttpStatusCode ?? 0, root?.Name ?? "", root?.ServiceName ?? "", method, path, services));
    }

    public static string Line(TraceSummary row) =>
        Line(row.TraceId, row.RootSpanId, row.RootStartNano, row.DurationNanos, row.SpanCount, row.HasRoot, row.HasError,
             row.RootStatus, row.HttpStatusCode, row.Name, row.HasRoot ? row.ServiceName : "", row.HttpMethod, row.HttpPath, row.Services);

    private static string Line(TraceId trace, SpanId root, long start, long duration, long spans, bool rooted, bool failed, SpanStatusCode status, short http,
                               string name, string service, string method, string path, IEnumerable<string> services) =>
        $"{trace} {root} at {start} for {duration}: {spans} spans, root {rooted}, failed {failed}, {status} {http} '{name}' of '{service}', '{method}' '{path}', {string.Join(',', services.Order(StringComparer.Ordinal))}";
}

/// <summary>
/// Spans as services send them, and as they should not: traces of one span and of dozens, with one
/// root, two or none, parents that come later or never, a span that is its own parent, one sent
/// twice, two that start at once, names that differ in case alone, traces far apart in time and
/// threaded through one another.
/// </summary>
/// <param name="numbers">How many numbers the traces have between them, by which the directory of a file knows a trace (<see cref="TraceDirectory.HashOf"/>). 0: each has one of its own.</param>
/// <param name="more">Whether some have a status text, events and links, up to some kilobytes of them: for a test that goes by how many pages its spans take, false.</param>
internal sealed class RandomSpans(int seed, int numbers = 0, bool more = true)
{
    private static readonly string[] Services = ["orders", "Orders", "payments", "gateway", "склад", "mail"];
    private static readonly string[] Names    = ["GET /orders/{id}", "SELECT", "send", "charge", "Ünïcode 注文", ""];

    public static readonly long Noon = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;

    private readonly Random _rng = new(seed), _ofMore = new(seed ^ 0x2F6E2B1);          // the spans were these before some of them had more
    private ulong _traces;

    /// <summary>Spans of <paramref name="traces"/> traces that begin within <paramref name="seconds"/> after <paramref name="from"/>, in the order they arrive.</summary>
    public List<SpanRecord> Next(int traces, long from, int seconds)
    {
        var arriving = new List<(double At, SpanRecord Span)>();
        for (int t = 0; t < traces; t++)
        {
            _traces++;
            var  id    = numbers == 0 ? new TraceId(_traces * 0x9E3779B97F4A7C15UL ^ (ulong)seed, _traces) : Alike(new TraceId((ulong)seed, _traces % (ulong)numbers), _traces);
            int  size  = _rng.Next(10) switch { 0 => 1, 9 => _rng.Next(20, 60), _ => _rng.Next(2, 12) };
            long begin = from + _rng.NextInt64(seconds * 1_000_000_000L) / 100 * 100;
            int  roots = _rng.Next(8) switch { 0 => 0, 1 => 2, _ => 1 };
            var  made  = new List<SpanRecord>(size);
            for (int s = 0; s < size; s++)
            {
                ulong parent = s < roots ? 0 : (ulong)(_rng.Next(20) switch { 0 => 9_000 + s, 1 => s + 1, 2 => _rng.Next(size) + 1, _ => _rng.Next(s) + 1 });
                if (s >= roots && s == 0) parent = 9_000;                // no root: the first span's parent never came
                string service = Services[_rng.Next(Services.Length)];
                made.Add(new SpanRecord
                {
                    TraceId = id, SpanId = new SpanId((ulong)s + 1), ParentSpanId = new SpanId(parent),
                    StartTimeUnixNano = begin + (_rng.Next(6) == 0 ? 0 : _rng.NextInt64(4_000_000_000L) / 100 * 100) + (_rng.Next(40) == 0 ? _rng.NextInt64(seconds) * 1_000_000_000L : 0),
                    DurationNanos = _rng.Next(5) == 0 ? 1_000_000 : _rng.NextInt64(3_000_000_000L) / 100 * 100,
                    Name = Names[_rng.Next(Names.Length)], ServiceName = service, Kind = (SpanKind)_rng.Next(6),
                    Status = _rng.Next(15) == 0 ? SpanStatusCode.Error : (SpanStatusCode)_rng.Next(2),
                    HttpStatusCode = _rng.Next(3) == 0 ? (short)(_rng.Next(2, 6) * 100) : (short)0,
                    AttributesBytes = Map(service, out int resource), ResourceBytes = resource,
                    MoreBytes = more && _ofMore.Next(8) == 0 ? SpanMoreSample.BytesOf(_ofMore) : default,
                });
            }
            foreach (var span in made)
            {
                double at = span.StartTimeUnixNano + span.DurationNanos + _rng.NextDouble() * 5e9;
                arriving.Add((at, span));
                if (_rng.Next(50) == 0) arriving.Add((at + _rng.NextDouble() * 9e9, span));        // its batch was sent again
            }
        }
        return [.. arriving.OrderBy(static a => a.At).Select(static a => a.Span)];
    }

    /// <summary>The id with this lower half that has the same number as <paramref name="trace"/>.</summary>
    public static TraceId Alike(TraceId trace, ulong low) => new(trace.High ^ FilterBits.Mix(trace.Low ^ FilterBits.Odd) ^ FilterBits.Mix(low ^ FilterBits.Odd), low);

    private byte[] Map(string service, out int resourceBytes)
    {
        resourceBytes = 0;
        if (_rng.Next(12) == 0) return [];
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        int own    = _rng.Next(5);
        w.WriteMapHeader(2 + own);
        w.Flush();
        int header = buffer.WrittenCount;
        w.Write("service.version");
        w.Write("1." + service.Length);
        w.Write("host.name");
        w.Write("node-" + service.Length % 3);
        w.Flush();
        resourceBytes = buffer.WrittenCount - header;
        for (int i = 0; i < own; i++)
        {
            switch (_rng.Next(7))
            {
                case 0: w.Write("http.request.method"); w.Write(_rng.Next(2) == 0 ? "GET" : "POST"); break;
                case 1: w.Write("url.path"); w.Write("/orders/" + _rng.Next(30)); break;
                case 2: w.Write("rows"); w.Write(_rng.Next(1000)); break;
                case 3: w.Write("ratio"); w.Write(_rng.NextDouble()); break;
                case 4: w.Write("cached"); w.Write(_rng.Next(2) == 0); break;
                case 5: w.Write("host.name"); w.Write("of its own"); break;
                default: w.Write("db.query.parameter." + _rng.Next(60)); w.Write(_rng.Next(3) == 0 ? "12" : "x" + _rng.Next(9)); break;
            }
        }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}
