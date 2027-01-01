using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;

namespace Ameto.Server;

/// <summary>
/// The Windows Event Log as one of the server's logs, and never a reason for the server to end.
///
/// <para>On Windows the host adds the framework's provider by itself, in a console run and as a service.
/// That one opens its source at the first entry, and of what may go wrong then it keeps one exception to
/// itself: the rest comes out of <c>LogWarning</c> at whoever logged, which at the start is the start.
/// Here an entry the system does not take is left out, and the next one is tried again. Every entry is in
/// the file log too (<see cref="FileLoggerProvider"/>).</para>
/// </summary>
[ProviderAlias("EventLog")]
internal sealed class EventLogSink(ILoggerProvider eventLog) : ILoggerProvider, ISupportExternalScope
{
    /// <summary>Puts this in the place of the framework's provider, wherever that was added. Call it after all that add it.</summary>
    [SupportedOSPlatform("windows")]
    public static void Guard(ILoggingBuilder logging)
    {
        var services = logging.Services;
        for (int i = 0; i < services.Count; i++)
            if (services[i].ServiceType == typeof(ILoggerProvider) && services[i].ImplementationType == typeof(EventLogLoggerProvider))
                services[i] = ServiceDescriptor.Singleton<ILoggerProvider>(static sp =>
                    new EventLogSink(new EventLogLoggerProvider(sp.GetRequiredService<IOptions<EventLogSettings>>())));

        // The host's own minimum for the Event Log is set for the type of the framework's provider.
        logging.AddFilter<EventLogSink>(category: null, LogLevel.Warning);
    }

    public ILogger CreateLogger(string categoryName) => new Logger(eventLog.CreateLogger(categoryName));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
        (eventLog as ISupportExternalScope)?.SetScopeProvider(scopeProvider);

    public void Dispose() => eventLog.Dispose();

    private sealed class Logger(ILogger eventLog) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => eventLog.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => eventLog.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            try { eventLog.Log(logLevel, eventId, state, exception, formatter); }
            catch { /* see above */ }
        }
    }
}
