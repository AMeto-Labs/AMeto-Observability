using System.Text;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Storage;
using Ameto.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// #138 item 4, through the ingest: one service's texts do not take the intern pool from the rest. A request's share
/// (round-6 review R5-M9, <see cref="IngestInternShareTests"/>) bounds a request and not a source: 512 requests of 128
/// distinct bodies — the issue's probe — took the whole pool, and the next service's templates were carried by each of
/// its events from then on. The rules are <c>StringInternPoolSourceTests</c>'; here, that every road names the service.
/// </summary>
public sealed class IngestInternSourceTests : IDisposable
{
    private readonly string             _dir   = Path.Combine(Path.GetTempPath(), "ameto-intern-source-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();
    private readonly StorageEngine      _storage;
    private readonly IngestionEndpoint  _endpoint;
    private StringInternPool Pool => _storage.TemplatePool;

    public IngestInternSourceTests()
    {
        var opts = new ServerOptions { DataDirectory = Directory.CreateDirectory(_dir).FullName, Ingestion = new IngestionOptions { MaxEventPayloadBytes = 1024 } };
        _storage = new StorageEngine(Microsoft.Extensions.Options.Options.Create(opts),
                                     new RetentionStore(opts, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        _storage.TemplatePool.SightsClockForTest = _clock;
        _endpoint = new IngestionEndpoint(_storage, _storage.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
    }

    public void Dispose()
    {
        _storage.DisposeAsync().AsTask().GetAwaiter().GetResult();
        TestDataDirectory.Delete(_dir);
    }

    private static readonly long Ts = new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private static void Raw(LogIngestBatch batch, string template, string service, int serviceIdx = -1) =>
        Assert.True(batch.TryIngestRaw(Ts, 2, Encoding.UTF8.GetBytes(template), [0x80], 0, 0, 0, Encoding.UTF8.GetBytes(service), serviceIdx));

    private static void Clef(LogIngestBatch batch, string template, string service) =>
        Assert.True(batch.TryIngestClef(Ts, 2, Encoding.UTF8.GetBytes(template), null, [0x80], 0, 0, 0, Encoding.UTF8.GetBytes(service)));

    /// <summary>The issue's probe, on both roads: after it a new service's first event has its template and its name by their index.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_service_that_fills_its_messages_with_ids_leaves_the_pool_to_the_rest(bool clef)
    {
        for (int request = 0; request < 512; request++)
        {
            using var batch = _endpoint.BeginBatch();
            int block = clef ? -1 : batch.InternService("noisy"u8);
            for (int i = 0; i < 128; i++)
                if (clef) Clef(batch, $"order {request}-{i} paid", "noisy");
                else      Raw(batch, $"order {request}-{i} paid", "noisy", block);
        }
        Assert.True(Pool.TryGet("noisy", out _, out int noisy));
        Assert.Equal(StringInternPool.DefaultMaxPoolSize / StringInternPool.AtOnceDivisor, Pool.HeldForTest(noisy));   // its own account: the service was named before its template

        using (var batch = _endpoint.BeginBatch())
        {
            if (clef) Clef(batch, "GET /orders/{Id}", "quiet"); else Raw(batch, "GET /orders/{Id}", "quiet", batch.InternService("quiet"u8));
            var header = batch.Staged.HeaderAt(0);
            Assert.Equal("GET /orders/{Id}", Pool.Get(header.MessageTemplatePoolIndex));
            Assert.Equal("quiet", Pool.Get(header.ServiceNamePoolIndex));
            Assert.Equal(1, (await batch.CommitAsync()).Ingested);
        }
    }

    /// <summary>
    /// A name the pool turned away is one sight in one request, whichever road asks for it and however often — at the
    /// OTLP block and at each of its records, at each CLEF event, at each oversized one — and in the request sent again
    /// after a 503. The second sight is another minute's request.
    /// </summary>
    [Theory]
    [InlineData("otlp")]
    [InlineData("otlp, no block index")]
    [InlineData("clef")]
    [InlineData("oversized")]
    [InlineData("clef, oversized")]
    public void A_name_turned_away_is_one_sight_however_often_a_request_asks(string road)
    {
        for (int i = 0; i < StringInternPool.DefaultMaxPoolSize / StringInternPool.AtOnceDivisor; i++)   // the names taken at once, and none that waits in a slot
            using (var batch = _endpoint.BeginBatch()) batch.InternService(Encoding.UTF8.GetBytes("run-" + i));

        for (int sent = 0; sent < 3; sent++) Request();
        Assert.False(Pool.TryGet("late", out _, out _), "a name of one request, sent again, took a place");

        _clock.Advance(StringInternPool.NameSightsApart);
        Request();
        Assert.True(Pool.TryGet("late", out _, out _), "a name that came again a minute later took no place");

        void Request()
        {
            byte[] tooLong = new byte[2048];
            tooLong[0] = 0x80;
            using var batch = _endpoint.BeginBatch();
            int block = road == "otlp" ? batch.InternService("late"u8) : -1;
            for (int i = 0; i < 3; i++)
                switch (road)
                {
                    case "otlp" or "otlp, no block index": Raw(batch, "t", "late", block); break;
                    case "clef":            Clef(batch, "t", "late"); break;
                    case "oversized":       Assert.False(batch.TryIngestOversized(Ts, 2, "t"u8, 1L << 20, 0, 0, 0, "late"u8, serviceIdx: -1)); break;
                    case "clef, oversized": Assert.False(batch.TryIngestClef(Ts, 2, "t"u8, null, tooLong, 0, 0, 0, "late"u8)); break;
                }
        }
    }

    /// <summary>The server's own drop marker is under no service's part: its one template is pooled whatever the rest took.</summary>
    [Fact]
    public void The_servers_own_marker_is_pooled_whoever_s_event_it_stands_for()
    {
        for (int pass = 0; pass < 4; pass++)
            for (int request = 0; request < 256; request++)
            {
                using var batch = _endpoint.BeginBatch();
                for (int i = 0; i < 128; i++) Raw(batch, $"user {request}-{i} logged in", "");
            }
        using var last = _endpoint.BeginBatch();
        Raw(last, "a template nobody has seen", "");
        Assert.Equal(-1, last.Staged.HeaderAt(0).MessageTemplatePoolIndex);        // setup: the part of events with no service is spent
        last.TryIngestOversized(Ts, 2, "t"u8, 1L << 20, 0, 0, 0, default, serviceIdx: -1);
        Assert.True(last.Seal().HeaderAt(1).MessageTemplatePoolIndex >= 0);
    }
}
