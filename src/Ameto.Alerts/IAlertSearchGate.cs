namespace Ameto.Alerts;

/// <summary>
/// The server's search limits, as the alert evaluator sees them: the slots every search on the
/// server shares, and the time one search may take. Implemented by the host over its
/// <c>QueryGuard</c>, so a rule's read of the log store queues with the Logs page's searches
/// rather than beside them. Absent (a host or a test that registers none) means no limit.
/// </summary>
public interface IAlertSearchGate
{
    /// <summary>The longest a search may run; zero for no limit.</summary>
    TimeSpan Budget { get; }

    /// <summary>A search slot to dispose when the search is done, or null when the server is at its limit.</summary>
    /// <param name="wait">How long to wait for one; zero or less: the server's own wait for a search
    /// (<c>Ameto:Query:QueueWait</c>), what a person at a page sits through.</param>
    ValueTask<IDisposable?> TryEnterAsync(TimeSpan wait, CancellationToken ct);
}

/// <summary>
/// One search slot, taken the first time a read that scans the log store asks for it and held
/// until released: a check cycle holds one for all of its scanning log reads (it is one client of
/// the log store, as one person at the Logs page is) and gives it back after the last of them; a
/// preview holds one for its read; a history check has one for a turn at a time (<see cref="LetOthersInAsync"/>).
/// </summary>
/// <param name="wait">How long to wait for the slot: the server's own wait for a search (zero) for a
/// preview, which a person is waiting on; longer for a check cycle, which keeps nobody waiting and
/// would otherwise give up its turn to two long searches as soon as a person at the page would.</param>
internal sealed class AlertSearchSlot(IAlertSearchGate? gate, TimeSpan wait = default) : IDisposable
{
    /// <summary>How long a history check reads before it lets others in, and for how long it does: longer than who waits for a slot pauses between two tries.</summary>
    private const int TurnMs = 250, PauseMs = 20;

    private IDisposable? _lease;
    private int          _state;   // 0 not asked, 1 held, 2 refused
    private long         _takenAt;

    /// <summary>True when the slot is held — taken now, or earlier; false when the server refused it.</summary>
    public async ValueTask<bool> EnsureAsync(CancellationToken ct)
    {
        if (_state != 0) return _state == 1;
        if (gate is null) { _state = 1; return true; }
        var lease = await gate.TryEnterAsync(wait, ct).ConfigureAwait(false);
        if (lease is null) { _state = 2; return false; }
        _lease   = lease;
        _state   = 1;
        _takenAt = Environment.TickCount64;
        return true;
    }

    /// <summary>
    /// Between two of many reads: a holder that has had the slot for a turn gives it back, waits for a moment, in which whoever
    /// wants one finds it free, and asks for another at its next read. The slots have no line to stand in, so one given back and
    /// taken again at once would be seen by nobody — and two histories would keep a small server's two slots from every search
    /// and every check for as long as they run.
    /// </summary>
    public ValueTask LetOthersInAsync(CancellationToken ct)
    {
        if (_lease is null || Environment.TickCount64 - _takenAt < TurnMs) return ValueTask.CompletedTask;
        Release();
        return new ValueTask(Task.Delay(PauseMs, ct));
    }

    /// <summary>The budget one search may take under this slot; zero for no limit.</summary>
    public TimeSpan Budget => gate?.Budget ?? TimeSpan.Zero;

    /// <summary>
    /// Gives the slot back before the holder is done — the cycle after its last scanning log rule,
    /// so the metric and trace rules after it do not keep a search slot from the Logs page. A read
    /// that asks again afterwards takes a new one.
    /// </summary>
    public void Release()
    {
        Interlocked.Exchange(ref _lease, null)?.Dispose();
        _state = 0;
    }

    public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
}
