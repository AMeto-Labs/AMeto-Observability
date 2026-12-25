using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;

namespace Ameto.Query;

public static class QueryServiceExtensions
{
    /// <summary>
    /// Registers query services. The executor reads the segments AddAmetoStorage registers.
    /// </summary>
    public static IServiceCollection AddAmetoQuery(this IServiceCollection services)
    {
        services.AddSingleton<IQueryExecutor, QueryExecutor>();
        // The storage layer's way to the veil of a deletion by a filter (see StorageEngine.Deletions).
        services.AddSingleton<IEventVeilCompiler, FilterVeilCompiler>();
        return services;
    }
}
