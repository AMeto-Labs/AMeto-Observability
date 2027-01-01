using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>
/// Hosted wrapper that owns the periodic <see cref="AlertEvaluator"/> lifecycle
/// (its eval loop starts in the constructor and stops on disposal).
///
/// <para>It also stops the evaluator ACTING the moment the host begins to stop —
/// <see cref="IHostApplicationLifetime.ApplicationStopping"/> fires before the first hosted
/// service's <c>StopAsync</c>, so before any engine the evaluator reads has begun to close. The
/// registration order in Program.cs already stops this service first; this is what still holds
/// if a host composes the services in another order, or if a second stopper overtakes the first.</para>
/// </summary>
internal sealed class AlertsHostedService : IHostedService, IAsyncDisposable
{
    private readonly AlertEvaluator _evaluator;
    private readonly IHostApplicationLifetime _lifetime;
    private CancellationTokenRegistration _onStopping;

    public AlertsHostedService(AlertEvaluator evaluator, IHostApplicationLifetime lifetime)
    {
        _evaluator = evaluator;
        _lifetime  = lifetime;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _onStopping = _lifetime.ApplicationStopping.Register(
            static s => ((AlertEvaluator)s!).StopEvaluating(), _evaluator);
        return Task.CompletedTask;
    }

    // Not async, here and in DisposeAsync: an await of the teardown that cannot be set up (out of memory) would end the stop
    // with that error while the teardown still runs, and the host would go on to stop the next service. The teardown's own
    // task is handed to the host instead (SharedTeardown).
    public Task StopAsync(CancellationToken ct)
    {
        _onStopping.Dispose();
        return _evaluator.DisposeAsync().AsTask();
    }

    public ValueTask DisposeAsync()
    {
        _onStopping.Dispose();
        return _evaluator.DisposeAsync();
    }
}

/// <summary>
/// DI extension for registering alert services. Must be called after the log/metric/trace
/// query services are registered (the evaluator consumes IQueryExecutor / IMetricAggregator /
/// ITraceStatsProvider) — and AFTER the hosted services that tear those engines down, because
/// hosted services stop in reverse registration order and a closed engine answers the evaluator
/// with an empty result, which reads as a value of 0 and resolves every firing "&gt;" rule.
/// </summary>
public static class AlertsServiceExtensions
{
    /// <param name="options">The <c>Ameto:Alerts</c> settings the evaluator reads; the defaults when null.</param>
    /// <param name="publicUrl">The address people open Ameto at (<see cref="PublicAddress"/>), for the links in notifications; none when null.</param>
    public static IServiceCollection AddAmetoAlerts(
        this IServiceCollection services,
        string dataDirectory,
        AlertEvaluatorOptions? options = null,
        string? publicUrl = null)
    {
        services.AddSingleton(options ?? new AlertEvaluatorOptions());

        services.AddSingleton<AlertRuleStore>(sp =>
            new AlertRuleStore(
                dataDirectory,
                sp.GetRequiredService<Ameto.Core.ISecretProtector>(),
                sp.GetRequiredService<ILogger<AlertRuleStore>>()));

        services.AddSingleton(sp => new AlertDraftStore(dataDirectory, sp.GetRequiredService<ILogger<AlertDraftStore>>()));

        services.AddSingleton<AlertPersistence>(sp =>
            new AlertPersistence(dataDirectory, sp.GetRequiredService<ILogger<AlertPersistence>>()));

        services.AddSingleton(sp => new AlertDispatcher(sp.GetRequiredService<ILogger<AlertDispatcher>>()) { PublicUrl = publicUrl });
        services.AddSingleton<AlertEvaluator>();
        services.AddHostedService<AlertsHostedService>();

        return services;
    }
}
