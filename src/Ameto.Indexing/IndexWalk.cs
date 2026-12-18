using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Storage;

namespace Ameto.Indexing;

/// <summary>
/// WHAT OF AN EVENT IS INDEXED, and under which words: the walk over one event that every index of
/// this server is built from.
///
/// <para>An index answers "this group (or page) holds no row for that filter", and the query side
/// believes it without reading the rows. So what an index is given has to be exactly what a scan
/// would read off the same event, spelled the same way — and that is one definition, not one per
/// index. This class is it: the header fields, the exception's type and message, and every scalar of
/// the property map under its flattened key, each handed to a <c>File…</c> member. What a kind of
/// index DOES with a term (a posting per row, a bit in a page's filter) is the derived class's
/// business; which terms there are is not.</para>
///
/// <para>The walk reads each event's msgpack payload with a streaming <see cref="MessagePackReader"/>
/// in place — no per-event <c>Dictionary</c>, no boxing, no per-attribute strings. A key repeated in
/// one map is handed over once per occurrence. Single-threaded: one walk belongs to one writer.</para>
/// </summary>
public abstract unsafe class IndexWalk
{
    private readonly int _maxFlattenDepth;

    // Scratch, grown on demand. Keys are the payload's own bytes copied behind their prefix, and
    // numbers are formatted as UTF-8.
    private readonly PinnedSpanMemoryManager _payload = new();   // MessagePackReader needs a sequence
    private byte[] _key = new byte[256];   // accumulated flat (dot-notation) key, UTF-8
    private byte[] _val = new byte[64];    // formatted numeric value (serialised form, prefix at [0..2])

    protected IndexWalk(int maxFlattenDepth) => _maxFlattenDepth = maxFlattenDepth;

    /// <summary>How many maps deep a property is still walked into; a value nested deeper is not indexed.</summary>
    protected int MaxFlattenDepth => _maxFlattenDepth;

    /// <summary>
    /// Hands every term of one event to the <c>File…</c> members, in a fixed order: the level, the
    /// template, the exception, the trace and span ids, the service, then the properties as the
    /// map lists them. <paramref name="offset"/> is passed through untouched: the row's ordinal, to
    /// an index that names rows.
    /// </summary>
    protected void Walk(uint offset, in SegmentEventRef ev)
    {
        HeaderFields(in ev, offset);
        Properties(ev.Properties, offset);
    }

    // ── What a kind of index does with a term ──────────────────────────────────

    /// <summary>The level, as the text a filter spells it with (<c>@l</c>).</summary>
    protected abstract void FileLevel(uint offset, ReadOnlySpan<byte> level);

    /// <summary>The message template: text to search in, and a value <c>@mt = '…'</c> asks for whole.</summary>
    protected abstract void FileTemplate(uint offset, string template);

    /// <summary>
    /// A trace or span id under its bucket (<c>@tr</c>, <c>@sp</c>): lowercase hex digits in the
    /// caller's scratch, which the callee may fold in place once it has filed them.
    /// </summary>
    protected abstract void FileId(uint offset, ReadOnlySpan<byte> bucket, Span<byte> hex);

    /// <summary>One of the header strings a client controls: the service, an exception's type or inner type.</summary>
    protected abstract void FileHeaderString(uint offset, ReadOnlySpan<byte> bucket, ReadOnlySpan<byte> value);

    /// <summary>The row has an exception, as <see cref="ExceptionInfo.IsPresent"/> reads its column.</summary>
    protected abstract void FileExceptionPresent(uint offset);

    /// <summary>Text to search in that is no property's value: an exception's type and its message.</summary>
    protected abstract void FileText(uint offset, ReadOnlySpan<byte> utf8);

    /// <summary>A row whose exception column delivery cannot read. The row is written; nothing of its exception is filed.</summary>
    protected abstract void NoteMalformedException(uint offset, int bytes);

    protected abstract void FileBool(uint offset, ReadOnlySpan<byte> flatKey, bool value);

    /// <summary>
    /// One string: a client's, or the text the reader reads a value as (<see cref="NullElementText"/>,
    /// <see cref="BinaryText"/>).
    /// </summary>
    protected abstract void FileString(uint offset, ReadOnlySpan<byte> flatKey, ReadOnlySpan<byte> value);

    /// <summary>A nil that is a property's value (not an element of an array).</summary>
    protected abstract void FileNil(uint offset, ReadOnlySpan<byte> flatKey);

    /// <summary>
    /// One number: <paramref name="plain"/> its digits as a text predicate reads them,
    /// <paramref name="serialised"/> the type-tagged form an equality asks for
    /// (<see cref="IndexValueForms"/>). Both are the walk's scratch, valid for the call.
    /// </summary>
    protected abstract void FileNumber(uint offset, ReadOnlySpan<byte> flatKey, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> serialised);

    /// <summary>
    /// A key of the event's own map of properties — every one that is a string, before its value
    /// is read and whatever the value turns out to be: a scalar filed under the key, a map, a
    /// list, or something of which nothing is filed at all. Until the next call every flattened
    /// key the walk files is this key or lies under it.
    /// </summary>
    protected virtual void TopLevelKey(ReadOnlySpan<byte> key) { }

    // ── Per-event header fields ────────────────────────────────────────────────

    private static readonly byte[][] LevelUtf8 = BuildLevelTable();

    private static byte[][] BuildLevelTable()
    {
        var t = new byte[8][];
        for (int i = 0; i < t.Length; i++)
            t[i] = System.Text.Encoding.UTF8.GetBytes(((LogLevel)i).ToSeqString());
        return t;
    }

    private void HeaderFields(in SegmentEventRef ev, uint offset)
    {
        // Level. Six spellings, pre-encoded once for the process.
        int lvl = (int)ev.Level;
        FileLevel(offset, (uint)lvl < (uint)LevelUtf8.Length ? LevelUtf8[lvl] : LevelUtf8[(int)LogLevel.Information]);

        string template = ev.MessageTemplate;
        if (!string.IsNullOrEmpty(template)) FileTemplate(offset, template);

        // Exception (structured). The index is the ONLY consumer that needs anything of it —
        // type, message and inner type — so this is where the decode belongs: a span read that
        // skips the stack trace; the writer copies the same bytes through untouched.
        Exception(in ev, offset);

        // TraceId / SpanId — 32 / 16 lowercase hex digits, formatted straight into stack scratch:
        // every event has its own ids, so this runs per event and must not cost a buffer.
        Span<byte> hex = stackalloc byte[32];
        if (ev.HasTraceId)
        {
            ev.TraceIdHi.TryFormat(hex,       out _, "x16");
            ev.TraceIdLo.TryFormat(hex[16..], out _, "x16");
            FileId(offset, "@tr"u8, hex);
        }
        if (ev.HasSpanId)
        {
            ev.SpanId.TryFormat(hex, out _, "x16");
            FileId(offset, "@sp"u8, hex[..16]);
        }

        // ServiceName — interned, so memoised by reference: one transcode per distinct service.
        // Filed under `@service` (ClefFields.ServiceName). Groups built before that filed it
        // under `service.name`; the readers fall back to that bucket for them.
        string? service = ev.ServiceName;
        if (!string.IsNullOrEmpty(service))
        {
            if (!ReferenceEquals(service, _serviceRef))
            {
                int max = System.Text.Encoding.UTF8.GetMaxByteCount(service.Length);
                if (max > _serviceUtf8.Length) _serviceUtf8 = new byte[Math.Max(max, _serviceUtf8.Length * 2)];
                _serviceLen = System.Text.Encoding.UTF8.GetBytes(service, _serviceUtf8);
                _serviceRef = service;
            }
            FileHeaderString(offset, "@service"u8, _serviceUtf8.AsSpan(0, _serviceLen));
        }
    }

    private string? _serviceRef;
    private byte[]  _serviceUtf8 = new byte[64];
    private int     _serviceLen;

    private void Exception(in SegmentEventRef ev, uint offset)
    {
        // nil, an empty legacy string and any non-string, non-map value are "no exception" to
        // ExceptionInfo.FromBytes, not a malformed one. TryReadIndexFields answers false for all
        // three as it does for a broken map, so they are told apart here, before the count below
        // could take them for a producer writing exceptions this reader cannot read. An empty
        // column — every row this server writes without an exception — leaves on the first test.
        if (!ExceptionInfo.IsPresent(ev.ExceptionPayload))
        {
            if (!ev.ExceptionPayload.IsEmpty && !ReadsAsNoException(ev.ExceptionPayload))
                NoteMalformedException(offset, ev.ExceptionPayload.Length);
            return;
        }

        // THE MARKER FIRST, and on IsPresent's answer alone — before anything tries to read the
        // payload. LogEvent.HasException is this same probe over these same bytes (the writer
        // stores the column untouched), so the bucket names exactly the rows `has(@x)` is true
        // for, the ones whose map cannot be read below included. That is what
        // VouchForExceptionMarker promises a reader, and what lets the marker stand in for a
        // scan. It used to be filed after the read, so an unreadable map was a row the scan
        // counted and the bucket did not.
        FileExceptionPresent(offset);

        // The raw msgpack, on the flush path and the merge path alike (the hot tier keeps the bytes
        // the client sent, as a segment's column does). Read only the three fields the index wants,
        // in place — the stack trace, 1-5 KB of UTF-16 nobody here reads, is skipped, not decoded.
        // That decode cost an Error-level merge 4 879 B per row for three short strings.
        fixed (byte* p = ev.ExceptionPayload)
        {
            _exception.Set(p, ev.ExceptionPayload.Length);
            try
            {
                if (!ExceptionInfo.TryReadIndexFields(_exception.Memory, out var type, out var message, out var innerType))
                {
                    // The row is written whatever its exception column holds, and it keeps its
                    // place in the marker above; what is lost is its place in the type, inner
                    // type and message terms. The old full decode threw here and
                    // failed the merge, so this is counted rather than silent: a non-zero count
                    // is a producer writing exception maps this reader cannot read (a non-string
                    // type, a truncated map), which is worth knowing about and not worth losing a
                    // compaction over. It is reported at Warning ONCE, when the group seals (see
                    // RecordHints), with the group's count — not per row, and not at Debug, which
                    // the production level never prints.
                    NoteMalformedException(offset, ev.ExceptionPayload.Length);
                    return;
                }
                if (!type.IsEmpty)
                {
                    type = WellFormed(type);
                    FileHeaderString(offset, "@x.type"u8, type);
                    FileText(offset, type);
                }
                // ExceptionInfo.Read keeps an empty message as "" and the object path indexes
                // only a message of 3+ chars; a UTF-8 length of 3+ can be a 1-char non-ASCII
                // message, which the trigram then ignores itself — same outcome. The trigram
                // decodes the bytes itself, so an ill-formed message needs no WellFormed.
                if (!message.IsEmpty) FileText(offset, message);
                if (!innerType.IsEmpty)
                {
                    innerType = WellFormed(innerType);
                    FileHeaderString(offset, "@x.inner.type"u8, innerType);
                }
            }
            finally
            {
                _exception.Set(null, 0);
            }
        }
    }

    private readonly PinnedSpanMemoryManager _exception = new();

    private char[]? _wellFormedChars;
    private byte[]? _wellFormedBytes;

    /// <summary>
    /// An exception's type as the reference oracle's string road files it. The hot tier keeps
    /// <c>@x</c> as the client sent it, and a client that mishandles encodings sends ill-formed
    /// UTF-8 in it; the tree reads that as U+FFFD per invalid sequence (<c>Encoding.UTF8</c>), and
    /// a term filed from the raw bytes instead differed from the oracle's — harmless to a lookup,
    /// which decodes stored terms the same way, but a term that is not UTF-8 on disk all the same.
    /// Well-formed bytes, which is every type a real client sends, come back as they are after one
    /// vectorised check; the transcode, through scratch of the builder's own, runs on the exception.
    /// (A property value on this path is filed as its bytes, as it always was.)
    /// </summary>
    private ReadOnlySpan<byte> WellFormed(ReadOnlySpan<byte> utf8)
    {
        if (System.Text.Unicode.Utf8.IsValid(utf8)) return utf8;

        if (_wellFormedChars is null || _wellFormedChars.Length < utf8.Length) _wellFormedChars = new char[Math.Max(utf8.Length, 64)];
        System.Text.Unicode.Utf8.ToUtf16(utf8, _wellFormedChars, out _, out int chars, replaceInvalidSequences: true, isFinalBlock: true);
        int max = chars * 3;   // U+FFFD is three bytes; nothing decodes to more per char
        if (_wellFormedBytes is null || _wellFormedBytes.Length < max) _wellFormedBytes = new byte[Math.Max(max, 192)];
        System.Text.Unicode.Utf8.FromUtf16(_wellFormedChars.AsSpan(0, chars), _wellFormedBytes, out _, out int bytes, isFinalBlock: true);
        return _wellFormedBytes.AsSpan(0, bytes);
    }

    /// <summary>
    /// Whether a payload <see cref="ExceptionInfo.IsPresent"/> calls absent really is "no
    /// exception" to delivery, rather than a torn header delivery throws on.
    ///
    /// <para>IsPresent answers from the lead byte and, for a string, the length that follows it —
    /// on purpose, since it runs per scanned row. So a str8/16/32 header too short to hold its own
    /// length (<c>D9</c>, <c>DA 00</c>, <c>DB 00 00 00</c>), or a scalar cut short, is ABSENT to it
    /// while <see cref="ExceptionInfo.FromBytes(ReadOnlyMemory{byte})"/> throws
    /// <see cref="EndOfStreamException"/>. Before IsPresent was consulted here those reached the
    /// malformed count, as everything TryReadIndexFields cannot read does; returning on IsPresent
    /// alone lost them from it, and only delivery noticed.</para>
    ///
    /// <para>FromBytes itself is asked, so the two cannot disagree. Over the shapes that get here
    /// it builds nothing — nil, an empty string and a skipped value are all null — so a readable
    /// one costs a header walk and no allocation, and none get here at all from a segment this
    /// server wrote, where a row without an exception has an empty column. IsPresent and
    /// FromBytes are unchanged: a presence probe still answers from the header, and delivery
    /// still throws.</para>
    ///
    /// <para>What counts as "throws" is <see cref="FileBounds.DescribesContent"/>, not a list of its
    /// own. The first version caught only MessagePackSerializationException and
    /// EndOfStreamException, and MessagePack 3.1.7 has a third answer for a torn header: a count
    /// of 2^31 or more (<c>DD 80 00 00 00</c>, or the same one array down) reaches a checked
    /// uint→int conversion in <c>TrySkip</c> / <c>TryReadArrayHeader</c> /
    /// <c>TryReadMapHeader</c> and throws <see cref="OverflowException"/>. That escaped
    /// <c>Add</c> and failed the merge, which the engine did not classify as corruption, so the
    /// same batch was re-selected every pass — where before this check the row was simply
    /// written. The shared list is also the list the engine quarantines a batch by, so what this
    /// lets escape is exactly what the engine will retry. Probed with two million byte-flipped
    /// exception maps and two million random 1-8 byte payloads, FromBytes threw nothing outside
    /// it (and a skip nested two million arrays deep did not recurse).</para>
    /// </summary>
    private bool ReadsAsNoException(ReadOnlySpan<byte> payload)
    {
        fixed (byte* p = payload)
        {
            _exception.Set(p, payload.Length);
            try
            {
                return ExceptionInfo.FromBytes(_exception.Memory) is null;
            }
            catch (Exception ex) when (FileBounds.DescribesContent(ex))
            {
                return false;
            }
            finally
            {
                _exception.Set(null, 0);
            }
        }
    }

    // ── Streaming property walk (msgpack → terms, no Dictionary/boxing) ───────
    private void Properties(ReadOnlySpan<byte> payload, uint offset)
    {
        if (payload.IsEmpty) return;
        // Read in place: the hot tier's native arena or the merge's block buffer, pinned for the
        // walk. Nothing is copied.
        fixed (byte* p = payload)
        {
            _payload.Set(p, payload.Length);
            try
            {
                var reader = new MessagePackReader(new ReadOnlySequence<byte>(_payload.Memory));
                // A payload the reader cannot read either — truncated, or holding a code msgpack
                // never uses. Not a key that is not a string: that is valid msgpack, and WalkMap
                // skips its pair rather than ending here.
                try { WalkMap(ref reader, 0, offset, depth: 0, nesting: 0); }
                catch { /* malformed payload — index what we could, mirror old try/catch tolerance */ }
            }
            finally
            {
                _payload.Set(null, 0);
            }
        }
    }

    // WHAT THE WALK FILES IS WHAT THE SCAN READS. A filter is matched against the event as
    // LogEventSerializer reads it — in the hot tier, and in a flushed group once the index has let
    // the group through — and both gates in front of that read "not filed" as "not there". So a
    // value has to be filed under the text the scan reads, or the row is one the hot tier returns
    // and the flushed segment does not. Where the reader does not read a value as itself, the walk
    // follows the reader: a pair whose key is not a string is skipped (WalkMap), a nil or extension
    // ELEMENT of an array is the string "<null>" and a binary value the text "System.Byte[]"
    // (AddScalar). The reference build reads the properties through that same reader, so the
    // parity tests hold the walk to it.
    //
    // Not every reading is followed. A map or an array is not filed as a WHOLE: the scan's text
    // predicates read one as its .NET type name ("System.Object[]", "System.Collections.Generic.
    // Dictionary`2[…]"), which no client is shown and no filter should match — there the scan is
    // the side that is wrong, and `contains(Payload, 'Dictionary')` still finds a row hot that a
    // flushed group drops. That is left to the scan.

    /// <param name="depth">The maps this one lies in: what <see cref="_maxFlattenDepth"/> bounds.</param>
    /// <param name="nesting">
    /// The maps AND arrays it lies in: what <see cref="LogEventSerializer.MaxValueNesting"/> bounds, for this walk as for
    /// the reader. An array adds nothing to <paramref name="depth"/>.
    /// </param>
    private void WalkMap(ref MessagePackReader reader, int prefixLen, uint offset, int depth, int nesting)
    {
        if (depth > _maxFlattenDepth) { reader.Skip(); return; }
        int count = reader.ReadMapHeader();
        for (int e = 0; e < count; e++)
        {
            // A key that is not a string — msgpack allows any; the project's own Serilog sink
            // writes a Dictionary<int, …> property's keys as integers — names nothing a filter can
            // ask for: the scan's probe skips the pair and reads on, and so does its dictionary.
            // So does the walk. Read as a string, the key threw, the catch-all in
            // Properties swallowed it, and every property after it on the row went
            // unindexed: `R = 'needle'` returned the row hot and nothing once flushed.
            if (reader.NextMessagePackType != MessagePackType.String)
            {
                reader.Skip();   // the key
                reader.Skip();   // its value
                continue;
            }
            ReadOnlySpan<byte> keyUtf8 = ReadStr(ref reader);
            EnsureKey(prefixLen + keyUtf8.Length + 1);
            keyUtf8.CopyTo(_key.AsSpan(prefixLen));
            if (prefixLen == 0) TopLevelKey(_key.AsSpan(0, keyUtf8.Length));
            WalkValue(ref reader, prefixLen + keyUtf8.Length, offset, depth, nesting, element: false);
        }
    }

    /// <param name="element">
    /// The value is an element of an array, at any depth of arrays — which is where the reader
    /// reads a nil or an extension as the string <c>"&lt;null&gt;"</c> (<see cref="AddScalar"/>).
    /// A map resets it: its values are map values again, wherever the map sits.
    /// </param>
    private void WalkValue(ref MessagePackReader reader, int flatLen, uint offset, int depth, int nesting, bool element)
    {
        switch (reader.NextMessagePackType)
        {
            case MessagePackType.Map when nesting < LogEventSerializer.MaxValueNesting:
                EnsureKey(flatLen + 1);
                _key[flatLen] = (byte)ClefFields.PropertyPathSeparator;
                WalkMap(ref reader, flatLen + 1, offset, depth + 1, nesting + 1);
                break;

            case MessagePackType.Array when nesting < LogEventSerializer.MaxValueNesting:
                int n = reader.ReadArrayHeader();
                for (int i = 0; i < n; i++) WalkValue(ref reader, flatLen, offset, depth, nesting + 1, element: true);
                break;

            default:
                AddScalar(ref reader, flatLen, offset, element);
                break;
        }
    }

    /// <summary>
    /// Files one scalar under the flat key in <see cref="_key"/>, as the scan reads it.
    ///
    /// <para>Three of them the reader does not read as themselves, and the walk follows it. A nil
    /// or an extension (a msgpack timestamp, say) is null to <c>LogEventSerializer.ReadDynamic</c>;
    /// as a map value it stays null, and is filed as a nil — but as an ELEMENT of an array
    /// <c>ReadArray</c> turns it into the string <c>"&lt;null&gt;"</c>, which the scan compares,
    /// the events API shows and the UI's "filter by this value" builds <c>Tags[1] = '&lt;null&gt;'</c>
    /// from, so it is filed as that string. A binary value is a <c>byte[]</c>, which the scan's text
    /// predicates (<c>contains</c>, <c>like</c>, <c>startsWith</c>, <c>in</c> and the text
    /// functions) read as its <c>ToString()</c>, <c>"System.Byte[]"</c> — the text clients are shown
    /// for it too — so it is filed as that text. The walk used to file a nil element as a nil and skip the other two,
    /// and those filters found the row hot and nothing once flushed.</para>
    ///
    /// <para>The index follows the reader rather than the reader the index because the reader's
    /// text is what every client sees and every saved filter means, while the index is read only to
    /// decide which rows the scan reads. Nothing is lost by it either: the nil an element was filed
    /// as is a term no query asks for — <c>X = null</c> is never hinted, since a missing property
    /// matches it too.</para>
    /// </summary>
    private void AddScalar(ref MessagePackReader reader, int flatLen, uint offset, bool element)
    {
        var flatKey = _key.AsSpan(0, flatLen);

        switch (reader.NextMessagePackType)
        {
            case MessagePackType.String:
                FileString(offset, flatKey, ReadStr(ref reader));
                break;
            case MessagePackType.Integer:
            {
                if (reader.NextCode == MessagePackCode.UInt64)
                {
                    ulong u = reader.ReadUInt64();
                    if (u > (ulong)long.MaxValue)
                    {
                        // ulong > long.Max: SerialiseValue default → plain ToString(), no prefix.
                        u.TryFormat(_val, out int uw, default, System.Globalization.CultureInfo.InvariantCulture);
                        FileNumber(offset, flatKey, _val.AsSpan(0, uw), _val.AsSpan(0, uw));
                        break;
                    }
                    AddLong((long)u, offset, flatKey); break;
                }
                AddLong(reader.ReadInt64(), offset, flatKey);
                break;
            }
            case MessagePackType.Float:
            {
                double d = reader.ReadDouble();
                // serialised = "\0d" + R-format; plain = same digits (default ToString == R in modern .NET).
                _val[0] = 0; _val[1] = (byte)'d';
                d.TryFormat(_val.AsSpan(2), out int w, "R", System.Globalization.CultureInfo.InvariantCulture);
                FileNumber(offset, flatKey, _val.AsSpan(2, w), _val.AsSpan(0, 2 + w));
                break;
            }
            case MessagePackType.Boolean:
                FileBool(offset, flatKey, reader.ReadBoolean());
                break;
            case MessagePackType.Nil:
                reader.ReadNil();
                if (element) FileString(offset, flatKey, NullElementText);
                else         FileNil(offset, flatKey);
                break;

            case MessagePackType.Binary:
                reader.Skip();
                FileString(offset, flatKey, BinaryText);
                break;

            default:
                // An extension, or a map or an array nested past what the reader reads: null to it. (The
                // one code that is neither, 0xC1, is never valid msgpack: the skip throws on it, as the
                // reader's does, and the row's walk ends there.)
                reader.Skip();
                if (element) FileString(offset, flatKey, NullElementText);
                else         FileNil(offset, flatKey);
                break;
        }
    }

    /// <summary>
    /// The string <c>LogEventSerializer.ReadArray</c> reads a nil or extension ELEMENT of an array
    /// as — and the text <c>MsgPackJsonTranscoder</c> shows clients for one.
    /// </summary>
    protected static ReadOnlySpan<byte> NullElementText => "<null>"u8;

    /// <summary>
    /// What the scan's text predicates read a binary value as — <c>byte[].ToString()</c> — and the
    /// text <c>MsgPackJsonTranscoder</c> shows clients for one.
    /// </summary>
    protected static ReadOnlySpan<byte> BinaryText => "System.Byte[]"u8;

    private void AddLong(long l, uint offset, ReadOnlySpan<byte> flatKey)
    {
        _val[0] = 0; _val[1] = (byte)'l';
        l.TryFormat(_val.AsSpan(2), out int w, default, System.Globalization.CultureInfo.InvariantCulture);
        FileNumber(offset, flatKey, _val.AsSpan(2, w), _val.AsSpan(0, 2 + w));
    }

    private static ReadOnlySpan<byte> ReadStr(ref MessagePackReader reader)
        => reader.TryReadStringSpan(out ReadOnlySpan<byte> span) ? span : ReadStrSlow(ref reader);

    private static byte[] _empty = System.Array.Empty<byte>();
    private static ReadOnlySpan<byte> ReadStrSlow(ref MessagePackReader reader)
    {
        // Rare: string spans buffer segments. Our payload is one array, so this is unreachable,
        // but keep it correct — materialise once.
        var seq = reader.ReadStringSequence();
        return seq.HasValue ? seq.Value.ToArray() : _empty;
    }

    private void EnsureKey(int len) { if (len > _key.Length) System.Array.Resize(ref _key, Math.Max(len, _key.Length * 2)); }
}
