using System.Runtime.CompilerServices;

namespace Ameto.Core;

/// <summary>
/// One teardown, however many callers dispose of its owner: the first call runs it, every later one waits for it to
/// end, and does not hear how it ended. A host stops on two chains at once and the container disposes each singleton
/// besides, so a later caller that returned on the exchange let the process exit — or the next disposal free native
/// memory — under a teardown still at work.
///
/// <para>NOT AN ASYNC METHOD, and that is what it is for (#178, item 1). The owners each had one —
/// <c>try { await the teardown; } finally { complete what later callers await; }</c> — and an async method's finally is
/// skipped when the await inside it cannot be set up (<see cref="OwnerAsync"/>'s remarks): out of memory there, the first
/// caller got the exception, the teardown ran on to its end, and every later caller waited for good. Nothing is awaited
/// in <see cref="Run"/>, its finally is an ordinary one, and both callers are handed the teardown's own task.</para>
/// </summary>
internal sealed class SharedTeardown
{
    private readonly TaskCompletionSource<Task> _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Runs <paramref name="teardown"/> if <paramref name="disposed"/> — the owner's own field, 0 = live, 1 = disposed,
    /// which the owner reads elsewhere — was still 0, and waits for the one that runs otherwise.
    /// </summary>
    public ValueTask Run(ref int disposed, Func<Task> teardown)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return new ValueTask(EndedAsync());

        Task? begun = null;
        try { return new ValueTask(begun = teardown()); }
        // A teardown with no task to hand over threw out of its own start: ended, for whoever waits.
        finally { _begun.TrySetResult(begun ?? Task.CompletedTask); }
    }

    /// <summary>
    /// A later caller's wait: for the teardown to have begun, then for it to end. On the owner builder, and each wait polled
    /// for when it cannot be set up, as the teardowns' own are: on the default builder a box that could not be made handed
    /// the caller an out of memory at once, and it returned with the teardown still at work — the host then stopped the next
    /// service under it (the summary's two chains).
    /// </summary>
    [AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task EndedAsync()
    {
        Task<Task> begun = _begun.Task;   // never faults: Run only ever gives it a result
        try { await begun.ConfigureAwait(false); }
        catch (Exception) { Poll(begun); }

        Task teardown = begun.Result;
        try { await teardown.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        catch (Exception) { Poll(teardown); }
    }

    /// <summary>
    /// Waits for a task whose awaited wait could not be set up — out of memory, past the owner builders' tries — on this
    /// thread, in pauses that allocate nothing, until it has ended or <paramref name="budget"/> is spent. Whether it ended.
    /// </summary>
    public static bool Poll(Task task, CancellationToken budget = default)
    {
        while (!task.IsCompleted && !budget.IsCancellationRequested) Thread.Sleep(10);
        return task.IsCompleted;
    }
}
