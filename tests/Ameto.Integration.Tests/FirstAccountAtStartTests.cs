using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ameto.Integration.Tests;

/// <summary>
/// What the log says of admin's password once the server is up, with no request made to it: the
/// installers and the documentation send the operator there to sign in for the first time.
/// </summary>
public sealed class FirstAccountAtStartTests
{
    [Theory]
    [InlineData(null,             "Seeded the initial 'admin' account with a RANDOM password: ")]
    [InlineData("chosen-by-them", "Seeded the initial 'admin' account from Ameto:Auth:AdminPassword.")]
    public async Task A_new_server_says_where_the_password_comes_from_before_anyone_asks(string? configured, string said)
    {
        await using var factory = new LoggedFactory(configured);
        _ = factory.Server;   // starts the host; a client would seed an API key, and the accounts with it

        string line = Assert.Single(factory.Lines, static l => l.Contains("'admin' account", StringComparison.Ordinal));
        Assert.StartsWith(said, line, StringComparison.Ordinal);
        if (configured is not null) Assert.DoesNotContain(configured, line, StringComparison.Ordinal);
    }

    private sealed class LoggedFactory(string? adminPassword) : AmetoWebAppFactory, ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public string[] Lines => [.. _lines];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (adminPassword is not null) builder.UseSetting("Ameto:Auth:AdminPassword", adminPassword);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(this));
        }

        ILogger ILoggerProvider.CreateLogger(string categoryName) => this;
        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(formatter(state, exception));
    }
}
