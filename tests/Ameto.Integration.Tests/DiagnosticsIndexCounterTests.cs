using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>indexMalformedExceptionPayloads</c> of <c>/api/diagnostics</c> is the figure the server's
/// own index builders count into, read through the whole server: a row whose exception map the
/// index cannot read is written by the engine, flushed, and the endpoint says one. The wiring
/// and the builder are held to it where they are made (<c>ServerIndexWiringTests</c>); this is
/// the last step, the endpoint reading that figure and not another.
/// </summary>
public sealed class DiagnosticsIndexCounterTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    private readonly HttpClient         _client;

    public DiagnosticsIndexCounterTests(AmetoWebAppFactory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    [Fact]
    public async Task A_row_the_index_could_not_read_the_exception_of_is_counted_where_an_operator_reads()
    {
        Assert.Equal(0, await CountedAsync());

        // An exception map whose type is a number: an exception to a scan, unreadable to the
        // index. Ingestion would not let it in, so the engine is written to directly — as a
        // segment written by another build of the server would bring it to a merge.
        var x  = new ArrayBufferWriter<byte>(32);
        var xw = new MessagePackWriter(x);
        xw.WriteMapHeader(2);
        xw.Write("type"); xw.Write(42L);
        xw.Write("msg");  xw.Write("m");
        xw.Flush();

        var    engine       = _factory.Services.GetRequiredService<StorageEngine>();
        long   baseTicks    = DateTimeOffset.UtcNow.UtcTicks - TimeSpan.TicksPerMinute;
        byte[] noProperties = [0x80];
        for (int i = 0; i < 3; i++)
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("Settlement failed"),
            }, noProperties, exception: i == 1 ? x.WrittenSpan : default));
        await engine.FlushHotTierAsync();

        Assert.Equal(1, await CountedAsync());
    }

    private async Task<long> CountedAsync()
    {
        var response = await _client.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("indexMalformedExceptionPayloads").GetInt64();
    }
}
