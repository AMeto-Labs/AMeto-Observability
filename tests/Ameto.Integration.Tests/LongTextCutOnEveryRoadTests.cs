using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Otel;
using Ameto.Storage;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// Every road a log event comes in by holds its message template to <c>Ingestion.MaxEventMessageBytes</c>
/// (a megabyte as it ships): a CLEF batch on <c>/api/events</c>, an OTLP/HTTP batch as JSON and as
/// protobuf on <c>/v1/logs</c>, and an OTLP/gRPC <c>LogsService/Export</c> call. On each, a record whose
/// text is two megabytes is taken, answered as taken, stored with its text cut as the engine's door
/// cuts one (<see cref="EventTextCut.CutMessage"/>), the mark at its end, and counted once in
/// <c>ingestTruncated</c>.
/// </summary>
public sealed partial class LongTextCutOnEveryRoadTests : IClassFixture<AmetoWebAppFactory>
{
    private const int Megabyte = 1 << 20;

    private static readonly OtlpGzipTooLargeLog NoLog       = new(NullLogger.Instance, TimeProvider.System);
    private static readonly OtlpOutOfMemoryLog  NoMemoryLog = new(NullLogger.Instance, TimeProvider.System);

    private readonly AmetoWebAppFactory _factory;

    public LongTextCutOnEveryRoadTests(AmetoWebAppFactory factory) => _factory = factory;

    [GeneratedRegex(@"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit Ingestion\.MaxEventMessageBytes\]$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkAtTheEnd();

    /// <summary>A text of numbered lines, about <paramref name="bytes"/> long in UTF-8 (a character of two bytes may end it one short).</summary>
    private static string Lines(int bytes, string line)
    {
        var sb    = new StringBuilder(bytes + line.Length + 16);
        int count = 0;
        for (int i = 0; count < bytes; i++)
        {
            string one = line + " " + i + "\n";
            sb.Append(one);
            count += Encoding.UTF8.GetByteCount(one);
        }
        while (count > bytes)
        {
            count -= Encoding.UTF8.GetByteCount(sb.ToString(sb.Length - 1, 1));   // every letter here is one UTF-16 unit
            sb.Length--;
        }
        return sb.ToString();
    }

    private StorageEngine Storage => _factory.Services.GetRequiredService<StorageEngine>();

    /// <summary>The one event of <paramref name="probe"/>, read back: its template cut as the door cuts one, with one mark.</summary>
    private async Task AssertStoredCutAsync(HttpClient client, string probe, string sent)
    {
        var read = Assert.Single(await TestHelpers.WaitForEventsAsync(client, expectedCount: 1, filter: $"Probe = '{probe}'", timeout: TimeSpan.FromSeconds(30)));
        string stored = read.GetProperty("@mt").GetString()!;
        Assert.Equal(EventTextCut.CutMessage(sent, Megabyte), stored);
        Assert.InRange(Encoding.UTF8.GetByteCount(stored), Megabyte - 600, Megabyte);
        Match mark = MarkAtTheEnd().Match(stored);
        Assert.True(mark.Success, "the stored template does not end with the mark");
        Assert.Equal(Encoding.UTF8.GetByteCount(sent), int.Parse(mark.Groups[2].Value));
        Assert.Equal(1, stored.Split("[truncated by Ameto server").Length - 1);
    }

    /// <summary>CLEF, <c>POST /api/events</c>: an event's <c>@mt</c> of two megabytes.</summary>
    [Fact]
    public async Task A_clef_template_over_its_limit_is_stored_cut()
    {
        var    client = _factory.CreateClient();
        long   before = Storage.IngestTruncated;
        string probe  = "road-clef-" + Guid.NewGuid().ToString("N");
        string text   = Lines(2 * Megabyte, "a line of a CLEF template — строка");

        var answer = await TestHelpers.IngestAsync(client, new LogEvent
        {
            Id              = new Ameto.Core.EventId(0, 0),
            Timestamp       = DateTimeOffset.UtcNow,
            Level           = Ameto.Core.LogLevel.Warning,
            MessageTemplate = text,
            Properties      = new Dictionary<string, object?> { ["Probe"] = probe },
        });

        Assert.Equal(1, answer.GetProperty("ingested").GetInt32());
        Assert.Equal(0, answer.GetProperty("dropped").GetInt32());
        Assert.Equal(before + 1, Storage.IngestTruncated);
        await AssertStoredCutAsync(client, probe, text);
    }

    /// <summary>OTLP/HTTP as JSON, <c>POST /v1/logs</c>: a record's body of two megabytes, its letters escaped as JSON escapes them.</summary>
    [Fact]
    public async Task An_otlp_json_body_over_its_limit_is_stored_cut()
    {
        var    client = _factory.CreateClient();
        long   before = Storage.IngestTruncated;
        string probe  = "road-json-" + Guid.NewGuid().ToString("N");
        string text   = Lines(2 * Megabyte, "a line of an OTLP body — строка \"quoted\"");
        long   nanos  = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100;

        string json =
            "{\"resourceLogs\":[{\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"road-svc\"}}]}," +
            "\"scopeLogs\":[{\"logRecords\":[{\"timeUnixNano\":\"" + nanos + "\",\"severityNumber\":13," +
            "\"body\":{\"stringValue\":" + JsonSerializer.Serialize(text) + "}," +
            "\"attributes\":[{\"key\":\"Probe\",\"value\":{\"stringValue\":\"" + probe + "\"}}]}]}]}]}";
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await client.PostAsync("/v1/logs", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before + 1, Storage.IngestTruncated);
        await AssertStoredCutAsync(client, probe, text);
    }

    /// <summary>OTLP/HTTP as protobuf, <c>POST /v1/logs</c>: a record's body of two megabytes.</summary>
    [Fact]
    public async Task An_otlp_protobuf_body_over_its_limit_is_stored_cut()
    {
        var    client = _factory.CreateClient();
        long   before = Storage.IngestTruncated;
        string probe  = "road-proto-" + Guid.NewGuid().ToString("N");
        string text   = Lines(2 * Megabyte, "a line of an OTLP body — строка");

        var content = new ByteArrayContent(LogsRequest(text, probe));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        using var response = await client.PostAsync("/v1/logs", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before + 1, Storage.IngestTruncated);
        await AssertStoredCutAsync(client, probe, text);
    }

    /// <summary>OTLP/gRPC, <c>LogsService/Export</c>: a record's body of two megabytes, in one identity frame.</summary>
    [Fact]
    public async Task An_otlp_grpc_body_over_its_limit_is_stored_cut()
    {
        var    client = _factory.CreateClient();   // also seeds the test API key the call carries
        long   before = Storage.IngestTruncated;
        string probe  = "road-grpc-" + Guid.NewGuid().ToString("N");
        string text   = Lines(2 * Megabyte, "a line of an OTLP body — строка");

        byte[] message = LogsRequest(text, probe);
        var    framed  = new byte[OtlpGrpcFraming.HeaderBytes + message.Length];
        framed[0] = 0;   // identity
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(1), (uint)message.Length);
        message.CopyTo(framed.AsSpan(OtlpGrpcFraming.HeaderBytes));
        var call = new DefaultHttpContext { RequestServices = _factory.Services };
        call.Request.Method        = "POST";
        call.Request.Protocol      = "HTTP/2";
        call.Request.ContentType   = "application/grpc";
        call.Request.ContentLength = framed.Length;
        call.Request.Body          = new MemoryStream(framed);
        call.Request.Headers["X-Seq-ApiKey"] = AmetoWebAppFactory.TestApiKey;
        call.Response.Body = new MemoryStream();

        await OtlpGrpcEndpointMapper.HandleLogsAsync(call, new OtlpInflateGate(1, TimeSpan.Zero), NoLog, NoMemoryLog);

        Assert.Equal("0", call.Response.Headers["grpc-status"].ToString());
        Assert.Equal(before + 1, Storage.IngestTruncated);
        await AssertStoredCutAsync(client, probe, text);
    }

    /// <summary>An <c>ExportLogsServiceRequest</c> of one record: the body <paramref name="text"/>, and the attribute <c>Probe</c>.</summary>
    private static byte[] LogsRequest(string text, string probe)
    {
        ulong nanos = (ulong)(DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100;
        return Msg(c =>
            Sub(c, 1, Msg(rl =>
            {
                Sub(rl, 1, Msg(r => Sub(r, 1, KeyValue("service.name", "road-svc"))));
                Sub(rl, 2, Msg(sl => Sub(sl, 2, Msg(lr =>
                {
                    lr.WriteTag(1, WireFormat.WireType.Fixed64);
                    lr.WriteFixed64(nanos);
                    lr.WriteTag(2, WireFormat.WireType.Varint); lr.WriteEnum(13);
                    Sub(lr, 5, Msg(b =>
                    {
                        b.WriteTag(1, WireFormat.WireType.LengthDelimited);
                        b.WriteString(text);
                    }));
                    Sub(lr, 6, KeyValue("Probe", probe));
                }))));
            })));
    }

    private static byte[] KeyValue(string key, string value) => Msg(kv =>
    {
        kv.WriteTag(1, WireFormat.WireType.LengthDelimited);
        kv.WriteString(key);
        Sub(kv, 2, Msg(v =>
        {
            v.WriteTag(1, WireFormat.WireType.LengthDelimited);
            v.WriteString(value);
        }));
    });

    private static byte[] Msg(Action<CodedOutputStream> body)
    {
        using var ms = new MemoryStream();
        var o = new CodedOutputStream(ms);
        body(o);
        o.Flush();
        return ms.ToArray();
    }

    private static void Sub(CodedOutputStream o, int field, byte[] payload)
    {
        o.WriteTag(field, WireFormat.WireType.LengthDelimited);
        o.WriteBytes(ByteString.CopyFrom(payload));
    }
}
