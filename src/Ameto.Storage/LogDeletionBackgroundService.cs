using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ameto.Storage;

/// <summary>
/// Writes again the files the deletions of log events hold (<see cref="StorageEngine.RunDeletionsOnceAsync"/>):
/// at once when one begins, and every minute for what a pass left — a file a merge kept, a server
/// that stopped half way.
/// </summary>
public sealed class LogDeletionBackgroundService(StorageEngine storage, ILogger<LogDeletionBackgroundService> logger) : BackgroundService
{
    internal TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await storage.DeletionBegun.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);
                try
                {
                    var pass = await storage.RunDeletionsOnceAsync(stoppingToken).ConfigureAwait(false);
                    if (pass.RewrittenFiles > 0 || pass.LeftFiles > 0 || pass.Finished > 0)
                        logger.LogInformation(
                            "Deletions of log events: {Files} file(s) written again without {Events} event(s), {Left} left as they are, " +
                            "{PutOff} put off, {Finished} deletion(s) finished",
                            pass.RewrittenFiles, pass.RemovedEvents, pass.LeftFiles, pass.PutOffFiles, pass.Finished);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // The next minute tries again: what a deletion hides stays hidden meanwhile.
                    logger.LogError(ex, "Deletions of log events: a pass failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutting down */ }
    }
}
