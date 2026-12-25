using Ameto.Storage.Columnar;

namespace Ameto.Storage;

/// <summary>What a row of a page holds under a property's name, as the page's columns show it.</summary>
public enum PageValueKind : byte
{
    /// <summary>The row's properties do not have the name at the top level of their map.</summary>
    Absent = 0,

    /// <summary>
    /// The name is there, or may be, with something the columns do not hand out as one value: a
    /// list, a nested map, a number spelled in more bytes than it needs, a float of four bytes, the
    /// name twice, or a row whose properties the page keeps whole. Whoever needs to know builds
    /// the row.
    /// </summary>
    Other = 1,

    /// <summary>An integer that fits a <see cref="long"/>.</summary>
    Integer = 2,

    /// <summary>A 64-bit float; the value handed out is its bits.</summary>
    Double = 3,

    /// <summary>The name is there and its value is nil.</summary>
    Nil = 4,

    /// <summary>The bool false.</summary>
    False = 5,

    /// <summary>The bool true.</summary>
    True = 6,

    /// <summary>Text; the value handed out is the slot of the <see cref="PageText"/> it is kept at.</summary>
    Text = 7,
}

/// <summary>
/// The texts of one column of the open page, by slot. Rows that hold the same text may share a
/// slot (a column kept as a dictionary) or have one each, so a reader that judges a text once a
/// slot judges it at most once a row. Good until the page is closed.
/// </summary>
public readonly struct PageText
{
    private readonly PageReader? _page;
    private readonly int         _column;

    internal PageText(PageReader page, int column)
    {
        _page   = page;
        _column = column;
    }

    /// <summary>The slots of the column; 0 for a column that is not there.</summary>
    public int Slots => _page is null ? 0 : _page.TextSlots(_column);

    /// <summary>The text at <paramref name="slot"/>: UTF-8, the bytes the event had.</summary>
    /// <exception cref="InvalidDataException">The page does not read, or has no such slot.</exception>
    public ReadOnlySpan<byte> Utf8(int slot) =>
        _page is null ? throw new InvalidDataException("A page was asked for a text of a column it does not have.")
                      : _page.Text(_column, slot);

    /// <summary>
    /// Every text of the column, one after another with nothing between them: for a reader that
    /// can say of all of them at once that none holds what it looks for, and then judges no slot.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public ReadOnlySpan<byte> AllUtf8 => _page is null ? default : _page.TextBytes(_column);

    /// <summary>
    /// The slot of <paramref name="row"/>'s text, for a column that has a text for every row (a
    /// service, a message template). A property's slots come with its values instead
    /// (<see cref="PageColumns.ReadProperty"/>).
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read, or has no such row.</exception>
    public int SlotOf(int row) =>
        _page is null ? throw new InvalidDataException("A page was asked for a row of a column it does not have.")
                      : _page.TextSlotOf(_column, row);
}

/// <summary>
/// The columns of the page a read has open, for a filter that can rule rows out before they are
/// built (<see cref="PageRowFilter"/>). A column is unpacked when it is first asked for, and no
/// other is.
/// </summary>
public sealed class PageColumns
{
    private readonly PageReader            _page;
    private readonly Pooled<PageValueKind> _kinds  = new();
    private readonly Pooled<long>          _values = new();

    internal PageColumns(PageReader page) => _page = page;

    /// <summary>The rows of the page.</summary>
    public int RowCount => _page.RowCount;

    /// <summary>The timestamp of every row, in UTC ticks.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public ReadOnlySpan<long> Timestamps => _page.Timestamps;

    /// <summary>The level of every row, as the number of its <see cref="Ameto.Core.LogLevel"/>.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public ReadOnlySpan<int> Levels => _page.Levels;

    /// <summary>The service names, a slot for every row; a row with no service has the empty text.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public PageText Services => new(_page, _page.ServiceText());

    /// <summary>The message templates, a slot for every row.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public PageText Templates => new(_page, _page.TemplateText());

    /// <summary>The trace id of <paramref name="row"/>; false, and zeros, when it has none.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public bool TryGetTraceId(int row, out ulong hi, out ulong lo) => _page.TryGetTraceId(row, out hi, out lo);

    /// <summary>The span id of <paramref name="row"/>; 0 when it has none.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public ulong SpanId(int row) => _page.SpanId(row);

    /// <summary>
    /// What every row holds under the property <paramref name="keyUtf8"/> names at the top level of
    /// its map, one entry a row: its kind, and its value where the kind has one — an integer as it
    /// is, a double as its bits, a text as its slot in <paramref name="text"/>. The spans are this
    /// object's own and last until its next read.
    ///
    /// <para>It speaks for the bytes the row is built with: a row given a value has the name once,
    /// with that value; a row given <see cref="PageValueKind.Absent"/> does not have the name.
    /// <see cref="PageValueKind.Other"/> promises nothing.</para>
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public void ReadProperty(
        ReadOnlySpan<byte> keyUtf8, out ReadOnlySpan<PageValueKind> kinds, out ReadOnlySpan<long> values, out PageText text)
    {
        int rows = _page.RowCount;
        var k = _kinds.Resize(rows);
        var v = _values.Resize(rows);
        _page.ReadValues(keyUtf8, k, v, out int textColumn);
        kinds  = k;
        values = v;
        text   = textColumn < 0 ? default : new PageText(_page, textColumn);
    }

    /// <summary>
    /// <see cref="ReadProperty(ReadOnlySpan{byte}, out ReadOnlySpan{PageValueKind}, out ReadOnlySpan{long}, out PageText)"/>
    /// into the caller's own two spans, one entry a row each, for a reader that holds several
    /// properties of the page at once.
    /// </summary>
    /// <exception cref="ArgumentException">A span is shorter than the page has rows.</exception>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public void ReadProperty(ReadOnlySpan<byte> keyUtf8, Span<PageValueKind> kinds, Span<long> values, out PageText text)
    {
        int rows = _page.RowCount;
        if (kinds.Length < rows || values.Length < rows) throw new ArgumentException("Fewer entries than the page has rows.");
        _page.ReadValues(keyUtf8, kinds[..rows], values[..rows], out int textColumn);
        text = textColumn < 0 ? default : new PageText(_page, textColumn);
    }

    // ── Every text of the properties ──────────────────────────────────────────────────
    //
    // For a filter that looks for a text wherever an event has one. A text of the properties
    // is in a column of bytes: a column of text, or — a text inside a list, or inside a map
    // deeper than a page pulls apart — between the other bytes of a value kept as it arrived.
    // The rows MarkRowsKeptWhole marks have no value in any column.

    /// <summary>The columns the page's properties are kept in, of every kind, numbered from 0.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public int PropertyColumnCount => _page.PropertyColumns;

    /// <summary>
    /// Property column <paramref name="column"/> as a column of bytes, when it is one and a row of
    /// the page has a value in it: a column of text, or (<paramref name="raw"/>) one of values
    /// kept as the MessagePack bytes they arrived as, whose texts lie between other bytes. False
    /// for a column of numbers or flags. Which rows hold which of its slots is asked of
    /// <see cref="MarkRowsHolding"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public bool TryGetBytesColumn(int column, out PageText values, out bool raw)
    {
        if (!_page.TryLoadBytesColumn(column, out raw))
        {
            values = default;
            return false;
        }
        values = new PageText(_page, column);
        return true;
    }

    /// <summary>
    /// Sets in <paramref name="rows"/>, one bit a row, every row that has among its values of the
    /// column of bytes <paramref name="column"/> one kept at a slot <paramref name="marked"/> is
    /// not zero at. Bits already set stay set.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public void MarkRowsHolding(int column, ReadOnlySpan<byte> marked, Span<ulong> rows) => _page.MarkRowsOfSlots(column, marked, rows);

    /// <summary>
    /// Sets in <paramref name="rows"/>, one bit a row, every row the page keeps whole: no column
    /// has a value of such a row. Bits already set stay set.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public void MarkRowsKeptWhole(Span<ulong> rows) => _page.MarkRowsKeptWhole(rows);

    /// <summary>Sets in <paramref name="rows"/>, one bit a row, every row that has an exception. Bits already set stay set.</summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public void MarkRowsWithException(Span<ulong> rows) => _page.MarkRowsWithException(rows);

    /// <summary>
    /// The exception of <paramref name="row"/> as the bytes it arrived as — what the row is built
    /// with — and empty for a row that has none. Good until the page is closed; the column is
    /// unpacked when it is first asked for.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read, or has no such row.</exception>
    public ReadOnlyMemory<byte> ExceptionOf(int row) => _page.ExceptionMemory(row);

    /// <summary>Gives the buffers back; they grow again at the next read.</summary>
    internal void Release()
    {
        _kinds.Dispose();
        _values.Dispose();
    }
}

/// <summary>
/// The part of a filter that a page's columns can answer: which rows cannot match, said before any
/// of them is built.
///
/// <para>It only ever rules a row OUT. A row it leaves is built and put to the filter itself, so a
/// filter may answer for as little of itself as it likes; what it must never do is rule out a row
/// the filter would have matched. One instance serves every read of a query at once, so it keeps
/// nothing between calls.</para>
/// </summary>
public abstract class PageRowFilter
{
    /// <summary>
    /// Clears from <paramref name="rows"/> the rows of <paramref name="page"/> that cannot match.
    /// One bit a row, row 0 in the lowest bit of the first word; the bits past the last row are
    /// zero and stay so.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public abstract void Narrow(PageColumns page, Span<ulong> rows);

    /// <summary>
    /// <see cref="Narrow"/>, and besides it the rows that match FOR CERTAIN, set in
    /// <paramref name="sure"/> (as many words as <paramref name="rows"/>, whatever they held). A
    /// row set there is one the filter itself would match, with nothing more to ask of it; that
    /// is a promise of another weight than leaving a row standing, and a filter that cannot make
    /// it sets none — which is what this does unless it is overridden.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public virtual void Judge(PageColumns page, Span<ulong> rows, Span<ulong> sure)
    {
        Narrow(page, rows);
        sure.Clear();
    }
}

/// <summary>
/// Where a read hands the rows a page's filter vouches for (<see cref="PageRowFilter.Judge"/>),
/// for a reader that wants something OF the rows — a count, a sum, the values of one property —
/// and not the rows: it takes that off the page's columns, and the rows are never built.
///
/// <para>It may leave any row it is offered; a row it leaves is built and comes out of the read
/// like any other. So a sink answers for the rows it can and owes nothing for the rest — down to
/// one that takes nothing and is there for <see cref="Pause"/> alone, on a read whose filter
/// rules rows out a page at a time.</para>
/// </summary>
public abstract class PageRowSink
{
    /// <summary>
    /// Takes what it wants of the rows set in <paramref name="rows"/> — rows of the open
    /// <paramref name="page"/> that match the read's filter and lie inside its window — and
    /// CLEARS the bit of every row it took. One bit a row, row 0 in the lowest bit of the first
    /// word. Called on the thread of the read, a page at a time.
    /// </summary>
    /// <exception cref="InvalidDataException">The page does not read.</exception>
    public abstract void Take(PageColumns page, Span<ulong> rows);

    /// <summary>True once the sink wants no more: the read stops at the page it is on.</summary>
    public virtual bool Full => false;

    /// <summary>
    /// Asked after each page: true when the read should let other work have its thread before the
    /// next one. A read whose pages are ruled out or handed over whole yields no row for long
    /// stretches, and it is at the rows that its caller would have paused.
    /// </summary>
    public virtual bool Pause() => false;
}
