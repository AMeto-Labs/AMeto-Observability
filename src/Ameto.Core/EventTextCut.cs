using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Text;
using System.Text.Unicode;
using MessagePack;

namespace Ameto.Core;

/// <summary>
/// What is kept of an event's message template or exception that is longer than its limit
/// (<c>Ingestion.MaxEventMessageBytes</c>, <c>Ingestion.MaxEventExceptionBytes</c>): the start of the
/// text, and a mark at its end that says how much was kept, of how much, and which setting bounds
/// it. The event itself is kept — its time, level, properties and trace are as they arrived.
///
/// <code>… [truncated by Ameto server: kept 1048000 of 5242880 B; limit Ingestion.MaxEventExceptionBytes]</code>
///
/// <para>WHAT IS STORED IS NEVER LONGER THAN THE LIMIT, the mark included. So a text that was cut
/// is not cut again by a replay of its log, a despill or an import under the same limit, and what
/// a build is priced for (the largest event the limits admit) holds for it. "kept" is what is
/// stored less the mark; "of" is the text as it arrived, in the bytes the limit is counted in
/// (UTF-8 for a message template, the stored payload for an exception). A template is stored as
/// UTF-8: where it arrived as bytes that are not — each such run is stored as U+FFFD, three bytes
/// — it is counted, cut and described as the text it is stored as.</para>
///
/// <para>A text ends where a character ends, and after a line break where one lies within
/// <see cref="LineSearchBytes"/> of that, so a stack trace ends on a whole frame.</para>
///
/// <para>AN EXCEPTION keeps its shape: the same map of <c>type</c>, <c>msg</c>, <c>stk</c> and
/// <c>inner</c> that <see cref="ExceptionInfo.Read"/> reads, to the depth it reads, or the one
/// string of a legacy <c>@x</c>. Its texts share the room: each keeps all of itself up to one
/// length, the longest that lets everything fit, and only a text longer than that is cut and
/// marked — a five-megabyte stack does not cost the exception its type, its message or its inner
/// exception. Keys <see cref="ExceptionInfo.Read"/> does not read, and levels below those it reads,
/// are not carried over. Every text of a cut exception is written with a four-byte length, so its
/// size does not depend on how many digits the mark has.</para>
/// </summary>
public static class EventTextCut
{
    /// <summary>
    /// The least a text limit is applied as: room for the mark on every text of an exception, and
    /// some text to put it on.
    /// </summary>
    public const int MinLimitBytes = 4 * 1024;

    /// <summary>How far back from the cut a line break is looked for.</summary>
    internal const int LineSearchBytes = 512;

    /// <summary>The setting named in the mark of a message template.</summary>
    public static ReadOnlySpan<byte> MessageSetting => "Ingestion.MaxEventMessageBytes"u8;

    /// <summary>The setting named in the mark of an exception.</summary>
    public static ReadOnlySpan<byte> ExceptionSetting => "Ingestion.MaxEventExceptionBytes"u8;

    private static ReadOnlySpan<byte> MarkStart => "\u2026 [truncated by Ameto server: kept "u8;
    private static ReadOnlySpan<byte> MarkOf    => " of "u8;
    private static ReadOnlySpan<byte> MarkLimit => " B; limit "u8;

    /// <summary>No mark is longer: two numbers of nineteen digits and the longer setting's name.</summary>
    internal const int MaxMarkBytes = 128;

    /// <summary>The length of the mark for these numbers.</summary>
    internal static int MarkBytes(long kept, long of, ReadOnlySpan<byte> setting) =>
        MarkStart.Length + Digits(kept) + MarkOf.Length + Digits(of) + MarkLimit.Length + setting.Length + 1;

    private static int Digits(long value)
    {
        int digits = 1;
        while (value >= 10) { value /= 10; digits++; }
        return digits;
    }

    /// <summary>Writes the mark; returns its length (<see cref="MarkBytes"/>).</summary>
    internal static int WriteMark(Span<byte> dest, long kept, long of, ReadOnlySpan<byte> setting)
    {
        int n = 0;
        MarkStart.CopyTo(dest);                                 n += MarkStart.Length;
        Utf8Formatter.TryFormat(kept, dest[n..], out int w);    n += w;
        MarkOf.CopyTo(dest[n..]);                               n += MarkOf.Length;
        Utf8Formatter.TryFormat(of, dest[n..], out w);          n += w;
        MarkLimit.CopyTo(dest[n..]);                            n += MarkLimit.Length;
        setting.CopyTo(dest[n..]);                              n += setting.Length;
        dest[n++] = (byte)']';
        return n;
    }

    /// <summary>
    /// What <paramref name="text"/> keeps where it has <paramref name="room"/> bytes: whole
    /// characters, and whole lines where a line ends near the cut — unless that would give up more
    /// than half of the room, as it may for a text with little of it.
    /// </summary>
    internal static int KeptOf(ReadOnlySpan<byte> text, int room)
    {
        if (room >= text.Length) return text.Length;
        int cut = Math.Max(0, room);
        // On a continuation byte: back to the start of its character, three bytes at the most. A longer
        // run is not UTF-8, and a reader makes U+FFFD of it wherever it is cut.
        for (int back = 0; back < 3 && cut > 0 && (text[cut] & 0xC0) == 0x80; back++) cut--;
        int from = Math.Max(0, cut - LineSearchBytes);
        int line = text[from..cut].LastIndexOf((byte)'\n');
        return line >= 0 && from + line + 1 >= cut / 2 ? from + line + 1 : cut;
    }

    /// <summary>
    /// Cuts a text LONGER than <paramref name="limit"/> — the caller's to see: a shorter one is given
    /// a mark all the same — into <paramref name="dest"/>, which has room for <paramref name="limit"/>
    /// bytes: its start and the mark. Returns the bytes written, at most <paramref name="limit"/> —
    /// UTF-8 whatever the text was (<see cref="CutIllFormed"/>), and what <see cref="CutMessage"/>
    /// makes of the same text as a string. <paramref name="of"/> is the mark's "of": the bytes of the
    /// text as it is stored. Allocates nothing.
    /// </summary>
    public static int Cut(ReadOnlySpan<byte> text, int limit, ReadOnlySpan<byte> setting, Span<byte> dest, out long of)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, MinLimitBytes);
        Debug.Assert(text.Length > limit, "a text within its limit is not one to cut");
        if (!Utf8.IsValid(text)) return CutIllFormed(text, limit, setting, dest, out of);
        of = text.Length;
        // "kept" is under the limit, so it has no more digits than the limit: the mark is given room at its longest.
        int kept = KeptOf(text, limit - MarkBytes(limit, text.Length, setting));
        text[..kept].CopyTo(dest);
        return kept + WriteMark(dest[kept..], kept, text.Length, setting);
    }

    private static ReadOnlySpan<byte> Replacement => "\uFFFD"u8;

    /// <summary>
    /// The cut of bytes that are not UTF-8 throughout. Such a text is STORED as UTF-8 — every run of
    /// it that is not becomes one U+FFFD, three bytes for one to three — so that is the text a limit
    /// counts and a mark describes, and the one this cuts: left as it arrived, a megabyte kept of it
    /// would be stored as more than a megabyte, and be cut again where it is written. Two passes of
    /// the text, a character at a time: the path of a text that is over its limit and ill-formed
    /// besides.
    /// </summary>
    private static int CutIllFormed(ReadOnlySpan<byte> text, int limit, ReadOnlySpan<byte> setting, Span<byte> dest, out long of)
    {
        of = 0;
        for (ReadOnlySpan<byte> rest = text; !rest.IsEmpty;)
        {
            bool whole = Rune.DecodeFromUtf8(rest, out _, out int consumed) == OperationStatus.Done;
            of  += whole ? consumed : Replacement.Length;
            rest = rest[consumed..];
        }

        // The longest start of whole characters that fits, and its last line: CutMessage's rule, in the same bytes.
        int room = limit - MarkBytes(limit, of, setting);
        int kept = 0, line = -1;
        for (ReadOnlySpan<byte> rest = text; !rest.IsEmpty;)
        {
            bool whole = Rune.DecodeFromUtf8(rest, out _, out int consumed) == OperationStatus.Done;
            int  size  = whole ? consumed : Replacement.Length;
            if (kept + size > room) break;
            if (whole) rest[..consumed].CopyTo(dest[kept..]);
            else       Replacement.CopyTo(dest[kept..]);
            kept += size;
            if (rest[0] == (byte)'\n') line = kept;
            rest = rest[consumed..];
        }
        if (line >= 0 && kept - line < LineSearchBytes) kept = line;
        return kept + WriteMark(dest[kept..], kept, of, setting);
    }

    /// <summary>
    /// A message template longer than <paramref name="limit"/> as UTF-8, cut as <see cref="Cut"/>
    /// cuts its bytes: the same start and the same mark. A new string; the path of an event over
    /// its limit, not of every event.
    /// </summary>
    public static string CutMessage(string text, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, MinLimitBytes);
        long of   = Encoding.UTF8.GetByteCount(text);
        int  room = limit - MarkBytes(limit, of, MessageSetting);

        // The longest start that is whole characters and fits, counted as UTF-8 writes it: a pair of
        // surrogates is four bytes and is not split, one without its pair is the three of U+FFFD.
        int bytes = 0, chars = 0, lineChars = -1, lineBytes = 0;
        while (chars < text.Length)
        {
            char c = text[chars];
            int size = c < 0x80 ? 1 : c < 0x800 ? 2 : 3, step = 1;
            if (char.IsHighSurrogate(c) && chars + 1 < text.Length && char.IsLowSurrogate(text[chars + 1])) { size = 4; step = 2; }
            if (bytes + size > room) break;
            bytes += size;
            chars += step;
            if (c == '\n') { lineChars = chars; lineBytes = bytes; }
        }
        // The line rule of KeptOf, in the same bytes. Its other half — not to give up more than half of the
        // room for a line — has nothing to decide here: the room is a whole limit less a mark, 4 KB or
        // more, and a line that ends within LineSearchBytes of its end ends in its second half.
        if (lineChars >= 0 && bytes - lineBytes < LineSearchBytes) { chars = lineChars; bytes = lineBytes; }

        Span<byte> mark = stackalloc byte[MaxMarkBytes];
        int markBytes = WriteMark(mark, bytes, of, MessageSetting);
        return string.Concat(text.AsSpan(0, chars), Encoding.UTF8.GetString(mark[..markBytes]));
    }

    // ── An exception ─────────────────────────────────────────────────────────

    /// <summary>A text of the payload: where its bytes start, how many there are (below zero: none), and how many are kept.</summary>
    private struct Text
    {
        public int Start, Length, Kept;
        public readonly bool Present => Length >= 0;
        public readonly bool IsCut   => Kept < Length;
        public static Text None => new() { Length = -1, Kept = -1 };
    }

    private enum Level : byte { None, Map, Legacy }

    private const int TextsALevel = 3;   // type, msg, stk — in that order

    /// <summary>
    /// An exception payload longer than <paramref name="limit"/>, cut into an array rented from the
    /// shared pool, which the caller returns: its first <paramref name="length"/> bytes are the
    /// payload to store, at most <paramref name="limit"/> — none where the payload is nothing
    /// <see cref="ExceptionInfo.Read"/> reads as an exception. The payload is one
    /// <see cref="ExceptionInfo.Validate"/> has passed; malformed bytes throw what it throws.
    ///
    /// <para><paramref name="marked"/>: a text of it was cut, and ends with the mark. False for a
    /// payload that was over its limit only by what no reader reads — a key that is none of the
    /// four, a level below the third: it is stored without that, every text it shows whole.</para>
    /// </summary>
    public static unsafe byte[] CutException(ReadOnlySpan<byte> payload, int limit, out int length, out bool marked)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, MinLimitBytes);
        // The reader walks memory, and the payload is a span of somebody's buffer — a batch's array, a
        // mapped log: it is walked where it lies, pinned for the walk (PinnedSpanMemoryManager), and not
        // copied. A copy would be megabytes rented for every such event, and kept by the pool after it.
        PinnedSpanMemoryManager view = _view ??= new PinnedSpanMemoryManager();
        byte[] dest = LargeArrayPool<byte>.Shared.Rent(limit);   // last of what may fail before the try: nothing is rented and not returned
        try
        {
            fixed (byte* bytes = payload)
            {
                view.Set(bytes, payload.Length);
                length = CutException(view.Memory, limit, dest, out marked);
            }
            return dest;
        }
        catch
        {
            LargeArrayPool<byte>.Shared.Return(dest);
            throw;
        }
        finally
        {
            view.Set(null, 0);
        }
    }

    /// <summary>This thread's view of the payload being cut: re-pointed for each, and pointing at nothing between two.</summary>
    [ThreadStatic] private static PinnedSpanMemoryManager? _view;

    /// <summary>The cut itself, into <paramref name="dest"/> of <paramref name="limit"/> bytes or more; returns the bytes written.</summary>
    internal static int CutException(ReadOnlyMemory<byte> payload, int limit, Span<byte> dest, out bool marked)
    {
        marked = false;
        Span<Text>  texts  = stackalloc Text[ExceptionInfo.MaxDepth * TextsALevel];
        Span<Level> levels = stackalloc Level[ExceptionInfo.MaxDepth];
        var reader = new MessagePackReader(payload);
        if (!Walk(ref reader, texts, levels, depth: 0)) return 0;

        int  framing = Framing(texts, levels);
        long whole   = framing;
        int  present = 0;
        foreach (ref readonly Text t in texts)
            if (t.Present) { whole += t.Length; present++; }

        ReadOnlySpan<byte> source = payload.Span;
        bool anyCut = false;
        if (whole > limit)
        {
            // Room for the texts, with a mark for each of them should each be cut. Then the longest
            // length every text may keep: the shorter ones in full, what they leave shared by the rest.
            int room = limit - framing - present * MarkBytes(limit, payload.Length, ExceptionSetting);
            Span<int> order = stackalloc int[texts.Length];
            int n = 0;
            for (int i = 0; i < texts.Length; i++)
            {
                if (!texts[i].Present) continue;
                int at = n++;
                while (at > 0 && texts[order[at - 1]].Length > texts[i].Length) { order[at] = order[at - 1]; at--; }
                order[at] = i;
            }
            for (int k = 0; k < n; k++)
            {
                int share = room / (n - k);
                if (texts[order[k]].Length <= share) { room -= texts[order[k]].Length; continue; }
                for (int j = k; j < n; j++)
                {
                    ref Text t = ref texts[order[j]];
                    t.Kept = KeptOf(source.Slice(t.Start, t.Length), share);
                }
                anyCut = true;
                break;
            }
        }

        long kept = framing;
        foreach (ref readonly Text t in texts)
            if (t.Present) kept += t.Kept;
        Span<byte> mark = stackalloc byte[MaxMarkBytes];
        int markBytes = anyCut ? WriteMark(mark, kept, payload.Length, ExceptionSetting) : 0;
        marked = anyCut;
        return Emit(source, texts, levels, depth: 0, mark[..markBytes], dest);
    }

    /// <summary>
    /// The texts of one level and of those under it, as <see cref="ExceptionInfo.Read"/> finds them:
    /// a key met again replaces what its first value gave, a <c>type</c>, <c>msg</c> or <c>stk</c>
    /// that is nil is one that is absent, an <c>inner</c> below the depth read is stepped over, and
    /// so is a key that is none of the four. False where Read answers null.
    /// </summary>
    private static bool Walk(ref MessagePackReader reader, scoped Span<Text> texts, scoped Span<Level> levels, int depth)
    {
        for (int d = depth; d < levels.Length; d++)
        {
            levels[d] = Level.None;
            texts.Slice(d * TextsALevel, TextsALevel).Fill(Text.None);
        }

        if (reader.TryReadNil()) return false;

        if (reader.NextMessagePackType == MessagePackType.String)
        {
            // Legacy @x: one string, the exception's message. An empty one is no exception.
            Text legacy = ReadText(ref reader);
            if (legacy.Length <= 0) return false;
            levels[depth] = Level.Legacy;
            texts[depth * TextsALevel + 1] = legacy;
            return true;
        }

        if (reader.NextMessagePackType != MessagePackType.Map)
        {
            reader.Skip();
            return false;
        }

        levels[depth] = Level.Map;
        int fields = reader.ReadMapHeader();
        for (int i = 0; i < fields; i++)
        {
            ExceptionInfo.ExcField field = reader.TryReadStringSpan(out ReadOnlySpan<byte> key)
                ? ExceptionInfo.ClassifyKey(key)
                : ExceptionInfo.ClassifyKey(reader.ReadString());

            switch (field)
            {
                case ExceptionInfo.ExcField.Type:    texts[depth * TextsALevel]     = ReadText(ref reader); break;
                case ExceptionInfo.ExcField.Message: texts[depth * TextsALevel + 1] = ReadText(ref reader); break;
                case ExceptionInfo.ExcField.Stack:   texts[depth * TextsALevel + 2] = ReadText(ref reader); break;
                case ExceptionInfo.ExcField.Inner:
                    if (depth + 1 < ExceptionInfo.MaxDepth) Walk(ref reader, texts, levels, depth + 1);
                    else reader.Skip();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return true;
    }

    /// <summary>A string where it lies in the payload, or none for a nil; any other value throws what <c>ReadString</c> throws for it.</summary>
    private static Text ReadText(ref MessagePackReader reader)
    {
        if (reader.TryReadNil()) return Text.None;
        if (reader.NextMessagePackType != MessagePackType.String || !reader.TryReadStringSpan(out ReadOnlySpan<byte> text))
        {
            reader.ReadString();   // not a string: the throw Read makes of it
            return Text.None;
        }
        return new Text { Start = (int)reader.Consumed - text.Length, Length = text.Length, Kept = text.Length };
    }

    private static bool HasInner(Span<Level> levels, int depth) =>
        depth + 1 < levels.Length && levels[depth + 1] != Level.None;

    /// <summary>Everything of the cut payload that is not text: map headers, keys, and a five-byte header for every text.</summary>
    private static int Framing(Span<Text> texts, Span<Level> levels)
    {
        const int TextHeader = 5;
        int bytes = 0;
        for (int d = 0; d < levels.Length && levels[d] != Level.None; d++)
        {
            if (levels[d] == Level.Legacy) { bytes += TextHeader; break; }
            bytes += 1;
            if (texts[d * TextsALevel].Present)     bytes += 1 + 4 + TextHeader;   // "type"
            if (texts[d * TextsALevel + 1].Present) bytes += 1 + 3 + TextHeader;   // "msg"
            if (texts[d * TextsALevel + 2].Present) bytes += 1 + 3 + TextHeader;   // "stk"
            if (HasInner(levels, d))                bytes += 1 + 5;                // "inner"
        }
        return bytes;
    }

    private static int Emit(ReadOnlySpan<byte> source, Span<Text> texts, Span<Level> levels, int depth, ReadOnlySpan<byte> mark, Span<byte> dest)
    {
        if (levels[depth] == Level.Legacy)
            return WriteText(dest, source, in texts[depth * TextsALevel + 1], mark);

        ref readonly Text type = ref texts[depth * TextsALevel];
        ref readonly Text msg  = ref texts[depth * TextsALevel + 1];
        ref readonly Text stk  = ref texts[depth * TextsALevel + 2];
        bool inner = HasInner(levels, depth);

        int n = 0;
        dest[n++] = (byte)(0x80 | ((type.Present ? 1 : 0) + (msg.Present ? 1 : 0) + (stk.Present ? 1 : 0) + (inner ? 1 : 0)));
        if (type.Present) { n += WriteKey(dest[n..], "type"u8); n += WriteText(dest[n..], source, in type, mark); }
        if (msg.Present)  { n += WriteKey(dest[n..], "msg"u8);  n += WriteText(dest[n..], source, in msg, mark); }
        if (stk.Present)  { n += WriteKey(dest[n..], "stk"u8);  n += WriteText(dest[n..], source, in stk, mark); }
        if (inner)        { n += WriteKey(dest[n..], "inner"u8); n += Emit(source, texts, levels, depth + 1, mark, dest[n..]); }
        return n;
    }

    private static int WriteKey(Span<byte> dest, ReadOnlySpan<byte> key)
    {
        dest[0] = (byte)(0xA0 | key.Length);
        key.CopyTo(dest[1..]);
        return 1 + key.Length;
    }

    /// <summary>A text with a four-byte length (str 32), and the mark after it where it was cut.</summary>
    private static int WriteText(Span<byte> dest, ReadOnlySpan<byte> source, in Text text, ReadOnlySpan<byte> mark)
    {
        int length = text.Kept + (text.IsCut ? mark.Length : 0);
        dest[0] = 0xDB;
        BinaryPrimitives.WriteUInt32BigEndian(dest[1..], (uint)length);
        source.Slice(text.Start, text.Kept).CopyTo(dest[5..]);
        if (text.IsCut) mark.CopyTo(dest[(5 + text.Kept)..]);
        return 5 + length;
    }
}
