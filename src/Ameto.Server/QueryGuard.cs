using Microsoft.Extensions.Options;
using Ameto.Core;

namespace Ameto.Server;

/// <summary>
/// The two bounds every search runs under: how long it may take, and how many may run at
/// once.
///
/// <para>Neither existed. A filter that matches nothing over an unbounded window walks the
/// whole catalog, and it did so for as long as it took — the request outliving the browser
/// tab that started it, because nothing on the server was watching the clock. And since a
/// search memory-maps segments and decompresses blocks in parallel, a few dashboards
/// refreshing together were enough to take the machine, with every one of them getting
/// slower rather than any one of them being told to come back later.</para>
///
/// <para>A refused query is a 503 with <c>Retry-After</c>, which is a much better answer
/// than a queue that never drains.</para>
/// </summary>
internal sealed class QueryGuard
{
    /// <summary>
    /// The longest pause between two tries at a slot: under one tick of the Windows timer (15.6 ms),
    /// which rounds a pause up to a whole tick. The log engine's owner polls use the same figure.
    /// </summary>
    internal const int QueuePollMaxMs = 8;

    private readonly SemaphoreSlim? _slots;

    /// <summary>The share of <see cref="_slots"/> that counts under a filter may hold at once; see <see cref="TryEnterCountNow"/>.</summary>
    private readonly SemaphoreSlim? _countSlots;

    /// <summary>
    /// How many exports are found and sent at once. An export gives its search slot back before it is
    /// sent, so that a slow download holds no search up, and the slots no longer bound how many
    /// selections are in memory: this does, and never by more than there are slots (<see cref="Limit"/>).
    /// </summary>
    internal const int MaxExports = 4;

    private int _exports;

    /// <summary>How many queries may run at once; <see cref="int.MaxValue"/> where there is no limit.</summary>
    internal int Limit { get; }

    public TimeSpan Timeout   { get; }
    public TimeSpan QueueWait { get; }

    public QueryGuard(IOptions<ServerOptions> options)
    {
        var q     = options.Value.Query;
        Timeout   = q.Timeout;
        QueueWait = q.QueueWait > TimeSpan.Zero ? q.QueueWait : TimeSpan.FromSeconds(5);

        int limit = q.MaxConcurrent switch
        {
            0   => Math.Clamp(ProcessLimits.ProcessorCount, 2, 16),
            < 0 => 0,                       // explicitly unlimited
            _   => q.MaxConcurrent,
        };
        _slots = limit > 0 ? new SemaphoreSlim(limit, limit) : null;
        Limit  = limit > 0 ? limit : int.MaxValue;

        // Half of the slots, and at least one: with a single slot a count and a search take turns.
        int counts  = Math.Max(1, limit / 2);
        _countSlots = limit > 0 ? new SemaphoreSlim(counts, counts) : null;
    }

    /// <summary>
    /// Waits (briefly) for a slot. Null means the server is saturated and the caller should
    /// refuse the request; otherwise dispose the lease when the query is finished.
    ///
    /// <para><b>A try, then timed pauses — never <see cref="SemaphoreSlim.WaitAsync(TimeSpan, CancellationToken)"/>.</b>
    /// Under contention <c>WaitAsync</c> enqueues the waiter and only then allocates (the task, the
    /// cancellation registration, the timer); an <see cref="OutOfMemoryException"/> there — a 512 MB
    /// stand under load — left a waiter in the queue that the next <see cref="Lease.Dispose"/>
    /// handed the slot to, and nobody took it: one of the 2–16 slots was gone until a restart, and
    /// once they all were, every query was refused as overload (#137; the log engine's cc46791).
    /// Nothing stands in the semaphore's queue here: a slot is taken in this frame with
    /// <see cref="SemaphoreSlim.Wait(int)"/> or not at all, and a pause that cannot be set up costs
    /// the request that asked, never a slot. The price: a freed slot is seen up to one pause late
    /// (8 ms nominal, one 15.6 ms timer tick on Windows) and the queue is no longer first come,
    /// first served — a request waiting long can be passed by a newer one until its
    /// <see cref="QueueWait"/> is up, which is what the log engine's waits accepted too.</para>
    ///
    /// <para><b>A wait whose caller is gone takes no slot for good</b> (the inflate gate's <c>Claim</c>,
    /// round-6 review R5-M12). The caller's await of a pending wait can throw — its state machine's box
    /// at its first real suspension, which the guard's await is for most endpoints, or the registration
    /// of its continuation, out of memory — and the wait then went on to take the next freed slot for
    /// nobody: one of the 2–16 slots, gone until a restart, the harm above in a smaller window. A wait
    /// that begins hands its caller a <see cref="Claim"/> through <paramref name="claim"/>; the caller
    /// abandons it when its await throws, the wait grants it as it takes a slot, and whichever of the
    /// two comes second gives the slot back. Null when no wait began: the slot was free, or there is no
    /// limit. The uncontended path allocates nothing.</para>
    /// </summary>
    public ValueTask<Lease?> TryEnterAsync(CancellationToken ct, out Claim? claim) => TryEnterAsync(QueueWait, ct, out claim);

    /// <summary>
    /// <see cref="TryEnterAsync(CancellationToken, out Claim?)"/> with a wait of the caller's own:
    /// <see cref="QueueWait"/> is what a person at a page will sit through; a background client that
    /// keeps nobody waiting — the alert evaluator's check cycle — may wait longer than that before it
    /// gives up its turn.
    /// </summary>
    /// <param name="wait">How long to wait for a slot; zero or less waits <see cref="QueueWait"/>.</param>
    public ValueTask<Lease?> TryEnterAsync(TimeSpan wait, CancellationToken ct, out Claim? claim)
    {
        claim = null;
        _onEnteringForTest?.Invoke();
        if (_slots is null) return new(new Lease(null));
        if (_slots.Wait(0)) return new(new Lease(_slots));
        claim = new Claim(_slots);   // before the wait begins: one that cannot be made throws here, with nothing pending
        return WaitForSlotAsync(claim, wait > TimeSpan.Zero ? wait : QueueWait, ct);
    }

    /// <summary>
    /// One try, without waiting, at a slot for a COUNT under a filter (the chart above the log list):
    /// true with the lease to dispose, false when the caller should pause and try again, or refuse.
    ///
    /// <para><b>Counts hold at most half of the slots.</b> The Logs page starts a count beside every
    /// search, and a count reads the whole window where the search stops at its first page, so it
    /// holds its slot for up to the whole <see cref="Timeout"/>. Without a bound of their own, a few
    /// open tabs' counts were enough to hold every slot, and the searches they were started for got
    /// the 503. A count therefore takes two things, one of the count slots and one of the search
    /// slots, both here in one frame or neither: the half that counts cannot hold is always left to
    /// the searches, the tails, the alert checks and the assistants.</para>
    ///
    /// <para><b>No waiting here</b>: a wait is the caller's own loop of this try and a pause, in its
    /// own frame, so nothing detached from a request can take a slot for a caller that is gone —
    /// what <see cref="Claim"/> has to mend for <see cref="TryEnterAsync(CancellationToken, out Claim?)"/>.
    /// Allocates nothing.</para>
    /// </summary>
    public bool TryEnterCountNow(out Lease lease)
    {
        _onEnteringForTest?.Invoke();
        if (_slots is null) { lease = new Lease(null); return true; }
        if (_countSlots!.Wait(0))
        {
            if (_slots.Wait(0)) { lease = new Lease(_slots, _countSlots); return true; }
            _countSlots.Release();   // no search slot: the count slot is not held while waiting for one
        }
        lease = default;
        return false;
    }

    /// <summary>
    /// One try at a place for an export (<see cref="MaxExports"/>): true for a caller that owes one
    /// <see cref="LeaveExport"/>, false for one to refuse, which owes nothing.
    /// </summary>
    internal bool TryEnterExport()
    {
        if (Interlocked.Increment(ref _exports) <= Math.Min(MaxExports, Limit)) return true;
        Interlocked.Decrement(ref _exports);
        return false;
    }

    /// <summary>Gives back the place <see cref="TryEnterExport"/> gave.</summary>
    internal void LeaveExport() => Interlocked.Decrement(ref _exports);

    private async ValueTask<Lease?> WaitForSlotAsync(Claim claim, TimeSpan wait, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        for (int pause = 1; ; pause = Math.Min(2 * pause, QueuePollMaxMs))
        {
            _beforeQueuePollForTest?.Invoke();
            long left = deadline - Environment.TickCount64;
            if (left <= 0) return null;
            await Task.Delay((int)Math.Min(pause, left), ct).ConfigureAwait(false);
            if (_slots!.Wait(0)) return claim.Grant() ? new Lease(_slots) : null;
        }
    }

    /// <summary>
    /// Who gives back the slot of a wait whose caller may not be there to take it (the inflate gate's
    /// <c>Claim</c>): the wait marks the claim granted as it takes a slot, a caller whose await threw marks
    /// it abandoned, and whichever comes second gives the slot back. Nothing waits for anything. One per
    /// contended wait, never on the uncontended path.
    /// </summary>
    internal sealed class Claim(SemaphoreSlim slots)
    {
        private const int Waiting = 0, Granted = 1, Abandoned = 2;
        private int _state;

        /// <summary>The wait took a slot: true when its caller is still there to hold it; false when the caller abandoned the claim first, and the slot went back here.</summary>
        internal bool Grant()
        {
            if (Interlocked.CompareExchange(ref _state, Granted, Waiting) == Waiting) return true;
            slots.Release();
            return false;
        }

        /// <summary>
        /// Said by a caller whose await threw, however it threw: it will never take the answer. A slot the
        /// wait has already taken goes back now; one it takes later goes back as it is taken
        /// (<see cref="Grant"/>). A wait that ended without a slot — null, cancelled, out of memory — owes
        /// none. Once: a second call gives nothing back. Allocates nothing and never throws.
        /// </summary>
        public void Abandon()
        {
            if (Interlocked.CompareExchange(ref _state, Abandoned, Waiting) == Granted
                && Interlocked.CompareExchange(ref _state, Abandoned, Granted) == Granted)
                slots.Release();
        }
    }

    /// <summary>
    /// A cancellation token that is also cancelled when the budget runs out. The caller
    /// must tell the two cases apart — a cancelled REQUEST is a client walking away and
    /// needs no message; an expired budget is something the client has to be told.
    /// </summary>
    public QueryDeadline StartDeadline(CancellationToken requestAborted)
        => new(requestAborted, Timeout);

    /// <summary>
    /// Test seam: called by every <see cref="TryEnterAsync"/> before it waits for a slot, and by
    /// every <see cref="TryEnterCountNow"/> — the instant a request is past everything it checked
    /// before queueing. Null in production.
    /// </summary>
    internal Action? _onEnteringForTest;

    /// <summary>
    /// Test seam: called before each pause of a contended <see cref="TryEnterAsync"/>; throwing from
    /// it is a pause that could not be set up (out of memory), the failure that used to cost a slot.
    /// Null in production.
    /// </summary>
    internal Action? _beforeQueuePollForTest;

    /// <summary>A search slot, and for a count under a filter its count slot with it; disposed once.</summary>
    internal readonly struct Lease(SemaphoreSlim? slots, SemaphoreSlim? countSlots = null) : IDisposable
    {
        public void Dispose()
        {
            slots?.Release();
            countSlots?.Release();
        }
    }
}

/// <summary>
/// Links the request's cancellation with the query budget; see <see cref="TimedOut"/>.
///
/// <para>One instance serves ONE query, or — for a caller that runs many bounded queries
/// on one request, the live tail — many in turn: <see cref="TryRearm"/> re-arms the same
/// linked source and timer for the next poll instead of building a new linked source, a
/// registration on the request token and a timer per poll, and <see cref="Disarm"/>
/// stops the clock between polls so the budget is per poll, not per connection.</para>
/// </summary>
internal sealed class QueryDeadline : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken       _requestAborted;
    private readonly TimeSpan                _budget;
    private bool                             _rearmRefused;

    public QueryDeadline(CancellationToken requestAborted, TimeSpan budget)
    {
        _requestAborted = requestAborted;
        _budget         = budget;
        _cts            = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        if (budget > TimeSpan.Zero) _cts.CancelAfter(budget);
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// True when the budget ended the query rather than the client disconnecting: the source
    /// is cancelled, or a <see cref="TryRearm"/> was refused, while the request is not.
    ///
    /// <para>The refused re-arm has to count on its own. <c>TryReset</c> also refuses a
    /// source whose budget timer has been QUEUED to fire but whose callback has not run yet
    /// (a poll that ended right at its budget, a starved pool): <see cref="Token"/> is not
    /// cancelled at that instant, but it will be, and nothing but the budget and the request
    /// cancels this source. Reading the token alone there answered "not a timeout", and the
    /// live tail ended without the frame that says why.</para>
    ///
    /// <para>The request is read LAST, so a disconnect that cancels the source between the
    /// two reads is still seen as a disconnect.</para>
    /// </summary>
    public bool TimedOut =>
        (_rearmRefused || _cts.IsCancellationRequested) && !_requestAborted.IsCancellationRequested;

    /// <summary>
    /// Stops the budget clock once a query has finished. Without it the timer started for
    /// one poll would keep running while the tail is parked waiting for a write, and fire
    /// into the next poll — or into nothing, cancelling a source the next
    /// <see cref="TryRearm"/> then finds unusable.
    /// </summary>
    public void Disarm()
    {
        if (_budget > TimeSpan.Zero) _cts.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Readies the same source for the next query: drops the previous query's
    /// registrations and starts a fresh budget. False when it cannot be: the request went
    /// away, or the previous budget ran out before <see cref="Disarm"/> stopped it — whether
    /// its timer has already cancelled the source or is only queued to (the source is then
    /// NOT cancelled yet: <c>TryReset</c> refuses any source whose timer was ever queued).
    /// The caller must stop, as it would have on a fresh deadline cancelled at birth, and ask
    /// <see cref="TimedOut"/> which of the two it was; a refusal while the request is still
    /// live reads as a timeout.
    /// </summary>
    public bool TryRearm()
    {
        if (!_cts.TryReset())
        {
            _rearmRefused = true;   // for good: a cancelled source, or a queued timer, stays that way
            return false;
        }
        if (_budget > TimeSpan.Zero) _cts.CancelAfter(_budget);
        return true;
    }

    public void Dispose() => _cts.Dispose();
}
