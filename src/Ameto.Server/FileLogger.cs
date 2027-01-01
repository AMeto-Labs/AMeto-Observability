using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Ameto.Server;

/// <summary>
/// Minimal rolling-file logger provider — no external logging dependency.
///
/// <para>WHY THIS EXISTS: running as a Windows Service there is no console, and
/// <c>AddWindowsService</c> routes host logs to the Windows Event Log, whose provider
/// applies its OWN default minimum of <see cref="LogLevel.Warning"/> regardless of
/// <c>builder.Logging.SetMinimumLevel(Information)</c>. Every Information-level
/// diagnostic — the 30-second <c>MEM ws=… gc_heap=… hot_tier=…</c> attribution line,
/// "Flushed segment", "Merged N small segments", the startup flush budgets — was
/// therefore written nowhere at all on the one deployment target that cannot show a
/// console. Raising the Event Log filter instead would spam a shared, size-capped
/// system log, so the server gets its own file.</para>
///
/// Writes are serialised through a single background drain so request threads never
/// block on disk. Files roll daily and old ones are pruned by count.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string                        _dir;
    private readonly LogLevel                      _min;
    private readonly int                           _retainDays;
    private readonly BlockingCollection<string>    _queue = new(boundedCapacity: 8192);
    private readonly Task                          _drain;
    private readonly CancellationTokenSource       _cts   = new();

    private StreamWriter? _writer;
    private DateOnly      _openFor;

    /// <summary>
    /// Set first thing in <see cref="Dispose"/>, so <see cref="Enqueue"/> drops a late line without
    /// touching <see cref="_queue"/>, which Dispose may already have disposed: every member of a
    /// disposed <see cref="BlockingCollection{T}"/> throws, and MEL hands that throw back to the
    /// caller that logged.
    /// </summary>
    private volatile bool _disposed;

    public FileLoggerProvider(string directory, LogLevel minimumLevel, int retainDays = 7)
    {
        _dir        = directory;
        _min        = minimumLevel;
        _retainDays = Math.Max(1, retainDays);
        Directory.CreateDirectory(_dir);
        _drain = Task.Run(DrainAsync);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>Test-facing: the drain, which leaves the queue only once <see cref="Dispose"/> completes adding.</summary>
    internal Task Drain => _drain;

    internal bool IsEnabled(LogLevel level) => level >= _min && level != LogLevel.None;

    /// <summary>Hands a formatted line to the drain. Drops rather than blocks when the
    /// queue is saturated — losing a log line must never stall ingest — and drops, never throws,
    /// once the provider is disposed.</summary>
    internal void Enqueue(string line)
    {
        // Not _queue.IsAddingCompleted: that is a member of the queue too, and throws
        // ObjectDisposedException once Dispose has disposed it. A late line — a flush left running
        // past the host's shutdown budget logging "Flushed segment" — then threw out of the
        // caller's LogInformation, skipping whatever the caller did next (the WAL delete and the
        // tier retire, in that case).
        if (_disposed) return;
        try { _queue.TryAdd(line); }
        // Read _disposed as false, then lost the race to Dispose: InvalidOperationException once
        // adding is completed, ObjectDisposedException (which derives from it) once disposed.
        catch (InvalidOperationException) { }
    }

    private async Task DrainAsync()
    {
        try
        {
            foreach (var line in _queue.GetConsumingEnumerable(_cts.Token))
            {
                try
                {
                    var today = DateOnly.FromDateTime(DateTime.Now);
                    if (_writer is null || today != _openFor) Roll(today);
                    await _writer!.WriteLineAsync(line).ConfigureAwait(false);
                }
                catch { /* a broken log file must not take the server down */ }
            }
        }
        catch (OperationCanceledException) { }
        // Also covers ObjectDisposedException (it derives from InvalidOperationException).
        // Dispose no longer cancels or disposes anything while this loop is live, so that
        // race is gone and this is defence in depth rather than the load-bearing handler
        // it briefly was.
        catch (InvalidOperationException)  { /* collection completed or disposed */ }
        finally
        {
            // Dispose alone: it flushes, and its own finally closes the stream even when that flush
            // throws, where a Flush before it left the file open on a throw (#138 item 8).
            try { _writer?.Dispose(); } catch { }
        }
    }

    private void Roll(DateOnly day)
    {
        try { _writer?.Dispose(); } catch { }
        // Never in the culture of the system: its year may be 2570, and Prune reads the name back.
        var path = Path.Combine(_dir, string.Create(CultureInfo.InvariantCulture, $"ameto-{day:yyyyMMdd}.log"));
        _writer  = new StreamWriter(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            Encoding.UTF8) { AutoFlush = true };
        _openFor = day;
        Prune();
    }

    /// <summary>
    /// Drops files older than <c>FileRetainDays</c>, judged by the DATE IN THE FILE NAME.
    /// Not by count (a gap in uptime leaves fewer files than days, and the option is
    /// named for days) and not by <c>LastWriteTime</c> (restoring a data volume or a
    /// backup restamps files whose content is genuinely old).
    /// </summary>
    private void Prune()
    {
        try
        {
            // retainDays == 1 means "today only", so the oldest day we keep is
            // today - (retainDays - 1).
            var cutoff = DateTime.Now.Date.AddDays(-(_retainDays - 1));

            foreach (var f in new DirectoryInfo(_dir).GetFiles("ameto-*.log"))
            {
                var stamp = Path.GetFileNameWithoutExtension(f.Name).AsSpan("ameto-".Length);
                if (!DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture,
                                            DateTimeStyles.None, out var day))
                    continue;                       // not one of ours — leave it alone
                if (day < cutoff)
                    try { f.Delete(); } catch { /* locked — next roll retries */ }
            }
        }
        catch { /* best-effort */ }
    }

    public void Dispose()
    {
        // Before anything below can dispose the queue. A line logged from here on is dropped, as it
        // would be once CompleteAdding runs anyway.
        _disposed = true;

        // CompleteAdding is what ends the drain's GetConsumingEnumerable, so on a healthy
        // shutdown the wait below returns once the backlog is on disk and the drain's
        // finally has flushed the writer.
        try { _queue.CompleteAdding(); } catch { }

        bool drained;
        try     { drained = _drain.Wait(TimeSpan.FromSeconds(5)); }
        catch   { drained = true; }   // faulted — it is no longer reading the queue

        // Tear down ONLY when the drain has actually finished. All three of these kill a
        // still-running drain, not just the Dispose calls: the enumeration is
        // GetConsumingEnumerable(_cts.Token), so Cancel ends it at the next MoveNext just
        // as surely as disposing the collection would — the backlog is dropped either way,
        // and that backlog is exactly the shutdown diagnostics worth keeping. Disposing the
        // CTS out from under a live waiter is separately unsafe: GetConsumingEnumerable
        // waits on the token's handle.
        //
        // If the drain is still going (a slow or full disk), leave everything alone.
        // CompleteAdding has already been called, so it ends by itself once the queue
        // empties and its finally flushes the writer. It runs on a thread-pool thread and
        // will not hold up process exit; leaking a CTS and a BlockingCollection on the way
        // out costs nothing next to losing the last lines written before shutdown.
        if (drained)
        {
            _cts.Cancel();
            _cts.Dispose();
            _queue.Dispose();
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => owner.IsEnabled(level);

        public void Log<TState>(
            LogLevel level, EventId eventId, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter)
        {
            if (!owner.IsEnabled(level)) return;

            var sb = new StringBuilder(160);
            // Invariant: some cultures write 10.05.07, and the installers compare this time with theirs.
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
              .Append(" [").Append(Short(level)).Append("] ")
              .Append(category).Append(": ")
              .Append(formatter(state, ex));
            if (ex is not null) sb.Append(Environment.NewLine).Append(ex);

            owner.Enqueue(sb.ToString());
        }

        private static string Short(LogLevel l) => l switch
        {
            LogLevel.Trace       => "TRC",
            LogLevel.Debug       => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning     => "WRN",
            LogLevel.Error       => "ERR",
            LogLevel.Critical    => "CRT",
            _                    => "???",
        };
    }
}
