using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ameto.Core;

/// <summary>What the pools of large arrays (<see cref="LargeArrayPool{T}"/>) hold together, whatever the element.</summary>
internal static class LargeArrays
{
    private static long _idle;

    /// <summary>Bytes of the arrays that lie in the pools unused.</summary>
    internal static long IdleBytes => Interlocked.Read(ref _idle);

    /// <summary>
    /// Test seam: bytes this thread took from the pools, and with a minus what it gave back. The shared pool tells
    /// as much through its event source, which a pool outside the runtime cannot raise. Null in production.
    /// </summary>
    [ThreadStatic] internal static Action<long>? MovedForTest;

    internal static void Lie(long bytes) => Interlocked.Add(ref _idle, bytes);
}

/// <summary>
/// <see cref="ArrayPool{T}.Shared"/> for small arrays, and for those of 32 KB and more one stack of a size for
/// the whole process.
///
/// <para>The shared pool keeps one array of every size for EVERY THREAD that has returned one, whatever the
/// size. A query runs on whichever thread of the pool is free, and a buffer that doubles leaves an array of
/// each size behind it, so after some minutes every thread had its own 64, 128, 256 and 512 KB of every element
/// type: 16 MB for a dozen threads, of which two or three arrays were in use at a time. Here the array given
/// back last is the next one handed out, to whoever asks, and there are as many as were in use at once.</para>
///
/// <para>A lock for each rent and each return, which for arrays of this size is nothing beside filling them.
/// Arrays are rounded up to a power of two and come back dirty, as from the shared pool.</para>
///
/// <para><b>What is not needed goes.</b> At a gen2 collection, at least <see cref="IdleAfter"/> after the last
/// time, the arrays that lay there untouched the whole while are dropped; when memory is short
/// (<see cref="PoolTrimPolicy"/>) all of them are. Whether that would make a difference is asked of the pools
/// of all element types together: each alone is too little to matter on a large machine.</para>
/// </summary>
public sealed class LargeArrayPool<T> : ArrayPool<T>
{
    /// <summary>From how many bytes on an array is kept here.</summary>
    public const int LargeFromBytes = 32 * 1024;

    /// <summary>How long an array lies unused before it is dropped: as long as the shared pool leaves one in its common stacks.</summary>
    public static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How many of a size are kept, what is given back beyond that is garbage: as many as the shared pool
    /// keeps for one processor. A guard only. What was not in use at once goes by itself.
    /// </summary>
    internal const int MostOfASize = 32;

    public static new ArrayPool<T> Shared { get; } = Started(new LargeArrayPool<T>(ArrayPool<T>.Shared, TimeProvider.System));

    private readonly ArrayPool<T> _small;
    private readonly TimeProvider _time;
    private readonly int          _largeFrom;                     // in elements, a power of two
    private readonly Lock         _gate = new();
    private readonly Stack[]      _stacks = new Stack[32];        // by the logarithm of the length
    private long _bytes, _lookedAt, _emptiedAt;

    private struct Stack
    {
        public T[]?[]? Arrays;
        public int     Count;
        public int     Untouched;    // the fewest there were since the last look: so many nobody needed
    }

    internal LargeArrayPool(ArrayPool<T> small, TimeProvider time)
    {
        _small       = small;
        _time        = time;
        _largeFrom   = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, LargeFromBytes / Unsafe.SizeOf<T>()));
        _lookedAt    = time.GetTimestamp();
    }

    private static LargeArrayPool<T> Started(LargeArrayPool<T> pool)
    {
        PoolTrimPolicy.OnGen2Collection(() => { pool.Trim(); return true; });
        return pool;
    }

    /// <summary>Bytes that lie here unused.</summary>
    internal long PooledBytes { get { lock (_gate) return _bytes; } }

    public override T[] Rent(int minimumLength)
    {
        if (minimumLength <= _largeFrom / 2) return _small.Rent(minimumLength);      // what it gives may be smaller than large, never larger
        if (minimumLength > 1 << 30) return New(minimumLength);

        int  length = (int)BitOperations.RoundUpToPowerOf2((uint)minimumLength);
        long bytes  = (long)length * Unsafe.SizeOf<T>();
        LargeArrays.MovedForTest?.Invoke(bytes);
        lock (_gate)
        {
            ref var stack = ref _stacks[BitOperations.Log2((uint)length)];
            if (stack.Count > 0)
            {
                var array = stack.Arrays![--stack.Count]!;
                stack.Arrays[stack.Count] = null;
                stack.Untouched = Math.Min(stack.Untouched, stack.Count);
                _bytes -= bytes;
                LargeArrays.Lie(-bytes);
                return array;
            }
        }
        return New(length);
    }

    private static T[] New(int length) =>
        RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? new T[length] : GC.AllocateUninitializedArray<T>(length);

    public override void Return(T[] array, bool clearArray = false)
    {
        if (array.Length < _largeFrom) { _small.Return(array, clearArray); return; }
        if (!BitOperations.IsPow2(array.Length)) return;            // not from here: one longer than any size there is
        if (clearArray) Array.Clear(array);
        long bytes = (long)array.Length * Unsafe.SizeOf<T>();
        LargeArrays.MovedForTest?.Invoke(-bytes);
        lock (_gate)
        {
            ref var stack = ref _stacks[BitOperations.Log2((uint)array.Length)];
            if (stack.Count == MostOfASize) return;
            (stack.Arrays ??= new T[]?[MostOfASize])[stack.Count++] = array;
            _bytes += bytes;
            LargeArrays.Lie(bytes);
        }
    }

    /// <summary>After a gen2 collection: lets go what was not needed since the last look, or everything when memory is short.</summary>
    internal void Trim(PoolTrimPolicy.Load? loadForTest = null)
    {
        long now  = _time.GetTimestamp();
        bool idle = _time.GetElapsedTime(Volatile.Read(ref _lookedAt), now) >= IdleAfter;
        long held = PooledBytes;
        if (held == 0 && !idle) return;

        var  load = loadForTest ?? PoolTrimPolicy.ReadLoad();
        bool all  = held > 0 && PoolTrimPolicy.ShouldTrim(LargeArrays.IdleBytes, load.LoadBytes, load.HighThresholdBytes, load.ScaleBytes, load.IsOurs,
                                              System.Diagnostics.Stopwatch.GetTimestamp(), Volatile.Read(ref _emptiedAt));
        if (!idle && !all) return;
        lock (_gate)
        {
            for (int b = 0; b < _stacks.Length; b++)
            {
                ref var stack = ref _stacks[b];
                int drop = all ? stack.Count : stack.Untouched;
                if (drop > 0)
                {
                    // The oldest lie at the bottom. Those above them stay, in their order.
                    Array.Copy(stack.Arrays!, drop, stack.Arrays!, 0, stack.Count - drop);
                    Array.Clear(stack.Arrays!, stack.Count - drop, drop);
                    stack.Count -= drop;
                    long gone = drop * (1L << b) * Unsafe.SizeOf<T>();
                    _bytes -= gone;
                    LargeArrays.Lie(-gone);
                }
                stack.Untouched = stack.Count;
            }
        }
        Volatile.Write(ref _lookedAt, now);
        if (all) Volatile.Write(ref _emptiedAt, System.Diagnostics.Stopwatch.GetTimestamp());
    }
}
