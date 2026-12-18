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
        return services;
    }
}
