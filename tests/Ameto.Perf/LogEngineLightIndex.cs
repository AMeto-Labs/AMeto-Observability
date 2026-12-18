using System.Buffers;
using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Storage.Columnar;
using MessagePack;

namespace Ameto.Perf;

/// <summary>
/// "lightindex": what an index of PAGE granularity would have to hold for a baseline corpus.
///
/// <code>
///   dotnet run -c Release --project tests/Ameto.Perf -- lightindex --corpus loggen --events 1000000
///   dotnet run -c Release --project tests/Ameto.Perf -- lightindex --corpus D:\data\segments
/// </code>
///
/// <para>Today's index names ROWS: a posting per (term, row) and per (trigram, row). An index that
/// names pages keeps one entry per distinct term of a page, so what it weighs is the number of
/// distinct terms, trigrams and longer grams a page holds. This counts them, page by page, with the
/// pages cut as the engine cuts them (by level, by rows and by bytes), and prices each at ten bits
/// an entry, which is a Bloom filter that is wrong once in a hundred.</para>
///
/// <para>Terms and trigrams are counted by the index builder itself, one builder a page, so they
/// are exactly what the engine indexes. The grams are counted by a walk of this probe's own over
/// the message template and every string value of the properties (maps and lists opened, as the
/// free-text search reads them); the exception's type and message are left out, so on logs with
/// many exceptions the gram lines are a little low. A "one of w" line keeps, of every w
/// neighbouring grams, the one with the smallest hash: any text of w + k - 1 characters or more
/// then holds at least one kept gram, wherever it stands in a value.</para>
/// </summary>
internal static partial class LogEngineBaseline
{
    private const double BitsPerEntry = 10;

    /// <summary>The distinct grams of one page, by one rule, and the counts of the pages before it.</summary>
    private sealed class Grams(string name, int k, int w)
    {
        public readonly string Name = name;
        public readonly List<int> PerPage = [];
        private readonly HashSet<ulong> _page = [];

        /// <summary>For each text asked about, the grams any value holding it must have kept; null for a text too short to say.</summary>
        private ulong[]?[] _asked = [];
        public int[] PagesThatMayHold = [];

        public void Ask(string[] texts)
        {
            _asked = new ulong[]?[texts.Length];
            PagesThatMayHold = new int[texts.Length];
            for (int i = 0; i < texts.Length; i++)
            {
                byte[] folded = Encoding.UTF8.GetBytes(texts[i].ToLowerInvariant());
                var kept = new HashSet<ulong>();
                Select(folded, kept);
                _asked[i] = kept.Count == 0 ? null : [.. kept];
            }
        }

        public void Add(ReadOnlySpan<byte> folded) => Select(folded, _page);

        private void Select(ReadOnlySpan<byte> folded, HashSet<ulong> _page)
        {
            int n = folded.Length - k + 1;
            if (n < w) return;

            ulong[] rented = ArrayPool<ulong>.Shared.Rent(n);
            try
            {
                var h = rented.AsSpan(0, n);
                for (int i = 0; i < n; i++)
                {
                    ulong x = 0;
                    for (int j = 0; j < k; j++) x = (x << 8) | folded[i + j];
                    x *= 0x9E3779B97F4A7C15UL; x ^= x >> 32;
                    x *= 0xD6E8FEB86659FD93UL; x ^= x >> 32;
                    h[i] = x;
                }

                if (w == 1)
                {
                    foreach (ulong x in h) _page.Add(x);
                    return;
                }

                int at = -1;
                for (int s = 0; s + w <= n; s++)
                {
                    if (at < s)
                    {
                        at = s;
                        for (int i = s + 1; i < s + w; i++) if (h[i] < h[at]) at = i;
                        _page.Add(h[at]);
                    }
                    else if (h[s + w - 1] < h[at])
                    {
                        at = s + w - 1;
                        _page.Add(h[at]);
                    }
                }
            }
            finally
            {
                ArrayPool<ulong>.Shared.Return(rented);
            }
        }

        public void ClosePage()
        {
            for (int i = 0; i < _asked.Length; i++)
            {
                bool may = true;
                if (_asked[i] is { } kept)
                    foreach (ulong gram in kept)
                        if (!_page.Contains(gram)) { may = false; break; }
                if (may) PagesThatMayHold[i]++;
            }
            PerPage.Add(_page.Count);
            _page.Clear();
        }
    }

    /// <summary>One level's page under construction: the page (for where the engine would cut it) and its index.</summary>
    private sealed class LevelIndex(int rows, long bytes, int quality, int depth) : IDisposable
    {
        public readonly PageBuilder Builder = new(rows, bytes, quality);
        public IndexBuildHints      Hints   = new();
        public SegmentIndexBuilder? Index;
        public uint                 Row;

        public SegmentIndexBuilder Open() => Index ??= new SegmentIndexBuilder(rows, depth, 0, Hints = new IndexBuildHints(), null);

        public void Dispose()
        {
            Builder.Dispose();
            Index?.Dispose();
        }
    }

    /// <summary>
    /// Values of the corpus's own that read like identifiers, taken from the events in its middle,
    /// each with a piece cut out of its middle: what someone pastes into the search box. They are
    /// asked about and never printed.
    /// </summary>
    private static (string[] Texts, string[] Labels) PickIdentifiers(List<string> files, int count, int depth)
    {
        var texts  = new List<string>();
        var labels = new List<string>();
        byte[] props = new byte[1 << 16];
        int seen = 0;

        using var source = MergingSegmentEventSource.Open(files);
        while (texts.Count < 8 && source.TryReadNext(out var ev))
        {
            if (seen++ < count / 2 || ev.Properties.IsEmpty) continue;
            if (props.Length < ev.Properties.Length) props = new byte[ev.Properties.Length * 2];
            ev.Properties.CopyTo(props);
            var reader = new MessagePackReader(new ReadOnlyMemory<byte>(props, 0, ev.Properties.Length));
            Collect(ref reader, 0);
        }
        return ([.. texts], [.. labels]);

        void Collect(ref MessagePackReader reader, int at)
        {
            if (reader.End) return;
            switch (reader.NextMessagePackType)
            {
                case MessagePackType.String:
                    string? s = reader.ReadString();
                    if (s is { Length: >= 16 and <= 64 } && texts.Count < 8 && !texts.Contains(s) && LooksLikeAnIdentifier(s))
                    {
                        int n = texts.Count / 2 + 1;
                        texts.Add(s);
                        labels.Add($"value {n} ({s.Length} chars, {Alphabet(s)})");
                        texts.Add(s.Substring((s.Length - 12) / 2, 12));
                        labels.Add($"12 from the middle of value {n}");
                    }
                    break;
                case MessagePackType.Map:
                    int entries = reader.ReadMapHeader();
                    for (int i = 0; i < entries; i++)
                    {
                        reader.Skip();
                        if (at + 1 > depth) reader.Skip(); else Collect(ref reader, at + 1);
                    }
                    break;
                case MessagePackType.Array:
                    int items = reader.ReadArrayHeader();
                    for (int i = 0; i < items; i++) Collect(ref reader, at);
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        static bool LooksLikeAnIdentifier(string s)
        {
            int digits = 0;
            foreach (char c in s)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')) return false;
                if (char.IsAsciiDigit(c)) digits++;
            }
            return digits >= 4;
        }

        static string Alphabet(string s)
        {
            bool hex = true, digits = true;
            foreach (char c in s)
            {
                if (c is '-' or '_' or ':' or '.') continue;
                if (!char.IsAsciiHexDigit(c)) hex = false;
                if (!char.IsAsciiDigit(c)) digits = false;
            }
            return digits ? "digits" : hex ? "hex" : "letters and digits";
        }
    }

    private static int WeighLightIndex(
        List<string> files, int count, Weight old, int rows, long bytes, int quality, int depth, string[] needles, bool named)
    {
        string[] labels = needles;
        if (!named) (needles, labels) = PickIdentifiers(files, count, depth);

        var levels = new LevelIndex?[256];
        using var output = new PooledBytes(1 << 20);

        Grams[] grams =
        [
            new("3-grams, every one", 3, 1),
            new("4-grams, every one", 4, 1),
            new("4-grams, one of 5 (text of 8+)", 4, 5),
            new("5-grams, one of 8 (text of 12+)", 5, 8),
            new("6-grams, one of 11 (text of 16+)", 6, 11),
        ];
        var terms    = new List<int>();
        var trigrams = new List<int>();
        var pageRows = new List<int>();
        foreach (var g in grams) g.Ask(needles);
        long pageBytes = 0, seen = 0;

        byte[] props = new byte[1 << 16];
        byte[] fold  = new byte[1 << 12];

        try
        {
            using (var source = MergingSegmentEventSource.Open(files))
            {
                while (source.TryReadNext(out var ev))
                {
                    var level = levels[(byte)ev.Level] ??= new LevelIndex(rows, bytes, quality, depth);
                    level.Builder.Add(ev);
                    level.Open().Add(level.Row++, ev);

                    Fold(Encoding.UTF8.GetBytes(ev.MessageTemplate), ref fold, grams);
                    if (!ev.Properties.IsEmpty)
                    {
                        if (props.Length < ev.Properties.Length) props = new byte[ev.Properties.Length * 2];
                        ev.Properties.CopyTo(props);
                        var reader = new MessagePackReader(new ReadOnlyMemory<byte>(props, 0, ev.Properties.Length));
                        Walk(ref reader, 0, depth, ref fold, grams);
                    }
                    seen++;

                    if (level.Builder.IsFull) Close(level);
                }
            }
            foreach (var level in levels)
                if (level is { Builder.RowCount: > 0 }) Close(level);
        }
        finally
        {
            foreach (var level in levels) level?.Dispose();
        }

        if (seen != count) throw new InvalidOperationException($"{count} events stored, {seen} read from the segments");

        double per = 1.0 / count;
        pageRows.Sort();
        Console.WriteLine($"{count:N0} events in {pageRows.Count:N0} pages of up to {rows:N0} rows; a page holds {pageRows[0]:N0} to {pageRows[^1]:N0} rows, {pageRows[pageRows.Count / 2]:N0} in the middle");
        Console.WriteLine();
        Console.WriteLine($"{"B/event",-36} {"today",8}");
        Console.WriteLine($"{"events, in today's blocks",-36} {old.Events * per,8:F1}");
        Console.WriteLine($"{"events, in pages",-36} {pageBytes * per,8:F1}");
        Console.WriteLine($"{"index: inverted (term, row)",-36} {old.Inverted * per,8:F1}");
        Console.WriteLine($"{"index: trigram (trigram, row)",-36} {old.Trigram * per,8:F1}");
        Console.WriteLine($"{"index: bloom (a group)",-36} {old.Bloom * per,8:F1}");
        Console.WriteLine();
        Console.WriteLine($"{"distinct in one page",-36} {"mean",9} {"middle",9} {"most",9}   B/event at {BitsPerEntry:F0} bits");
        Line("terms (the index builder's)", terms);
        Line("trigrams (the index builder's)", trigrams);
        foreach (var g in grams) Line(g.Name, g.PerPage);

        if (needles.Length > 0)
        {
            // A page "may hold" a text when it has every gram the rule keeps of that text, anywhere
            // in it: all a filter of page granularity can know. A rule that keeps nothing of a text
            // (too short for it) can rule no page out.
            Console.WriteLine();
            Console.WriteLine($"pages that may hold a text, of {pageRows.Count:N0}, by the grams kept:");
            foreach (var g in grams)
            {
                Console.Write($"  {g.Name,-34}");
                for (int i = 0; i < needles.Length; i++) Console.Write($" {g.PagesThatMayHold[i],5:N0}");
                Console.WriteLine();
            }
            Console.WriteLine($"  the texts, in that order: {string.Join("  |  ", labels)}");
        }
        return 0;

        void Line(string name, List<int> perPage)
        {
            long sum = 0;
            foreach (int n in perPage) sum += n;
            var sorted = new List<int>(perPage);
            sorted.Sort();
            Console.WriteLine($"{name,-36} {sum / (double)sorted.Count,9:F0} {sorted[sorted.Count / 2],9:N0} {sorted[^1],9:N0}   {sum * BitsPerEntry / 8 * per,8:F2}");
        }

        void Close(LevelIndex level)
        {
            pageRows.Add(level.Builder.RowCount);
            output.Clear();
            pageBytes += level.Builder.WriteTo(output);

            level.Index!.Serialise();
            terms.Add(level.Hints.LastTerms);
            trigrams.Add(level.Hints.LastTrigrams);
            level.Index.Dispose();
            level.Index = null;
            level.Row   = 0;

            foreach (var g in grams) g.ClosePage();
        }
    }

    /// <summary>Every string value of a property map, however deep, as the free-text search reads them.</summary>
    private static void Walk(ref MessagePackReader reader, int depth, int maxDepth, ref byte[] fold, Grams[] grams)
    {
        if (reader.End) return;
        switch (reader.NextMessagePackType)
        {
            case MessagePackType.String:
                var text = reader.ReadStringSequence();
                if (text is { } s) Fold(s.IsSingleSegment ? s.FirstSpan : s.ToArray(), ref fold, grams);
                break;
            case MessagePackType.Map:
                int entries = reader.ReadMapHeader();
                for (int i = 0; i < entries; i++)
                {
                    reader.Skip();
                    if (depth + 1 > maxDepth) reader.Skip();
                    else Walk(ref reader, depth + 1, maxDepth, ref fold, grams);
                }
                break;
            case MessagePackType.Array:
                int items = reader.ReadArrayHeader();
                for (int i = 0; i < items; i++) Walk(ref reader, depth, maxDepth, ref fold, grams);
                break;
            default:
                reader.Skip();
                break;
        }
    }

    private static void Fold(ReadOnlySpan<byte> utf8, ref byte[] fold, Grams[] grams)
    {
        if (utf8.Length < 3) return;
        if (fold.Length < utf8.Length) fold = new byte[utf8.Length * 2];
        var lower = fold.AsSpan(0, utf8.Length);
        for (int i = 0; i < utf8.Length; i++)
        {
            byte b = utf8[i];
            lower[i] = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;
        }
        foreach (var g in grams) g.Add(lower);
    }
}
