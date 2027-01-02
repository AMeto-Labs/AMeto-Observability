using Ameto.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ameto.Columnar;

/// <summary>
/// A growable byte buffer on <see cref="ArrayPool{T}"/>. A page builder and a page reader keep theirs
/// for their whole life and clear them between pages, so a page costs no allocation once the
/// buffers have grown to its size.
/// </summary>
internal sealed class PooledBytes : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int    _length;

    public PooledBytes(int capacity = 256) => _buffer = LargeArrayPool<byte>.Shared.Rent(capacity);

    public int Length => _length;

    /// <summary>How many bytes the buffer it has rented would hold.</summary>
    public int Capacity => _buffer.Length;

    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _length);

    /// <summary>The written bytes, writable: for a value patched after what follows it is known.</summary>
    public Span<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    public void Clear() => _length = 0;

    /// <summary>Clears it, and gives the buffer back when it is of more than <paramref name="most"/> bytes: the next write rents one that will do.</summary>
    public void Clear(int most)
    {
        if (_buffer.Length > most) Dispose();
        else Clear();
    }

    public void Truncate(int length)
    {
        if ((uint)length > (uint)_length) throw new ArgumentOutOfRangeException(nameof(length));
        _length = length;
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(Math.Max(sizeHint, 1));
        return _buffer.AsSpan(_length);
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(Math.Max(sizeHint, 1));
        return _buffer.AsMemory(_length);
    }

    public void Advance(int count)
    {
        if (count < 0 || count > _buffer.Length - _length) throw new ArgumentOutOfRangeException(nameof(count));
        _length += count;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_length));
        _length += bytes.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteByte(byte value)
    {
        if (_length == _buffer.Length) Grow(1);
        _buffer[_length++] = value;
    }

    public void WriteUInt32(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    public void WriteInt64(long value)
    {
        Ensure(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    /// <summary>LEB128, the low seven bits first.</summary>
    public void WriteVarUInt(ulong value)
    {
        Ensure(10);
        var span = _buffer.AsSpan(_length);
        int n = 0;
        while (value >= 0x80)
        {
            span[n++] = (byte)(value | 0x80);
            value >>= 7;
        }
        span[n++] = (byte)value;
        _length += n;
    }

    /// <summary>A signed value as a zigzag LEB128: small magnitudes of either sign stay short.</summary>
    public void WriteVarInt(long value) => WriteVarUInt((ulong)((value << 1) ^ (value >> 63)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int extra)
    {
        if (_buffer.Length - _length < extra) Grow(extra);
    }

    private void Grow(int extra)
    {
        long need = (long)_length + extra;
        if (need > Array.MaxLength) throw new InvalidOperationException("A page buffer cannot hold more than an array can.");

        long doubled = Math.Min((long)_buffer.Length * 2, Array.MaxLength);
        // Rent first, then return: a rent that throws leaves this buffer as it was.
        byte[] bigger = LargeArrayPool<byte>.Shared.Rent((int)Math.Max(need, doubled));
        _buffer.AsSpan(0, _length).CopyTo(bigger);
        byte[] old = _buffer;
        _buffer = bigger;
        LargeArrayPool<byte>.Shared.Return(old);
    }

    public void Dispose()
    {
        byte[] old = _buffer;
        _buffer = [];
        _length = 0;
        if (old.Length > 0) LargeArrayPool<byte>.Shared.Return(old);
    }
}

/// <summary>A growable list of unmanaged values on <see cref="ArrayPool{T}"/>; see <see cref="PooledBytes"/>.</summary>
internal sealed class Pooled<T> : IDisposable where T : unmanaged
{
    private T[] _items = [];
    private int _count;

    public int Count => _count;

    public Span<T> Span => _items.AsSpan(0, _count);

    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
            return ref _items[index];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T value)
    {
        if (_count == _items.Length) Grow(_count + 1);
        _items[_count++] = value;
    }

    /// <summary>Sets the count to <paramref name="count"/> and returns the items; what was not there before is not cleared.</summary>
    public Span<T> Resize(int count)
    {
        if (count > _items.Length) Grow(count);
        _count = count;
        return _items.AsSpan(0, count);
    }

    public void Clear() => _count = 0;

    public void Truncate(int count)
    {
        if ((uint)count > (uint)_count) throw new ArgumentOutOfRangeException(nameof(count));
        _count = count;
    }

    private void Grow(int need)
    {
        long doubled = Math.Min(Math.Max((long)_items.Length * 2, 16), Array.MaxLength);
        T[] bigger = LargeArrayPool<T>.Shared.Rent((int)Math.Max(need, doubled));
        _items.AsSpan(0, _count).CopyTo(bigger);
        T[] old = _items;
        _items = bigger;
        if (old.Length > 0) LargeArrayPool<T>.Shared.Return(old);
    }

    public void Dispose()
    {
        T[] old = _items;
        _items = [];
        _count = 0;
        if (old.Length > 0) LargeArrayPool<T>.Shared.Return(old);
    }
}

/// <summary>
/// A set of byte strings that numbers each in the order it was first seen. It is the dictionary of a
/// string column, the key table of a page, its paths and its shapes: all four are "have I seen these
/// bytes, and under which number".
///
/// <para>The bytes live in one arena and the table holds indexes, so a lookup allocates nothing and a
/// cleared set keeps what it had grown to.</para>
/// </summary>
internal sealed class ByteStringSet : IDisposable
{
    // A seed of the process: a sender cannot choose values that land in one bucket. The numbering is
    // by arrival, so the seed changes nothing that is written.
    private static readonly ulong Seed = (ulong)Random.Shared.NextInt64() | 1;

    private readonly PooledBytes   _arena   = new(1024);
    private readonly Pooled<Entry> _entries = new();
    private int[] _table = LargeArrayPool<int>.Shared.Rent(64);   // entry index + 1; 0 is empty
    private int   _mask;

    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public int   Offset;
        public int   Length;
        public ulong Hash;
    }

    public ByteStringSet()
    {
        _mask = 63;
        _table.AsSpan(0, 64).Clear();
    }

    public int Count => _entries.Count;

    /// <summary>The bytes of all members together.</summary>
    public int ByteCount => _arena.Length;

    public ReadOnlySpan<byte> this[int index]
    {
        get
        {
            ref Entry e = ref _entries[index];
            return _arena.Written.Slice(e.Offset, e.Length);
        }
    }

    public int LengthOf(int index) => _entries[index].Length;

    public int Find(ReadOnlySpan<byte> value) => Probe(value, Hash(value), out _);

    /// <summary>
    /// The number of <paramref name="value"/>, added when it is new. -1 when it is new and the set
    /// already holds <paramref name="limit"/> members.
    /// </summary>
    public int GetOrAdd(ReadOnlySpan<byte> value, int limit = int.MaxValue)
    {
        ulong hash  = Hash(value);
        int   found = Probe(value, hash, out int slot);
        if (found >= 0) return found;
        if (_entries.Count >= limit) return -1;

        int index = _entries.Count;
        _entries.Add(new Entry { Offset = _arena.Length, Length = value.Length, Hash = hash });
        _arena.Write(value);
        _table[slot] = index + 1;

        if ((long)_entries.Count * 4 > (long)(_mask + 1) * 3) Rehash();
        return index;
    }

    public void Clear(int mostBytes = int.MaxValue)
    {
        _arena.Clear(mostBytes);
        _entries.Clear();
        _table.AsSpan(0, _mask + 1).Clear();
    }

    private int Probe(ReadOnlySpan<byte> value, ulong hash, out int slot)
    {
        int[] table   = _table;
        var   entries = _entries.Span;
        var   arena   = _arena.Written;
        int   i       = (int)(hash >> 32) & _mask;
        while (true)
        {
            int stored = table[i];
            if (stored == 0)
            {
                slot = i;
                return -1;
            }
            ref Entry e = ref entries[stored - 1];
            if (e.Hash == hash && e.Length == value.Length && arena.Slice(e.Offset, e.Length).SequenceEqual(value))
            {
                slot = i;
                return stored - 1;
            }
            i = (i + 1) & _mask;
        }
    }

    private void Rehash()
    {
        int   size   = checked((_mask + 1) * 2);
        int[] bigger = LargeArrayPool<int>.Shared.Rent(size);
        bigger.AsSpan(0, size).Clear();
        int mask    = size - 1;
        var entries = _entries.Span;
        for (int n = 0; n < entries.Length; n++)
        {
            int i = (int)(entries[n].Hash >> 32) & mask;
            while (bigger[i] != 0) i = (i + 1) & mask;
            bigger[i] = n + 1;
        }
        int[] old = _table;
        _table = bigger;
        _mask  = mask;
        LargeArrayPool<int>.Shared.Return(old);
    }

    private static ulong Hash(ReadOnlySpan<byte> s)
    {
        ulong h = Seed ^ ((ulong)s.Length * 0x9E3779B97F4A7C15UL);
        while (s.Length >= 8)
        {
            h = (h ^ BinaryPrimitives.ReadUInt64LittleEndian(s)) * 0xFF51AFD7ED558CCDUL;
            h ^= h >> 32;
            s = s.Slice(8);
        }
        if (s.Length > 0)
        {
            ulong tail = 0;
            for (int i = 0; i < s.Length; i++) tail |= (ulong)s[i] << (8 * i);
            h = (h ^ tail) * 0xC4CEB9FE1A85EC53UL;
            h ^= h >> 29;
        }
        h *= 0x9E3779B97F4A7C15UL;
        return h ^ (h >> 31);
    }

    public void Dispose()
    {
        _arena.Dispose();
        _entries.Dispose();
        int[] old = _table;
        _table = [];
        if (old.Length > 0) LargeArrayPool<int>.Shared.Return(old);
    }
}
