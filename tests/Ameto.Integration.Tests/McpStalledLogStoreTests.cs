using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// A log store slower than the preview's time budget: the preview of an event says its read was
/// cut, in the same <c>partial</c> a span's preview answers with, so that <c>found: false</c> is
/// never read as "there is no such event" — whether the read was cut by an exception or ended
/// without a word, as the store's executor ends a read whose token is cancelled.
/// </summary>
public sealed class McpStalledLogStoreTests(McpStalledLogStoreTests.Host host) : IClassFixture<McpStalledLogStoreTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        /// <summary>Short, so a read that waits on the store runs out of it soon.</summary>
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(1) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Registered after the server's own, so the endpoint resolves the stall; behind it is
            // the executor the server would have used.
            builder.ConfigureTestServices(static services =>
            {
                services.AddSingleton<QueryExecutor>();
                services.AddSingleton<IQueryExecutor>(static sp => new StallingLogs(sp.GetRequiredService<QueryExecutor>()));
            });
        }
    }

    /// <summary>
    /// The store as a busy disk makes it, for a read whose filter names <see cref="StalledService"/>:
    /// nothing comes until the caller gives up. Every other read is the store's own.
    /// </summary>
    private sealed class StallingLogs(IQueryExecutor inner) : IQueryExecutor
    {
        public const string StalledService = "stalled-log-store";

        /// <summary>
        /// For a read whose filter names it: a few records of the AI's own calls — which a preview
        /// passes by —, then nothing until the caller gives up, and then the end of the stream
        /// without an exception, as the store's executor ends a read whose token is cancelled
        /// (<c>if (ct.IsCancellationRequested) yield break;</c>).
        /// </summary>
        public const string QuietService = "quiet-log-store";

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) =>
            request.Filter?.Contains(StalledService, StringComparison.Ordinal) == true ? StallAsync(ct)
          : request.Filter?.Contains(QuietService, StringComparison.Ordinal) == true   ? QuietAsync(ct)
          : inner.ExecuteAsync(request, ct);

        private static async IAsyncEnumerable<LogEvent> StallAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }

        private static async IAsyncEnumerable<LogEvent> QuietAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            for (uint i = 1; i <= 3; i++)
                yield return new LogEvent
                {
                    Id              = new EventId(0u, i),
                    Timestamp       = now.AddSeconds(-i),
                    Level           = LogLevel.Information,
                    MessageTemplate = "AI call {Tool} by {Profile}: {Status}",
                    ServiceName     = FilterGuard.AuditService,
                };
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                // Given up on: the stream ends here, as if the day had.
            }
        }
    }

    [Fact]
    public async Task APreviewWhoseTimeRunsOut_SaysItIsPartial()
    {
        var admin = host.CreateClient();

        using var response = await admin.PostAsJsonAsync("/api/mcp/preview", new { filter = $"@service = '{StallingLogs.StalledService}'" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Nothing was read before the time ran out: whether there is such an event is not known.
        Assert.False(body.GetProperty("found").GetBoolean(), body.ToString());
        Assert.True(body.GetProperty("partial").GetBoolean(), body.ToString());
    }

    [Fact]
    public async Task APreviewWhosePageOfTheAIsOwnRecordsTheBudgetEndsWithoutAWord_SaysItIsPartial()
    {
        var admin = host.CreateClient();

        // A page of three records of the AI's calls, short of a whole one, that the deadline ends
        // without an exception: it reads like the last page of the day, and is not.
        using var response = await admin.PostAsJsonAsync("/api/mcp/preview", new { filter = $"@service = '{StallingLogs.QuietService}'" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(body.GetProperty("found").GetBoolean(), body.ToString());
        Assert.True(body.GetProperty("partial").GetBoolean(), body.ToString());
    }
}
