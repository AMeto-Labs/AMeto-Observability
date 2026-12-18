using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Metrics.Storage;

namespace Ameto.Metrics;

public static class MetricsServiceExtensions
{
    /// <summary>
    /// Registers metric storage, ingestion, and query services.
    /// </summary>
    public static IServiceCollection AddAmetoMetrics(
        this IServiceCollection services,
        string dataDirectory)
    {
        // RegisterForMemoryPressure HERE and not in the constructor: registration is a
        // process-wide effect, so it belongs to the composition that means it, not to every
        // engine a test builds. Until this, the only shedder in the process was the
        // segment-index cache — the RAM pressure loop could flush the LOG tier and drop cached
        // indexes while the metric tier, which is the larger of the two on a metrics-heavy
        // deployment, sat there holding everything it had.
        //
        // The options come out of the container rather than through this method's signature, so
        // `Ameto:Metrics` in config.yml reaches the engine without Program.cs having to know the
        // block exists — ServerOptions is bound from the whole Ameto section and registered as a
        // singleton there. A host that registers no ServerOptions (tests, an embedded use) gets
        // the derived defaults, which is what it would have got anyway.
        //
        // The rewrite gate is the process's ONE instance, whichever of AddAmetoMetrics and
        // AddAmetoTracing registers it first (#125): a metric rewrite chunk and a trace compaction
        // pass are bounded by the same share of the heap and take turns through it.
        services.TryAddSingleton<BackgroundRewriteGate>();
        services.AddSingleton(sp =>
            new MetricStorageEngine(
                Path.Combine(dataDirectory, "metrics"),
                sp.GetRequiredService<ILogger<MetricStorageEngine>>(),
                sp.GetService<ServerOptions>()?.Metrics,
                sp.GetService<TimeProvider>(),
                sp.GetRequiredService<BackgroundRewriteGate>())
            .RegisterForMemoryPressure());

        services.AddSingleton<IMetricIngester>(sp => sp.GetRequiredService<MetricStorageEngine>());
        services.AddSingleton<IMetricQuery>(sp => sp.GetRequiredService<MetricStorageEngine>());
        services.AddSingleton<IMetricCatalog>(sp => sp.GetRequiredService<MetricStorageEngine>());
        services.AddSingleton<IMetricExemplars>(sp => sp.GetRequiredService<MetricStorageEngine>());
        services.AddSingleton<IMetricStats>(sp => sp.GetRequiredService<MetricStorageEngine>());
        services.AddSingleton<IRetentionTarget>(sp => sp.GetRequiredService<MetricStorageEngine>());

        services.AddSingleton<IMetricAggregator, MetricAggregator>();

        services.AddHostedService<MetricStorageHostedService>();

        return services;
    }
}

internal sealed class MetricStorageHostedService : IHostedService, IAsyncDisposable
{
    private readonly MetricStorageEngine _engine;

    public MetricStorageHostedService(MetricStorageEngine engine) => _engine = engine;

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    // Not async, here and in DisposeAsync: an await of the teardown that cannot be set up (out of memory) would end the stop
    // with that error while the teardown still runs, and the host would go on to stop the next service. The teardown's own
    // task is handed to the host instead (SharedTeardown).
    public Task StopAsync(CancellationToken ct) => _engine.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => _engine.DisposeAsync();
}
