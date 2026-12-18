using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Indexing;
using Ameto.Ingestion;
using Ameto.Storage;
using Ameto.Storage.Columnar;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Perf;

/// <summary>
/// "pages": the events of a baseline corpus, taken from the segments today's engine writes for them,
/// put through the columnar page format and read back.
///
/// <code>
///   dotnet run -c Release --project tests/Ameto.Perf -- pages --corpus loggen --events 1000000
///   dotnet run -c Release --project tests/Ameto.Perf -- pages --corpus D:\data\segments --rows 8192 --quality 3
/// </code>
///
/// <para>It says what a page weighs per event and where the bytes go, next to the same events in
/// today's blocks, and it exits 1 when a single event comes back different from the one that went
/// in. The events are split by level first, as the engine splits its files. The times it prints are
/// rough: the clock is read around every event.</para>
/// </summary>
internal static partial class LogEngineBaseline
{
    private readonly record struct Kept(
        ulong Id, long Ts, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span, string Template, string? Service,
        int PropsAt, int PropsLength, int ExceptionAt, int ExceptionLength);

    /// <summary>One level's page under construction, and a copy of what was put into it.</summary>
    private sealed class LevelPage(int rows, long bytes, int quality) : IDisposable
    {
        public readonly PageBuilder Builder = new(rows, bytes, quality);
        public readonly PooledBytes Copy    = new(1 << 20);
        public readonly List<Kept>  Rows    = new(rows);

        public void Keep(in SegmentEventRef ev)
        {
            int props = Copy.Length;
            Copy.Write(ev.Properties);
            int exception = Copy.Length;
            Copy.Write(ev.ExceptionPayload);
            Rows.Add(new Kept(ev.Id, ev.TimestampUtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId,
                              ev.MessageTemplate, ev.ServiceName, props, ev.Properties.Length, exception, ev.ExceptionPayload.Length));
        }

        public void Dispose()
        {
            Builder.Dispose();
            Copy.Dispose();
        }
    }

    public static async Task<int> RunPagesAsync(string[] args, bool index = false)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        string corpus     = Arg("--corpus") ?? "loggen";
        int    events     = int.Parse(Arg("--events") ?? "1000000", CultureInfo.InvariantCulture);
        int    flushEvery = int.Parse(Arg("--flush-every") ?? "125000", CultureInfo.InvariantCulture);
        int    seed       = int.Parse(Arg("--seed") ?? "42", CultureInfo.InvariantCulture);
        string work       = Arg("--work") ?? Path.GetTempPath();
        int    rows       = int.Parse(Arg("--rows") ?? PageBuilder.DefaultMaxRows.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        long   bytes      = long.Parse(Arg("--bytes") ?? PageBuilder.DefaultMaxBytes.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        int    quality    = int.Parse(Arg("--quality") ?? PageBuilder.DefaultQuality.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
#if DEBUG
        Console.Error.WriteLine("warning: a Debug build — the times mean nothing.");
#endif

        string dir = Path.Combine(work, "ameto-pages-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var newest = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            string bodies = Path.Combine(dir, "corpus.bin");
            int count = corpus == "loggen"
                ? WriteGenerated(bodies, events, seed, newest)
                : await WriteFromSegmentsAsync(bodies, corpus, newest);

            string data = Path.Combine(dir, "data");
            Directory.CreateDirectory(data);
            var opts = new ServerOptions { DataDirectory = data };
            await using var engine = new StorageEngine(
                Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance, maintenanceStartDelay: TimeSpan.FromDays(1));
            var hints = new IndexBuildHints();
            int depth = opts.Indexing.MaxPropertyFlattenDepth;
            engine.IndexSinkFactory = (c, t) => new SegmentIndexBuilder(c, depth, t, hints, null);
            var endpoint = new IngestionEndpoint(engine, engine.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);

            using (var file = new BinaryReader(File.OpenRead(bodies)))
            {
                byte[] body = [];
                int written = 0, inTier = 0;
                while (written < count)
                {
                    int n = file.ReadInt32(), len = file.ReadInt32();
                    if (body.Length < len) body = new byte[len + len / 4];
                    file.BaseStream.ReadExactly(body.AsSpan(0, len));
                    using (var batch = endpoint.BeginBatch(len))
                    {
                        LogEventSerializer.StreamBatch(body.AsMemory(0, len), batch, out int dropped);
                        var r = await batch.CommitAsync();
                        if (r.Ingested != n || dropped != 0)
                            throw new InvalidOperationException($"{n} events sent, {r.Ingested} ingested, {dropped} dropped");
                    }
                    written += n;
                    inTier  += n;
                    if (inTier >= flushEvery || written >= count)
                    {
                        inTier = 0;
                        await engine.FlushHotTierAsync();
                        await Task.WhenAll(engine.InFlightFlushTasks());
                    }
                }
            }

            var old   = Weigh(engine);
            var files = engine.ListSegments().Select(static s => s.FilePath).ToList();
            if (old.EventCount != count) throw new InvalidOperationException($"{count} events sent, {old.EventCount} stored");

            if (index)
            {
                // The texts the baseline's three text queries look for; of a corpus of the user's own
                // nothing is known, and nothing of it is printed.
                string[] needles = corpus == "loggen"
                    ? ["q-37fc7cb1c7c01b", "req-37fc7cb1c7c01bed", "HTTP", "Method", "deadlock"]
                    : [];
                return WeighLightIndex(files, count, old, rows, bytes, quality, depth, needles, named: corpus == "loggen");
            }
            return WeighPages(files, count, old, rows, bytes, quality);
        }
        finally
        {
            Ameto.Testing.TestDataDirectory.Delete(dir);
        }
    }

    private static int WeighPages(List<string> files, int count, Weight old, int rows, long bytes, int quality)
    {
        var levels = new LevelPage?[256];
        using var reader  = new PageReader();
        using var output  = new PooledBytes(1 << 20);
        using var scratch = new PooledBytes(1 << 16);

        Span<long> byKind = stackalloc long[16];
        Span<long> byType = stackalloc long[PageFormat.PropertyTypeCount];
        long total = 0, seen = 0, rawRows = 0, rawValues = 0, propertyBytes = 0, exceptionBytes = 0;
        long encode = 0, decode = 0;
        int  pages = 0, smallest = int.MaxValue, largest = 0;

        try
        {
            using (var source = MergingSegmentEventSource.Open(files))
            {
                while (source.TryReadNext(out var ev))
                {
                    var level = levels[(byte)ev.Level] ??= new LevelPage(rows, bytes, quality);
                    level.Keep(ev);
                    propertyBytes  += ev.Properties.Length;
                    exceptionBytes += ev.ExceptionPayload.Length;

                    long t = Stopwatch.GetTimestamp();
                    level.Builder.Add(ev);
                    encode += Stopwatch.GetTimestamp() - t;
                    seen++;

                    if (level.Builder.IsFull) Close(level, byKind, byType);
                }
            }
            foreach (var level in levels)
                if (level is { Builder.RowCount: > 0 }) Close(level, byKind, byType);
            foreach (var level in levels)
                if (level is not null)
                {
                    rawRows   += level.Builder.RawRows;
                    rawValues += level.Builder.RawValues;
                }
        }
        catch (InvalidDataException e)
        {
            Console.WriteLine("A PAGE DOES NOT READ BACK: " + e.Message);
            return 1;
        }
        finally
        {
            foreach (var level in levels) level?.Dispose();
        }

        if (seen != count) throw new InvalidOperationException($"{count} events stored, {seen} read from the segments");

        double per = 1.0 / count;
        Console.WriteLine($"{count:N0} events in {pages:N0} pages of up to {rows:N0} rows (zstd {quality}); a page is {smallest:N0} to {largest:N0} bytes");
        Console.WriteLine($"every event read back equal: its properties ({propertyBytes * per:F1} B/event as sent) and its exception ({exceptionBytes * per:F1}) byte for byte");
        Console.WriteLine();
        Console.WriteLine($"{"B/event",-26} {"today",8} {"pages",8}");
        Console.WriteLine($"{"events (no index)",-26} {old.Events * per,8:F1} {total * per,8:F1}   {old.Events / (double)total:F1}x smaller");
        Console.WriteLine($"{"index sections",-26} {(old.Inverted + old.Trigram + old.Bloom) * per,8:F1} {"—",8}   (stage 2)");
        Console.WriteLine();

        void Line(string name, long b) => Console.WriteLine($"  {name,-24} {b * per,8:F2} {100.0 * b / total,6:F1} %");
        Line("timestamps", byKind[(int)ChunkKind.Timestamps]);
        Line("ids", byKind[(int)ChunkKind.Ids]);
        Line("levels", byKind[(int)ChunkKind.Levels]);
        Line("templates", byKind[(int)ChunkKind.Templates]);
        Line("services", byKind[(int)ChunkKind.Services]);
        Line("trace ids", byKind[(int)ChunkKind.TracePresence] + byKind[(int)ChunkKind.TraceIds]);
        Line("span ids", byKind[(int)ChunkKind.SpanPresence] + byKind[(int)ChunkKind.SpanIds]);
        Line("exceptions", byKind[(int)ChunkKind.ExceptionPresence] + byKind[(int)ChunkKind.Exceptions]);
        Line("schema (keys, shapes)", byKind[(int)ChunkKind.Schema]);
        Line("shape of each row", byKind[(int)ChunkKind.Shapes]);
        Line("rows kept whole", byKind[(int)ChunkKind.RawProperties]);
        Line("properties: flags", byType[(int)PropertyType.Bool]);
        Line("properties: integers", byType[(int)PropertyType.Int]);
        Line("properties: doubles", byType[(int)PropertyType.Double]);
        Line("properties: strings", byType[(int)PropertyType.String]);
        Line("properties: other bytes", byType[(int)PropertyType.Raw]);
        Line("headers and directories", byKind[0]);
        Console.WriteLine();
        Console.WriteLine($"rows kept whole: {rawRows:N0} of {count:N0}; values kept as their bytes: {rawValues:N0}");
        Console.WriteLine($"rough times: write {Stopwatch.GetElapsedTime(0, encode).TotalMicroseconds * per:F2} µs/event, " +
                          $"read everything back and compare {Stopwatch.GetElapsedTime(0, decode).TotalMicroseconds * per:F2} µs/event");
        return 0;

        void Close(LevelPage level, Span<long> kinds, Span<long> types)
        {
            output.Clear();
            long t = Stopwatch.GetTimestamp();
            int length = level.Builder.WriteTo(output);
            encode += Stopwatch.GetTimestamp() - t;

            pages++;
            total += length;
            smallest = Math.Min(smallest, length);
            largest  = Math.Max(largest, length);

            t = Stopwatch.GetTimestamp();
            reader.Open(output.WrittenMemory);
            if (reader.PageLength != length || reader.RowCount != level.Rows.Count)
                throw new InvalidDataException($"a page of {level.Rows.Count} rows and {length} bytes opens as {reader.RowCount} rows and {reader.PageLength} bytes");

            var kept = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(level.Rows);
            var copy = level.Copy.Written;
            for (int row = 0; row < kept.Length; row++)
            {
                ref readonly Kept k = ref kept[row];
                bool hasTrace = reader.TryGetTraceId(row, out ulong hi, out ulong lo);
                scratch.Clear();
                reader.WriteProperties(row, scratch);

                bool same =
                    reader.Timestamps[row] == k.Ts && unchecked((ulong)reader.Ids[row]) == k.Id && reader.Levels[row] == (int)k.Level &&
                    hasTrace == ((k.TraceHi | k.TraceLo) != 0) && hi == k.TraceHi && lo == k.TraceLo && reader.SpanId(row) == k.Span &&
                    SameText(reader.Template(row), k.Template) && SameText(reader.Service(row), k.Service) &&
                    reader.ExceptionPayload(row).SequenceEqual(copy.Slice(k.ExceptionAt, k.ExceptionLength)) &&
                    scratch.Written.SequenceEqual(copy.Slice(k.PropsAt, k.PropsLength));
                if (!same) throw new InvalidDataException($"row {row} of page {pages} (level {k.Level}) differs from the event that was written");
            }
            decode += Stopwatch.GetTimestamp() - t;

            reader.AddSizes(kinds);
            reader.AddPropertySizes(types);
            level.Rows.Clear();
            level.Copy.Clear();
        }

        static bool SameText(ReadOnlySpan<byte> utf8, string? text)
        {
            if (string.IsNullOrEmpty(text)) return utf8.IsEmpty;
            Span<byte> small = stackalloc byte[512];
            int max = Encoding.UTF8.GetMaxByteCount(text.Length);
            byte[]? rented = max > small.Length ? System.Buffers.ArrayPool<byte>.Shared.Rent(max) : null;
            try
            {
                Span<byte> buffer = rented ?? small;
                return utf8.SequenceEqual(buffer[..Encoding.UTF8.GetBytes(text, buffer)]);
            }
            finally
            {
                if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
