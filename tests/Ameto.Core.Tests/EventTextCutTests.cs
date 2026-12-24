using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using MessagePack;
using Ameto.Core;
using Xunit;

namespace Ameto.Core.Tests;

/// <summary>
/// A message template or an exception longer than its limit is stored cut to the limit, with a mark
/// at the end of the cut text (<see cref="EventTextCut"/>). Held here: the mark's wording, letter for
/// letter; what is stored is never longer than the limit, the mark included, so nothing is cut a
/// second time under the same limit; a text ends where a character ends, and on a whole line where
/// one ends near; a string is cut exactly as its bytes are; and an exception stays one that
/// <see cref="ExceptionInfo.Read"/> reads, with every short text whole.
/// </summary>
public sealed partial class EventTextCutTests
{
    private const int Megabyte = 1 << 20;

    /// <summary>Throws on bytes that are not UTF-8: a character split by a cut is found by it.</summary>
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [GeneratedRegex(@"\u2026 \[truncated by Ameto server: kept (\d+) of (\d+) B; limit (Ingestion\.MaxEvent(?:Message|Exception)Bytes)\]", RegexOptions.CultureInvariant)]
    private static partial Regex Mark();

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] Cut(byte[] text, int limit) => Cut(text, limit, out _);

    private static byte[] Cut(byte[] text, int limit, out long of)
    {
        byte[] dest = new byte[limit];
        int n = EventTextCut.Cut(text, limit, EventTextCut.MessageSetting, dest, out of);
        return dest[..n];
    }

    /// <summary>A stack trace of <paramref name="bytes"/> bytes: lines of a frame each, the last one filled out with letters.</summary>
    private static string Frames(int bytes, string method = "Run")
    {
        var sb = new StringBuilder(bytes + 128);
        for (int i = 0; sb.Length < bytes; i++)
            sb.Append("   at Sample.Pipeline.Stage").Append(i % 97).Append('.').Append(method).Append("(Context context) in /src/Sample/Pipeline.cs:line ").Append(i).Append('\n');
        sb.Length = bytes - 1;
        sb.Append('.');
        return sb.ToString();
    }

    // ── The mark ─────────────────────────────────────────────────────────────

    /// <summary>The mark as it was agreed, letter for letter, for each of the two settings.</summary>
    [Fact]
    public void TheMarkReadsAsItWasAgreed()
    {
        Span<byte> dest = stackalloc byte[EventTextCut.MaxMarkBytes];

        int n = EventTextCut.WriteMark(dest, 1048576, 5242880, EventTextCut.ExceptionSetting);
        Assert.Equal("… [truncated by Ameto server: kept 1048576 of 5242880 B; limit Ingestion.MaxEventExceptionBytes]", Encoding.UTF8.GetString(dest[..n]));
        Assert.Equal(n, EventTextCut.MarkBytes(1048576, 5242880, EventTextCut.ExceptionSetting));

        n = EventTextCut.WriteMark(dest, 4000, 4097, EventTextCut.MessageSetting);
        Assert.Equal("… [truncated by Ameto server: kept 4000 of 4097 B; limit Ingestion.MaxEventMessageBytes]", Encoding.UTF8.GetString(dest[..n]));
        Assert.Equal(n, EventTextCut.MarkBytes(4000, 4097, EventTextCut.MessageSetting));

        // The longest a mark can be has room.
        n = EventTextCut.WriteMark(dest, long.MaxValue, long.MaxValue, EventTextCut.ExceptionSetting);
        Assert.InRange(n, 1, EventTextCut.MaxMarkBytes);
    }

    /// <summary>
    /// A text of five megabytes under a limit of one: its start is kept as it was, to the end of a
    /// line; the mark follows on a line of its own and says how many bytes of the text were kept,
    /// of how many, and by which setting.
    /// </summary>
    [Fact]
    public void ACutTextIsItsStartAndTheMark()
    {
        byte[] text = Utf8(Frames(5 * Megabyte));
        byte[] cut  = Cut(text, Megabyte, out long of);
        Assert.Equal(5 * Megabyte, of);

        string stored = Strict.GetString(cut);
        Match  mark   = Assert.Single(Mark().Matches(stored));
        Assert.Equal(stored.Length, mark.Index + mark.Length);
        int kept = int.Parse(mark.Groups[1].Value);
        Assert.Equal("5242880", mark.Groups[2].Value);
        Assert.Equal("Ingestion.MaxEventMessageBytes", mark.Groups[3].Value);

        Assert.Equal(cut.Length - Encoding.UTF8.GetByteCount(mark.Value), kept);
        Assert.True(cut.AsSpan(0, kept).SequenceEqual(text.AsSpan(0, kept)), "the kept part is not the start of the text");
        Assert.Equal((byte)'\n', cut[kept - 1]);
        Assert.InRange(cut.Length, Megabyte - 700, Megabyte);
    }

    /// <summary>
    /// What is stored is never longer than the limit, the mark included — and wastes none of it: a
    /// text with no line to end on is cut within a few bytes of the limit.
    /// </summary>
    [Theory]
    [InlineData(4096, 4097)]
    [InlineData(4096, Megabyte)]
    [InlineData(4097, 9000)]
    [InlineData(9999, 10_000)]
    [InlineData(10_000, 10_001)]
    [InlineData(65_536, 65_537)]
    [InlineData(Megabyte, Megabyte + 1)]
    [InlineData(Megabyte, 8 * Megabyte)]
    public void WhatIsStoredIsNeverLongerThanTheLimit(int limit, int length)
    {
        byte[] cut = Cut(Utf8(new string('a', length)), limit);
        Assert.InRange(cut.Length, limit - 4, limit);

        // And so it is not a text to cut under the same limit: a replay, a despill or an import leaves it as it is.
        Assert.False(cut.Length > limit);
        Assert.Single(Mark().Matches(Strict.GetString(cut)));
    }

    /// <summary>A text cut under one limit and cut again under a lower one has one mark: the first went with the end it stood at.</summary>
    [Fact]
    public void ATextCutAgainUnderALowerLimitHasOneMark()
    {
        byte[] once  = Cut(Utf8(Frames(300_000)), 100_000);
        byte[] twice = Cut(once, 50_000);

        Match mark = Assert.Single(Mark().Matches(Strict.GetString(twice)));
        Assert.Equal(once.Length.ToString(), mark.Groups[2].Value);
        Assert.InRange(twice.Length, 50_000 - 700, 50_000);
    }

    [Fact]
    public void ALimitBelowTheLeastIsNotOneToCutTo()
    {
        Assert.Equal(4096, EventTextCut.MinLimitBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => Cut(Utf8(new string('a', 5000)), 4095));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventTextCut.CutMessage(new string('a', 5000), 4095));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventTextCut.CutException(new byte[5000], 4095, out _, out _));
    }

    // ── Where a text ends ────────────────────────────────────────────────────

    /// <summary>
    /// A character of four bytes on the boundary: with room that ends at its first byte, inside it,
    /// or at its last, it is left out whole; with room for all four it is kept whole.
    /// </summary>
    [Fact]
    public void ACharacterOnTheBoundaryIsKeptWholeOrNotAtAll()
    {
        byte[] text = Utf8("aaaa\U0001F600bbbb");
        Assert.Equal(12, text.Length);

        Assert.Equal(4, EventTextCut.KeptOf(text, 4));
        Assert.Equal(4, EventTextCut.KeptOf(text, 5));
        Assert.Equal(4, EventTextCut.KeptOf(text, 6));
        Assert.Equal(4, EventTextCut.KeptOf(text, 7));
        Assert.Equal(8, EventTextCut.KeptOf(text, 8));
        Assert.Equal(9, EventTextCut.KeptOf(text, 9));

        // Two and three bytes a letter.
        Assert.Equal(2, EventTextCut.KeptOf(Utf8("яяя"), 3));
        Assert.Equal(3, EventTextCut.KeptOf(Utf8("語語語"), 5));
        Assert.Equal(6, EventTextCut.KeptOf(Utf8("語語語"), 6));

        // Room for all of it, and for none of it.
        Assert.Equal(12, EventTextCut.KeptOf(text, 12));
        Assert.Equal(12, EventTextCut.KeptOf(text, 4000));
        Assert.Equal(0, EventTextCut.KeptOf(text, 0));
        Assert.Equal(0, EventTextCut.KeptOf(text, -5));
    }

    /// <summary>
    /// The same through the cut itself: a text of four-byte characters after zero to three letters
    /// puts the end of the room on each byte of a character in turn. What is stored is UTF-8 with no
    /// character split, and less than one character short of the room.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ACutNeverSplitsACharacter(int lettersFirst)
    {
        byte[] text = Utf8(new string('a', lettersFirst) + string.Concat(Enumerable.Repeat("\U0001F600", 3000)));
        byte[] cut  = Cut(text, 4096);

        string stored = Strict.GetString(cut);
        Match  mark   = Assert.Single(Mark().Matches(stored));
        int    kept   = int.Parse(mark.Groups[1].Value);
        Assert.Equal(0, (kept - lettersFirst) % 4);
        Assert.InRange(cut.Length, 4096 - 4 - 3, 4096);
        Assert.DoesNotContain('\uFFFD', stored);
    }

    /// <summary>
    /// A text ends after a line break where one lies within 512 bytes of the cut — a stack trace
    /// ends on a whole frame — and at the cut where none does. A text with little room keeps what
    /// it can: a line is not ended on where that gives up more than half of the room.
    /// </summary>
    [Fact]
    public void ATextEndsOnAWholeLineWhereOneEndsNear()
    {
        byte[] near = Utf8(new string('a', 900) + "\n" + new string('b', 2000));
        Assert.Equal(901, EventTextCut.KeptOf(near, 1000));
        Assert.Equal(901, EventTextCut.KeptOf(near, 901));
        Assert.Equal(900, EventTextCut.KeptOf(near, 900));     // the break itself is past the room
        Assert.Equal(901, EventTextCut.KeptOf(near, 1412));    // 512 back from 1412 is 900: the break is the first byte looked at
        Assert.Equal(1413, EventTextCut.KeptOf(near, 1413));   // and here it is one byte too far

        // The last of several.
        byte[] lines = Utf8("one\ntwo\nthree\nfour");
        Assert.Equal(14, EventTextCut.KeptOf(lines, 16));

        // Little room: "a\n" and a long line. Ending on the break would keep 2 bytes of 10.
        byte[] little = Utf8("a\n" + new string('b', 100));
        Assert.Equal(10, EventTextCut.KeptOf(little, 10));
        Assert.Equal(2, EventTextCut.KeptOf(little, 4));       // 2 of 4 is half: taken
        Assert.Equal(2, EventTextCut.KeptOf(little, 3));
    }

    // ── A string is cut as its bytes are ─────────────────────────────────────

    /// <summary>The letters a text is made of, by name: half of a surrogate pair is not a value a test's name can carry.</summary>
    private static string Unit(string alphabet) => alphabet switch
    {
        "one byte"     => "a",
        "two bytes"    => "я",
        "three bytes"  => "語",
        "four bytes"   => "\U0001F600",
        "half a pair"  => "\uD83D",
        "mixed"        => "aя語\U0001F600",
        "lines"        => "line of text\n",
        "mixed lines"  => "я\n語\U0001F600\uDE00a",
        _              => throw new ArgumentException(alphabet),
    };

    public static TheoryData<string> Alphabets() =>
        new() { "one byte", "two bytes", "three bytes", "four bytes", "half a pair", "mixed", "lines", "mixed lines" };

    /// <summary>
    /// A template that reaches the engine as a string (<see cref="EventTextCut.CutMessage"/>) and one
    /// the endpoint cuts as bytes (<see cref="EventTextCut.Cut"/>) are stored as the same text, for
    /// letters of one to four bytes, for half of a surrogate pair by itself — stored as U+FFFD, and
    /// counted as its three bytes — and at every place a limit can fall inside a character.
    /// </summary>
    [Theory]
    [MemberData(nameof(Alphabets))]
    public void AStringIsCutAsItsBytesAre(string alphabet)
    {
        string unit = Unit(alphabet);
        foreach (int limit in (int[])[4096, 4097, 4098, 4099, 4100, 5003, 65_536])
        foreach (int over in (int[])[1, 2, 3, 4, 5, 600, 100_000])
        {
            var sb = new StringBuilder();
            int bytes = 0, unitBytes = Encoding.UTF8.GetByteCount(unit);
            while (bytes < limit + over) { sb.Append(unit); bytes += unitBytes; }
            string text = sb.ToString();

            string cut      = EventTextCut.CutMessage(text, limit);
            byte[] asBytes  = Cut(Utf8(text), limit);
            byte[] asString = Utf8(cut);

            Assert.True(asString.AsSpan().SequenceEqual(asBytes), $"{alphabet}, limit {limit}, {over} over: the string was cut to {asString.Length} bytes and its bytes to {asBytes.Length}");
            Assert.InRange(asString.Length, 1, limit);
            Match mark = Assert.Single(Mark().Matches(cut));
            Assert.Equal(bytes.ToString(), mark.Groups[2].Value);
            Assert.Equal(asString.Length - Encoding.UTF8.GetByteCount(mark.Value), int.Parse(mark.Groups[1].Value));
            Assert.True(text.StartsWith(cut[..mark.Index], StringComparison.Ordinal), "the kept part is not the start of the text");
        }
    }

    /// <summary>
    /// A line break is looked for as far back from the end of a string as from the end of its bytes:
    /// at every distance from the cut, for letters of one byte and of two.
    /// </summary>
    [Theory]
    [InlineData('a')]
    [InlineData('я')]
    public void ALineBreakIsFoundInAStringWhereItIsFoundInItsBytes(char letter)
    {
        const int limit = 4096;
        int letterBytes = Encoding.UTF8.GetByteCount([letter]);
        int ended = 0, whole = 0;
        for (int before = 3000 / letterBytes; before * letterBytes < limit; before++)
        {
            string text = new string(letter, before) + "\n" + new string('b', 6000);
            string cut  = EventTextCut.CutMessage(text, limit);
            Assert.True(Utf8(cut).AsSpan().SequenceEqual(Cut(Utf8(text), limit)), $"a break after {before} letters of {letterBytes} byte(s)");

            Match mark = Assert.Single(Mark().Matches(cut));
            if (cut[mark.Index - 1] == '\n') ended++; else whole++;
        }
        // Both sides of the distance were met: texts that end on the break, and texts whose break is too far back.
        Assert.True(ended > 100 && whole > 100, $"{ended} ended on the break, {whole} did not");
    }

    /// <summary>Bytes that are not UTF-8, by name: a test's name carries no such bytes.</summary>
    private static byte[] IllFormed(string kind) => kind switch
    {
        "no character at all"   => [0xFF],
        "a lead without a tail" => [(byte)'a', 0xC3, (byte)'b'],
        "two of three"          => [0xE2, 0x82, (byte)'a'],
        "three of four"         => [(byte)'a', (byte)'b', 0xF0, 0x9F, 0x98],
        "half a pair as bytes"  => [0xED, 0xA0, 0x80, (byte)'a'],
        "a tail by itself"      => [0x80, (byte)'\n', (byte)'a'],
        "among whole letters"   => [.. "aя語\U0001F600\n"u8, 0xFE, .. "line of text\n"u8, 0xF0, 0x9F],
        _                       => throw new ArgumentException(kind),
    };

    public static TheoryData<string> IllFormedKinds() =>
        new() { "no character at all", "a lead without a tail", "two of three", "three of four", "half a pair as bytes", "a tail by itself", "among whole letters" };

    /// <summary>
    /// A template that arrives as bytes that are not UTF-8 is STORED as UTF-8 — each run that is no
    /// character as U+FFFD, three bytes — and is counted and cut as that text: what the cut of its
    /// bytes gives is what the cut of the string they are read as gives, byte for byte. So it is
    /// UTF-8, within the limit as it is stored, and not a text to cut a second time; and its mark
    /// counts the bytes of the text as it is stored, not as it arrived. For every place a limit can
    /// fall in such a run, and for a text that ends part way through a character.
    /// </summary>
    [Theory]
    [MemberData(nameof(IllFormedKinds))]
    public void BytesThatAreNotUtf8AreCutAsTheTextTheyAreStoredAs(string kind)
    {
        byte[] unit = IllFormed(kind);
        foreach (int limit in (int[])[4096, 4097, 4098, 4099, 4100, 5003])
        foreach (int over in (int[])[1, 2, 3, 4, 5, 600, 30_000])
        foreach (int torn in (int[])[0, 1, 2])
        {
            var bytes = new List<byte>();
            while (bytes.Count < limit + over + torn) bytes.AddRange(unit);
            bytes.RemoveRange(bytes.Count - torn, torn);   // an end part way through the unit, the text still past its limit
            byte[] text = [.. bytes];
            string read = Encoding.UTF8.GetString(text);

            byte[] cut = Cut(text, limit, out long of);

            Assert.Equal(Encoding.UTF8.GetByteCount(read), of);
            Assert.True(cut.AsSpan().SequenceEqual(Utf8(EventTextCut.CutMessage(read, limit))),
                        $"{kind}, limit {limit}, {over} over, {torn} off the end: the bytes were not cut as the text they are read as");
            Assert.InRange(cut.Length, 1, limit);
            string stored = Strict.GetString(cut);
            Match  mark   = Assert.Single(Mark().Matches(stored));
            Assert.Equal(Encoding.UTF8.GetByteCount(read).ToString(), mark.Groups[2].Value);
            Assert.Equal(cut.Length - Encoding.UTF8.GetByteCount(mark.Value), int.Parse(mark.Groups[1].Value));
            Assert.True(read.StartsWith(stored[..mark.Index], StringComparison.Ordinal), "the kept part is not the start of the text as it is read");
        }
    }

    /// <summary>
    /// A line break is looked for as far back in bytes that are not UTF-8 as in the text they are
    /// stored as: at every distance from the cut, behind a byte that is no character.
    /// </summary>
    [Fact]
    public void ALineBreakIsFoundInBytesThatAreNotUtf8WhereItIsFoundInTheirText()
    {
        const int limit = 4096;
        int ended = 0, whole = 0;
        for (int before = 3000; before < limit; before++)
        {
            byte[] text = [0xFF, .. Utf8(new string('a', before) + "\n" + new string('b', 6000))];
            byte[] cut  = Cut(text, limit);
            Assert.True(cut.AsSpan().SequenceEqual(Utf8(EventTextCut.CutMessage(Encoding.UTF8.GetString(text), limit))), $"a break after {before} letters");

            string stored = Strict.GetString(cut);
            if (stored[Mark().Match(stored).Index - 1] == '\n') ended++; else whole++;
        }
        Assert.True(ended > 100 && whole > 100, $"{ended} ended on the break, {whole} did not");
    }

    /// <summary>A pair of surrogates is never split: the string ends before it or after it.</summary>
    [Fact]
    public void AStringNeverEndsInsideASurrogatePair()
    {
        string text = string.Concat(Enumerable.Repeat("\U0001F600", 3000));
        for (int limit = 4096; limit < 4104; limit++)
        {
            string cut  = EventTextCut.CutMessage(text, limit);
            Match  mark = Assert.Single(Mark().Matches(cut));
            Assert.Equal(0, mark.Index % 2);
            Assert.False(char.IsHighSurrogate(cut[mark.Index - 1]));
            Strict.GetString(Utf8(cut));
            Assert.DoesNotContain('\uFFFD', cut);
        }
    }

    // ── An exception ─────────────────────────────────────────────────────────

    /// <summary>A map of these keys and values in this order: a text, nil, bytes written as they are, or a number.</summary>
    private static byte[] Map(params (string Key, object? Value)[] entries)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(entries.Length);
        foreach ((string key, object? value) in entries)
        {
            w.Write(key);
            switch (value)
            {
                case null:       w.WriteNil(); break;
                case string s:   w.Write(s); break;
                case byte[] raw: w.WriteRaw(raw); break;
                case int i:      w.Write(i); break;
                default:         throw new ArgumentException(value.GetType().Name);
            }
        }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static byte[] Text(string text)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.Write(text);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static ExceptionInfo? Read(byte[] payload)
    {
        var reader = new MessagePackReader(payload);
        var read   = ExceptionInfo.Read(ref reader);
        Assert.True(reader.End, "the payload has bytes after its exception");
        return read;
    }

    private static byte[] CutException(byte[] payload, int limit) => CutException(payload, limit, out _);

    private static byte[] CutException(byte[] payload, int limit, out bool marked)
    {
        byte[] dest = new byte[limit];
        int n = EventTextCut.CutException((ReadOnlyMemory<byte>)payload, limit, dest, out marked);
        return dest[..n];
    }

    /// <summary>The one mark of a cut exception: every text of it that was cut ends with the same.</summary>
    private static string MarkOf(byte[] payload, byte[] cut)
    {
        var marks = Mark().Matches(Encoding.UTF8.GetString(cut)).Select(m => m.Value).Distinct().ToList();
        string mark = Assert.Single(marks);
        Match m = Mark().Match(mark);
        Assert.Equal(payload.Length.ToString(), m.Groups[2].Value);
        Assert.Equal("Ingestion.MaxEventExceptionBytes", m.Groups[3].Value);
        return mark;
    }

    /// <summary>A text that was cut: the start of what it was, and the mark.</summary>
    private static void AssertCut(string was, string? stored, string mark)
    {
        Assert.NotNull(stored);
        Assert.EndsWith(mark, stored, StringComparison.Ordinal);
        string start = stored[..^mark.Length];
        Assert.True(start.Length < was.Length && was.StartsWith(start, StringComparison.Ordinal), "the kept part is not the start of the text");
    }

    /// <summary>
    /// An exception with a stack of five megabytes under a limit of one: its type and its message
    /// are whole, its stack is its first frames — whole ones — and the mark; the payload is within
    /// the limit, and is one both readers of an exception take. The mark's "kept" is what is stored
    /// less the mark, its "of" the payload as it arrived.
    /// </summary>
    [Fact]
    public void AnExceptionWithALongStackKeepsItsTypeItsMessageAndItsFirstFrames()
    {
        string stack   = Frames(5 * Megabyte);
        byte[] payload = Map(("type", "System.InvalidOperationException"), ("msg", "The stage did not finish"), ("stk", stack));

        byte[] cut = CutException(payload, Megabyte);

        Assert.InRange(cut.Length, Megabyte - 700, Megabyte);
        Assert.True(ExceptionInfo.Validate(cut));
        ExceptionInfo read = Read(cut)!;
        Assert.Equal("System.InvalidOperationException", read.Type);
        Assert.Equal("The stage did not finish", read.Message);
        Assert.Null(read.Inner);

        string mark = MarkOf(payload, cut);
        AssertCut(stack, read.StackTrace, mark);
        Assert.EndsWith("\n" + mark, read.StackTrace, StringComparison.Ordinal);
        Assert.Equal(cut.Length - Encoding.UTF8.GetByteCount(mark), int.Parse(Mark().Match(mark).Groups[1].Value));

        // Under the same limit it is not an exception to cut again.
        Assert.False(cut.Length > Megabyte);
    }

    /// <summary>
    /// The texts share the room. Two long ones are each cut to about half of it, each with the
    /// mark; a short one beside a long one is whole, and the long one has all the rest.
    /// </summary>
    [Fact]
    public void TheTextsOfAnExceptionShareTheRoom_TheShortOnesWhole()
    {
        string message = new('m', 3 * Megabyte);
        string stack   = Frames(3 * Megabyte);
        byte[] both    = Map(("type", "Sample.StageException"), ("msg", message), ("stk", stack));

        byte[] cut  = CutException(both, Megabyte);
        var    read = Read(cut)!;
        string mark = MarkOf(both, cut);
        Assert.InRange(cut.Length, Megabyte - 700, Megabyte);
        Assert.Equal("Sample.StageException", read.Type);
        AssertCut(message, read.Message, mark);
        AssertCut(stack, read.StackTrace, mark);
        Assert.InRange(read.Message!.Length - read.StackTrace!.Length, 0, 600);   // the stack ends on a line, up to 512 bytes back
        Assert.InRange(read.Message.Length, Megabyte / 2 - 400, Megabyte / 2);

        string shortMessage = new('m', 10_000);
        byte[] one = Map(("type", "Sample.StageException"), ("msg", shortMessage), ("stk", stack));
        cut  = CutException(one, Megabyte);
        read = Read(cut)!;
        mark = MarkOf(one, cut);
        Assert.Equal(shortMessage, read.Message);
        AssertCut(stack, read.StackTrace, mark);
        Assert.InRange(cut.Length, Megabyte - 700, Megabyte);
    }

    /// <summary>
    /// Inner exceptions are kept to the depth a reader reads them, three levels, and all their
    /// texts share the room: three stacks of a megabyte under a limit of one are each about a
    /// third, the types and messages whole. A level below those is not carried over, as a reader
    /// never shows it.
    /// </summary>
    [Fact]
    public void InnerExceptionsAreKeptToTheDepthTheyAreReadAt()
    {
        string s1 = Frames(Megabyte, "Outer"), s2 = Frames(Megabyte, "Middle"), s3 = Frames(Megabyte, "Inmost");
        byte[] fourth  = Map(("type", "Sample.Fourth"), ("stk", Frames(Megabyte, "Fourth")));
        byte[] third   = Map(("type", "Sample.Third"), ("msg", "inmost"), ("stk", s3), ("inner", fourth));
        byte[] second  = Map(("type", "Sample.Second"), ("msg", "middle"), ("stk", s2), ("inner", third));
        byte[] payload = Map(("type", "Sample.First"), ("msg", "outer"), ("stk", s1), ("inner", second));

        byte[] cut = CutException(payload, Megabyte);

        Assert.InRange(cut.Length, Megabyte - 3 * 700, Megabyte);
        Assert.True(ExceptionInfo.Validate(cut));
        string mark = MarkOf(payload, cut);
        var first = Read(cut)!;
        Assert.Equal(("Sample.First", "outer"), (first.Type, first.Message));
        AssertCut(s1, first.StackTrace, mark);
        var middle = first.Inner!;
        Assert.Equal(("Sample.Second", "middle"), (middle.Type, middle.Message));
        AssertCut(s2, middle.StackTrace, mark);
        var inmost = middle.Inner!;
        Assert.Equal(("Sample.Third", "inmost"), (inmost.Type, inmost.Message));
        AssertCut(s3, inmost.StackTrace, mark);
        Assert.Null(inmost.Inner);
        Assert.InRange(first.StackTrace!.Length, Megabyte / 3 - 800, Megabyte / 3);
        Assert.DoesNotContain("Sample.Fourth", Encoding.UTF8.GetString(cut), StringComparison.Ordinal);
    }

    /// <summary>
    /// At the least limit there is, 4 KB, an exception of nine long texts — three at each of three
    /// levels — still fits: each keeps a start and has its mark.
    /// </summary>
    [Fact]
    public void NineLongTextsFitTheLeastLimit()
    {
        string T(char c) => new(c, 20_000);
        byte[] third   = Map(("type", T('g')), ("msg", T('h')), ("stk", T('i')));
        byte[] second  = Map(("type", T('d')), ("msg", T('e')), ("stk", T('f')), ("inner", third));
        byte[] payload = Map(("type", T('a')), ("msg", T('b')), ("stk", T('c')), ("inner", second));

        byte[] cut = CutException(payload, EventTextCut.MinLimitBytes);

        Assert.InRange(cut.Length, EventTextCut.MinLimitBytes - 64, EventTextCut.MinLimitBytes);
        Assert.True(ExceptionInfo.Validate(cut));
        string mark = MarkOf(payload, cut);
        Assert.Equal(9, Mark().Matches(Encoding.UTF8.GetString(cut)).Count);
        var level = Read(cut);
        foreach (string letters in (string[])["abc", "def", "ghi"])
        {
            Assert.NotNull(level);
            AssertCut(T(letters[0]), level.Type, mark);
            AssertCut(T(letters[1]), level.Message, mark);
            AssertCut(T(letters[2]), level.StackTrace, mark);
            Assert.InRange(level.Type.Length - mark.Length, 300, 400);
            level = level.Inner;
        }
        Assert.Null(level);
    }

    /// <summary>A legacy <c>@x</c>, one string, stays one string: its start and the mark. So does one in the place of an inner exception.</summary>
    [Fact]
    public void ALegacyExceptionStaysOneString()
    {
        string text    = Frames(2 * Megabyte);
        byte[] payload = Text(text);

        byte[] cut = CutException(payload, 65_536);

        Assert.Equal(0xDB, cut[0]);
        Assert.InRange(cut.Length, 65_536 - 700, 65_536);
        Assert.True(ExceptionInfo.Validate(cut));
        var read = Read(cut)!;
        Assert.Equal("Exception", read.Type);
        AssertCut(text, read.Message, MarkOf(payload, cut));
        Assert.Null(read.StackTrace);

        byte[] outer = Map(("type", "Sample.Outer"), ("inner", payload));
        cut  = CutException(outer, 65_536);
        read = Read(cut)!;
        Assert.Equal("Sample.Outer", read.Type);
        Assert.Equal("Exception", read.Inner!.Type);
        AssertCut(text, read.Inner.Message, MarkOf(outer, cut));
    }

    /// <summary>
    /// What a reader makes of a payload decides what is kept of it: a key met twice counts by its
    /// last value, a text that is nil is one that is absent, and an inner exception replaced by nil
    /// is gone.
    /// </summary>
    [Fact]
    public void AKeyMetTwiceCountsByItsLastValue()
    {
        string stack   = Frames(200_000);
        byte[] dropped = Map(("type", "Sample.Dropped"), ("stk", Frames(100_000, "Dropped")));
        byte[] payload = Map(
            ("stk", "the first stack"), ("type", "Sample.First"), ("msg", "said once"), ("inner", dropped),
            ("stk", stack), ("type", null), ("msg", null), ("inner", null));

        var was = Read(payload)!;
        Assert.Equal(("Exception", null, stack, null), (was.Type, was.Message, was.StackTrace, was.Inner));

        byte[] cut  = CutException(payload, 65_536);
        var    read = Read(cut)!;
        Assert.Equal(("Exception", null, null), (read.Type, read.Message, read.Inner));
        AssertCut(stack, read.StackTrace, MarkOf(payload, cut));
        Assert.InRange(cut.Length, 65_536 - 700, 65_536);
        Assert.DoesNotContain("Sample.Dropped", Encoding.UTF8.GetString(cut), StringComparison.Ordinal);
    }

    /// <summary>
    /// A payload that is over its limit only for what no reader reads of it — a key that is none of
    /// the four — loses that and nothing else: every text is whole, and there is no mark.
    /// </summary>
    [Fact]
    public void WhatNoReaderReadsIsNotCarriedOver()
    {
        byte[] payload = Map(("type", "Sample.Wide"), ("data", new string('d', 200_000)), ("msg", "said"), ("code", 7), ("stk", "   at Sample.Run()"));

        byte[] cut = CutException(payload, 65_536, out bool marked);

        Assert.False(marked);
        Assert.InRange(cut.Length, 1, 100);
        Assert.Empty(Mark().Matches(Encoding.UTF8.GetString(cut)));
        var read = Read(cut)!;
        Assert.Equal(("Sample.Wide", "said", "   at Sample.Run()", null), (read.Type, read.Message, read.StackTrace, read.Inner));
    }

    /// <summary>A payload a reader takes for no exception has nothing to keep: nil, an empty legacy string, a value that is neither a map nor a string.</summary>
    [Fact]
    public void WhatIsNoExceptionHasNothingToKeep()
    {
        Assert.Empty(CutException([0xC0], 4096));
        Assert.Empty(CutException(Text(""), 4096));
        Assert.Empty(CutException([0x93, 0x01, 0x02, 0x03], 4096));
        Assert.Empty(CutException([0x2A], 4096));
    }

    /// <summary>Bytes that are not MessagePack, or end part way, throw as they do for the reader of an exception; nothing is returned for them.</summary>
    [Fact]
    public void MalformedBytesThrow()
    {
        byte[] whole = Map(("type", "Sample.Torn"), ("stk", Frames(10_000)));
        byte[] torn  = whole[..5000];
        Assert.ThrowsAny<Exception>(() => CutException(torn, 4096));
        Assert.ThrowsAny<Exception>(() => EventTextCut.CutException(torn, 4096, out _, out _));

        // A text that is not a text.
        Assert.ThrowsAny<Exception>(() => CutException(Map(("type", 5), ("stk", new string('s', 9000))), 4096));
    }

    /// <summary>The cut the engine calls — from a span, into an array of the shared pool — gives the same bytes.</summary>
    [Fact]
    public void TheCutIntoARentedArrayIsTheSame()
    {
        byte[] payload  = Map(("type", "Sample.Pooled"), ("msg", new string('m', 50_000)), ("stk", Frames(90_000)));
        byte[] expected = CutException(payload, 8192);

        byte[] rented = EventTextCut.CutException(payload.AsSpan(), 8192, out int length, out bool marked);
        try
        {
            Assert.True(marked);
            Assert.True(rented.Length >= 8192);
            Assert.True(rented.AsSpan(0, length).SequenceEqual(expected));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        rented = EventTextCut.CutException([0xC0], 8192, out length, out marked);
        ArrayPool<byte>.Shared.Return(rented);
        Assert.Equal(0, length);
        Assert.False(marked);
    }

    /// <summary>
    /// The limit is held to the byte. A payload that is over it only by what no reader reads, and
    /// whose texts fill the limit exactly as they are stored — a map of three texts is 29 bytes of
    /// keys and headers beside them — is stored whole, at the limit, with no mark; with one byte
    /// more of stack it is cut and marked.
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(65_536)]
    public void TextsThatFillTheLimitExactlyAreStoredWhole_AndAByteMoreIsCut(int limit)
    {
        const string type = "Sample.Edge", msg = "said";
        string stack = new('s', limit - 29 - type.Length - msg.Length);

        byte[] fits = Map(("type", type), ("data", new string('d', 5000)), ("msg", msg), ("stk", stack));
        byte[] cut  = CutException(fits, limit, out bool marked);

        Assert.False(marked);
        Assert.Equal(limit, cut.Length);
        Assert.Empty(Mark().Matches(Encoding.UTF8.GetString(cut)));
        var read = Read(cut)!;
        Assert.True((read.Type, read.Message, read.StackTrace) == (type, msg, stack), "a text that fits was not stored as it was");

        byte[] over = Map(("type", type), ("data", new string('d', 5000)), ("msg", msg), ("stk", stack + "s"));
        cut = CutException(over, limit, out marked);

        Assert.True(marked);
        Assert.InRange(cut.Length, limit - 2 * EventTextCut.MaxMarkBytes, limit);
        read = Read(cut)!;
        Assert.Equal((type, msg), (read.Type, read.Message));
        AssertCut(stack + "s", read.StackTrace, MarkOf(over, cut));
    }

    /// <summary>
    /// The room is used to the byte, and never passed. One text of letters with no line to end on
    /// — by itself as a legacy exception, or the only text of a map — is stored at exactly the limit.
    /// Two texts, one exactly as long as an equal share of the room: that one is whole, and the
    /// other has all the rest — what is stored is the limit less the one mark that was kept room
    /// for and not needed.
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(65_536)]
    public void TheRoomIsUsedToTheByte(int limit)
    {
        byte[] legacy = Text(new string('m', limit * 2));
        byte[] cut    = CutException(legacy, limit, out bool marked);
        Assert.True(marked);
        Assert.Equal(limit, cut.Length);
        AssertKeptIsStoredLessMarks(legacy, cut, marks: 1);

        byte[] one = Map(("stk", new string('s', limit * 2)));
        cut = CutException(one, limit);
        Assert.Equal(limit, cut.Length);
        AssertKeptIsStoredLessMarks(one, cut, marks: 1);

        // A map of a message and a stack is 19 bytes beside its texts, and room is kept for a mark on
        // each. The mark's length goes with the payload's, which goes with the message's: found by trying.
        byte[]? two = null;
        string message = "";
        int markBytes = 0;
        for (long of = 1000; two is null; of *= 10)
        {
            Assert.True(of < 1_000_000_000, "no payload has the length its mark was sized for");
            markBytes = EventTextCut.MarkBytes(limit, of, EventTextCut.ExceptionSetting);
            message   = new string('m', (limit - 19 - 2 * markBytes) / 2);
            byte[] tried = Map(("msg", message), ("stk", new string('s', limit * 3)));
            if (EventTextCut.MarkBytes(limit, tried.Length, EventTextCut.ExceptionSetting) == markBytes) two = tried;
        }

        cut = CutException(two, limit);

        Assert.Equal(limit - markBytes, cut.Length);
        var read = Read(cut)!;
        Assert.True(read.Message == message, "the text as long as its share was not kept whole");
        AssertCut(new string('s', limit * 3), read.StackTrace, MarkOf(two, cut));
        AssertKeptIsStoredLessMarks(two, cut, marks: 1);
    }

    /// <summary>The mark's "kept" is what is stored less the marks in it.</summary>
    private static void AssertKeptIsStoredLessMarks(byte[] payload, byte[] cut, int marks)
    {
        string mark = MarkOf(payload, cut);
        Assert.Equal(marks, Mark().Matches(Encoding.UTF8.GetString(cut)).Count);
        Assert.Equal(cut.Length - marks * Encoding.UTF8.GetByteCount(mark), int.Parse(Mark().Match(mark).Groups[1].Value));
    }

    /// <summary>
    /// Exceptions of every shape a sender may give — one to four levels, each text there or not,
    /// short or far past the limit, in letters of one to four bytes with line breaks among them —
    /// under limits from the least up. Whatever the shape: the cut payload is within the limit, is
    /// read by both readers, has the levels and the texts the original is read with, each text
    /// either as it was or its start with the mark, no character split; and where the texts did not
    /// fit, at least one of them has the mark, which gives the sizes of the whole.
    /// </summary>
    [Fact]
    public void AnExceptionOfAnyShapeIsCutToOneThatReadsTheSame()
    {
        var rng = new Random(20261224);
        string[] letters = ["a", "я", "語", "\U0001F600", "\n", "at Sample.Run() ", "\r\n"];

        string? RandomText(int limit)
        {
            int kind = rng.Next(10);
            if (kind == 0) return null;
            int bytes = kind switch { 1 => 0, < 5 => rng.Next(1, 200), < 8 => rng.Next(limit / 4, limit), _ => rng.Next(limit, limit * 3) };
            var sb = new StringBuilder();
            for (int n = 0; n < bytes;) { string l = letters[rng.Next(letters.Length)]; sb.Append(l); n += Encoding.UTF8.GetByteCount(l); }
            return sb.ToString();
        }

        byte[] RandomLevel(int limit, int levels, List<(string? Type, string? Message, string? Stack)> texts)
        {
            (string? type, string? msg, string? stk) = (RandomText(limit), RandomText(limit), RandomText(limit));
            if (texts.Count < ExceptionInfo.MaxDepth) texts.Add((type, msg, stk));
            var entries = new List<(string, object?)>();
            if (type is not null || rng.Next(2) == 0) entries.Add(("type", type));
            if (msg  is not null || rng.Next(2) == 0) entries.Add(("msg", msg));
            if (stk  is not null || rng.Next(2) == 0) entries.Add(("stk", stk));
            if (rng.Next(4) == 0) entries.Add(("extra", "not read"));
            if (levels > 1) entries.Add(("inner", RandomLevel(limit, levels - 1, texts)));
            // Keys in any order.
            for (int i = entries.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); (entries[i], entries[j]) = (entries[j], entries[i]); }
            return Map([.. entries]);
        }

        int cutOnes = 0;
        for (int round = 0; round < 400; round++)
        {
            int limit = rng.Next(3) == 0 ? EventTextCut.MinLimitBytes : rng.Next(EventTextCut.MinLimitBytes, 30_000);
            var texts = new List<(string? Type, string? Message, string? Stack)>();
            byte[] payload = RandomLevel(limit, rng.Next(1, 5), texts);
            if (payload.Length <= limit) continue;   // not one the engine cuts

            byte[] cut = CutException(payload, limit);

            Assert.InRange(cut.Length, 1, limit);
            Assert.True(ExceptionInfo.Validate(cut), $"round {round}: the cut payload is not one a reader takes");
            var marks = Mark().Matches(Encoding.UTF8.GetString(cut)).Select(m => m.Value).Distinct().ToList();
            Assert.InRange(marks.Count, 0, 1);
            string? mark = marks.Count == 1 ? MarkOf(payload, cut) : null;
            if (mark is not null) cutOnes++;

            ExceptionInfo? was = Read(payload), read = Read(cut);
            int marked = 0;
            for (int level = 0; level < texts.Count; level++)
            {
                Assert.NotNull(was);
                Assert.NotNull(read);
                Same(was.Type, read.Type);
                Same(was.Message, read.Message);
                Same(was.StackTrace, read.StackTrace);
                (was, read) = (was.Inner, read.Inner);
            }
            Assert.Null(was);
            Assert.Null(read);
            if (mark is not null)
                Assert.Equal(cut.Length - marked * Encoding.UTF8.GetByteCount(mark), int.Parse(Mark().Match(mark).Groups[1].Value));

            void Same(string? before, string? after)
            {
                if (before == after) return;
                Assert.NotNull(mark);
                AssertCut(before!, after, mark);
                Assert.DoesNotContain('\uFFFD', after!);
                marked++;
            }
        }
        Assert.InRange(cutOnes, 100, 400);
    }
}
