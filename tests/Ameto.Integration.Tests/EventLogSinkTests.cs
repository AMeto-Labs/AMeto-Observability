using Ameto.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;

namespace Ameto.Integration.Tests;

/// <summary>
/// The Windows Event Log may refuse an entry, its first above all, which opens the source. The
/// framework's provider lets that out to whoever logged, and a server that logged a warning as it
/// started ended there.
/// </summary>
public sealed class EventLogSinkTests(AmetoWebAppFactory factory) : IClassFixture<AmetoWebAppFactory>
{
    [Fact]
    public void An_entry_the_Event_Log_does_not_take_does_not_reach_who_logged_it()
    {
        var eventLog = new RefusingProvider();
        using (var sink = new EventLogSink(eventLog))
        using (var loggers = LoggerFactory.Create(b => b.AddProvider(sink)))
        {
            var logger = loggers.CreateLogger("start");
            logger.LogWarning("one");
            logger.LogWarning("two");
        }

        Assert.Equal(["one", "two"], eventLog.Offered);   // the second is tried, whatever became of the first
        Assert.True(eventLog.Disposed);
    }

    /// <summary>The server as it is put together.</summary>
    [Fact]
    public void The_server_has_the_Event_Log_behind_the_sink_alone_and_from_Warning_up()
    {
        if (!OperatingSystem.IsWindows()) return;   // there is no Event Log elsewhere

        var providers = factory.Services.GetServices<ILoggerProvider>().ToArray();

        Assert.DoesNotContain(providers, p => p is EventLogLoggerProvider);
        Assert.Equal(1, providers.Count(p => p is EventLogSink));
        var rule = Assert.Single(factory.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules,
                                 r => r.ProviderName == typeof(EventLogSink).FullName);
        Assert.Equal((null, LogLevel.Warning), (rule.CategoryName, rule.LogLevel));
    }

    private sealed class RefusingProvider : ILoggerProvider, ILogger
    {
        public List<string> Offered { get; } = [];
        public bool Disposed { get; private set; }

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() => Disposed = true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Offered.Add(formatter(state, exception));
            throw new InvalidOperationException("no entry is taken");
        }
    }
}
