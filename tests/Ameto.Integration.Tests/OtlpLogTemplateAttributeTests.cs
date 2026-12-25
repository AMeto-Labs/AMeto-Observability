using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;

namespace Ameto.Integration.Tests;

/// <summary>
/// End to end, over <c>POST /v1/logs</c> and the search: records a sender posts with a rendered body
/// and their template beside it, in the attribute <c>{OriginalFormat}</c>, are stored under that
/// template — found by it, all of them by the one text, with their values as properties and the
/// attribute gone from them. A record whose template names something it does not carry keeps its
/// body, and the attribute with it.
///
/// <para>The rule itself, shape by shape and against the mapper, is <c>OtlpLogTemplateAttributeTests</c>
/// of Ameto.Perf. This holds what that cannot: the template reaches the store from where the parser
/// read it, a buffer the next record writes over.</para>
/// </summary>
public sealed class OtlpLogTemplateAttributeTests(AmetoWebAppFactory factory) : IClassFixture<AmetoWebAppFactory>
{
    private const string Key = "{OriginalFormat}";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly HttpClient _client = factory.CreateClient();

    private sealed record Sent(string Body, string Template, (string Name, string Value)[] Attributes);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Records_with_a_rendered_body_are_stored_under_the_template_they_carry(bool protobuf)
    {
        string marker   = $"{(protobuf ? "pb" : "json")}-{Guid.NewGuid():N}";
        string template = $"Order {{OrderId}} shipped by {{Carrier}} [{marker}]";
        string unfilled = $"Order {{OrderId}} lost by {{Carrier}} [{marker}]";
        string lostBody = $"Order 4 lost by nobody [{marker}]";

        Sent[] batch =
        [
            new($"Order 1 shipped by dhl [{marker}]",   template, [("OrderId", "1"), ("Carrier", "dhl")]),
            new($"Order 2 shipped by ups [{marker}]",   template, [("Carrier", "ups"), ("OrderId", "2")]),
            new(lostBody,                               unfilled, [("OrderId", "4")]),
            new($"Order 3 shipped by fedex [{marker}]", template, [("OrderId", "3"), ("Carrier", "fedex")]),
        ];

        using var content = new ByteArrayContent(protobuf ? Proto(batch) : Json(batch));
        content.Headers.ContentType = new MediaTypeHeaderValue(protobuf ? "application/x-protobuf" : "application/json");
        using var response = await _client.PostAsync("/v1/logs", content);
        Assert.Equal(200, (int)response.StatusCode);

        // Three records, three rendered texts, one template: they are found by it…
        var shipped = await TestHelpers.WaitForEventsAsync(_client, 3, $"@mt = '{template}'", Patience);
        Assert.Equal(3, shipped.Count);
        Assert.All(shipped, e => Assert.Equal(template, e.GetProperty("@mt").GetString()));
        Assert.Equal(["1:dhl", "2:ups", "3:fedex"],
            shipped.Select(static e => $"{Text(e, "OrderId")}:{Text(e, "Carrier")}").Order(StringComparer.Ordinal));
        Assert.All(shipped, e => Assert.False(e.GetProperty("props").TryGetProperty(Key, out _), "the template is the header's, not a property too"));

        // …and no longer by what any of them rendered to.
        Assert.Empty(await TestHelpers.StreamEventsAsync(_client,
            TestHelpers.EventsUrl(count: 5, filter: $"@mt = 'Order 1 shipped by dhl [{marker}]'")));

        // The one whose template names a carrier it does not have keeps its body, and the attribute.
        var lost = Assert.Single(await TestHelpers.WaitForEventsAsync(_client, 1, $"@mt = '{lostBody}'", Patience));
        Assert.Equal(unfilled, Text(lost, Key));
        Assert.Equal("4", Text(lost, "OrderId"));
        Assert.Empty(await TestHelpers.StreamEventsAsync(_client, TestHelpers.EventsUrl(count: 5, filter: $"@mt = '{unfilled}'")));
    }

    private static string? Text(JsonElement row, string property) => row.GetProperty("props").GetProperty(property).GetString();

    // ── The batch in its two wire forms ─────────────────────────────────────────

    private static ulong Nanos(int i) => (ulong)DateTimeOffset.UtcNow.AddSeconds(-10 + i).ToUnixTimeMilliseconds() * 1_000_000UL;

    private static byte[] Json(Sent[] batch)
    {
        var records = new JsonArray();
        for (int i = 0; i < batch.Length; i++)
        {
            var attributes = new JsonArray([.. batch[i].Attributes.Select(static a => Pair(a.Name, a.Value))]);
            attributes.Add(Pair(Key, batch[i].Template));
            records.Add(new JsonObject
            {
                ["timeUnixNano"]   = Nanos(i).ToString(CultureInfo.InvariantCulture),
                ["severityNumber"] = 9,
                ["body"]           = new JsonObject { ["stringValue"] = batch[i].Body },
                ["attributes"]     = attributes,
            });
        }
        var block = new JsonObject
        {
            ["resource"]  = new JsonObject { ["attributes"] = new JsonArray(Pair("service.name", "shipping")) },
            ["scopeLogs"] = new JsonArray(new JsonObject { ["logRecords"] = records }),
        };
        return Encoding.UTF8.GetBytes(new JsonObject { ["resourceLogs"] = new JsonArray(block) }.ToJsonString());

        static JsonNode Pair(string key, string value) =>
            new JsonObject { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } };
    }

    private static byte[] Proto(Sent[] batch) => Msg(c => Nested(c, 1, Msg(block =>
    {
        Nested(block, 1, Msg(resource => Nested(resource, 1, Pair("service.name", "shipping"))));
        Nested(block, 2, Msg(scope =>
        {
            for (int i = 0; i < batch.Length; i++)
            {
                var (sent, nanos) = (batch[i], Nanos(i));
                Nested(scope, 2, Msg(record =>
                {
                    record.WriteTag(1, WireFormat.WireType.Fixed64); record.WriteFixed64(nanos);
                    record.WriteTag(2, WireFormat.WireType.Varint);  record.WriteEnum(9);
                    Nested(record, 5, Msg(body => { body.WriteTag(1, WireFormat.WireType.LengthDelimited); body.WriteString(sent.Body); }));
                    Nested(record, 6, Pair(Key, sent.Template));   // before the attributes it names, where the JSON form has it after
                    foreach (var (name, value) in sent.Attributes) Nested(record, 6, Pair(name, value));
                }));
            }
        }));
    })));

    private static byte[] Pair(string key, string value) => Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        Nested(c, 2, Msg(v => { v.WriteTag(1, WireFormat.WireType.LengthDelimited); v.WriteString(value); }));
    });

    private static byte[] Msg(Action<CodedOutputStream> body)
    {
        using var ms = new MemoryStream();
        var cos = new CodedOutputStream(ms);
        body(cos);
        cos.Flush();
        return ms.ToArray();
    }

    private static void Nested(CodedOutputStream cos, int field, byte[] child)
    {
        cos.WriteTag(field, WireFormat.WireType.LengthDelimited);
        cos.WriteBytes(ByteString.CopyFrom(child));
    }
}
