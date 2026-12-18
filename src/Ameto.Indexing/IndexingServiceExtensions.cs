using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Indexing;

public static class IndexingServiceExtensions
{
    /// <summary>
    /// Registers indexing services and wires the index builder delegate into StorageEngine.
    /// Must be called AFTER <c>AddAmetoStorage</c>.
    /// </summary>
    public static IServiceCollection AddAmetoIndexing(this IServiceCollection services)
    {
        // Wire the index-building callback into StorageEngine without a circular project reference.
        services.AddSingleton<IndexingWiring>();
        services.AddHostedService<IndexingWiring>(sp => sp.GetRequiredService<IndexingWiring>());

        return services;
    }
}

/// <summary>
/// Hosted service that runs at startup and sets <see cref="StorageEngine.IndexSinkFactory"/>,
/// so that every index group a flush or a merge writes gets its page index.
/// </summary>
public sealed class IndexingWiring : Microsoft.Extensions.Hosting.IHostedService
{
    private readonly StorageEngine  _storage;
    private readonly IndexingOptions _opts;
    private readonly Microsoft.Extensions.Logging.ILogger<IndexingWiring> _log;

    public IndexingWiring(StorageEngine storage, IOptions<ServerOptions> options,
                          Microsoft.Extensions.Logging.ILogger<IndexingWiring> log)
    {
        _storage = storage;
        _opts    = options.Value.Indexing;
        _log     = log;
    }

    /// <summary>What every builder this process makes counts into — see <see cref="IndexCounters"/>.</summary>
    public IndexCounters Counters { get; } = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The query side reads the same option (QueryExecutor) and compiles every filter for an
        // index flattened this deep. A group's section records the depth it was built with, so a
        // group written under another setting is asked at its own where that is shallower.
        int maxDepth = _opts.MaxPropertyFlattenDepth;
        var counters = Counters;
        var log      = _log;
        // A FRESH builder per index group. It sizes each page's filters from what the page held,
        // and holds one page's worth of terms while it works (PageIndexBuilder), so the writer's
        // forecast of the group — both arguments — is of no use to it.
        _storage.IndexSinkFactory = (_, _) => new PageIndexBuilder(maxDepth, PageIndexOptions.Default, log, counters);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
