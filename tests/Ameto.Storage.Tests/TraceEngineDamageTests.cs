using System.Text.Json;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// One byte of one file is not what it was when the server starts. Whichever it is, every answer that is another
/// than before says that something is missing, or the log does where an answer has no word for it.
///
/// <para>OF TRACES THAT HAVE A SPAN ABOUT ALL THE OTHERS, as a request has: it goes on while they start, and is
/// sent when it ends. What is left of a trace without one may lie wholly before the time of a file that is lost, or after
/// it. Nothing tells of the rest of it then, and nothing is said: it would have to be said of every trace that is near.</para>
/// </summary>
public sealed class TraceEngineDamageTests : IDisposable
{
    private const long Second = 1_000_000_000, Hour = 3600 * Second;

    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-trace-damage-").FullName;
    private int _named;

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private string NewDirectory() => Directory.CreateDirectory(Path.Combine(_dir, $"{_named++}")).FullName;

    private sealed class Warnings : ILogger<TraceStorageEngine>
    {
        public readonly List<string> Said = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? fault, Func<TState, Exception?, string> format)
        {
            if (IsEnabled(level)) lock (Said) Said.Add(format(state, fault));
        }
    }

    /// <summary>What came, and whether the answer says that something is missing: null where it has no word for that.</summary>
    private readonly record struct Answer(string Of, string Text, bool? IsPart);

    private static DateTimeOffset At(long nano) => DateTimeOffset.UnixEpoch.AddTicks(nano / 100);

    private static List<Answer> Ask(TraceStorageEngine engine, IEnumerable<(long From, long To)> windows, TraceId[] ids)
    {
        var said = new List<Answer>();
        foreach (var (first, last) in windows)
        {
            DateTimeOffset from = At(first), to = At(last);
            var page = engine.GetTraceListAsync(from, to, null, null, null, null, null, 10_000).Result;
            said.Add(new("the list", string.Join('\n', page.Rows.Select(SpanTruth.Line)), page.Unreadable || page.Capped));
            var count = engine.CountTracesAsync(default, from, to).Result;
            said.Add(new("the count", $"{count.Traces}", !count.IsWhole));
            // That a trace is there is known before what it is: damage may cost the list a row that is counted, and nothing the
            // other way round.
            Assert.True(count.Traces >= page.Rows.Count && !(count.AskAgain && !page.Capped) && !(count.Unreadable && !page.Unreadable), $"{count} and a list of {page.Rows.Count}");
            var stats = engine.GetWindowStatsAsync(from, to).Result;
            said.Add(new("the statistics", string.Join('\n', stats.Services.OrderBy(static s => s.ServiceName, StringComparer.Ordinal).Select(static s => $"{s.ServiceName} {s.SpanCount} {s.ErrorCount} {s.DurationSumNanos}")), stats.Unreadable));
            said.Add(new("the volume", JsonSerializer.Serialize(engine.GetTraceVolumeAsync(from, to, 20).Result), null));
            var map = engine.GetServiceGraphAsync(from, to).Result;
            said.Add(new("the map", string.Join('\n', map.Edges.Select(static e => $"{e.From}>{e.To} {e.CallCount} {e.ErrorCount}").Order(StringComparer.Ordinal)), null));
        }
        foreach (var id in ids)
        {
            var report = new TraceReadReport();
            string all = string.Join('\n', SpanQuestions.Texts(engine.GetTraceAsync(id, report, int.MaxValue).ToBlockingEnumerable()));
            said.Add(new($"the trace {id}", all, report.Gaps != TraceReadGaps.None));
        }
        var gaps  = new TraceReadReport();
        var spans = engine.ReadTracesAsync(new TraceRead { TraceIds = ids, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance }, gaps).ToBlockingEnumerable().ToLookup(static s => s.TraceId);
        foreach (var id in ids) said.Add(new($"the trace {id} among others", string.Join('\n', SpanQuestions.Texts(spans[id])), gaps.GapsOf(id) != TraceReadGaps.None || !spans.Contains(id)));
        return said;
    }

    /// <summary>The spans with the first of each trace about all its others, each sent when it ended.</summary>
    private static List<SpanRecord> WithSpansAboutTheOthers(List<SpanRecord> spans)
    {
        var made = new List<SpanRecord>(spans.Count);
        foreach (var trace in spans.GroupBy(static s => s.TraceId))
        {
            long from = trace.Min(static s => s.StartTimeUnixNano), to = trace.Max(static s => s.StartTimeUnixNano + s.DurationNanos) + 1000;
            foreach (var s in trace)
                made.Add(s.SpanId.RawValue != 1 ? s : new SpanRecord
                {
                    TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = from, DurationNanos = to - from, Name = s.Name, ServiceName = s.ServiceName,
                    Kind = s.Kind, Status = s.Status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes, ResourceBytes = s.ResourceBytes,
                    MoreBytes = s.MoreBytes,
                });
        }
        return [.. made.OrderBy(static s => s.StartTimeUnixNano + s.DurationNanos)];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void An_answer_that_is_not_what_it_was_says_that_something_is_missing(int seed)
    {
        // Seven files, two of them of a merge, with traces that go on from one to the next.
        var    rng   = new Random(seed);
        var    spans = WithSpansAboutTheOthers(new RandomSpans(seed).Next(100, RandomSpans.Noon, 280));
        int    part  = spans.Count / 8;
        string sound = NewDirectory();
        var    times = new Dictionary<string, TimeRange>();
        using (var store = new SpanSegmentStore(sound, null, new UnreadableRegionLog(), new Warnings()) { PageSize = new PageSize(40, 100_000) })
        {
            store.Load();
            for (int f = 0; f < 7; f++)
            {
                if (f == 5) store.Merge(new BackgroundRewriteGate(), default);
                store.Add(store.Write(spans.GetRange(f * part, part).InMemory()));
            }
            foreach (var file in store.Files) times.Add(file.FilePath, file.Facts.Starts);
        }
        var unflushed = spans.Skip(7 * part).ToList();
        var bytes     = times.Keys.ToDictionary(static path => path, File.ReadAllBytes);
        Assert.InRange(bytes.Count, 3, 6);

        // The traces that are in several of the runs, and some others.
        var ids = spans.Select(static (span, i) => (span.TraceId, i)).GroupBy(static s => s.TraceId).Where(its => its.Select(s => s.i / part).Distinct().Count() > 1 || rng.Next(8) == 0)
                       .Select(static its => its.Key).ToArray();
        Assert.InRange(ids.Length, 20, 100);

        var right = new Dictionary<string, List<Answer>>();
        using (var engine = Start(sound, out var warnings))
        {
            foreach (var (path, _) in times) right.Add(path, Ask(engine, WindowsAbout(path), ids));
            Assert.Empty(warnings.Said);
            Assert.All(right.Values.SelectMany(static answers => answers), static answer => Assert.NotEqual(true, answer.IsPart));
        }

        int differ = 0, refused = 0;
        for (int start = 0; start < 40; start++)
        {
            string dir = NewDirectory(), hurt = bytes.Keys.ElementAt(start % bytes.Count);
            foreach (var (path, its) in bytes) File.WriteAllBytes(Path.Combine(dir, Path.GetFileName(path)), its);
            byte[] other = [.. bytes[hurt]];
            // What is at its end is small beside the pages, and says the most.
            int place = rng.Next(2) == 0 ? rng.Next(other.Length) : other.Length - 1 - rng.Next(Math.Min(3000, other.Length));
            if (place is >= SegmentFormat.HeaderUsed and < SegmentFormat.HeaderSize) continue;       // nothing is there
            other[place] ^= (byte)rng.Next(1, 256);
            File.WriteAllBytes(Path.Combine(dir, Path.GetFileName(hurt)), other);

            using var engine = Start(dir, out var warnings);
            refused += engine.StoreForTest.Files.Length < bytes.Count ? 1 : 0;
            for (int time = 1; time <= 2; time++)                          // what was said once is said again
            {
                var said = Ask(engine, WindowsAbout(hurt), ids);
                foreach (var (answer, was) in said.Zip(right[hurt]))
                {
                    if (answer.Text == was.Text) continue;
                    differ++;
                    Assert.True((answer.IsPart ?? true) && warnings.Said.Count > 0,
                        $"byte {place} of {other.Length}, asked for the {(time == 1 ? "first" : "second")} time: {answer.Of} is another, and says {answer.IsPart}; the log says {string.Join(" / ", warnings.Said)}\nwas {was.Text}\nis {answer.Text}");
                }
            }
        }
        Assert.InRange(refused, 1, 39);
        Assert.InRange(differ, 20, int.MaxValue);

        // All of time, the time of a file, and what is right before it and right after it.
        (long From, long To)[] WindowsAbout(string path) =>
            [(0, RandomSpans.Noon + Hour), (times[path].From, times[path].To), (0, times[path].From - 100), (times[path].To + 100, RandomSpans.Noon + Hour)];

        TraceStorageEngine Start(string dir, out Warnings warnings)
        {
            var engine = new TraceStorageEngine(dir, warnings = new Warnings());
            engine.LoadColdSegments();
            foreach (var s in unflushed)
                Assert.True(engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = s.DurationNanos, Name = s.Name,
                    ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status, AttributesBytes = s.AttributesBytes.ToArray(), HttpStatusCode = s.HttpStatusCode,
                    MoreBytes = s.MoreBytes.ToArray(),
                }));
            return engine;
        }
    }
}
