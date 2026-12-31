using System.Buffers;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A SPAN CARRIED IS WHAT IS READ BACK, whatever it is: every type an OTLP value has, written the way the
/// decoders write it, goes through the engine, into a file and through a merge, and comes back to the byte.
///
/// <para>A map used to be decoded on the way in and encoded again on the way out, and that lost types: MessagePack
/// hands 1433 back as a <c>ushort</c>, for which the encoder had no case, and every port and content length was
/// stored as a text. The files keep values by column now, with their type, and a map in a form that a column
/// cannot give back is kept as it came.</para>
/// </summary>
public sealed class SpanAttributeRoundTripTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-attrs-" + Guid.NewGuid().ToString("N"));

    public SpanAttributeRoundTripTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    /// <summary>
    /// One msgpack attribute map per case, built exactly the way <c>OtlpTraceMapper.WriteAnyValue</c>
    /// and <c>OtlpTraceStreamParser</c> build one: a map header, then typed values, then nothing.
    /// The integer cases are chosen by ENCODING WIDTH — positive fixint, uint8, uint16, uint32,
    /// int64, negative fixint, int8, int16, int32 — because the encoding is what decides which CLR
    /// type a decode hands back, and that is where a re-encode can go wrong.
    /// </summary>
    public static byte[] BlobFor(string name)
    {
        var buf = new ArrayBufferWriter<byte>(512);
        var w   = new MessagePackWriter(buf);

        switch (name)
        {
            case "string.ascii":     One(ref w, "db.system", static (ref MessagePackWriter x) => x.Write("mssql")); break;
            case "string.unicode":   One(ref w, "user.name", static (ref MessagePackWriter x) => x.Write("Ünïcödé — 数据库 🎉")); break;
            case "string.empty":     One(ref w, "db.name",   static (ref MessagePackWriter x) => x.Write("")); break;
            case "bool.true":        One(ref w, "cache.hit", static (ref MessagePackWriter x) => x.Write(true)); break;
            case "bool.false":       One(ref w, "cache.hit", static (ref MessagePackWriter x) => x.Write(false)); break;
            case "double":           One(ref w, "cpu.ratio", static (ref MessagePackWriter x) => x.Write(0.1)); break;
            case "double.negzero":   One(ref w, "cpu.ratio", static (ref MessagePackWriter x) => x.Write(-0.0)); break;
            case "double.nan":       One(ref w, "cpu.ratio", static (ref MessagePackWriter x) => x.Write(double.NaN)); break;
            case "double.infinity":  One(ref w, "cpu.ratio", static (ref MessagePackWriter x) => x.Write(double.PositiveInfinity)); break;
            case "int.fixpos":       One(ref w, "thread.id", static (ref MessagePackWriter x) => x.Write(63L)); break;
            case "int.uint8":        One(ref w, "thread.id", static (ref MessagePackWriter x) => x.Write(200L)); break;
            case "int.uint16":       One(ref w, "net.peer.port", static (ref MessagePackWriter x) => x.Write(1433L)); break;
            case "int.uint32":       One(ref w, "http.request.body.size", static (ref MessagePackWriter x) => x.Write(70_000L)); break;
            case "int.int64":        One(ref w, "db.rows", static (ref MessagePackWriter x) => x.Write(5_000_000_000L)); break;
            case "int.int64.min":    One(ref w, "db.rows", static (ref MessagePackWriter x) => x.Write(long.MinValue)); break;
            case "int.fixneg":       One(ref w, "retry.delta", static (ref MessagePackWriter x) => x.Write(-1L)); break;
            case "int.int8":         One(ref w, "retry.delta", static (ref MessagePackWriter x) => x.Write(-100L)); break;
            case "int.int16":        One(ref w, "retry.delta", static (ref MessagePackWriter x) => x.Write(-30_000L)); break;
            case "int.int32":        One(ref w, "retry.delta", static (ref MessagePackWriter x) => x.Write(-2_000_000_000L)); break;
            case "nil":              One(ref w, "tenant.id",  static (ref MessagePackWriter x) => x.WriteNil()); break;

            case "array":
                w.WriteMapHeader(1);
                w.Write("http.request.header.accept");
                w.WriteArrayHeader(3); w.Write("text/html"); w.Write(2L); w.Write(true);
                break;

            case "kvlist":
                w.WriteMapHeader(1);
                w.Write("peer.info");
                w.WriteMapHeader(2); w.Write("host"); w.Write("sql-03"); w.Write("port"); w.Write(1433L);
                break;

            case "duplicate.key":
                // The mapper writes RESOURCE attributes first and span attributes second, exactly
                // so a span attribute shadows a resource one of the same name.
                w.WriteMapHeader(2);
                w.Write("service.name"); w.Write("from-resource");
                w.Write("service.name"); w.Write("from-span");
                break;

            case "map16":
                // 20 pairs — past the fixmap boundary, so the map HEADER width is exercised too.
                w.WriteMapHeader(20);
                for (int i = 0; i < 20; i++) { w.Write($"attr.{i:00}"); w.Write((long)(i * 1000)); }
                break;

            case "sqlclient":
                w.WriteMapHeader(8);
                w.Write("db.system");     w.Write("mssql");
                w.Write("db.name");       w.Write("payments");
                w.Write("db.statement");  w.Write("SELECT TOP 100 Id, TenantId, Amount FROM dbo.Payments WHERE TenantId = @p0");
                w.Write("net.peer.name"); w.Write("sql-prod-03.svc.cluster.local");
                w.Write("net.peer.port"); w.Write(1433L);
                w.Write("http.route");    w.Write("/api/v1/tenants/{tenantId}/payments");
                w.Write("thread.id");     w.Write(17L);
                w.Write("otel.library.name"); w.Write("OpenTelemetry.Instrumentation.SqlClient");
                break;

            default: throw new ArgumentOutOfRangeException(nameof(name), name, "unknown attribute case");
        }

        w.Flush();
        return buf.WrittenMemory.ToArray();
    }

    private delegate void WriteValue(ref MessagePackWriter w);

    private static void One(ref MessagePackWriter w, string key, WriteValue value)
    {
        w.WriteMapHeader(1);
        w.Write(key);
        value(ref w);
    }

    private static readonly string[] Cases =
    [
        "string.ascii", "string.unicode", "string.empty", "bool.true", "bool.false", "double", "double.negzero", "double.nan", "double.infinity",
        "int.fixpos", "int.uint8", "int.uint16", "int.uint32", "int.int64", "int.int64.min", "int.fixneg", "int.int8", "int.int16", "int.int32",
        "nil", "array", "kvlist", "duplicate.key", "map16", "sqlclient",
    ];

    /// <summary>
    /// All of them in one file, beside maps that are none: one cut in the middle of a value, and one with a byte
    /// more than it says. Nothing of them reaches the spans beside them.
    /// </summary>
    [Fact]
    public void Every_type_of_value_comes_back_to_the_byte_from_a_file_and_from_a_merged_one()
    {
        byte[] good = BlobFor("sqlclient");
        byte[][] maps = [.. Cases.Select(BlobFor), good[..(good.Length / 2)], [.. good, 0xC0], [0x80], []];
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        for (int half = 0; half < 2; half++)
        {
            for (int i = half; i < maps.Length; i += 2)
                engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(0xA77, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = 1_754_049_600_000_000_000L + i, DurationNanos = 1_000_000,
                    Name = "SELECT payments", ServiceName = "billing", Kind = SpanKind.Client, AttributesBytes = maps[i],
                });
            AssertCameBack(half);
            engine.FlushHotTier();
            AssertCameBack(half);
        }
        Assert.Equal(1, engine.CompactSmallSegments());
        AssertCameBack(1);

        void AssertCameBack(int half)
        {
            var read = engine.GetTraceAsync(new TraceId(0xA77, 1)).ToBlockingEnumerable().ToDictionary(static s => (int)s.SpanId.RawValue - 1);
            Assert.Equal(half == 0 ? (maps.Length + 1) / 2 : maps.Length, read.Count);
            foreach (var (i, span) in read) Assert.Equal(Convert.ToHexString(maps[i]), Convert.ToHexString(span.AttributesBytes.Span));
            if (half == 0) return;

            Assert.Equal(1433L, read[Array.IndexOf(Cases, "int.uint16")].Attributes!["net.peer.port"]);
            Assert.Equal("from-span", read[Array.IndexOf(Cases, "duplicate.key")].Attributes!["service.name"]);
            Assert.Null(read[Cases.Length].Attributes);
            Assert.Equal("mssql", read[Cases.Length + 1].Attributes!["db.system"]);
        }
    }
}
