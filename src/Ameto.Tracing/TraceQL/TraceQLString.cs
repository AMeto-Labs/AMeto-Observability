using System.Buffers;
using System.Text;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// TraceQL's string literals, read as Tempo reads them — by Go's rules (#214).
///
/// <list type="bullet">
/// <item><c>"…"</c> has escapes: <c>\\ \" \a \b \f \n \r \t \v</c>, a byte as <c>\x41</c> or <c>\101</c>, a
/// character as <c>\u00e9</c> or <c>\U0001f600</c>. Any other is refused, and so is a line break.</item>
/// <item><c>'…'</c> is the same with <c>\'</c> for <c>\"</c>. Tempo has no such string; this TraceQL always
/// had, and its filters are saved with it.</item>
/// <item><c>`…`</c> is what is written, a backslash included, to the next backtick; a carriage return in it
/// is dropped, as Go drops it.</item>
/// </list>
///
/// <para>A BACKSLASH USED TO STAND FOR ITSELF AND FOR THE CHARACTER AFTER IT, in all three: <c>"a\"b"</c>
/// was the four characters <c>a\"b</c>. Nothing could spell a value with a quote in it, and a pattern copied
/// from Tempo, <c>"\\d+"</c>, asked for a backslash. A filter saved then is read through
/// <see cref="FromBeforeEscapes"/>, which keeps what it asked.</para>
/// </summary>
public static class TraceQLString
{
    private static readonly SearchValues<char> StopsDouble = SearchValues.Create("\"\\\n");
    private static readonly SearchValues<char> StopsSingle = SearchValues.Create("'\\\n");

    /// <summary>
    /// The string whose opening quote is at <paramref name="pos"/>, which is left after its closing one. One
    /// without an escape is a slice of the query, copied once.
    /// </summary>
    /// <exception cref="TraceQLException">It is not closed, or holds what no string can.</exception>
    internal static string Read(ReadOnlySpan<char> src, ref int pos)
    {
        int  open  = pos;
        char quote = src[pos++];
        if (quote == '`')
        {
            int close = src[pos..].IndexOf('`');
            if (close < 0) throw NotClosed(open, quote);
            var raw = src.Slice(pos, close);
            pos += close + 1;
            return raw.Contains('\r') ? raw.ToString().Replace("\r", "") : raw.ToString();
        }

        var stops = quote == '"' ? StopsDouble : StopsSingle;
        StringBuilder? text = null;
        while (true)
        {
            int run = src[pos..].IndexOfAny(stops);
            if (run < 0) throw NotClosed(open, quote);
            var plain = src.Slice(pos, run);
            pos += run;
            switch (src[pos])
            {
                case '\\':
                    (text ??= new StringBuilder()).Append(plain);
                    ReadEscape(src, ref pos, open, quote, text);
                    break;
                case '\n':
                    throw new TraceQLException(
                        $"The string opened at position {open} has a line break at position {pos}: one is written \\n, or the string in backticks, which may hold one");
                default:
                    pos++;
                    return text is null ? plain.ToString() : text.Append(plain).ToString();
            }
        }
    }

    /// <summary>The escape whose backslash is at <paramref name="pos"/>, appended to <paramref name="text"/>.</summary>
    private static void ReadEscape(ReadOnlySpan<char> src, ref int pos, int open, char quote, StringBuilder text)
    {
        int at = pos;
        if (at + 1 >= src.Length) throw NotClosed(open, quote);
        char c = src[at + 1];
        pos += 2;
        switch (c)
        {
            case 'a':  text.Append('\a'); return;
            case 'b':  text.Append('\b'); return;
            case 'f':  text.Append('\f'); return;
            case 'n':  text.Append('\n'); return;
            case 'r':  text.Append('\r'); return;
            case 't':  text.Append('\t'); return;
            case 'v':  text.Append('\v'); return;
            case '\\': text.Append('\\'); return;
            case 'u' or 'U':
            {
                int digits = c == 'u' ? 4 : 8;
                if (!TryReadDigits(src, pos, digits, 16, out uint code))
                    throw Unfinished(open, at, src, $"\\{c} takes {digits} hexadecimal digits");
                if (!Rune.TryCreate(code, out var rune))
                    throw new TraceQLException(
                        $"The string opened at position {open} has no character at position {at}: U+{code:X4} is "
                      + (code <= 0x10FFFF ? "half of a surrogate pair" : "past U+10FFFF, the last one"));
                pos += digits;
                Span<char> utf16 = stackalloc char[2];
                text.Append(utf16[..rune.EncodeToUtf16(utf16)]);
                return;
            }
            case 'x' or (>= '0' and <= '7'):
                pos = at;
                ReadBytes(src, ref pos, open, text);
                return;
            default:
                if (c == quote) { text.Append(c); return; }
                throw new TraceQLException(
                    $"The string opened at position {open} has an unknown escape {Shown(src, at)} at position {at}: "
                  + @"a backslash is written \\, or the string in backticks, where it stands for itself");
        }
    }

    /// <summary>
    /// Bytes given one by one, <c>\xc3\xa9</c> or <c>\303\251</c>: those that follow one another are read
    /// together, as UTF-8. What is no text is refused — a string in a span is text, so none would be found.
    /// </summary>
    private static void ReadBytes(ReadOnlySpan<char> src, ref int pos, int open, StringBuilder text)
    {
        int at = pos;
        var bytes = new ArrayBufferWriter<byte>(8);
        while (pos + 1 < src.Length && src[pos] == '\\' && src[pos + 1] is 'x' or (>= '0' and <= '7'))
        {
            bool hex   = src[pos + 1] == 'x';
            int  first = hex ? pos + 2 : pos + 1, digits = hex ? 2 : 3;
            if (!TryReadDigits(src, first, digits, hex ? 16u : 8u, out uint value))
                throw Unfinished(open, pos, src, hex ? @"\x takes two hexadecimal digits" : @"a byte in octal takes three digits, as in \101");
            if (value > 255)
                throw Unfinished(open, pos, src, @"the last byte in octal is \377");
            bytes.GetSpan(1)[0] = (byte)value;
            bytes.Advance(1);
            pos = first + digits;
        }

        Span<char> utf16 = stackalloc char[2];
        for (var left = bytes.WrittenSpan; left.Length > 0;)
        {
            if (Rune.DecodeFromUtf8(left, out var rune, out int used) != OperationStatus.Done)
                throw new TraceQLException(
                    $"The string opened at position {open} has bytes at position {at} that are not UTF-8 text: {src[at..pos]}");
            text.Append(utf16[..rune.EncodeToUtf16(utf16)]);
            left = left[used..];
        }
    }

    private static bool TryReadDigits(ReadOnlySpan<char> src, int at, int count, uint radix, out uint value)
    {
        value = 0;
        if (at + count > src.Length) return false;
        foreach (char c in src.Slice(at, count))
        {
            if (!char.IsAsciiHexDigit(c)) return false;
            uint digit = (uint)(c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10);
            if (digit >= radix) return false;
            value = value * radix + digit;
        }
        return true;
    }

    private static TraceQLException NotClosed(int open, char quote) =>
        new($"The string opened at position {open} is not closed: it needs a closing {quote}");

    private static TraceQLException Unfinished(int open, int at, ReadOnlySpan<char> src, string why) =>
        new($"The string opened at position {open} has an unreadable escape {Shown(src, at)} at position {at}: {why}");

    /// <summary>The backslash and the character after it, whole where it takes two.</summary>
    private static string Shown(ReadOnlySpan<char> src, int at) =>
        src.Slice(at, Math.Min(at + 2 < src.Length && char.IsSurrogatePair(src[at + 1], src[at + 2]) ? 3 : 2, src.Length - at)).ToString();

    // ── Text written before ─────────────────────────────────────────────────────

    /// <summary>
    /// A string as it was read before it had escapes: its text as written, a quote after a backslash not its
    /// end. False when it is not closed.
    /// </summary>
    private static bool TryReadBeforeEscapes(ReadOnlySpan<char> src, ref int pos, out string value)
    {
        char quote = src[pos++];
        int  start = pos;
        while (pos < src.Length && src[pos] != quote)
        {
            if (src[pos] == '\\') pos++;
            pos++;
        }
        bool closed = pos < src.Length;
        value = closed ? src[start..pos++].ToString() : "";
        return closed;
    }

    /// <summary>
    /// A query written before strings had escapes, in words that ask the same now. Each string that would be
    /// read as another is written in backticks, <c>"\d+"</c> as <c>`\d+`</c>, which the release before reads
    /// alike, so the text holds after a rollback too; one with a backtick or a carriage return in it, which
    /// backticks cannot hold, in double quotes (<see cref="Quote"/>). The same instance when nothing changes.
    ///
    /// <para>WHATEVER ELSE THE TEXT ASKS: every quote outside a string begins one, so its strings are found
    /// without parsing it. A filter refused for another reason — <c>{ kind = abc &amp;&amp; name =~ "\d+" }</c>, which
    /// was taken then — has its strings rewritten too: whoever corrects the kind alone must not be left with
    /// a string that says another thing. Text with a string that is not closed was refused then, and is left.</para>
    /// </summary>
    public static string FromBeforeEscapes(string query)
    {
        if (!query.AsSpan().ContainsAny('\\', '\n', '\r')) return query;   // read alike, whatever it holds

        StringBuilder? text = null;
        var src = query.AsSpan();
        int copied = 0;
        for (int pos = 0; pos < src.Length;)
        {
            if (src[pos] is not ('"' or '\'' or '`')) { pos++; continue; }
            int open = pos;
            if (!TryReadBeforeEscapes(src, ref pos, out string value)) return query;
            if (ReadsAs(src, open, value)) continue;
            (text ??= new StringBuilder(query.Length + 16)).Append(src[copied..open]);
            text.Append(value.AsSpan().ContainsAny('`', '\r') ? Quote(value) : $"`{value}`");
            copied = pos;
        }
        return text is null ? query : text.Append(src[copied..]).ToString();
    }

    /// <summary>
    /// Whether the string at <paramref name="open"/> is read as <paramref name="value"/> now — and so ends
    /// where it did: one that ends sooner, at a quote a backslash used to pass, is shorter.
    /// </summary>
    private static bool ReadsAs(ReadOnlySpan<char> src, int open, string value)
    {
        try { return Read(src, ref open) == value; }
        catch (TraceQLException) { return false; }
    }

    /// <summary>The string literal for <paramref name="value"/>, in double quotes: any text at all has one.</summary>
    public static string Quote(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('"');
        foreach (char c in value)
            _ = c switch
            {
                '"'  => text.Append("\\\""),
                '\\' => text.Append(@"\\"),
                '\n' => text.Append(@"\n"),
                '\r' => text.Append(@"\r"),
                '\t' => text.Append(@"\t"),
                < ' ' or '\x7f' => text.Append(@"\x").Append(((int)c).ToString("x2")),
                _    => text.Append(c),
            };
        return text.Append('"').ToString();
    }
}
