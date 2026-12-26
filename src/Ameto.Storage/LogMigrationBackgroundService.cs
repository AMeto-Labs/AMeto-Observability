using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ameto.Storage;

/// <summary>
/// Writes the log files of an older segment format again in the format this build reads, one at a
/// time, so that their events are served (<see cref="StorageEngine.MigrateOldFormatOnceAsync(Func{bool}?, CancellationToken)"/>).
///
/// <para>Unhurried on purpose: one file per pass, and after a file a rest as long as the file took,
/// so the work takes at most half of one thread and of the disk over any stretch. A pass that was
/// put off — the server is busy with its own events, short of memory, or over its storage limit —
/// looks again a little later; with nothing left to write a look every few minutes is what is left,
/// and that is one listing of a directory.</para>
///
/// <para>With <c>Ameto:LogMigration:Enabled</c> off the passes still run, and write nothing: they
/// put away the old files whose events are served already, which is not a migration but the end
/// of one (see <see cref="StorageEngine"/>'s note on twins).</para>
///
/// <para>Guarded like the engine's own loops: a failed pass costs that pass, never the service, and
/// never stops the host.</para>
/// </summary>
public sealed class LogMigrationBackgroundService : BackgroundService
{
    private readonly StorageEngine                          _storage;
    private readonly StorageLimitStore                      _limit;
    private readonly ILogger<LogMigrationBackgroundService> _logger;

    /// <summary>After the catalog is loaded and before the first pass: a start has its own work first.</summary>
    internal TimeSpan FirstPassDelay = TimeSpan.FromSeconds(30);

    /// <summary>The shortest and the longest rest after a file; between them, as long as the file took.</summary>
    internal TimeSpan LeastRest = TimeSpan.FromSeconds(1), MostRest = TimeSpan.FromSeconds(30);

    /// <summary>After a pass that was put off.</summary>
    internal TimeSpan PutOff = TimeSpan.FromSeconds(15);

    /// <summary>After a pass that found nothing to write, and after one that failed.</summary>
    internal TimeSpan Idle = TimeSpan.FromMinutes(5);

    /// <summary>How many passes have run to their end (tests).</summary>
    internal int Passes => Volatile.Read(ref _passes);
    private int _passes;

    public LogMigrationBackgroundService(
        StorageEngine storage, StorageLimitStore limit, ILogger<LogMigrationBackgroundService> logger)
    {
        _storage = storage;
        _limit   = limit;
        _logger  = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _storage.CatalogLoaded.WaitAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // A faulted scan has ended, and the engine says why; a pass after it starts no file
            // (it asks whether the scan ran to its end).
        }

        try { await Task.Delay(FirstPassDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        Func<bool> limitPassed = () => _storage.StorageLimitIsPassed(_limit.Get());
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan rest;
            try
            {
                long began = Stopwatch.GetTimestamp();
                var  pass  = await _storage.MigrateOldFormatOnceAsync(limitPassed, stoppingToken);
                Interlocked.Increment(ref _passes);

                rest = RestAfter(pass, Stopwatch.GetElapsedTime(began), _storage.OldFormatMigration.Enabled);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                try { _logger.LogError(ex, "The log migration pass failed"); }
                catch (Exception) { /* the line is lost; the service is not */ }
                rest = Idle;
            }

            try { await Task.Delay(rest, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>How long the service rests after <paramref name="pass"/>, which took <paramref name="took"/>.</summary>
    internal TimeSpan RestAfter(in OldFormatMigrationPass pass, TimeSpan took, bool enabled) => pass switch
    {
        { Migrated: > 0 } => Clamp(took),
        { PutOff: true }  => PutOff,
        // Turned off, the files that wait are waited for by nobody: what is left is to put away the
        // ones whose events are served already, and a look every few minutes does that.
        _ when !enabled   => Idle,
        // A file that turned out a copy, gone, or not one to write: the next is looked for at once.
        { Waiting: > 0 }  => LeastRest,
        _                 => Idle,
    };

    private TimeSpan Clamp(TimeSpan took) => took < LeastRest ? LeastRest : took > MostRest ? MostRest : took;
}
