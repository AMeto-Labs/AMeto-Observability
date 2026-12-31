using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Ameto.Core;
using Ameto.Tracing;
using MessagePack;

namespace Ameto.Otel;

/// <summary>
/// The status text, the events and the links of a span (<see cref="SpanMore"/>), put together by either parser as they come,
/// AND THE BOUNDS THEY ARE HELD TO, in one place for both: a parser writes the attributes of an event or a link where
/// <see cref="Attributes"/> says and then says what else it is; what is kept of it is decided here.
///
/// <para><b>The bounds.</b> <see cref="MaxEvents"/> events and <see cref="MaxLinks"/> links, as many as an SDK records by
/// default, and <see cref="MaxBytes"/> in all, of which the events, the links and the status text have a room each: a
/// span is handed over whole and lies in memory whole, so that what one may weigh has to be known. What is left out is
/// counted, and the span says so.</para>
///
/// <para><b>An exception before the other events.</b> It is what the events of a span are read for, and often its last. Where
/// one finds the events full, the last of the others give up theirs, until it has <see cref="RoomOfAnException"/>; but none
/// does for one that would not fit then either. The order of what stays is the order it was sent in.</para>
///
/// <para><b>A text that is too long is cut</b>, not its event: a stack trace costs neither the exception's type nor its
/// message. All texts of an event keep up to one length, the longest that lets everything fit, and one that is cut ends
/// with the mark the logs cut theirs with (<see cref="EventTextCut"/>). An exception with so much besides that this does not
/// help keeps what makes it one: its type, its message and its stack. A link keeps its ids, which are what it is for,
/// and its attributes only while the ids of the links to come still have room.</para>
///
/// <para>One to a thread, made for the first span that has any of this; it allocates nothing after its buffers have grown.</para>
/// </summary>
internal sealed class SpanMoreBuilder
{
    internal const int MaxEvents = 128;
    internal const int MaxLinks  = 128;

    /// <summary>The longest there is: the three rooms, and the heads and the counts.</summary>
    internal const int MaxBytes = EventsRoom + LinksRoom + StatusRoom + FrameBytes;

    internal const int EventsRoom = 44 * 1024;
    internal const int LinksRoom  = 12 * 1024;
    internal const int StatusRoom =  8 * 1024 - FrameBytes;
    private  const int FrameBytes = 64;

    /// <summary>What an exception finds at the least, unless those before it have it: the last of the other events make room.</summary>
    internal const int RoomOfAnException = 16 * 1024;

    /// <summary>An event is cut to what room there is only while there is this much. Less is a stump, and it is left out.</summary>
    internal const int LeastRoomToCut = 4 * 1024;

    /// <summary>What every text of a cut event keeps at the least, its mark included.</summary>
    internal const int LeastText = 256;

    /// <summary>The head of an event's array and its time at the longest.</summary>
    private const int EventHead = 1 + 9;

    /// <summary>A link without attributes: the head, two ids with two bytes before each, an empty map.</summary>
    private const int BareLink = 1 + 2 + 16 + 2 + 8 + 1;

    /// <summary>A buffer that has grown past this is not kept over a batch. An ordinary stack trace fits.</summary>
    private const int MaxKeptScratch = 16 * 1024;

    /// <summary>What the mark of a cut text says of the limit.</summary>
    internal static ReadOnlySpan<byte> Limit => "64 KB a span"u8;

    /// <summary>An event that is kept: its name and attributes in <see cref="_events"/>, and what is said only when all is known.</summary>
    private struct Kept
    {
        public int  Start;
        public int  Length;
        public long TimeNano;
        public bool IsException;
    }

    [ThreadStatic] private static SpanMoreBuilder? _ofThread;

    private readonly Kept[] _kept = new Kept[MaxEvents];
    private ArrayBufferWriter<byte> _pairs  = new(256);
    private ArrayBufferWriter<byte> _events = new(1024);
    private ArrayBufferWriter<byte> _links  = new(256);
    private ArrayBufferWriter<byte> _whole  = new(1024);

    private int  _eventCount;     // of _kept
    private int  _otherCount;     // of those, the ones that are no exception
    private int  _eventBytes;     // what they take, the heads included
    private int  _otherBytes;     // of that, what those take that are no exception
    private int  _linkCount;
    private uint _leftOutEvents;
    private uint _leftOutLinks;

    /// <summary>How many events, and links, the sender says that it dropped itself.</summary>
    public uint SenderDroppedEvents, SenderDroppedLinks;

    /// <summary>This thread's, with nothing in it yet: for the first thing a span has of all this.</summary>
    public static SpanMoreBuilder OfNewSpan()
    {
        var builder = _ofThread ??= new SpanMoreBuilder();
        builder._events.ResetWrittenCount();
        builder._links.ResetWrittenCount();
        builder._eventCount = builder._otherCount = builder._eventBytes = builder._otherBytes = builder._linkCount = 0;
        builder._leftOutEvents = builder._leftOutLinks = 0;
        builder.SenderDroppedEvents = builder.SenderDroppedLinks = 0;
        return builder;
    }

    /// <summary>The batch is over: what has grown large is not kept for the next.</summary>
    public static void ReleaseScratch()
    {
        if (_ofThread is not { } builder) return;
        if (builder._pairs.Capacity  > MaxKeptScratch) builder._pairs  = new(256);
        if (builder._events.Capacity > MaxKeptScratch) builder._events = new(1024);
        if (builder._links.Capacity  > MaxKeptScratch) builder._links  = new(256);
        if (builder._whole.Capacity  > MaxKeptScratch) builder._whole  = new(1024);
    }

    /// <summary>Where the attributes of the next event or link go, a key and its value after another. Empty.</summary>
    public ArrayBufferWriter<byte> Attributes()
    {
        _pairs.ResetWrittenCount();
        return _pairs;
    }

    /// <summary>An event of the span, with the attributes written since <see cref="Attributes"/>.</summary>
    /// <param name="timeNano">As it was sent; 0 or less when it was not.</param>
    /// <param name="attributes">How many pairs there are.</param>
    public void Event(long timeNano, ReadOnlySpan<byte> name, int attributes)
    {
        name = Valid(name);
        bool isException = name.SequenceEqual(SpanMore.ExceptionEvent);
        long bytes       = WholeBytes(name, attributes);
        if (isException && (_eventCount == MaxEvents || bytes > EventsRoom - _eventBytes)) MakeRoomForAnException(name, ref attributes, ref bytes);

        int room  = EventsRoom - _eventBytes;
        int most  = _eventCount == MaxEvents ? 0
                  : bytes <= room            ? int.MaxValue
                  : room >= LeastRoomToCut   ? LengthOfTexts(name, attributes, room - EventHead) : 0;
        if (most == 0) { _leftOutEvents++; return; }

        int start = _events.WrittenCount;
        if (most == int.MaxValue) WriteWhole(name, attributes);
        else                      WriteCut(name, attributes, most);
        int length = _events.WrittenCount - start;
        _kept[_eventCount++] = new Kept { Start = start, Length = length, TimeNano = timeNano, IsException = isException };
        _eventBytes += EventHead + length;
        if (isException) return;
        _otherCount++;
        _otherBytes += EventHead + length;
    }

    /// <summary>An event that cannot be read: there is nothing in it to keep.</summary>
    public void LeaveOutEvent() => _leftOutEvents++;

    /// <summary>
    /// For an exception that finds too little: reduces it to its own three attributes when it would not fit cut either, whoever made room, and has the last
    /// of the other events make as much as it then needs. They stay when all that they have would not do.
    /// </summary>
    private void MakeRoomForAnException(ReadOnlySpan<byte> name, ref int attributes, ref long bytes)
    {
        int room = EventsRoom - _eventBytes, most = Math.Min(Math.Max(room, RoomOfAnException), room + _otherBytes);
        if (bytes > most && (most < LeastRoomToCut || LengthOfTexts(name, attributes, most - EventHead) == 0))
        {
            attributes = KeepWhatMakesItOne(attributes);
            bytes      = WholeBytes(name, attributes);
        }
        if (_eventCount - _otherCount == MaxEvents || most < Math.Min(bytes, LeastRoomToCut)) return;
        while ((_eventCount == MaxEvents || EventsRoom - _eventBytes < Math.Min(bytes, RoomOfAnException)) && TryLeaveOutLastOther()) { }
    }

    /// <summary>A link of the span, with the attributes written since <see cref="Attributes"/>.</summary>
    public void Link(TraceId trace, SpanId span, int attributes)
    {
        if (_linkCount == MaxLinks) { _leftOutLinks++; return; }

        long bytes = _links.WrittenCount + (BareLink - 1) + MapHeadBytes(attributes) + (long)_pairs.WrittenCount;
        bool fits  = bytes <= LinksRoom - BareLink * (MaxLinks - _linkCount - 1);

        var w = new MessagePackWriter(_links);
        w.WriteArrayHeader(3);
        w.WriteBinHeader(16);
        trace.WriteTo(w.GetSpan(16));
        w.Advance(16);
        w.WriteBinHeader(8);
        BinaryPrimitives.WriteUInt64BigEndian(w.GetSpan(8), span.RawValue);
        w.Advance(8);
        w.WriteMapHeader(fits ? attributes : 0);
        if (fits) w.WriteRaw(_pairs.WrittenSpan);
        w.Flush();
        _linkCount++;
    }

    /// <summary>A link that names no span: there is nothing in it to keep.</summary>
    public void LeaveOutLink() => _leftOutLinks++;

    /// <summary>All of it as the store keeps it, or nothing when the span said nothing. The next span on this thread overwrites it.</summary>
    /// <param name="startNano">The start of the span, which the times of its events are said from.</param>
    public ReadOnlySpan<byte> Finish(long startNano, ReadOnlySpan<byte> statusText)
    {
        int parts = _leftOutLinks       > 0 ? 7
                  : _leftOutEvents      > 0 ? 6
                  : SenderDroppedLinks  > 0 ? 5
                  : SenderDroppedEvents > 0 ? 4
                  : _linkCount          > 0 ? 3
                  : _eventCount         > 0 ? 2
                  : statusText.IsEmpty      ? 0 : 1;
        if (parts == 0) return default;

        _whole.ResetWrittenCount();
        var w = new MessagePackWriter(_whole);
        w.WriteArrayHeader(parts);
        if (statusText.IsEmpty) w.WriteNil();
        else                    WriteText(ref w, Valid(statusText), StatusRoom);
        if (parts > 1)
        {
            w.WriteArrayHeader(_eventCount);
            foreach (ref readonly Kept e in _kept.AsSpan(0, _eventCount))
            {
                w.WriteArrayHeader(3);
                if (e.TimeNano > 0) w.Write(e.TimeNano - startNano);
                else                w.WriteNil();
                w.WriteRaw(_events.WrittenSpan.Slice(e.Start, e.Length));
            }
        }
        if (parts > 2)
        {
            w.WriteArrayHeader(_linkCount);
            w.WriteRaw(_links.WrittenSpan);
        }
        if (parts > 3) w.Write(SenderDroppedEvents);
        if (parts > 4) w.Write(SenderDroppedLinks);
        if (parts > 5) w.Write(_leftOutEvents);
        if (parts > 6) w.Write(_leftOutLinks);
        w.Flush();
        return _whole.WrittenSpan;
    }

    /// <summary>Takes back the last event that is no exception; false when there is none. Its bytes stay where they are, and go with the span.</summary>
    private bool TryLeaveOutLastOther()
    {
        if (_otherCount == 0) return false;
        int at = _eventCount - 1;
        while (_kept[at].IsException) at--;
        _eventBytes -= EventHead + _kept[at].Length;
        _otherBytes -= EventHead + _kept[at].Length;
        _eventCount--;
        _otherCount--;
        _leftOutEvents++;
        Array.Copy(_kept, at + 1, _kept, at, _eventCount - at);
        return true;
    }

    private void WriteWhole(ReadOnlySpan<byte> name, int attributes)
    {
        var w = new MessagePackWriter(_events);
        w.WriteString(name);
        w.WriteMapHeader(attributes);
        w.WriteRaw(_pairs.WrittenSpan);
        w.Flush();
    }

    /// <summary>
    /// The length to cut the long texts of an event to for it to take at most <paramref name="room"/> bytes: one for all, the longest that lets it
    /// fit. 0 when they would be left with less than <see cref="LeastText"/>. The name is a text like the others.
    /// </summary>
    private int LengthOfTexts(ReadOnlySpan<byte> name, int attributes, int room)
    {
        // Each of them takes LeastText, so more than this many do not fit whatever they are cut to.
        Span<int> texts = stackalloc int[EventsRoom / LeastText];
        int  count = 0;
        long rest  = MapHeadBytes(attributes) + StringBytes(name.Length);      // all that is no long text
        if (name.Length > LeastText) { texts[count++] = name.Length; rest -= name.Length; }

        var reader = new MessagePackReader(_pairs.WrittenMemory);
        for (int i = 0; i < attributes; i++)
        {
            long before = reader.Consumed;
            reader.Skip();                                                     // the key
            if (TryReadLongText(ref reader, out int length))
            {
                if (count == texts.Length) return 0;
                texts[count++] = length;
                rest -= length;
            }
            rest += reader.Consumed - before;
            if (rest > room) return 0;
        }

        // The longest length every text may keep: the shorter ones whole, what they leave shared by the others.
        int left = room - (int)rest, most = int.MaxValue;
        texts[..count].Sort();
        for (int i = 0; i < count; i++)
        {
            int share = left / (count - i);
            if (texts[i] <= share) { left -= texts[i]; continue; }
            most = share;
            break;
        }
        return most < LeastText ? 0 : most;
    }

    private void WriteCut(ReadOnlySpan<byte> name, int attributes, int most)
    {
        var w = new MessagePackWriter(_events);
        WriteText(ref w, name, most);
        w.WriteMapHeader(attributes);
        var reader = new MessagePackReader(_pairs.WrittenMemory);
        ReadOnlySpan<byte> pairs = _pairs.WrittenSpan;
        for (int i = 0; i < attributes; i++)
        {
            int before = (int)reader.Consumed;
            reader.Skip();
            int value = (int)reader.Consumed;
            bool cut  = TryReadLongText(ref reader, out int length) && length > most;
            int after = (int)reader.Consumed;
            w.WriteRaw(pairs[before..(cut ? value : after)]);
            if (cut) WriteText(ref w, pairs[(after - length)..after], most);
        }
        w.Flush();
    }

    /// <summary>
    /// Drops all attributes written but the type, the message and the stack of an exception, where they are texts: those fit into any room an event is cut
    /// to. Of a name that is there twice the first counts, as it does for who reads them. How many are left.
    /// </summary>
    private int KeepWhatMakesItOne(int attributes)
    {
        Span<byte> pairs = MemoryMarshal.AsMemory(_pairs.WrittenMemory).Span;
        var reader = new MessagePackReader(_pairs.WrittenMemory);
        int seen = 0, kept = 0, end = 0;
        for (int i = 0; i < attributes; i++)
        {
            int from = (int)reader.Consumed;
            int which = !reader.TryReadStringSpan(out ReadOnlySpan<byte> key)  ? 0
                      : key.SequenceEqual(SpanMore.ExceptionType)    ? 1
                      : key.SequenceEqual(SpanMore.ExceptionMessage) ? 2
                      : key.SequenceEqual(SpanMore.ExceptionStack)   ? 4 : 0;
            bool isText = reader.NextMessagePackType == MessagePackType.String;
            reader.Skip();
            bool isFirst = (seen & which) == 0;
            seen |= which;
            if (which == 0 || !isFirst || !isText) continue;
            pairs[from..(int)reader.Consumed].CopyTo(pairs[end..]);         // never over what is still to be read
            end += (int)reader.Consumed - from;
            kept++;
        }
        _pairs.ResetWrittenCount();
        _pairs.Advance(end);
        return kept;
    }

    /// <summary>Steps over a value; true, with its length, when it is a text longer than <see cref="LeastText"/>. It ends where the reader then is.</summary>
    private static bool TryReadLongText(ref MessagePackReader reader, out int length)
    {
        length = 0;
        if (reader.NextMessagePackType != MessagePackType.String) { reader.Skip(); return false; }
        if (reader.TryReadStringSpan(out ReadOnlySpan<byte> text)) length = text.Length;
        return length > LeastText;
    }

    /// <summary>The text, or its start and the mark, in at most <paramref name="most"/> bytes, <see cref="LeastText"/> or more.</summary>
    private static void WriteText(ref MessagePackWriter w, ReadOnlySpan<byte> text, int most)
    {
        if (text.Length <= most) { w.WriteString(text); return; }
        int kept  = EventTextCut.KeptOf(text, most - EventTextCut.MarkBytes(most, text.Length, Limit));
        int bytes = kept + EventTextCut.MarkBytes(kept, text.Length, Limit);
        w.WriteStringHeader(bytes);
        Span<byte> dest = w.GetSpan(bytes);
        text[..kept].CopyTo(dest);
        EventTextCut.WriteMark(dest[kept..], kept, text.Length, Limit);
        w.Advance(bytes);
    }

    /// <summary>
    /// Text as the store keeps it, valid UTF-8: the bytes themselves, or U+FFFD for each sequence that is none. The second is for
    /// senders that break the protocol, and allocates.
    /// </summary>
    private static ReadOnlySpan<byte> Valid(ReadOnlySpan<byte> text) =>
        Utf8.IsValid(text) ? text : Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(text));

    /// <summary>What an event takes with all it has.</summary>
    private long WholeBytes(ReadOnlySpan<byte> name, int attributes) => EventHead + StringBytes(name.Length) + MapHeadBytes(attributes) + (long)_pairs.WrittenCount;

    private static int StringBytes(int length) => length + (length < 32 ? 1 : length <= byte.MaxValue ? 2 : length <= ushort.MaxValue ? 3 : 5);

    private static int MapHeadBytes(int count) => count < 16 ? 1 : count <= ushort.MaxValue ? 3 : 5;
}
