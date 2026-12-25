using System.Text;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// One instance of every template and service name a read meets, however many rows carry it:
/// a day's files share a handful of templates between them, so what a read or a merge builds of
/// strings follows the distinct values and not the rows.
///
/// <para>The lookup is BY UTF-8, straight off the page where the value already lies
/// (<see cref="Utf8StringComparer"/>). Decoding first and looking the result up ran
/// <c>Encoding.UTF8.GetString</c> for every string of every row and handed the fresh instance to
/// the collector the moment the table gave back the one already on the heap. A value goes IN
/// through the string key, so that the entry holds one instance: going in through the UTF-8
/// lookup has no key to store and asks the comparer to make one, which decodes a second time
/// (measured at 44 characters a template: 18.49 MB held for 65 536 entries against 10.50 MB).</para>
///
/// <para><b>Bounded three ways</b>, because the table is otherwise the one thing in a merge that
/// is not counted by a page or a group: it holds its entries for the whole merge, and a message
/// built by interpolation — every body of a plain-text log — is a template of its own on every
/// row. By ENTRIES (<see cref="MaxEntries"/>), and by the TEXT it holds
/// (<see cref="MaxChars"/>): with either reached the table is emptied and fills again with what
/// the read is seeing now. And a LONG text is not kept at all (<see cref="MaxKeptBytes"/>): it
/// is handed out and belongs to its row alone. The table is an economy of allocation and nothing
/// reads differently for it, so emptying it costs a string a value and no more. Before the text
/// was counted the table held 65 536 texts of any length — a merge of rows with a kilobyte of
/// message each held 130 MB in it, which no price of a merge knew of.</para>
///
/// <para>Not shared between threads: one read, or one merge, at a time.</para>
/// </summary>
internal sealed class Utf8StringTable
{
    /// <summary>
    /// Entries before the table is emptied. <see cref="Ameto.Core.StringInternPool"/>'s ceiling,
    /// and for the same reason: past it the values are not a vocabulary any more.
    /// </summary>
    internal const int MaxEntries = 65_536;

    /// <summary>
    /// UTF-16 characters of text the table holds at the most, 2 MB of them: with its entries'
    /// own overhead (some 70 bytes each) the table is under 7 MB however long the values are.
    /// </summary>
    internal const int MaxChars = 1 << 20;

    /// <summary>
    /// A text of more bytes than this is not kept, nor looked up: it is a rendered message, no two
    /// alike, and looking one up would hash megabytes to find nothing. The bound is the longest
    /// text the template pool takes (<see cref="StringInternPool.DefaultMaxPooledTextChars"/> units,
    /// three bytes a unit at the most): a template that long is ONE instance for all its events in
    /// the hot tier, and it is one here — under a lower bound every row of it was decoded anew by
    /// every read and every merge.
    /// </summary>
    internal const int MaxKeptBytes = 3 * StringInternPool.DefaultMaxPooledTextChars;

    private readonly Dictionary<string, string> _byString = new(Utf8StringComparer.Instance);
    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<byte>> _byUtf8;
    private int _chars;

    public Utf8StringTable() => _byUtf8 = _byString.GetAlternateLookup<ReadOnlySpan<byte>>();

    /// <summary>The text of <paramref name="utf8"/>: the instance the table holds, where it holds one. Null for none.</summary>
    public string? Get(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) return null;
        if (utf8.Length > MaxKeptBytes) return Encoding.UTF8.GetString(utf8);
        if (_byUtf8.TryGetValue(utf8, out string? kept)) return kept;

        string created = Encoding.UTF8.GetString(utf8);
        // Bytes that are not well-formed UTF-8 are looked up by bytes in vain: a kept text is found by
        // the bytes it encodes to, and theirs read as U+FFFD for every bad sequence. What they read
        // as may be kept already — then that instance, and nothing counted twice.
        if (_byString.TryGetValue(created, out kept)) return kept;
        if (_byString.Count >= MaxEntries || _chars + created.Length > MaxChars)
        {
            // The dictionary keeps its buckets; what is let go is the strings, which are the bulk.
            _byString.Clear();
            _chars = 0;
        }
        _byString[created] = created;
        _chars += created.Length;
        return created;
    }

    /// <summary>How many values the table holds now.</summary>
    internal int Count => _byString.Count;

    /// <summary>The UTF-16 characters of the values the table holds now.</summary>
    internal int Chars => _chars;

    /// <summary>What the table holds, for a test to read back.</summary>
    internal Dictionary<string, string> Entries => _byString;
}
