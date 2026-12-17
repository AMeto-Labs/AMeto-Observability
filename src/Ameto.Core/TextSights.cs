using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Ameto.Core;

/// <summary>
/// The texts a pool turned away at their first sight, so that a second one lets them in (#138): a text that never comes
/// back — a message with an id in it, a service name per pod — then takes no place a pool keeps for the life of the
/// process, and one that does is pooled from its second event on.
///
/// <para>A table of hashes, one a slot, the latest text of a slot over the one before it: bounded by its length, with no
/// text held and nothing to evict. Two texts of one hash, or two threads in one slot, cost a place given a sight early or
/// a sight late, never a wrong answer.</para>
///
/// <para>The slot comes from one half of a 64-bit hash and what it keeps from the other. Both cut from the runtime's 32
/// bits, a text was taken for the one before it in its slot once in 2^18 — a place lost to noise for every 262 144 texts
/// of it, thousands a day — and it is once in 2^32 now. Seeded afresh in every process: what collides here cannot be
/// worked out from outside.</para>
///
/// <para>With a time <c>apart</c>, a second sight counts only that long after the first. It is for a name a request asks
/// for more than once — at its block, at each of its records, in the request sent again after a 503: all of them are
/// one sight.</para>
/// </summary>
internal sealed class TextSights
{
    private static readonly ulong Seed = (ulong)Random.Shared.NextInt64();

    private readonly uint[]       _hashes;      // 0: no text yet
    private readonly uint[]?      _seconds;     // when each was first seen; null with no time apart
    private readonly uint         _apartSeconds;
    private readonly TimeProvider _clock;

    /// <param name="slots">How many texts it remembers at the most; a power of two.</param>
    /// <param name="apart">How long after the first sight a second counts; zero: at once.</param>
    /// <param name="clock">The clock <paramref name="apart"/> is read from; null: the system's.</param>
    public TextSights(int slots, TimeSpan apart = default, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(System.Numerics.BitOperations.IsPow2(slots), true, nameof(slots));
        _hashes       = new uint[slots];
        _apartSeconds = (uint)apart.TotalSeconds;
        _seconds      = _apartSeconds == 0 ? null : new uint[slots];
        _clock        = clock ?? TimeProvider.System;
    }

    /// <summary>The slots for a pool of <paramref name="texts"/> places: as many, a power of two, <paramref name="most"/> at the most.</summary>
    public static int SlotsFor(int texts, int most) => (int)Math.Min((uint)most, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)texts));

    /// <summary>
    /// True when <paramref name="text"/> was seen before — and, with a time apart, that long ago. Otherwise this is its
    /// first sight, remembered (<paramref name="first"/>), or it comes too soon after that one, which stays the first.
    /// </summary>
    public bool Again(ReadOnlySpan<char> text, out bool first)
    {
        ulong full = Hash(MemoryMarshal.AsBytes(text));
        uint  hash = Math.Max(1, (uint)(full >> 32));
        uint  slot = (uint)full & (uint)(_hashes.Length - 1);
        uint  now  = _seconds is null ? 0 : (uint)(_clock.GetTimestamp() / _clock.TimestampFrequency);
        first = Volatile.Read(ref _hashes[slot]) != hash;
        if (!first) return _seconds is null || now - Volatile.Read(ref _seconds[slot]) >= _apartSeconds;

        if (_seconds is not null) Volatile.Write(ref _seconds[slot], now);   // before the hash: whoever reads the hash reads a time no older than it
        Volatile.Write(ref _hashes[slot], hash);
        return false;
    }

    /// <summary>Eight bytes a round, a multiply and a shift, as the index's <c>Utf8Hash</c>: every round is one to one, so texts that differ in one of them differ here.</summary>
    private static ulong Hash(ReadOnlySpan<byte> text)
    {
        ulong h = Seed ^ (ulong)text.Length;
        for (; text.Length >= 8; text = text[8..]) h = Round(h ^ BinaryPrimitives.ReadUInt64LittleEndian(text));
        ulong tail = 0;
        for (int i = 0; i < text.Length; i++) tail |= (ulong)text[i] << (8 * i);
        h  = Round(h ^ tail);
        h *= 0x94D049BB133111EBUL;
        return h ^ (h >> 32);

        static ulong Round(ulong h)
        {
            h *= 0xBF58476D1CE4E5B9UL;
            return h ^ (h >> 29);
        }
    }
}
