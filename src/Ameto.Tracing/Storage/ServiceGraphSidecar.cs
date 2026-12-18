using Ameto.Core;
using System.Text;

namespace Ameto.Tracing.Storage;

/// <summary>Per-edge stats for a cold-tier segment's service graph.</summary>
public sealed class ServiceEdgeRecord
{
    public string From        { get; init; } = string.Empty;
    public string To          { get; init; } = string.Empty;
    public uint   CallCount   { get; init; }
    public uint   ErrorCount  { get; init; }
    public uint[] Buckets     { get; init; } = new uint[HistogramBuckets.Count];

    /// <summary>
    /// No call is shorter. Measured where every call counted was counted by a build that records it; of calls
    /// that came from an older sidecar, the shortest the first bucket in use can hold.
    /// </summary>
    public long   MinDurationNanos { get; internal set; }

    /// <summary>No call is longer: likewise, or the longest the last bucket in use can hold.</summary>
    public long   MaxDurationNanos { get; internal set; }
}

/// <summary>
/// Builds service-call edges from a span batch and writes a <c>.svcgraph</c> sidecar.
///
/// <para>Binary format "RDTG":</para>
/// <code>
///   Magic uint32 | Version uint16 | EdgeCount uint32
///   per edge: fromLen uint16 | from UTF-8 | toLen uint16 | to UTF-8
///             callCount uint32 | errorCount uint32 | buckets uint32[19]
///   from version 2, after the edges and in their order:
///   per edge: minDurationNanos int64 | maxDurationNanos int64
/// </code>
/// <para>The limits come after the edges so that a build that knows version 1 alone still draws the map
/// from such a file: it reads the edges and stops. Its merge asks that the file end there and leaves the
/// source to the merge that rebuilds edges from spans.</para>
/// <para>A LIMIT IS NOT ALWAYS A CALL'S DURATION. A merge that took an edge from a version-1 file writes what
/// that file's buckets allow, and the result is version 2 like any other: the limits are never narrower than
/// the calls, and may be wider. And two limits that their own edge's buckets contradict — a damaged file —
/// are not taken; the buckets' are.</para>
/// </summary>
internal static partial class ServiceGraphSidecar
{
    private const uint   GraphMagic = 0x52_44_54_47; // "RDTG"
    private const ushort Version    = 2;

    /// <summary>The first version that records each edge's shortest and longest call.</summary>
    private const ushort LimitsSince = 2;

    // ── Writer ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Derives cross-service edges from <paramref name="spans"/>, writes them
    /// to <c>{basePath}.svcgraph</c> — or to <paramref name="outputPath"/> when given
    /// (SpanWriter passes a temp name it renames after ALL files of the flush landed).
    /// Returns nothing — caller uses ReadEdges.
    /// </summary>
    public static void Write(string baseTrcPath, IList<SpanRecord> spans, string? outputPath = null)
    {
        var batch = new OrderedSpans(spans);
        WriteOrdered(baseTrcPath, in batch, outputPath);
    }

    /// <summary>
    /// The same, for a batch the flush has already put in order — see <see cref="OrderedSpans"/>.
    /// The order is not cosmetic here: <c>edges</c> is enumerated in INSERTION order when the file
    /// is written, so the order the spans are walked in is the order the edges land on disk.
    /// </summary>
    /// <param name="spanSvc">
    /// The span→service map, WHEN THE CALLER ALREADY BUILT IT. <c>SpanWriter</c> does, in the
    /// block pass it is already making over exactly these spans in exactly this order, so passing
    /// it here removes a second full walk of the batch — 6,3 ms per 50 000-span flush, measured —
    /// and the 50 000-entry dictionary that walk allocated. Null means "build your own", which is
    /// what the public entry point above and every direct caller get.
    /// </param>
    internal static void WriteOrdered(string baseTrcPath, in OrderedSpans spans, string? outputPath = null,
                                      Dictionary<SpanId, string>? spanSvc = null)
    {
        int count = spans.Count;
        if (count == 0) return;

        // spanId → serviceName lookup for the entire batch. Same walk order and the same
        // last-writer-wins for a duplicated span id whichever side builds it, so the same map.
        if (spanSvc is null)
        {
            // Sized by `spans.Count`, not by the `count` local holding the same number: the
            // file-bounds convention scan (FileBoundsConventionTests) reads this file for its
            // reader half, and `.Count` is how it recognises a size taken from memory rather than
            // from a file. Renaming it to a local is what made that scan fail at 7a3b416.
            spanSvc = new Dictionary<SpanId, string>(spans.Count);
            for (int i = 0; i < count; i++)
            {
                var s = spans[i];
                spanSvc[s.SpanId] = s.ServiceName;
            }
        }

        // Accumulate edges
        var edges = new Dictionary<(string From, string To), MutableEdge>(16);

        for (int i = 0; i < count; i++)
        {
            var s = spans[i];
            if (s.ParentSpanId.IsEmpty) continue;
            if (!spanSvc.TryGetValue(s.ParentSpanId, out var parentSvc)) continue;
            if (string.Equals(parentSvc, s.ServiceName, StringComparison.Ordinal)) continue;

            var key = (parentSvc, s.ServiceName);
            if (!edges.TryGetValue(key, out var edge))
            {
                edge = new MutableEdge();
                edges[key] = edge;
            }
            edge.Count(s.Status, s.DurationNanos);
        }

        if (edges.Count > 0) WriteFile(outputPath ?? Path.ChangeExtension(baseTrcPath, ".svcgraph"), edges);
    }

    /// <summary>Writes the edges to <paramref name="path"/>, fsynced: the one writer, of a flush and of a merge.</summary>
    private static void WriteFile(string path, Dictionary<(string From, string To), MutableEdge> edges)
    {
        // Create (not CreateNew): a temp name may carry the residue of a flush that died.
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var bw = new BinaryWriter(fs);

        bw.Write(GraphMagic);
        bw.Write(Version);
        bw.Write((uint)edges.Count);

        foreach (var ((from, to), e) in edges)
        {
            var fb = Encoding.UTF8.GetBytes(from);
            var tb = Encoding.UTF8.GetBytes(to);
            bw.Write((ushort)fb.Length); bw.Write(fb);
            bw.Write((ushort)tb.Length); bw.Write(tb);
            bw.Write(e.CallCount);
            bw.Write(e.ErrorCount);
            foreach (var b in e.Buckets) bw.Write(b);
        }
        foreach (var e in edges.Values)
        {
            bw.Write(e.MinNanos);
            bw.Write(e.MaxNanos);
        }

        bw.Flush();
        fs.Flush(flushToDisk: true); // durable before the caller renames and resets the WAL
    }

    // ── Reader ────────────────────────────────────────────────────────────────

    /// <summary>Reads edges from the companion <c>.svcgraph</c> sidecar. Empty on missing/corrupt file.</summary>
    public static List<ServiceEdgeRecord> ReadEdges(string trcFilePath)
    {
        var path = Path.ChangeExtension(trcFilePath, ".svcgraph");
        if (!File.Exists(path)) return [];

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);
            using var br = new BinaryReader(fs);

            if (br.ReadUInt32() != GraphMagic) return [];
            ushort version = br.ReadUInt16();
            // THE RULE, AND IT IS THE SAME RULE EVERYWHERE: a count read out of a file is bounded
            // by the bytes of that file which could hold what it counts. An edge costs at least its
            // two length prefixes, its call and error counts, and one uint per histogram bucket, so
            // anything past that quotient is a number no writer produced.
            //
            // This is the tenth site of a shape whose ninth was fixed one file over, with the
            // measurement written into its comment — and it is why the sweep is now a rule applied
            // to every reader rather than a fix applied to a reported one. Measured here: a 10-byte
            // .svcgraph whose count field says 500 000 000 allocated 4 000 005 632 bytes, and the
            // catch below then turned the EOF into an empty list, so the sidecar reported "no
            // edges" and the box reported nearly four gigabytes.
            uint count = br.ReadUInt32();
            int perEdge = 2 + 2 + 4 + 4 + 4 * HistogramBuckets.Count;
            FileBounds.RequireCountFits(count, fs.Length - fs.Position,
                fileBytesPerElement: perEdge,
                "Service-graph sidecar", path);

            var result = new List<ServiceEdgeRecord>((int)count);
            for (uint i = 0; i < count; i++)
            {
                string from     = Encoding.UTF8.GetString(br.ReadBytes(br.ReadUInt16()));
                string to       = Encoding.UTF8.GetString(br.ReadBytes(br.ReadUInt16()));
                uint   calls    = br.ReadUInt32();
                uint   errors   = br.ReadUInt32();
                var    buckets  = new uint[HistogramBuckets.Count];
                for (int b = 0; b < HistogramBuckets.Count; b++)
                    buckets[b] = br.ReadUInt32();

                result.Add(new ServiceEdgeRecord
                {
                    From = from, To = to,
                    CallCount = calls, ErrorCount = errors,
                    Buckets = buckets,
                });
            }
            ReadLimits(br, version, result);
            return result;
        }
        catch { return []; }
    }

    /// <summary>
    /// Each edge's shortest and longest call, from where <paramref name="br"/> stands after the edges; of a
    /// file that records none, what its buckets allow (<see cref="HistogramBuckets.Limits"/>). So too of a
    /// file whose two are not in the first and the last bucket in use: the limits of every segment in a
    /// window are summed, and one damaged file — a longest call of two hundred years — would put the edge's
    /// p95 there for all of them.
    /// </summary>
    private static void ReadLimits(BinaryReader br, ushort version, List<ServiceEdgeRecord> edges)
    {
        foreach (var e in edges)
        {
            var (min, max) = HistogramBuckets.Limits(e.Buckets);
            if (version >= LimitsSince)
            {
                long shortest = br.ReadInt64(), longest = br.ReadInt64();
                if (shortest <= longest
                    && HistogramBuckets.IndexOf(shortest) == HistogramBuckets.IndexOf(min)
                    && HistogramBuckets.IndexOf(longest)  == HistogramBuckets.IndexOf(max))
                    (min, max) = (shortest, longest);
            }
            (e.MinDurationNanos, e.MaxDurationNanos) = (min, max);
        }
    }

    private sealed class MutableEdge
    {
        public uint   CallCount  = 0;
        public uint   ErrorCount = 0;
        public uint[] Buckets    = new uint[HistogramBuckets.Count];
        public long   MinNanos   = long.MaxValue;
        public long   MaxNanos   = long.MinValue;

        /// <summary>Counts one call: the child span's status and duration.</summary>
        public void Count(SpanStatusCode status, long durationNanos)
        {
            CallCount++;
            if (status == SpanStatusCode.Error) ErrorCount++;
            Buckets[HistogramBuckets.IndexOf(durationNanos)]++;
            MinNanos = Math.Min(MinNanos, durationNanos);
            MaxNanos = Math.Max(MaxNanos, durationNanos);
        }
    }
}
