using System.Buffers;
using System.Collections.Concurrent;
using Ameto.Columnar;
using Ameto.Core;

namespace Ameto.Storage.Columnar;

/// <summary>
/// Bytes that lie outside the managed heap, in a file mapping, as a <see cref="Memory{T}"/>: a
/// page is read where it lies, and only the streams a read asks for are touched.
///
/// <para>It owns nothing. Whoever points it at a mapping holds the mapping for as long as anything
/// may read through it, and points it away before letting go.</para>
/// </summary>
internal sealed unsafe class MappedBytes : MemoryManager<byte>
{
    private byte* _pointer;
    private int   _length;

    public void Point(byte* pointer, int length)
    {
        _pointer = pointer;
        _length  = length;
    }

    public override Span<byte> GetSpan() => new(_pointer, _length);

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        if ((uint)elementIndex > (uint)_length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
        return new MemoryHandle(_pointer + elementIndex);
    }

    public override void Unpin() { }

    protected override void Dispose(bool disposing) { }
}

/// <summary>
/// What one read of a segment needs to take pages apart: a page reader, the window it looks at the
/// file through, and a buffer for the properties of the row in hand.
///
/// <para>A segment reader is shared by concurrent reads and a page reader is not, so each read
/// rents a session for its length. The objects are pooled, their buffers are not: a session goes
/// back holding only its zstd context, so an idle server keeps no page-sized arrays for reads that
/// are not running.</para>
/// </summary>
internal sealed class PageSession
{
    private static readonly ConcurrentQueue<PageSession> Idle = new();
    private static readonly int MaxIdle = Math.Max(4, ProcessLimits.ProcessorCount);
    private static int _idle;

    public readonly PageReader  Page    = new();
    public readonly MappedBytes Mapped  = new();
    public readonly PooledBytes Scratch = new(0);

    /// <summary>The open page as a filter may read it, before its rows are built.</summary>
    public readonly PageColumns Columns;

    private byte[]  _stored  = [];
    private ulong[] _rowBits  = [];
    private ulong[] _sureBits = [];

    private PageSession() => Columns = new PageColumns(Page);

    /// <summary>
    /// One bit for each of <paramref name="rows"/> rows, all set, and zero past the last row: what
    /// a <see cref="PageRowFilter"/> clears from. Whole words, <c>(rows + 63) / 64</c> of them.
    /// </summary>
    public ulong[] RowBits(int rows)
    {
        int words = (rows + 63) >> 6;
        if (_rowBits.Length < words)
        {
            ulong[] grown = LargeArrayPool<ulong>.Shared.Rent(words);
            if (_rowBits.Length > 0) LargeArrayPool<ulong>.Shared.Return(_rowBits);
            _rowBits = grown;
        }
        var bits = _rowBits.AsSpan(0, words);
        bits.Fill(ulong.MaxValue);
        if ((rows & 63) != 0) bits[words - 1] = (1UL << (rows & 63)) - 1;
        return _rowBits;
    }

    /// <summary>
    /// A second set of <see cref="RowBits"/>'s size, all zero: the rows a filter vouches for.
    /// </summary>
    public ulong[] SureBits(int rows)
    {
        int words = (rows + 63) >> 6;
        if (_sureBits.Length < words)
        {
            ulong[] grown = LargeArrayPool<ulong>.Shared.Rent(words);
            if (_sureBits.Length > 0) LargeArrayPool<ulong>.Shared.Return(_sureBits);
            _sureBits = grown;
        }
        _sureBits.AsSpan(0, words).Clear();
        return _sureBits;
    }

    /// <summary>
    /// Room for one page as the file stores it. A read that hands its rows out one at a time keeps
    /// the page open across its caller's turns, and a pointer into the mapping may not be held that
    /// long (an enumeration nobody finishes would pin the file for good), so such a read copies the
    /// stored page here first: a fifth to a tenth of what it unpacks to.
    /// </summary>
    public byte[] Stored(int length)
    {
        if (_stored.Length < length)
        {
            // Rented before the old one goes back: a rent that fails must leave this still owning it.
            byte[] grown = LargeArrayPool<byte>.Shared.Rent(length);
            if (_stored.Length > 0) LargeArrayPool<byte>.Shared.Return(_stored);
            _stored = grown;
        }
        return _stored;
    }

    public static PageSession Rent()
    {
        if (!Idle.TryDequeue(out var session)) return new PageSession();
        Interlocked.Decrement(ref _idle);
        return session;
    }

    public static void Return(PageSession session)
    {
        session.Page.Release();
        session.Scratch.Dispose();      // gives the array back; the buffer grows again on its next use
        session.Columns.Release();
        if (session._rowBits.Length > 0)
        {
            LargeArrayPool<ulong>.Shared.Return(session._rowBits);
            session._rowBits = [];
        }
        if (session._sureBits.Length > 0)
        {
            LargeArrayPool<ulong>.Shared.Return(session._sureBits);
            session._sureBits = [];
        }
        if (session._stored.Length > 0)
        {
            LargeArrayPool<byte>.Shared.Return(session._stored);
            session._stored = [];
        }
        if (Interlocked.Increment(ref _idle) <= MaxIdle)
        {
            Idle.Enqueue(session);
            return;
        }
        Interlocked.Decrement(ref _idle);
        session.Page.Dispose();
    }
}
