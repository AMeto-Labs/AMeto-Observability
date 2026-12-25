using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Ameto.Core;

namespace Ameto.Indexing;

/// <summary>
/// How big the filters of a page index are made. A filter is a Bloom filter over what one page
/// holds, and a number here is its bits per distinct entry: more bits, fewer pages opened for
/// nothing. Zero leaves a filter out, and a reader then has nothing to say about what it covered.
/// </summary>
public sealed record PageIndexOptions
{
    public static PageIndexOptions Default { get; } = new();

    /// <summary>
    /// Bits per distinct (property, value) of a page. Twelve is wrong about a page once in three
    /// hundred, and an equality asks for up to a dozen spellings of its value, so this is the
    /// filter a lookup of one identifier lives by.
    /// </summary>
    public int TermBits { get; init; } = 12;

    /// <summary>
    /// Bits per distinct trigram of a page's text. Coarser than the terms: a text is asked for
    /// through every trigram it has, and a page has to pass all of them.
    /// </summary>
    public int TrigramBits { get; init; } = 8;

    /// <summary>Bits per kept gram of a page's text (<see cref="GramLength"/>, <see cref="GramWindow"/>).</summary>
    public int GramBits { get; init; } = 10;

    /// <summary>
    /// The characters in a gram. A trigram of an identifier's alphabet is in every page — sixteen
    /// hex digits make four thousand trigrams, and a page of four thousand identifiers has them
    /// all — so a pasted identifier is told apart by something longer.
    /// </summary>
    public int GramLength { get; init; } = 5;

    /// <summary>
    /// Of every this many neighbouring grams one is kept: the one with the smallest hash. Which
    /// one that is depends on the grams alone, so a text and any value that holds it keep the same
    /// gram of the stretch they share, and a text of <c>GramWindow + GramLength - 1</c> characters
    /// or more always has one to ask for. Keeping one in eight is what makes the longer gram
    /// cheaper than the trigram it helps.
    /// </summary>
    public int GramWindow { get; init; } = 8;

    internal void Validate()
    {
        if (TermBits is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(TermBits));
        if (TrigramBits is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(TrigramBits));
        if (GramBits is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(GramBits));
        if (GramLength is < PageIndexFormat.MinGramLength or > PageIndexFormat.MaxGramLength) throw new ArgumentOutOfRangeException(nameof(GramLength));
        if (GramWindow is < 1 or > PageIndexFormat.MaxGramWindow) throw new ArgumentOutOfRangeException(nameof(GramWindow));
    }
}

/// <summary>
/// The PAGE INDEX of one index group: for every page of the group, three small filters that say
/// what the page cannot hold, and the range of the numbers it holds under each property.
///
/// <para>The index it replaced named ROWS — a posting for every (term, row) and every
/// (trigram, row) — and was nine tenths of a segment file. A reader does not need rows named:
/// a page is columns, and a filter over the columns of one page rules its rows out without
/// building them (<c>PageRowFilter</c>). What is left for an index to do is to say which pages
/// are worth opening, and that takes one entry per distinct thing a page holds, not one per
/// row.</para>
///
/// <code>
/// section (after the writer's uint32 length):
///   header, 24 bytes, little-endian
///     u32 magic "APIX"   u8 version
///     u8 term probes     u8 trigram probes (0: no such filter)   u8 gram probes (0: no such filter)
///     u8 gram length     u8 gram window    u8 depth the properties were flattened to (255: none was walked)
///     u8 flags: 1 the bucket list was cut short, 2 the property list was, 4 the list of text buckets was (MaxListed)
///     u32 page count     u64 fingerprint of the case-fold table the text was folded with
///   directory, 16 bytes a page
///     u32 bytes of its term filter   u32 of its trigram filter   u32 of its gram filter
///     u32 bytes of its ranges, with the top bit set where the page had more than a list holds (MaxPageRanges)
///   buckets: u32 count, then u64 a bucket, ascending
///   properties: u32 count, then u64 a property's name, ascending
///   text buckets: u32 count, then u64 a bucket a string was filed in, ascending
///   the filters, page after page, in that order
///   the ranges, page after page: 24 bytes each — u64 a bucket, f64 floor, f64 ceiling — ascending by bucket
///   u32 CRC-32C of everything before it
/// </code>
///
/// <para>A filter is a plain Bloom filter: a bit array sized for what its page holds, and for
/// each entry as many bits set as the header says (<c>probes</c>), at places taken from the
/// entry's 64-bit hash. A filter of no bytes holds nothing. What goes into each:</para>
///
/// <list type="bullet">
/// <item><b>terms</b> — every (bucket, value) <see cref="IndexWalk"/> files for a row of the
/// page, the value in the spelling an equality asks for (<see cref="IndexValueForms"/>) and
/// case-folded; the message template under the empty bucket;</item>
/// <item><b>trigrams</b> — every three neighbouring characters of the page's text (templates,
/// exception types and messages, values), case-folded;</item>
/// <item><b>grams</b> — of the same text, the kept longer grams (<see cref="PageIndexOptions"/>).</item>
/// </list>
///
/// <para>NEVER A FALSE "NO". A filter answers "may hold" for everything it was given, so a page it
/// rules out holds no row for the question; what it lets through is read and judged by the
/// filter itself. The pages of a section are the blocks of its group, in order: a section whose
/// page count is not its group's block count describes something else and is not used.</para>
///
/// <para>A BUCKET THE GROUP DOES NOT KNOW SAYS NOTHING. The buckets are an exact list of the
/// buckets a row of the group filed a value in (the header's own always among them): of every
/// one, unless the header says the list was cut short (<see cref="MaxListed"/>). A term that
/// no page holds proves the VALUE absent only where its bucket is in that list; a question about
/// a bucket outside it is a question the index cannot answer, and it is not asked. That rule
/// ("property unknown to this group") is what stands between a query
/// and every way a filter can name a value otherwise than the walk files it — a path the group
/// was not flattened down to, a list read through a key. The list is exact, not a filter: a
/// bucket taken for known by mistake would turn "cannot say" into "no". One left out of a list
/// that was cut short is only unknown, which is the side this rule is safe on.</para>
///
/// <para>A PROPERTY NO ROW OF THE GROUP HAS IS IN NO PAGE. Beside its buckets a section lists the
/// names of the properties its rows have: the keys of the events' own maps, whatever their
/// values are and whether anything was filed under them. A value is read through one of those
/// keys or it is not read, so an equality on a property whose key no row has holds for no row
/// of the group — and that is the one thing said where a bucket is unknown. It is said only by
/// a list that holds every name: one the header marks as cut short denies nothing. It is what a
/// group is asked first when it has no row of the kind the filter is after: without it every
/// page of such a group was read to find that out. Where a row does have the key and the bucket
/// is unknown all the same, the rule above stands.</para>
///
/// <para>THE NUMBERS OF A PAGE LIE IN A RANGE. For every bucket a row of the page filed a number
/// in, the page keeps two doubles all those numbers lie between: the floor is not above the least
/// of them and the ceiling not below the greatest (an integer a double cannot hold is rounded
/// away from, <see cref="IndexValueForms.DoubleBounds(long, out double, out double)"/>; a NaN,
/// which orders with nothing, is left out). An ordering against a number — <c>Elapsed &gt; 5000</c>
/// — holds for no row of a page whose range lies wholly on the other side of it, and for no row
/// of a page that lists no range for the bucket: it filed no number there. TEXT IS THE EXCEPTION,
/// and it is the group's: a string under the property is compared with the number as text
/// (<c>FilterEvaluator.Compare</c>), which a range of numbers says nothing about, so the section
/// lists the buckets a string was filed in, and of such a bucket no page's range is asked. The
/// rule of the unknown bucket stands here too.</para>
/// </summary>
internal static class PageIndexFormat
{
    public const uint Magic          = 0x58495041;   // "APIX"

    /// <summary>The header's depth byte of a section whose builder walked no property at all.</summary>
    public const byte NoPropertyDepth = byte.MaxValue;

    /// <summary>
    /// The header's depth byte for a builder set to <paramref name="maxFlattenDepth"/>
    /// (<c>Indexing.MaxPropertyFlattenDepth</c>): the setting itself, <see cref="NoPropertyDepth"/> for
    /// a negative one — which walks no property, and is not a depth of 255 — and the last value
    /// below that for a setting the byte cannot hold, which is deeper than any question goes.
    /// </summary>
    public static byte DepthByte(int maxFlattenDepth) =>
        maxFlattenDepth < 0 ? NoPropertyDepth : (byte)Math.Min(maxFlattenDepth, NoPropertyDepth - 1);

    /// <summary>The depth a header's byte stands for: -1 for a section that holds nothing of any property.</summary>
    public static int DepthOf(byte recorded) => recorded == NoPropertyDepth ? -1 : recorded;

    // A MERGE MOVES A PAGE'S FILTERS FROM ONE SECTION INTO ANOTHER AS THEY ARE
    // (PageIndexBuilder.AddPage), so a section is no longer made again from its rows every time
    // its file is merged. Whatever changes what a page's filters hold for the same rows — what
    // the walk files, how a value is spelled, how an entry is hashed or probed — has to change
    // this number with it: sections of another version are not taken, and their pages are
    // indexed from their rows again.
    public const byte Version        = 3;
    public const int  HeaderSize     = 24;
    public const int  DirectoryEntry = 16;
    public const int  BucketEntry    = 8;
    public const int  NameEntry      = 8;
    public const int  TextEntry      = 8;
    public const int  RangeEntry     = 24;

    /// <summary>
    /// The top bit of a page's fourth directory field: the page filed numbers in more buckets than
    /// its list holds (<see cref="MaxPageRanges"/>), and of a bucket the list does not hold it
    /// says nothing. The other bits are the bytes of the list.
    /// </summary>
    public const uint RangesCut = 0x8000_0000;

    /// <summary>
    /// How many ranges a page lists at most: 24 KB of them. A page of rows that each bring a
    /// numeric property no other row has lists the first it met and says so (<see cref="RangesCut"/>).
    /// </summary>
    public const int MaxPageRanges = 1024;

    /// <summary>
    /// How many entries a section's bucket list holds at most, and its property list. A group
    /// whose rows have more — rows that each bring names no other row has — lists the first it
    /// met and says in its header that the list was cut short (<see cref="BucketsCut"/>,
    /// <see cref="NamesCut"/>). Of what a cut list does not hold the section says nothing:
    /// neither that a value was filed there, nor that no row has the property.
    ///
    /// <para>Without the bound a group of such rows kept, while it was built, sixteen bytes for
    /// every name of every row in each list (75 MB for a tier of 131 072 rows of eight names
    /// each) and wrote eight of them. Far above what a schema has: a tier of twenty thousand
    /// property names lists them all.</para>
    /// </summary>
    public const int  MaxListed  = 65_536;

    /// <summary>Header byte 11: the bucket list does not hold every bucket a row of the group filed a value in.</summary>
    public const byte BucketsCut = 1;

    /// <summary>Header byte 11: the property list does not hold every property a row of the group has.</summary>
    public const byte NamesCut   = 2;

    /// <summary>Header byte 11: the list of text buckets does not hold every bucket a row of the group filed a string in.</summary>
    public const byte TextsCut   = 4;

    public const int MinGramLength = 4;
    public const int MaxGramLength = 8;
    public const int MaxGramWindow = 64;
    public const int MaxProbes     = 16;

    /// <summary>The bucket of a message template: no property is named by the empty key.</summary>
    public static ReadOnlySpan<byte> TemplateBucket => ""u8;

    /// <summary>Bits set per entry in a filter of <paramref name="bitsPerEntry"/>: the count that leaves it least often wrong.</summary>
    public static int Probes(int bitsPerEntry) =>
        bitsPerEntry <= 0 ? 0 : Math.Clamp((int)Math.Round(bitsPerEntry * 0.6931471805599453), 1, MaxProbes);

    /// <summary>The bytes of a filter for <paramref name="entries"/> entries: whole 64-bit words, none for none.</summary>
    public static int FilterBytes(long entries, int bitsPerEntry)
    {
        if (entries <= 0 || bitsPerEntry <= 0) return 0;
        long words = (entries * bitsPerEntry + 63) >> 6;
        return checked((int)(Math.Max(1, words) * 8));
    }

    // ── A filter's bits ────────────────────────────────────────────────────────
    //
    // The i-th of an entry's bits is at (a + i·b) mod m: a and b the two halves of its hash, each
    // scaled into the filter's m bits by one multiply, and b made odd. Two independent hashes are
    // as good as k for a Bloom filter (Kirsch and Mitzenmacher). The step is taken INSIDE the
    // filter: a filter is whole 64-bit words, so m is a multiple of 64, and an odd step under
    // sixteen probes never comes back to a bit it has set — every entry sets, and is asked
    // through, as many different bits as it has probes. (Stepping the hash and scaling after
    // gave an entry whose upper half is small all its bits in one place: one entry in m, and in
    // a filter of a page with three terms that is one question in sixty-four answered by two
    // bits.)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set(Span<byte> bits, ulong hash, int probes)
    {
        uint m  = (uint)bits.Length << 3;
        uint at = (uint)(((ulong)(uint)hash * m) >> 32);
        uint by = (uint)(((hash >> 32) * m) >> 32) | 1;
        for (int i = 0; i < probes; i++)
        {
            bits[(int)(at >> 3)] |= (byte)(1 << (int)(at & 7));
            at += by;
            if (at >= m) at -= m;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MayHold(ReadOnlySpan<byte> bits, ulong hash, int probes)
    {
        if (bits.IsEmpty) return false;
        uint m  = (uint)bits.Length << 3;
        uint at = (uint)(((ulong)(uint)hash * m) >> 32);
        uint by = (uint)(((hash >> 32) * m) >> 32) | 1;
        for (int i = 0; i < probes; i++)
        {
            if ((bits[(int)(at >> 3)] & (1 << (int)(at & 7))) == 0) return false;
            at += by;
            if (at >= m) at -= m;
        }
        return true;
    }

    // ── Hashes ─────────────────────────────────────────────────────────────────
    //
    // Part of the format: a builder and a reader of another release must get the same number
    // for the same bytes, so none of this may be swapped for the runtime's own hashing.

    private const ulong K1 = 0x9E3779B97F4A7C15UL, K2 = 0xBF58476D1CE4E5B9UL, K3 = 0x94D049BB133111EBUL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong x)
    {
        x ^= x >> 30; x *= K2;
        x ^= x >> 27; x *= K3;
        return x ^ (x >> 31);
    }

    /// <summary>A 64-bit hash of bytes, continued from <paramref name="seed"/>.</summary>
    public static ulong Bytes(ReadOnlySpan<byte> s, ulong seed)
    {
        ulong h = seed ^ ((ulong)s.Length * K1);
        while (s.Length >= 8)
        {
            h = Mix(h ^ BinaryPrimitives.ReadUInt64LittleEndian(s)) + K1;
            s = s[8..];
        }
        if (!s.IsEmpty)
        {
            ulong tail = 0;
            for (int i = 0; i < s.Length; i++) tail |= (ulong)s[i] << (i << 3);
            h = Mix(h ^ tail) + K1;
        }
        return Mix(h);
    }

    /// <summary>
    /// <see cref="Bytes"/> of bytes that come a part at a time, their count known beforehand: the
    /// number <see cref="Bytes"/> gives for the same bytes given whole, however they are parted.
    /// It is how a builder hashes a text too long to hold folded in one piece.
    /// </summary>
    public struct ByteHash
    {
        private ulong _h, _word;
        private int   _held;   // bytes of _word not mixed in yet: fewer than eight

        internal ByteHash(long length, ulong seed) => _h = seed ^ ((ulong)length * K1);

        public void Append(ReadOnlySpan<byte> s)
        {
            if (_held != 0)
            {
                while (_held < 8 && !s.IsEmpty)
                {
                    _word |= (ulong)s[0] << (_held << 3);
                    _held++;
                    s = s[1..];
                }
                if (_held < 8) return;
                _h    = Mix(_h ^ _word) + K1;
                _word = 0;
                _held = 0;
            }
            while (s.Length >= 8)
            {
                _h = Mix(_h ^ BinaryPrimitives.ReadUInt64LittleEndian(s)) + K1;
                s  = s[8..];
            }
            for (int i = 0; i < s.Length; i++) _word |= (ulong)s[i] << (i << 3);
            _held = s.Length;
        }

        /// <summary>The hash of everything appended, which must be as many bytes as were announced.</summary>
        public readonly ulong Finish() => Mix(_held == 0 ? _h : Mix(_h ^ _word) + K1);
    }

    /// <summary>A bucket's name, as the UTF-8 the scan's decoded key encodes to.</summary>
    public static ulong Bucket(ReadOnlySpan<byte> bucketUtf8) => Bytes(bucketUtf8, 0x5041474549445831UL);

    /// <summary>
    /// A property's name: a key of an event's own map, as the UTF-8 a filter's spelling of it
    /// encodes to. The bucket of a value filed under the key itself, so a builder hashes the key
    /// once for both.
    /// </summary>
    public static ulong Name(ReadOnlySpan<byte> keyUtf8) => Bucket(keyUtf8);

    /// <summary>A value: the UTF-8 of its case-folded text.</summary>
    public static ulong Value(ReadOnlySpan<byte> foldedUtf8) => Bytes(foldedUtf8, ValueSeed);

    /// <summary><see cref="Value"/> of a folded text of <paramref name="foldedLength"/> bytes that is given a part at a time.</summary>
    public static ByteHash ValueOf(long foldedLength) => new(foldedLength, ValueSeed);

    private const ulong ValueSeed = 0x76616C7565763031UL;

    /// <summary>
    /// The term (bucket, value). Apart from the value's own hash so that one pass over a value's
    /// bytes serves the term and the builder's memo of the text it has already cut into grams.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Term(ulong bucket, ulong value) => Mix(bucket ^ (value * K1));

    /// <summary>Three neighbouring folded characters.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Trigram(char c0, char c1, char c2) =>
        Mix((c0 | ((ulong)c1 << 16) | ((ulong)c2 << 32)) + K1);

    /// <summary>The folded characters of one gram, <paramref name="units"/> long.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Gram(ReadOnlySpan<char> units)
    {
        ulong h = K1 ^ (ulong)units.Length;
        for (int i = 0; i < units.Length; i++) h = (h ^ units[i]) * K2;
        return Mix(h);
    }

    // ── The text a filter was given, and the text it is asked about ──────────────

    /// <summary>
    /// The grams kept of a run of folded characters: of every <paramref name="window"/>
    /// neighbouring grams of <paramref name="length"/> characters, the one whose hash is smallest.
    /// The hashes are written to <paramref name="kept"/> (as many as there are grams at most; one
    /// may be written twice) and counted in the result. A run with fewer than
    /// <paramref name="window"/> grams keeps none: no text long enough to be asked about fits in it.
    ///
    /// <para>The same call serves the builder, over a value, and the reader, over the text asked
    /// for. That is the whole argument for the filter's soundness: a value that holds the text has
    /// every window of the text among its own, a window's smallest hash is a property of the
    /// window alone, and so what this keeps of the text it has also kept of the value.</para>
    /// </summary>
    public static int KeptGrams(ReadOnlySpan<char> units, int length, int window, Span<ulong> kept)
    {
        int grams = units.Length - length + 1;
        if (grams < window) return 0;

        ulong[]? rented = grams > 256 ? ArrayPool<ulong>.Shared.Rent(grams) : null;
        Span<ulong> h = rented is null ? stackalloc ulong[256] : rented;
        h = h[..grams];
        for (int i = 0; i < grams; i++) h[i] = Gram(units.Slice(i, length));

        int n = 0, at = -1;
        for (int s = 0; s + window <= grams; s++)
        {
            if (at < s)
            {
                at = s;
                for (int i = s + 1; i < s + window; i++) if (h[i] < h[at]) at = i;
                kept[n++] = h[at];
            }
            else if (h[s + window - 1] < h[at])
            {
                at = s + window - 1;
                kept[n++] = h[at];
            }
        }

        if (rented is not null) ArrayPool<ulong>.Shared.Return(rented);
        return n;
    }

    /// <summary>
    /// The text a filter is asked about, folded as its builder folded what it was given: one
    /// character per scalar, and for each whether the reader may rely on it. A character is not
    /// to be relied on where this host compares it otherwise than the table folds it, or where the
    /// section was folded with another table (then only ASCII is): what is asked through such a
    /// character could be answered "no" for a row the scan would return.
    /// </summary>
    public static int FoldAsked(ReadOnlySpan<char> text, ulong sectionFingerprint, Span<char> units, Span<bool> trusted)
    {
        bool sameTable = sectionFingerprint == CaseFold.Fingerprint;
        bool drift     = sameTable && CaseFold.HostDisagreementCount > 0;

        int n = 0, i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            char f;
            bool t;
            if (char.IsSurrogate(c))
            {
                i += char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                f = CaseFold.Collapsed;
                t = sameTable;
            }
            else
            {
                i++;
                f = CaseFold.Bmp(c);
                t = c < 0x80 || (sameTable && !(drift && CaseFold.HostDisagrees(c)));
            }
            units[n]   = f;
            trusted[n] = t;
            n++;
        }
        return n;
    }
}
