using System.Numerics;
using System.Runtime.CompilerServices;
using MessagePack;

namespace Ameto.Otel;

/// <summary>
/// The message template a sender carries beside a rendered body: the record attribute
/// <c>{OriginalFormat}</c>.
///
/// <para>A .NET sender told to send the formatted message puts the rendered text in the body and the
/// template it was rendered from in this attribute; left alone it sends the template as the body and
/// no such attribute. Events of the first kind had their rendered text for a template, each its own,
/// and nothing that groups by template could group them.</para>
///
/// <para>The rule, the same on the three roads — <see cref="OtlpLogMapper"/> states it, and the JSON
/// and protobuf parsers are pinned to it: the record's FIRST attribute of that name decides. A
/// non-empty string whose every hole names an attribute of the record becomes the event's template
/// and leaves the property map: the header is its one copy, as it is the service's. Anything else —
/// another kind of value, an empty string, a hole no attribute fills — leaves the body the template
/// and the attribute an ordinary property, which every later <c>{OriginalFormat}</c> is too.</para>
///
/// <para>Why the holes are checked. The server keeps the template and the properties, and no rendered
/// text: the page renders one from the other (<c>clef-renderer.ts</c>). A template with a hole nothing
/// fills would be shown with the hole in it, where the body it replaced had the value. So a hole here
/// is what that renderer takes for one — from a <c>{</c> to the first <c>}</c> after it, with at least
/// one character between — and is looked up as it looks one up: the text before the first <c>:</c> or
/// <c>,</c>, trimmed, without one leading <c>@</c> or <c>$</c>. Only the record's own attributes
/// count, which is stricter than the page (it reads the resource's too) and errs to the body. A
/// doubled brace is no escape to that renderer, so a template with one keeps its rendered body.</para>
///
/// <para>The parsers ask after the record's attributes are written, of the msgpack they wrote: the
/// body and the attributes come in either order, and what a hole names is known only at the end.</para>
/// </summary>
internal static class OtlpMessageTemplate
{
    /// <summary>The attribute's key.</summary>
    public const string KeyText = "{OriginalFormat}";

    /// <summary>
    /// The most holes a template may name and still be taken. They are marked in one 64-bit word as the
    /// record's keys go by, so the check is one pass over the record however the template is written;
    /// no sender's template comes near it, and one past it keeps its body.
    /// </summary>
    public const int MaxHoles = 64;

    private static ReadOnlySpan<byte> Key => "{OriginalFormat}"u8;

    /// <summary>The key as both parsers write it: a msgpack fixstr of 16 bytes.</summary>
    private static ReadOnlySpan<byte> PackedKey =>
    [
        0xB0, (byte)'{', (byte)'O', (byte)'r', (byte)'i', (byte)'g', (byte)'i', (byte)'n', (byte)'a', (byte)'l',
        (byte)'F', (byte)'o', (byte)'r', (byte)'m', (byte)'a', (byte)'t', (byte)'}',
    ];

    /// <summary>Where, in a record's pairs, the attribute that became the template lies: the whole pair, to leave out of the map, and its text.</summary>
    public readonly record struct Taken(int PairStart, int PairEnd, int TextStart, int TextLength);

    /// <summary>
    /// Whether the record whose own attributes are <paramref name="pairs"/> — <paramref name="count"/>
    /// msgpack key and value pairs, as a parser wrote them, without the <c>@tr</c> and <c>@sp</c> it
    /// adds — carries its template in <c>{OriginalFormat}</c>, and where. Allocates nothing.
    /// </summary>
    public static bool TryTake(ReadOnlyMemory<byte> pairs, int count, out Taken taken)
    {
        // Nearly every record: no such key anywhere in its pairs, which one vectorised search says.
        if (count == 0 || pairs.Span.IndexOf(PackedKey) < 0)
        {
            taken = default;
            return false;
        }
        return Find(pairs, count, out taken);
    }

    /// <summary>The first pair whose key is the attribute's — the bytes found above may as well lie inside a value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Find(ReadOnlyMemory<byte> pairs, int count, out Taken taken)
    {
        taken = default;
        var r = new MessagePackReader(pairs);
        for (int i = 0; i < count; i++)
        {
            int at = (int)r.Consumed;
            if (!ReadKey(ref r, out var key) || !key.SequenceEqual(Key))
            {
                r.Skip();
                continue;
            }

            // The first one decides, whatever it holds.
            if (r.NextMessagePackType != MessagePackType.String || !r.TryReadStringSpan(out var text) || text.IsEmpty)
                return false;
            int end = (int)r.Consumed;
            var found = new Taken(at, end, end - text.Length, text.Length);
            if (!HolesAreFilled(pairs, count, text)) return false;
            taken = found;
            return true;
        }
        return false;
    }

    /// <summary>A pair's key, read; false for one that is no string, which is passed over.</summary>
    private static bool ReadKey(ref MessagePackReader r, out ReadOnlySpan<byte> key)
    {
        if (r.NextMessagePackType == MessagePackType.String) return r.TryReadStringSpan(out key);
        key = default;
        r.Skip();
        return false;
    }

    /// <summary>Whether every hole of <paramref name="template"/> is named by a key among the pairs.</summary>
    private static bool HolesAreFilled(ReadOnlyMemory<byte> pairs, int count, ReadOnlySpan<byte> template)
    {
        Span<int> starts  = stackalloc int[MaxHoles];
        Span<int> lengths = stackalloc int[MaxHoles];
        int holes = 0;
        for (int from = 0; ;)
        {
            int open = IndexFrom(template, (byte)'{', from);
            if (open < 0) break;
            int close = IndexFrom(template, (byte)'}', open + 1);
            if (close < 0) break;                                   // nothing after it closes either
            if (close == open + 1) { from = close; continue; }      // "{}" is no hole
            if (holes == MaxHoles) return false;
            HoleKey(template, open + 1, close, out starts[holes], out lengths[holes]);
            holes++;
            from = close + 1;
        }
        if (holes == 0) return true;

        ulong missing = holes == MaxHoles ? ulong.MaxValue : (1UL << holes) - 1;
        var r = new MessagePackReader(pairs);
        for (int i = 0; i < count && missing != 0; i++)
        {
            bool named = ReadKey(ref r, out var key);
            r.Skip();
            if (!named) continue;
            for (ulong left = missing; left != 0; left &= left - 1)
            {
                int h = BitOperations.TrailingZeroCount(left);
                if (lengths[h] == key.Length && template.Slice(starts[h], lengths[h]).SequenceEqual(key))
                    missing &= ~(1UL << h);
            }
        }
        return missing == 0;
    }

    /// <summary>
    /// The key a hole's text — <paramref name="template"/> from <paramref name="start"/> to
    /// <paramref name="end"/>, the braces left out — is looked up by: <c>Name</c> for <c>Name:000</c>,
    /// <c>Name,10</c>, <c> Name </c>, <c>@Name</c> and <c>$Name</c>.
    /// </summary>
    private static void HoleKey(ReadOnlySpan<byte> template, int start, int end, out int keyStart, out int keyLength)
    {
        int cut = template[start..end].IndexOf((byte)':');
        if (cut >= 0) end = start + cut;
        cut = template[start..end].IndexOf((byte)',');
        if (cut >= 0) end = start + cut;
        while (start < end && IsSpace(template[start])) start++;
        while (end > start && IsSpace(template[end - 1])) end--;
        // One prefix, and what follows it is not trimmed again: "{@ Name}" looks up " Name".
        if (start < end && template[start] is (byte)'@' or (byte)'$') start++;
        keyStart  = start;
        keyLength = end - start;
    }

    /// <summary>
    /// White space as the renderer's trim has it, of one byte. Its others (U+00A0, U+FEFF, the Unicode
    /// spaces) stay in the key here, and such a hole finds no attribute: the body stays.
    /// </summary>
    private static bool IsSpace(byte b) => b == (byte)' ' || (b >= 0x09 && b <= 0x0D);

    private static int IndexFrom(ReadOnlySpan<byte> text, byte value, int from)
    {
        int at = text[from..].IndexOf(value);
        return at < 0 ? -1 : from + at;
    }
}
