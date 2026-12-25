using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Ameto.Core;

namespace Ameto.Otel;

/// <summary>Why a gzip body could not be turned into the message it wraps.</summary>
internal enum InflateResult
{
    Ok,
    /// <summary>Not gzip, cut off before its trailer, or a trailer that does not match what it inflated to.</summary>
    Malformed,
    /// <summary>It inflates past the batch limit.</summary>
    TooLarge,
    /// <summary>
    /// The server could not inflate it NOW — out of memory, the runtime's or zlib's. Not the
    /// client's fault, so answered as a retry (503 / UNAVAILABLE), never as a refusal.
    /// </summary>
    Unavailable,
}

/// <summary>
/// The one gzip inflate both OTLP receivers use: the gRPC one for a frame whose compression flag
/// is set, the HTTP one for a body sent with <c>Content-Encoding: gzip</c> — which is what the
/// collector's <c>otlphttp</c> exporter does by default.
///
/// <para>One copy rather than two, because what matters here is the ceiling, and the ceiling is
/// easy to get wrong: the review of the gRPC receiver (#57) blocked on an inflate that had none.
/// Deflate reaches about 1032:1, so a body small enough to pass the wire check inflates to
/// gigabytes, and the buffer doubling on the way there commits several times that. One valid
/// ingest key — the credential on every application that ships logs — was enough to take the
/// process down. A second, hand-copied inflate on the HTTP path would have been a second place
/// for that to come back.</para>
/// </summary>
internal static class OtlpGzip
{
    /// <summary>Smallest inflate buffer worth renting — below this the growth loop costs more than the slack.</summary>
    internal const int MinInflateBuffer = 64 * 1024;

    /// <summary>
    /// Deflate's ceiling: a 258-byte match coded in two bits is the most one input byte can
    /// buy, 4 x 258 = 1032 output bytes per input byte. No stream inflates further, so no
    /// honest ISIZE can exceed its payload's length times this.
    /// </summary>
    internal const int MaxDeflateRatio = 1032;

    /// <summary>
    /// Inflates <paramref name="payload"/> into a buffer from <see cref="IngestBufferPool"/>,
    /// refusing the moment the output would pass <paramref name="maxInflatedBytes"/> — decided
    /// from bytes ALREADY written, so a bomb is stopped after at most one limit's worth of output
    /// rather than after it has been materialised and measured.
    ///
    /// <para>On <see cref="InflateResult.Ok"/> the CALLER owns <paramref name="rented"/> and returns
    /// it to <see cref="IngestBufferPool"/> in a finally; the message is its first
    /// <paramref name="length"/> bytes. On anything else <paramref name="rented"/> is null and
    /// nothing is left rented. A stream zlib cannot read is <see cref="InflateResult.Malformed"/>
    /// (the client's error); running out of memory — the runtime's or zlib's — is
    /// <see cref="InflateResult.Unavailable"/> (the server's, and retryable); any other exception
    /// is a bug and propagates, after the buffer has gone back.</para>
    /// </summary>
    /// <remarks>
    /// Takes the payload as <see cref="ReadOnlyMemory{T}"/>, not a span, for one reason:
    /// <c>GZipStream</c> needs a <c>Stream</c>, and a memory can be handed to a
    /// <c>MemoryStream</c> over the caller's own array. From a span the only route was
    /// <c>ToArray()</c> — a copy of the whole compressed payload, per request.
    /// </remarks>
    public static InflateResult Inflate(
        ReadOnlyMemory<byte> payload, int maxInflatedBytes, out byte[]? rented, out int length)
    {
        length = 0;

        // Sized from the message, not from the ceiling. Renting maxInflatedBytes meant every
        // compressed request — which for a collector is every request — took an 8 MiB array to
        // hold what is usually a few hundred KB, and made the pool keep 8 MiB arrays around for
        // it. The gzip trailer says how big the output will be; failing that, 4:1 is the guess.
        // Either way it grows by doubling if the guess was low, and the limit check below is
        // unchanged.
        //
        // The trailer is the CLIENT's claim, so it is believed only as far as the payload could
        // make it true: deflate cannot beat MaxDeflateRatio, so a body of N bytes inflates to at
        // most N x 1032 whatever its last four bytes say. Clamped to the limit alone, a 30-byte
        // body claiming 2 GiB rented a whole limit-sized buffer — 8 MiB, a fresh large-object
        // array whenever the pool was drained — for a request that could never fill 31 KB of it.
        int hint     = InflatedSizeHint(payload.Span);
        long ceiling = (long)payload.Length * MaxDeflateRatio;
        long want    = Math.Max(hint > 0 ? Math.Min(hint, ceiling) : (long)payload.Length * 4, MinInflateBuffer);
        int capacity = (int)Math.Min(want, Math.Max(maxInflatedBytes, 1));
        rented       = null;

        try
        {
            // Inside the try, like the grow below: the first rent is an allocation too, and an
            // OutOfMemoryException from it used to escape as a 500 where the same failure one
            // doubling later was a 400 — the answer depended on which rent ran out.
            rented = IngestBufferPool.Rent(capacity);

            // No copy of the compressed bytes: the payload is a window onto the caller's request
            // buffer, and MemoryStream can wrap that array where it lies.
            using var input = AsStream(payload);
            using var gzip  = new GZipStream(input, CompressionMode.Decompress);

            int total = 0;
            while (true)
            {
                // Against the LIMIT, never against the buffer. The pool rounds a rent up to the
                // next power of two, so Rent(10_000_000) hands back 16 MiB — measuring against
                // that would silently raise every non-power-of-two limit to nearly double what
                // the operator configured, and only the 8 MiB default would mean what it says.
                if (total == maxInflatedBytes)
                {
                    // Full, and the stream still has bytes: over the limit. One more byte rather
                    // than growing, so nothing past the cap is ever committed.
                    if (gzip.ReadByte() >= 0)
                    {
                        IngestBufferPool.Return(rented);
                        rented = null;
                        return InflateResult.TooLarge;
                    }
                    break;
                }

                // Room left in THIS buffer, which is what runs out first now. Doubling, never
                // past the limit, so the "one more byte" test above remains the only thing that
                // decides whether a message is too large.
                int room = Math.Min(rented.Length, maxInflatedBytes) - total;
                if (room == 0)
                {
                    // Full — which is where an EXACT-FIT message ends, not only one that needs
                    // more: a trailer naming a bucket size, and every rent above
                    // IngestBufferPool.MaxPooledBytes (those are exact-length), fill the buffer
                    // to the byte. Growing first meant doubling and copying just to learn the
                    // stream was over — at a 16 MiB limit a 9 MiB message took 25 MiB of large-
                    // object arrays. One byte asks the same question for nothing.
                    int next = gzip.ReadByte();
                    if (next < 0) break;

                    int target   = (int)Math.Min((long)rented.Length * 2, maxInflatedBytes);
                    byte[] grown = IngestBufferPool.Rent(target);
                    rented.AsSpan(0, total).CopyTo(grown);
                    IngestBufferPool.Return(rented);
                    rented = grown;
                    rented[total++] = (byte)next;                    // total < limit here, so it fits
                    continue;                                        // back past the limit check
                }

                int read = gzip.Read(rented, total, room);
                if (read == 0) break;
                total += read;
            }

            if (!payload.IsEmpty && !TrailerFits(payload.Span, total))
            {
                IngestBufferPool.Return(rented);
                rented = null;
                return InflateResult.Malformed;
            }

            length = total;
            return InflateResult.Ok;
        }
        catch (InvalidDataException)
        {
            // What zlib says about the BYTES — not deflate, a bad block, a CRC or length that
            // disagrees: the one failure that is the client's, and not worth retrying.
            ReturnRented(ref rented);
            return InflateResult.Malformed;
        }
        catch (Exception ex) when (ex is OutOfMemoryException or IOException)
        {
            // The SERVER could not do it now: the runtime out of memory for a buffer, or zlib out
            // of memory for its state (Z_MEM_ERROR surfaces as the runtime's internal
            // ZLibException, an IOException — nothing else here throws one, the input is a
            // MemoryStream). Answered as the gate's refusal is, 503 / UNAVAILABLE, which OTLP
            // exporters retry. It used to be Malformed — 400 / INVALID_ARGUMENT, which they never
            // retry — so under memory pressure a collector discarded a valid batch.
            ReturnRented(ref rented);
            return InflateResult.Unavailable;
        }
        catch
        {
            // Anything else is a bug here, and blaming the client for it would hide it: it
            // propagates, with the buffer back where it belongs.
            ReturnRented(ref rented);
            throw;
        }
    }

    private static void ReturnRented(ref byte[]? rented)
    {
        if (rented is not null) IngestBufferPool.Return(rented);
        rented = null;
    }

    /// <summary>A gzip member's fixed header (10 bytes) and trailer (CRC-32 and ISIZE, 8 bytes): nothing shorter is one.</summary>
    internal const int HeaderAndTrailerBytes = 18;

    /// <summary>
    /// Whether the stream could have ENDED where it did, rather than been cut off.
    ///
    /// <para><c>GZipStream</c> is strict about everything but one thing, and that one thing
    /// matters here: input that simply stops. zlib checks a member's CRC-32 and ISIZE only when
    /// it reaches the trailer, and a stream that runs out before then is reported as an ordinary
    /// end — so a body cut short mid-member inflated to a clean-looking PREFIX, and the parser
    /// ingested whatever records that prefix held. (The runtime's
    /// <c>System.IO.Compression.UseStrictValidation</c> switch would catch it, but it is
    /// process-wide and latched on the first <c>DeflateStream</c> anyone touches, so it cannot
    /// be relied on from here.)</para>
    ///
    /// <para>The trailer settles it instead. A complete stream ends with its last member's ISIZE,
    /// which can never exceed everything inflated: it EQUALS it for the single member every
    /// exporter sends (and zlib has already verified it did), and is smaller for a multi-member
    /// stream. A cut-off stream ends in deflate data or half a trailer, and those four bytes
    /// usually read as a length far past the output. USUALLY, not always: compressed data looks
    /// random, and then a cut slips past about (total + 1) / 2^32 of the time — fewer than one in
    /// 500 at the 8 MiB default — but a STORED block carries the message raw, and a cut that ends
    /// on four zero bytes (an empty field, the low half of a <c>1.0</c> double) reads as a size
    /// of 0 and passes. Then the parser sees a message cut short and refuses it as it would any
    /// malformed body. Zero padding after a member, which some tools add, reads as 0 and passes
    /// too — on purpose.</para>
    /// </summary>
    internal static bool TrailerFits(ReadOnlySpan<byte> payload, int inflated)
        => payload.Length >= HeaderAndTrailerBytes
        && BinaryPrimitives.ReadUInt32LittleEndian(payload[^4..]) <= (uint)inflated;

    /// <summary>
    /// The uncompressed length a gzip member declares in its last four bytes (ISIZE, little
    /// endian, modulo 2^32). Exporters send exactly one member, so this is normally the exact
    /// answer and the buffer is rented once at the right size instead of doubling into it —
    /// which on a 20:1 batch is three rents and three copies of everything written so far.
    ///
    /// <para>A hint and nothing more: a truncated body, a multi-member stream or an outright lie
    /// costs one resize, never correctness, because the loop above measures what it actually
    /// wrote against the limit and never trusts this number for anything else.</para>
    /// </summary>
    internal static int InflatedSizeHint(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) return 0;
        uint isize = BinaryPrimitives.ReadUInt32LittleEndian(payload[^4..]);
        return isize <= int.MaxValue ? (int)isize : 0;
    }

    /// <summary>
    /// A stream over the payload without copying it, when the memory is array-backed — which it
    /// always is here, since it is a slice of a pooled request buffer. The fallback exists so a
    /// caller passing some other memory still works rather than throwing.
    /// </summary>
    private static Stream AsStream(ReadOnlyMemory<byte> payload)
        => MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> seg) && seg.Array is not null
               ? new MemoryStream(seg.Array, seg.Offset, seg.Count, writable: false)
               : new MemoryStream(payload.ToArray(), writable: false);
}

/// <summary>
/// How many gzip bodies may be inflated — and held inflated — at once, across BOTH OTLP receivers.
///
/// <para>Each inflate is bounded; nothing bounded how many ran together. A bomb needs ~8 KB of
/// deflate to fill the 8 MiB default and holds 8–12 MiB until it is refused, so ~30 concurrent
/// requests with any ingest key — some 360 KB uploaded — reached the 512 MB stand's 384 MB heap
/// limit. Nothing on the way stopped them: the ingest routes skip the rate limiter, the pool caps
/// only what it PARKS and allocates past that when empty, and Kestrel's connection and stream
/// limits are the defaults. An uncompressed body costs its sender every byte it makes the
/// server hold; only inflation multiplies, so only inflation is gated — identity bodies never
/// see this.</para>
///
/// <para><b>What a slot covers is the inflated BUFFER, not the inflate call.</b> The buffer is
/// what occupies the memory, and it lives until the parser behind it is done; releasing at the
/// end of the inflate would leave N highly compressible — valid — batches parsing at once with a
/// limit-sized buffer each. So a receiver takes a slot before it inflates and gives it back with
/// the inflated buffer.</para>
///
/// <para><b>How many:</b> <c>min(ProcessorCount, MemoryBudgets.IngestBufferBytes /
/// MaxOtlpBatchBytes)</c>, at least one. The budget term is the memory model's share for request
/// bodies, spent a limit-sized buffer at a time — 2 on the stand (0.05 x 384 MiB ≈ 20.1 MB over
/// 8 MiB), 16 where the 128 MiB cap applies; the core term because inflating and parsing are CPU
/// work, and more of them than cores only queue while holding their buffers.</para>
///
/// <para><b>Full</b> is a brief wait (<see cref="DefaultPatience"/>), then a refusal the receiver
/// answers as HTTP 503 with <c>Retry-After</c> or gRPC <c>UNAVAILABLE</c> — the two answers OTLP
/// exporters retry. The wait is asynchronous: a queued request holds its compressed body and its
/// connection, not a thread. Uncontended, entering is one compare-and-swap and a cached completed
/// task, no allocation.</para>
///
/// <para><b>The counter is the only ledger</b> (#126 review F4). The gate was a
/// <see cref="SemaphoreSlim"/>, whose timed wait queues its waiter and only then allocates the
/// timeout's machinery; an OutOfMemoryException there — a heap peak is exactly when a gzip batch
/// finds the gate full — left the waiter queued with nobody to collect it, and the next release
/// handed it a slot no one would ever give back. On the stand's two slots, two such events and
/// every compressed batch, the Collector's default, waited a second and got 503 until a restart.
/// Here a slot is only ever taken by a compare-and-swap on the counter, by the caller that will
/// give it back, and a wait that fails — memory, cancellation — leaves the count as it was.</para>
///
/// <para><b>A doorbell hands a freed slot over, in order</b> (#126 review NEW-3). A waiter used to
/// poll the counter every 10 ms: <see cref="Exit"/> only incremented it, so a slot went to whoever
/// looked first — a newcomer's fast path, 10 of 10 times ahead of a batch that had waited 50 ms —
/// and reached a waiter a timer tick late (15.7 ms at the median on Windows), which under a burst
/// turned more batches into 503 / UNAVAILABLE. Now a newcomer takes the fast path only while nobody
/// waits; a waiter sleeps on a <see cref="SemaphoreSlim"/> used only as a doorbell, rung once by
/// each <see cref="Exit"/> while anyone waits and answered in the order the waiters came; the woken
/// one takes the slot from the counter. A ring that reaches nobody — a waiter that has just timed
/// out, or one orphaned by an allocation failure inside the doorbell's own timed wait — costs a
/// look, never a slot, and a waiter that misses its ring looks at the counter on its own every
/// <see cref="PollInterval"/>.</para>
///
/// <para><b>A wait whose caller is gone takes no slot for good</b> (round-6 review R5-M12). A caller's
/// await of a pending wait can throw — its box, the registration of its continuation — and the wait
/// went on to take a slot nobody would give back. Each wait carries a <see cref="Claim"/> its caller
/// abandons then, and whichever of the wait and the caller comes second gives the slot back: no
/// thread waits a wait out.</para>
/// </summary>
internal sealed class OtlpInflateGate
{
    /// <summary>How long a compressed batch waits for a slot before it is told to retry.</summary>
    internal static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a waiter sleeps on the doorbell before it looks at the counter on its own: the safety
    /// net for a ring it missed. A freed slot reaches a waiter through the ring, at once; each look
    /// costs the doorbell's timed wait, so this is long beside a hand-off and short beside the patience.
    /// </summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private readonly TimeSpan _patience;

    /// <summary>Slots free; taken by compare-and-swap, given back by an increment. The only ledger.</summary>
    private int _available;

    /// <summary>Callers inside <see cref="WaitAsync"/>: while there are any, a newcomer queues behind them.</summary>
    private int _waiting;

    /// <summary>Rung by <see cref="Exit"/> while anyone waits; it carries no slot, only the news of one.</summary>
    private readonly SemaphoreSlim _doorbell = new(0, int.MaxValue);

    public OtlpInflateGate(int capacity, TimeSpan patience)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity   = capacity;
        _patience  = patience;
        _available = capacity;
    }

    /// <summary>Slots in all.</summary>
    public int Capacity { get; }

    /// <summary>Slots free right now.</summary>
    public int Available => Volatile.Read(ref _available);

    /// <summary>
    /// Test seam: the wait on the doorbell between two looks at a full gate, in place of the
    /// semaphore's timed wait — where an OutOfMemoryException allocating its timer would surface
    /// (#126 review F4). Null in production.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task<bool>>? WaitForTest;

    /// <summary>
    /// Test seam: a doorbell waiter nobody will ever collect — what an allocation failure inside the
    /// semaphore's timed wait leaves queued. It takes the next ring meant for a real waiter.
    /// </summary>
    internal void ParkDeadDoorbellWaiterForTest() => _ = _doorbell.WaitAsync();

    /// <summary>The sizing rule, separated so it can be checked against the figures it is argued from.</summary>
    public static int CapacityFor(long ingestBufferBytes, int maxOtlpBatchBytes, int processorCount)
        => (int)Math.Clamp(Math.Min(processorCount, ingestBufferBytes / Math.Max(1L, maxOtlpBatchBytes)), 1L, int.MaxValue);

    /// <summary>
    /// The gate for this process. <see cref="IngestBufferPool.MaxPooledTotalBytes"/> IS
    /// <c>MemoryBudgets.Current().IngestBufferBytes</c>, read once at startup — the same figure,
    /// without a second pass over the GC's configuration.
    /// </summary>
    public static OtlpInflateGate For(int maxOtlpBatchBytes)
        => new(CapacityFor(IngestBufferPool.MaxPooledTotalBytes, maxOtlpBatchBytes, ProcessLimits.ProcessorCount),
               DefaultPatience);

    /// <summary>
    /// Takes a slot, waiting at most the gate's patience. False: none came free — the caller
    /// answers "retry" and must NOT call <see cref="Exit"/>. Throws if <paramref name="ct"/> (the
    /// request's abort) fires, or if the wait itself cannot be had (out of memory for its timer);
    /// either way no slot is taken and none is owed. For a caller whose await of the wait may throw
    /// while it is pending, see the overload with a <see cref="Claim"/>: a receiver's.
    /// </summary>
    public Task<bool> TryEnterAsync(CancellationToken ct) => TryEnterAsync(ct, out _);

    /// <summary>
    /// <see cref="TryEnterAsync(CancellationToken)"/>, and the <paramref name="claim"/> on a wait it began:
    /// the caller ABANDONS it when its await of the wait throws — its state machine's box, or the
    /// registration of its continuation, out of memory, with the wait still pending (round-5 H-G, round-6
    /// review R5-M12). A slot that wait has taken, or takes later, then goes back to the gate, and
    /// nothing waits for it to end. Null when no wait began: a slot taken at once, or a refusal.
    /// </summary>
    public Task<bool> TryEnterAsync(CancellationToken ct, out Claim? claim)
    {
        claim = null;
        if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);

        // The fast path only while nobody waits: a slot an Exit has just rung for belongs to the
        // waiter it rang for, not to whoever arrives in between.
        if (Volatile.Read(ref _waiting) == 0 && TryTake()) return Task.FromResult(true);

        // Made BEFORE the wait begins: one that cannot be allocated throws here, with nothing pending.
        claim = new Claim(this);
        var wait = WaitAsync(claim, ct);
        AfterWaitBegunForTest?.Invoke();
        return wait;
    }

    /// <summary>
    /// Test seam: a wait has begun and its claim is the caller's. Throwing from it is the caller's await of the
    /// pending wait throwing — a registration of its continuation that failed. Null in production.
    /// </summary>
    internal Action? AfterWaitBegunForTest;

    /// <summary>
    /// Who gives back the slot of a wait whose caller may not be there to take the answer (round-6 review
    /// R5-M12). The caller's await of a pending wait can throw — its state machine's box at its first
    /// suspension, or the registration of its continuation, out of memory — and the wait then went on to take
    /// the next freed slot for nobody, the gate one slot narrower until a restart (round-5 H-G). Round 5 had
    /// the caller wait the wait out on its thread: a pool thread the wait's own doorbell and timer needed, so
    /// concurrent failures stalled the whole pool for seconds (6.6 s at sixteen, in the review's probe).
    ///
    /// <para>One compare-and-swap on each side, and nothing to wait for: the wait marks the claim granted as it
    /// takes a slot, the caller marks it abandoned when its await throws, and whichever of the two comes
    /// second gives the slot back. Allocated once per wait — only a gate that is full waits — and held by
    /// nothing but the wait and its caller.</para>
    /// </summary>
    internal sealed class Claim
    {
        private const int Waiting = 0, Granted = 1, Abandoned = 2;

        private readonly OtlpInflateGate _gate;
        private int _state;

        internal Claim(OtlpInflateGate gate) => _gate = gate;

        /// <summary>
        /// The wait has taken a slot: true when its caller is still there to hold it. False when the caller
        /// abandoned the claim first — the slot is then given back here, and the answer reaches nobody.
        /// </summary>
        internal bool Grant()
        {
            if (Interlocked.CompareExchange(ref _state, Granted, Waiting) == Waiting) return true;
            _gate.Exit();
            return false;
        }

        /// <summary>
        /// Said by a caller whose await of the wait threw, however it threw: it will never take the answer. A
        /// slot the wait has already taken goes back now; one it takes later goes back as it is taken
        /// (<see cref="Grant"/>). A wait that ended without a slot — false, cancelled, out of memory — owes
        /// none. Once: a second call gives nothing back. Allocates nothing and never throws.
        /// </summary>
        public void Abandon()
        {
            if (Interlocked.CompareExchange(ref _state, Abandoned, Waiting) == Granted
                && Interlocked.CompareExchange(ref _state, Abandoned, Granted) == Granted)
                _gate.Exit();
        }
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<bool> WaitAsync(Claim claim, CancellationToken ct)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(_patience.TotalSeconds * Stopwatch.Frequency);

        // The first in line has nobody to pass, so it looks once more now: an Exit that found
        // nobody waiting a moment ago rang no bell. Anyone behind it waits for a ring.
        if (Interlocked.Increment(ref _waiting) == 1 && TryTake())
        {
            Interlocked.Decrement(ref _waiting);
            return claim.Grant();
        }

        bool counted = true;
        try
        {
            while (true)
            {
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining <= 0) return TryTake() && claim.Grant();
                var pause = TimeSpan.FromSeconds(Math.Clamp((double)remaining / Stopwatch.Frequency, 0.001, PollInterval.TotalSeconds));
                await (WaitForTest?.Invoke(pause, ct) ?? _doorbell.WaitAsync(pause, ct)).ConfigureAwait(false);
                if (TryTake()) return claim.Grant();
            }
        }
        catch
        {
            // Off the count here as well as in the finally, once (round-5, found with H-G). The await above
            // is this method's first real suspension, where its state machine is boxed, and a box that
            // cannot be allocated skips the finally — a catch still runs. The count stayed up for good: the
            // fast path, taken only while nobody waits, closed to every newcomer, and each Exit rang for a
            // waiter that was not there.
            Interlocked.Decrement(ref _waiting);
            counted = false;
            throw;
        }
        finally
        {
            if (counted) Interlocked.Decrement(ref _waiting);
        }
    }

    private bool TryTake()
    {
        int free = Volatile.Read(ref _available);
        while (free > 0)
        {
            int seen = Interlocked.CompareExchange(ref _available, free - 1, free);
            if (seen == free) return true;
            free = seen;
        }
        return false;
    }

    /// <summary>
    /// Gives back a slot <see cref="TryEnterAsync"/> granted — once, when the inflated buffer goes
    /// back — and rings for the first waiter, if any. A second give-back is refused as the semaphore
    /// refused it, rather than widening the gate.
    /// </summary>
    public void Exit()
    {
        if (Interlocked.Increment(ref _available) > Capacity)
        {
            Interlocked.Decrement(ref _available);
            throw new SemaphoreFullException("an inflate slot was given back that the gate did not grant");
        }

        // After the slot is back, so the waiter the ring wakes finds it. A ring that cannot be made
        // costs that waiter one PollInterval, never the slot — and is not worth turning a give-back,
        // which runs in finally blocks, into a throw.
        if (Volatile.Read(ref _waiting) > 0)
        {
            try { _doorbell.Release(); }
            catch { /* the waiter looks on its own */ }
        }
    }
}
