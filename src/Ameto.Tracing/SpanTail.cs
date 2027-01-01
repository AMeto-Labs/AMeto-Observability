using System.Buffers.Binary;

namespace Ameto.Tracing;

/// <summary>
/// WHERE WHAT A SPAN HAS BESIDES ITS ATTRIBUTES LIES (<see cref="SpanMore"/>), in the ring and in memory: right behind them, with its
/// own length after it.
///
/// <code>
/// attributes | more | length of more, uint32
/// </code>
///
/// <para>Most spans have nothing of the kind, and then the attributes are all there is. Which of the two it is says the SIGN of the
/// length that is kept of it all, which no length needs: a field of its own would have cost every span four bytes, here and in the ring.</para>
/// </summary>
internal static class SpanTail
{
    private const int HasMore = int.MinValue, LengthBytes = sizeof(uint);

    /// <summary>The length as it is kept: of the attributes, or of all three with the sign that says so.</summary>
    public static int LengthOf(int attributes, int more) => more == 0 ? attributes : attributes + more + LengthBytes | HasMore;

    /// <summary>How many bytes a length that is kept so stands for.</summary>
    public static int Bytes(int length) => length & int.MaxValue;

    /// <summary>The attributes among the bytes of a span.</summary>
    public static ReadOnlySpan<byte> Attributes(ReadOnlySpan<byte> bytes, int length) => length >= 0 ? bytes : bytes[..^(LengthBytes + MoreIn(bytes))];

    /// <summary>What it has besides them; empty when it has nothing.</summary>
    public static ReadOnlySpan<byte> More(ReadOnlySpan<byte> bytes, int length) =>
        length >= 0 ? default : bytes[^(LengthBytes + MoreIn(bytes))..^LengthBytes];

    /// <summary>The same of bytes that are memory: for a reader that hands parts of it on.</summary>
    public static ReadOnlyMemory<byte> More(ReadOnlyMemory<byte> bytes, int length) =>
        length >= 0 ? default : bytes[^(LengthBytes + MoreIn(bytes.Span))..^LengthBytes];

    /// <summary>Writes what there is besides the attributes, and its length, into what is left behind them. Nothing when there is nothing.</summary>
    public static void Write(ReadOnlySpan<byte> more, Span<byte> to)
    {
        if (more.IsEmpty) return;
        more.CopyTo(to);
        BinaryPrimitives.WriteUInt32LittleEndian(to[more.Length..], (uint)more.Length);
    }

    private static int MoreIn(ReadOnlySpan<byte> bytes) => (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[^LengthBytes..]);
}
