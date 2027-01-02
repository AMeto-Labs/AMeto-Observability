using Ameto.Metrics;
using Ameto.Metrics.Storage;
using K4os.Compression.LZ4;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// v3 .mts format: roundtrip fidelity, legacy-v2 readability, and the size win
/// over v2 on a corpus shaped like real OTel data (GUID-heavy label sets across
/// thousands of series, histograms with bucket counts).
/// </summary>
public sealed class MetricFormatV3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-mts-" + Guid.NewGuid().ToString("N"));

    public MetricFormatV3Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ── Corpus generation (deterministic) ─────────────────────────────────────

    private static readonly double[] Bounds =
        [0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];

    private static List<(SeriesKey, HotSeries)> HistogramCorpus(int seriesCount, int pointsPerSeries)
    {
        var rnd    = new Random(42);
        var routes = new[]
        {
            "console/api/{provider}/ProviderPayment/{providerPaymentId}",
            "api/payments/{id}/status", "api/kiosk/{kioskId}/heartbeat",
            "health", "metrics", "api/providers/{providerId}/balance",
        };
        var result = new List<(SeriesKey, HotSeries)>(seriesCount);
        for (int s = 0; s < seriesCount; s++)
        {
            var labels = new LabelSet(new Dictionary<string, string>
            {
                ["Environment"]                 = "Development",
                ["PR"]                          = "pr7170",
                ["service.name"]                = "OrderDesk.API",
                ["service.instance.id"]         = new Guid(s, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0).ToString(),
                ["http.route"]                  = routes[s % routes.Length],
                ["http.request.method"]         = s % 3 == 0 ? "GET" : "POST",
                ["http.response.status_code"]   = s % 7 == 0 ? "500" : "200",
                ["network.protocol.version"]    = "1.1",
                ["url.scheme"]                  = "http",
            });
            var pts = new List<MetricDataPoint>(pointsPerSeries);
            // Cumulative histogram, realistic idle-service shape: observations
            // arrive on ~15 % of exports and land in 1–3 adjacent buckets;
            // between them the cumulative state repeats unchanged.
            long ts = 1_784_800_000_000_000_000L + s * 1_000_000L;
            var cumulative = new long[Bounds.Length + 1];
            long cumCount = 0;
            double cumSum = 0;
            for (int p = 0; p < pointsPerSeries; p++)
            {
                ts += 60_000_000_000L + rnd.Next(-5000, 5000) * 1_000_000L;
                if (rnd.NextDouble() < 0.15)
                {
                    int hot = rnd.Next(2, 6); // typical latency bucket for this series
                    int n   = rnd.Next(1, 4);
                    for (int o = 0; o < n; o++)
                    {
                        int b = Math.Min(cumulative.Length - 1, hot + rnd.Next(0, 2));
                        cumulative[b]++;
                        cumCount++;
                        cumSum += Bounds[Math.Min(b, Bounds.Length - 1)];
                    }
                }
                pts.Add(new MetricDataPoint
                {
                    TimestampUnixNano = ts,
                    Value             = 0,
                    Count             = cumCount,
                    Sum               = cumSum,
                    BucketCounts      = (long[])cumulative.Clone(),
                });
            }
            result.Add((
                new SeriesKey("http.server.request.duration", MetricKind.Histogram, "s", labels),
                new HotSeries(pts, Bounds)));
        }
        return result;
    }

    private static List<(SeriesKey, HotSeries)> ScalarCorpus(int seriesCount, int pointsPerSeries)
    {
        var rnd    = new Random(7);
        var result = new List<(SeriesKey, HotSeries)>(seriesCount);
        for (int s = 0; s < seriesCount; s++)
        {
            var labels = new LabelSet(new Dictionary<string, string>
            {
                ["Environment"]         = "Development",
                ["PR"]                  = "pr7170",
                ["service.name"]        = "OrderDesk.API",
                ["service.instance.id"] = new Guid(s, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0).ToString(),
            });
            var pts = new List<MetricDataPoint>(pointsPerSeries);
            long ts = 1_784_800_000_000_000_000L + s * 500_000L;
            long v  = 200_000_000 + s;
            for (int p = 0; p < pointsPerSeries; p++)
            {
                ts += 60_000_000_000L + rnd.Next(-5000, 5000) * 1_000_000L;
                v  += rnd.Next(0, 100_000);
                pts.Add(new MetricDataPoint { TimestampUnixNano = ts, Value = v });
            }
            result.Add((
                new SeriesKey("dotnet.gc.heap.total_allocated", MetricKind.Counter, "By", labels),
                new HotSeries(pts)));
        }
        return result;
    }

    // ── Roundtrip fidelity ────────────────────────────────────────────────────

    [Fact]
    public void V3_Roundtrip_PreservesEverything_ToMsPrecision()
    {
        var corpus = HistogramCorpus(50, 24).Concat(ScalarCorpus(50, 24)).ToList();
        var infos  = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour);
        Assert.Equal(2, infos.Count); // one file per metric name
        Assert.All(infos, i => Assert.Equal(3, i.FormatVersion));

        foreach (var info in infos)
        {
            var readBack = MetricReader.ReadAllSync(info.FilePath).ToList();
            var expected = corpus.Where(c => c.Item1.Name == info.MetricName).ToList();
            Assert.Equal(expected.Count, readBack.Count);

            for (int i = 0; i < expected.Count; i++)
            {
                var (key, hot) = expected[i];
                var got        = readBack[i];
                Assert.Equal(key.Kind, got.Kind);
                Assert.Equal(key.Unit, got.Unit);
                Assert.Equal(key.Labels, got.Labels);

                var pts = hot.GetPoints(long.MinValue, long.MaxValue);
                Assert.Equal(pts.Count, got.Points.Count);
                for (int p = 0; p < pts.Count; p++)
                {
                    // Timestamps survive to ms precision (the corpus is ms-aligned → exact).
                    Assert.Equal(pts[p].TimestampUnixNano / 1_000_000, got.Points[p].TimestampUnixNano / 1_000_000);
                    Assert.Equal(pts[p].Value, got.Points[p].Value);
                    Assert.Equal(pts[p].Count, got.Points[p].Count);
                    Assert.Equal(pts[p].Sum,   got.Points[p].Sum);
                    Assert.Equal(pts[p].BucketCounts ?? [], got.Points[p].BucketCounts ?? []);
                }
                if (key.Kind == MetricKind.Histogram)
                    Assert.Equal(Bounds, got.BucketBounds);
            }
        }
    }

    /// <summary>
    /// Writing the same metric + time range twice must not collide: a v2→v3
    /// migration re-writes the identical (name, min, max, granularity) tuple, and
    /// FileMode.CreateNew on a name-collision threw "already exists", failing the
    /// compaction every pass (observed live on the VPS). Distinct nonces fix it.
    /// </summary>
    [Fact]
    public void Write_SameRangeTwice_DoesNotCollide()
    {
        var corpus = ScalarCorpus(3, 8);

        var a = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour);
        var b = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour); // identical range — used to throw

        Assert.Single(a);
        Assert.Single(b);
        Assert.NotEqual(a[0].FilePath, b[0].FilePath);
        Assert.True(File.Exists(a[0].FilePath));
        Assert.True(File.Exists(b[0].FilePath));
        // Both are independently readable.
        Assert.Equal(3, MetricReader.ReadAllSync(a[0].FilePath).Count());
        Assert.Equal(3, MetricReader.ReadAllSync(b[0].FilePath).Count());
    }

    /// <summary>
    /// A high-cardinality metric must be split across several files. The writer
    /// serialises a whole file into one msgpack buffer before compressing, so an
    /// unbounded series count meant an unbounded buffer — with 38k series live
    /// that alone drove ~180 MB/s of allocation and a >1 GB working set on every
    /// rollup. Splitting is lossless: the reader merges across files.
    /// </summary>
    [Fact]
    public void Write_SplitsHighCardinalityMetricAcrossFiles()
    {
        var corpus = ScalarCorpus(1300, 6);   // one metric, 1300 series
        var infos  = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour);

        // 1300 series ⇒ 3 files at the 512-series cap, none exceeding it.
        Assert.Equal(3, infos.Count);
        Assert.All(infos, i => Assert.True(new FileInfo(i.FilePath).Exists));

        var readBack = infos.SelectMany(i => MetricReader.ReadAllSync(i.FilePath)).ToList();
        Assert.Equal(1300, readBack.Count);
        Assert.All(infos, i => Assert.True(MetricReader.ReadAllSync(i.FilePath).Count() <= 512));

        // Every series survives with its points intact.
        var expected = corpus.ToDictionary(c => c.Item1.Labels, c => c.Item2.GetPoints(long.MinValue, long.MaxValue).Count);
        foreach (var s in readBack)
            Assert.Equal(expected[s.Labels], s.Points.Count);
    }

    /// <summary>
    /// The grouping a flush depends on, which the byte goldens cannot see — they write one metric
    /// per call. Several metrics interleaved in the input come out one file per name (per 512
    /// series), the names in the order they were first met, each file's series in input order —
    /// what <c>GroupBy</c> gave before the writer grouped by a counting sort. And a series whose
    /// points are out of order is written sorted, its file's range taken from the sorted ends.
    /// </summary>
    [Fact]
    public void Write_groups_interleaved_metrics_by_first_seen_name_keeping_input_order()
    {
        const long T = 1_784_800_000_000_000_000L, Sec = 1_000_000_000L;
        string[] input = ["b", "a", "b", "c", "a", "b", "c"];
        var items = new List<(SeriesKey, HotSeries)>();
        for (int i = 0; i < input.Length; i++)
        {
            var labels = new LabelSet(new Dictionary<string, string> { ["i"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            // Series 4 ("a") arrives out of order: 30 s, 10 s, 20 s.
            List<MetricDataPoint> pts = i == 4
                ? [new() { TimestampUnixNano = T + 30 * Sec, Value = 3 }, new() { TimestampUnixNano = T + 10 * Sec, Value = 1 }, new() { TimestampUnixNano = T + 20 * Sec, Value = 2 }]
                : [new() { TimestampUnixNano = T + (i + 1) * Sec, Value = i }];
            items.Add((new SeriesKey("m." + input[i], MetricKind.Gauge, "1", labels), new HotSeries(pts)));
        }

        var infos = MetricWriter.Write(_dir, items, MetricGranularity.Raw);

        Assert.Equal(["m.b", "m.a", "m.c"], infos.Select(f => f.MetricName));
        string[][] expected = [["0", "2", "5"], ["1", "4"], ["3", "6"]];
        for (int f = 0; f < infos.Count; f++)
        {
            var series = MetricReader.ReadAllSync(infos[f].FilePath).ToList();
            Assert.Equal(expected[f], series.Select(s => s.Labels.ValueAt(0)));
            Assert.Equal(infos[f].MetricName, MetricReader.ReadSegmentInfo(infos[f].FilePath).MetricName);
        }

        var a4 = MetricReader.ReadAllSync(infos[1].FilePath).Single(s => s.Labels.ValueAt(0) == "4");
        Assert.Equal([1d, 2d, 3d], a4.Points.Select(p => p.Value));
        Assert.Equal(T + 2 * Sec,  infos[1].MinNano);    // series 1's only point
        Assert.Equal(T + 30 * Sec, infos[1].MaxNano);    // series 4's last point once sorted
        Assert.Equal(new FileInfo(infos[1].FilePath).Length, infos[1].SizeBytes);
    }

    /// <summary>
    /// A METRIC NAME TOO LONG FOR A FILE NAME (#106 review, P1). The whole sanitized name went into
    /// the file name, so a name past ~186 characters — OpenTelemetry allows 255; on Linux, where the
    /// limit is 255 BYTES, a Cyrillic one past ~90 — made <c>File.Create</c> throw, retracted the whole
    /// flush, deleted the other metrics' files of it, and failed every flush after it the same way.
    /// Here one flush carries a 200-character ASCII name, a 150-character Cyrillic one and an ordinary
    /// one: all three land, each file name fits 255 bytes, and each reads back under its full name.
    /// </summary>
    [Fact]
    public async Task Metric_names_too_long_for_a_file_name_still_flush_and_read_back()
    {
        string ascii    = "otel." + new string('a', 195);       // 200 characters
        string cyrillic = new string('\u0436', 150);            // 150 characters, 300 UTF-8 bytes
        string ordinary = "beside.them";
        long   ts       = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;

        await using (var engine = new MetricStorageEngine(_dir,
                         Microsoft.Extensions.Logging.Abstractions.NullLogger<MetricStorageEngine>.Instance))
        {
            MetricIngestItem Item(string name) => new()
            {
                Name = name, Kind = MetricKind.Gauge, Unit = "1", TimestampUnixNano = ts, ScalarValue = 42,
                Labels = new LabelSet(new Dictionary<string, string> { ["service.name"] = "T" }),
            };
            engine.Ingest([Item(ascii), Item(cyrillic), Item(ordinary)]);
        }   // the final flush: one flush, all three metrics

        var files = Directory.GetFiles(_dir, "*.mts");
        Assert.Equal(3, files.Length);
        foreach (string name in new[] { ascii, cyrillic, ordinary })
        {
            string file = Assert.Single(files, f => MetricReader.ReadSegmentInfo(f).MetricName == name);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(file) + MetricWriter.TempSuffix) <= 255,
                $"{Path.GetFileName(file)} is longer than a file name may be on ext4");
            var series = Assert.Single(MetricReader.ReadAllSync(file));
            Assert.Equal(name, series.Name);
            Assert.Equal(42, Assert.Single(series.Points).Value);
        }
        Assert.Single(files, f => Path.GetFileName(f).StartsWith("metrics-beside_them-", StringComparison.Ordinal));   // a short name is as it was
    }

    /// <summary>
    /// The cap keeps names apart: two long names that share far more than the kept prefix differ in
    /// the hash of the whole name, and a name of three-byte letters is cut by bytes, not characters.
    /// </summary>
    [Fact]
    public void Long_names_that_share_a_prefix_get_different_file_names_within_the_byte_budget()
    {
        string a = new string('m', 80) + ".alpha", b = new string('m', 80) + ".beta", cjk = new string('\u4E2D', 100);
        foreach (string name in new[] { a, b, cjk })
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(MetricWriter.FileNamePart(name)) <= MetricWriter.MaxNamePartBytes, name);
        Assert.NotEqual(MetricWriter.FileNamePart(a), MetricWriter.FileNamePart(b));
        Assert.Equal(MetricWriter.FileNamePart(a), MetricWriter.FileNamePart(a));                 // stable
        Assert.Equal("http_server_duration", MetricWriter.FileNamePart("http.server.duration"));  // short: unchanged

        const long T = 1_784_800_000_000_000_000L;
        var items = new List<(SeriesKey, HotSeries)>();
        foreach (string name in new[] { a, b })
            items.Add((new SeriesKey(name, MetricKind.Gauge, "1", new LabelSet(new Dictionary<string, string> { ["k"] = "v" })),
                       new HotSeries([new MetricDataPoint { TimestampUnixNano = T, Value = 1 }])));
        var infos = MetricWriter.Write(_dir, items, MetricGranularity.Raw);
        Assert.Equal([a, b], infos.Select(i => MetricReader.ReadSegmentInfo(i.FilePath).MetricName));
    }

    /// <summary>
    /// <c>PointsForWrite</c> reads a series' list without its lock, which is sound only for a series
    /// nothing appends to (#106 review, F3): a drain's snapshot or a list-built batch, never a live
    /// series from the hot tier. A Debug build asserts it; here the assertion is turned into an
    /// exception for the duration of the call. Debug only — the assertion compiles away in Release.
    /// </summary>
#if DEBUG
    [Fact]
#else
    [Fact(Skip = "Debug.Assert compiles away in Release.")]
#endif
    public void Reading_a_live_series_for_the_writer_asserts_in_Debug()
    {
        var live     = new HotSeries(new LabelSet(new Dictionary<string, string> { ["k"] = "v" }));
        var snapshot = new HotSeries([new MetricDataPoint { TimestampUnixNano = 1, Value = 1 }]);

        var listener = new ThrowingListener();
        System.Diagnostics.Trace.Listeners.Insert(0, listener);   // Debug.Assert reports through these
        try
        {
            Assert.Equal(1, snapshot.PointsForWrite(new()).Length);
            var ex = Assert.Throws<InvalidOperationException>(() => { _ = live.PointsForWrite(new()).Length; });
            Assert.Contains("live series", ex.Message);
        }
        finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
    }

    private sealed class ThrowingListener : System.Diagnostics.TraceListener
    {
        public override void Fail(string? message, string? detailMessage) => throw new InvalidOperationException(message);
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }
    }

    [Fact]
    public void V2_LegacyFiles_StillReadable()
    {
        var corpus = HistogramCorpus(20, 12).Concat(ScalarCorpus(20, 12)).ToList();
        foreach (var name in new[] { "http.server.request.duration", "dotnet.gc.heap.total_allocated" })
        {
            var items = corpus.Where(c => c.Item1.Name == name).ToList();
            var path  = Path.Combine(_dir, $"legacy-{name.Replace('.', '_')}.mts");
            WriteV2File(path, name, items);

            var info = MetricReader.ReadSegmentInfo(path);
            Assert.Equal(2, info.FormatVersion);
            Assert.Equal(name, info.MetricName);

            var readBack = MetricReader.ReadAllSync(path).ToList();
            Assert.Equal(items.Count, readBack.Count);
            for (int i = 0; i < items.Count; i++)
            {
                var pts = items[i].Item2.GetPoints(long.MinValue, long.MaxValue);
                Assert.Equal(items[i].Item1.Labels, readBack[i].Labels);
                Assert.Equal(pts.Count, readBack[i].Points.Count);
                // v2 keeps exact nano timestamps.
                Assert.Equal(pts[0].TimestampUnixNano, readBack[i].Points[0].TimestampUnixNano);
            }
        }
    }

    // ── Size comparison ───────────────────────────────────────────────────────

    [Fact]
    public void V3_IsMuchSmallerThanV2()
    {
        // Shape of the 1-h tier after merging: 7 days × 24 points per series.
        var histogram = HistogramCorpus(300, 168);
        var scalar    = ScalarCorpus(300, 168);

        long v2Size = 0, v3Size = 0;
        foreach (var (name, corpus) in new[]
        {
            ("http.server.request.duration", histogram),
            ("dotnet.gc.heap.total_allocated", scalar),
        })
        {
            var v2Path = Path.Combine(_dir, $"v2-{name.Replace('.', '_')}.mts");
            WriteV2File(v2Path, name, corpus);
            v2Size += new FileInfo(v2Path).Length;

            var infos = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour);
            v3Size += infos.Sum(i => new FileInfo(i.FilePath).Length);
            foreach (var i in infos) File.Delete(i.FilePath);
        }

        // The structural change (shared compression window + delta timestamps +
        // slim scalar points) must at least halve the on-disk size.
        Assert.True(v3Size * 2 <= v2Size,
            $"expected v3 ≤ ½ of v2, got v2={v2Size:N0} B vs v3={v3Size:N0} B");
    }

    /// <summary>
    /// The production pathology: before same-granularity merging, every rollup
    /// pass wrote one file per metric with ~1 point per series, repeating the
    /// full label sets each time. Compare 24 such v2 files against the single
    /// merged v3 file the compaction now produces.
    /// </summary>
    [Fact]
    public void MergedV3_CrushesThePerPassV2FilePileup()
    {
        var corpus = HistogramCorpus(300, 24);

        // 24 legacy files, one per "pass": each holds point p of every series.
        long pileupSize = 0;
        for (int p = 0; p < 24; p++)
        {
            var slice = corpus
                .Select(c =>
                {
                    var pt = c.Item2.GetPoints(long.MinValue, long.MaxValue)[p];
                    return (c.Item1, new HotSeries([pt], Bounds));
                })
                .ToList();
            var path = Path.Combine(_dir, $"pass-{p}.mts");
            WriteV2File(path, "http.server.request.duration", slice);
            pileupSize += new FileInfo(path).Length;
        }

        // One merged v3 file with the same data.
        var infos = MetricWriter.Write(_dir, corpus, MetricGranularity.OneHour);
        long mergedSize = infos.Sum(i => new FileInfo(i.FilePath).Length);

        Assert.True(mergedSize * 20 <= pileupSize,
            $"expected merged v3 ≤ 1/20 of the per-pass pileup, got pileup={pileupSize:N0} B vs merged={mergedSize:N0} B");
    }

    /// <summary>
    /// Full engine cycle: ingest histogram points → shutdown flush → cold read.
    /// Guards the flush regression where bucket bounds were dropped from the
    /// snapshot, silently breaking quantile/heatmap over anything cold.
    /// </summary>
    [Fact]
    public async Task EngineFlush_PreservesHistogramBounds()
    {
        // await using, not a bare local: an engine this test does not reach the disposal of keeps
        // metrics.wal mapped, and Dispose's Directory.Delete then fails and swallows saying so.
        await using var engine = new MetricStorageEngine(_dir,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MetricStorageEngine>.Instance);

        var labels = new LabelSet(new Dictionary<string, string> { ["service.name"] = "T" });
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        var items = new MetricIngestItem[3];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = new MetricIngestItem
            {
                Name              = "e2e.duration",
                Kind              = MetricKind.Histogram,
                Unit              = "s",
                Labels            = labels,
                TimestampUnixNano = ts + i * 60_000_000_000L,
                HistogramCount    = 2 + i,
                HistogramSum      = 0.5 * (i + 1),
                BucketBounds      = Bounds,
                BucketCounts      = Enumerable.Range(0, Bounds.Length + 1).Select(b => (long)(b == 3 ? 2 + i : 0)).ToArray(),
            };
        }
        engine.Ingest(items);
        await engine.DisposeAsync(); // final flush writes the cold file

        var file = Directory.EnumerateFiles(_dir, "*.mts").Single();
        var series = MetricReader.ReadAllSync(file).Single();
        Assert.Equal(Bounds, series.BucketBounds);          // ← the regression
        Assert.Equal(3, series.Points.Count);
        Assert.Equal(2, series.Points[0].Count);
        Assert.NotNull(series.Points[2].BucketCounts);
        Assert.Equal(4, series.Points[2].BucketCounts![3]);
    }

    // ── Legacy v2 writer (copied from the pre-v3 MetricWriter) ────────────────

    private static void WriteV2File(string filePath, string metricName, List<(SeriesKey, HotSeries)> items)
    {
        using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        using var bw = new BinaryWriter(fs);

        long minNano = items.Min(i => i.Item2.GetPoints(long.MinValue, long.MaxValue)[0].TimestampUnixNano);
        long maxNano = items.Max(i => i.Item2.GetPoints(long.MinValue, long.MaxValue)[^1].TimestampUnixNano);

        bw.Write(0x52_44_4D_54u); // "RDMT"
        bw.Write((ushort)2);
        bw.Write((byte)MetricGranularity.OneHour);
        bw.Write((uint)items.Count);
        bw.Write(minNano);
        bw.Write(maxNano);
        bw.Write((byte)0);

        var blockOffsets = new List<long>(items.Count);
        foreach (var (key, hs) in items)
        {
            var buf = new System.Buffers.ArrayBufferWriter<byte>();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(6);
            w.Write("k");   w.Write((byte)key.Kind);
            w.Write("u");   w.Write(key.Unit);
            w.Write("lbs");
            var pairs = key.Labels.Pairs;
            w.WriteMapHeader(pairs.Count);
            foreach (var (k, v) in pairs) { w.Write(k); w.Write(v); }
            w.Write("bnds");
            var bounds = hs.Bounds;
            w.WriteArrayHeader(bounds?.Length ?? 0);
            if (bounds is not null) foreach (var b in bounds) w.Write(b);
            var pts = hs.GetPoints(long.MinValue, long.MaxValue);
            w.Write("pts");
            w.WriteArrayHeader(pts.Count);
            foreach (var p in pts)
            {
                w.WriteArrayHeader(5);
                w.Write(p.TimestampUnixNano);
                w.Write(p.Value);
                w.Write(p.Count);
                w.Write(p.Sum);
                if (p.BucketCounts is { Length: > 0 } bc)
                {
                    w.WriteArrayHeader(bc.Length);
                    foreach (var c in bc) w.Write(c);
                }
                else w.WriteNil();
            }
            w.Write("cnt"); w.Write((uint)pts.Count);
            w.Flush();

            var raw        = buf.WrittenSpan.ToArray();
            var compressed = LZ4Pickler.Pickle(raw);
            blockOffsets.Add(fs.Position);
            bw.Write((uint)raw.Length);
            bw.Write((uint)compressed.Length);
            bw.Write(compressed);
        }

        long nameIdxOffset = fs.Position;
        bw.Write((uint)1);
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(metricName);
        bw.Write((ushort)nameBytes.Length);
        bw.Write(nameBytes);
        bw.Write((ulong)blockOffsets[0]);
        bw.Write((uint)blockOffsets.Count);
        bw.Write((ulong)nameIdxOffset);
        bw.Write(0x52_44_4D_46u); // "RDMF"
    }
}
