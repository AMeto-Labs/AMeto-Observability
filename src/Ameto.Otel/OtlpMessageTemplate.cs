using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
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
/// and protobuf parsers are pinned to it: the record's FIRST attribute of that name decides. It
/// becomes the event's template, and leaves the property map (the header is its one copy, as it is
/// the service's), when it is a non-empty string and
/// <list type="bullet">
/// <item>every hole in it names ONE attribute of the record, and</item>
/// <item>its text outside the holes is the body's: the body begins with what stands before the
/// first hole, ends with what stands after the last, and holds the pieces between in their order
/// — a template with no hole is the body itself. A record with no string body, or an empty one,
/// has no text to disagree with.</item>
/// </list>
/// Anything else — another kind of value, an empty string, a hole no attribute fills or two do, a
/// text the body does not have — leaves the body the template and the attribute an ordinary
/// property, which every later <c>{OriginalFormat}</c> is too.</para>
///
/// <para>WHY SO STRICT. The server keeps the template and the properties, and no rendered text: the
/// page renders one from the other (<c>clef-renderer.ts</c>). Once the template is taken the body
/// is kept nowhere, so the template is taken only when what the page will show is what the body
/// said, but for how a value is written (a number's format, a null).
/// <list type="bullet">
/// <item>A template with a hole nothing fills would be shown with the hole in it, where the body
/// had the value. So a hole here is what that renderer takes for one — from a <c>{</c> to the first
/// <c>}</c> after it, with at least one character between — and is looked up as it looks one up:
/// the text before the first <c>:</c> or <c>,</c>, trimmed, without one leading <c>@</c> or
/// <c>$</c>. Only the record's own attributes count, which is stricter than the page (it reads the
/// resource's too) and errs to the body.</item>
/// <item>A name two attributes carry — a scope's value beside the message's own, or one name in
/// two holes — is shown by the page with the last of them, whichever the body was rendered with.</item>
/// <item>An attribute cut short on its way (a limit on attribute values at the sender or in a
/// collector) is a template that says less than the body; the body, which no such limit cuts, is
/// then the text to keep. The comparison is of the template's bytes as they are: a doubled brace
/// is no escape to the page's renderer, the body has one brace where the template has two, and
/// such a template keeps its rendered body.</item>
/// </list></para>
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
    /// <param name="body">The record's body when it is a string; empty for any other, and for none.</param>
    public static bool TryTake(ReadOnlyMemory<byte> pairs, int count, ReadOnlySpan<byte> body, out Taken taken)
    {
        // Nearly every record: no such key anywhere in its pairs, which one vectorised search says.
        if (count == 0 || pairs.Span.IndexOf(PackedKey) < 0)
        {
            taken = default;
            return false;
        }
        return Find(pairs, count, body, out taken);
    }

    /// <summary>The first pair whose key is the attribute's — the bytes found above may as well lie inside a value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Find(ReadOnlyMemory<byte> pairs, int count, ReadOnlySpan<byte> body, out Taken taken)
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
            if (!Fits(pairs, count, text, body)) return false;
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

    /// <summary>
    /// Whether <paramref name="template"/> is one to take: every hole of it named by one key among
    /// the pairs, and its text outside the holes found in <paramref name="body"/> as the summary says.
    /// </summary>
    private static bool Fits(ReadOnlyMemory<byte> pairs, int count, ReadOnlySpan<byte> template, ReadOnlySpan<byte> body)
    {
        Span<int> starts  = stackalloc int[MaxHoles];
        Span<int> lengths = stackalloc int[MaxHoles];
        bool compare = !body.IsEmpty;
        int  holes   = 0;
        int  text    = 0;   // where the template's text after the last hole begins
        int  read    = 0;   // how much of the body the text before it has taken
        for (int from = 0; ;)
        {
            int open = IndexFrom(template, (byte)'{', from);
            if (open < 0) break;
            int close = IndexFrom(template, (byte)'}', open + 1);
            if (close < 0) break;                                   // nothing after it closes either
            if (close == open + 1) { from = close; continue; }      // "{}" is no hole
            if (holes == MaxHoles) return false;
            if (!HoleKey(template, open + 1, close, out starts[holes], out lengths[holes])) return false;
            if (compare && !Follows(body, ref read, template[text..open], first: holes == 0)) return false;
            holes++;
            from = text = close + 1;
        }
        if (compare)
        {
            // What stands after the last hole ends the body; a template with no hole is all of it.
            var tail = template[text..];
            if (holes == 0 ? !body.SequenceEqual(tail) : body.Length - read < tail.Length || !body.EndsWith(tail)) return false;
        }
        if (holes == 0) return true;

        // Every pair is read, not only until the holes are filled: a second attribute of a hole's name is asked after.
        ulong all     = holes == MaxHoles ? ulong.MaxValue : (1UL << holes) - 1;
        ulong missing = all;
        var r = new MessagePackReader(pairs);
        for (int i = 0; i < count; i++)
        {
            bool named = ReadKey(ref r, out var key);
            r.Skip();
            if (!named) continue;
            ulong filled = 0;
            for (ulong left = all; left != 0; left &= left - 1)
            {
                int h = BitOperations.TrailingZeroCount(left);
                if (lengths[h] == key.Length && template.Slice(starts[h], lengths[h]).SequenceEqual(key))
                    filled |= 1UL << h;
            }
            if ((filled & ~missing) != 0) return false;   // an attribute before this one has the name
            missing &= ~filled;
        }
        return missing == 0;
    }

    /// <summary>
    /// The text before a hole, looked for in the body from where the text before it ended: the first
    /// piece begins the body, and a later one is taken where it first comes — which leaves the most
    /// of the body to the pieces after it.
    /// </summary>
    private static bool Follows(ReadOnlySpan<byte> body, ref int read, ReadOnlySpan<byte> piece, bool first)
    {
        if (first)
        {
            if (!body.StartsWith(piece)) return false;
            read = piece.Length;
            return true;
        }
        int found = body[read..].IndexOf(piece);
        if (found < 0) return false;
        read += found + piece.Length;
        return true;
    }

    /// <summary>
    /// The key a hole's text — <paramref name="template"/> from <paramref name="start"/> to
    /// <paramref name="end"/>, the braces left out — is looked up by: <c>Name</c> for <c>Name:000</c>,
    /// <c>Name,10</c>, <c> Name </c>, <c>@Name</c> and <c>$Name</c>. False for a name the page would
    /// look up by another: one with a white space that is not ASCII at an end. The page trims those
    /// too, and a sender names the attribute by the hole's text as it is written — the attribute
    /// would be found here and not there.
    /// </summary>
    private static bool HoleKey(ReadOnlySpan<byte> template, int start, int end, out int keyStart, out int keyLength)
    {
        int cut = template[start..end].IndexOf((byte)':');
        if (cut >= 0) end = start + cut;
        cut = template[start..end].IndexOf((byte)',');
        if (cut >= 0) end = start + cut;
        while (start < end && IsSpace(template[start])) start++;
        while (end > start && IsSpace(template[end - 1])) end--;
        bool trimmedMore = start < end && EndsInWideSpace(template[start..end]);
        // One prefix, and what follows it is not trimmed again: "{@ Name}" looks up " Name".
        if (start < end && template[start] is (byte)'@' or (byte)'$') start++;
        keyStart  = start;
        keyLength = end - start;
        return !trimmedMore;
    }

    /// <summary>White space as the renderer's trim has it, of one byte.</summary>
    private static bool IsSpace(byte b) => b == (byte)' ' || (b >= 0x09 && b <= 0x0D);

    /// <summary>
    /// Whether the text begins or ends with a white space of more than one byte: U+00A0, U+FEFF, the
    /// Unicode spaces and line ends — what the renderer's trim takes besides <see cref="IsSpace"/>.
    /// (U+0085 is one here and not there, which errs to the body.)
    /// </summary>
    private static bool EndsInWideSpace(ReadOnlySpan<byte> text) =>
        (text[0] >= 0x80 && Rune.DecodeFromUtf8(text, out var first, out _) == OperationStatus.Done && IsWideSpace(first))
     || (text[^1] >= 0x80 && Rune.DecodeLastFromUtf8(text, out var last, out _) == OperationStatus.Done && IsWideSpace(last));

    private static bool IsWideSpace(Rune rune) => Rune.IsWhiteSpace(rune) || rune.Value == 0xFEFF;

    private static int IndexFrom(ReadOnlySpan<byte> text, byte value, int from)
    {
        int at = text[from..].IndexOf(value);
        return at < 0 ? -1 : from + at;
    }
}
