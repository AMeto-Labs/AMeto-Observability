using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>
/// One property a query reads, as the open page holds it for every row: what kind of value, and
/// the value. Each member below gives what the event built from the same row gives
/// (<see cref="FilterEvaluator.ReadProperty"/>).
///
/// <list type="bullet">
///   <item>The level is the name <c>ToSeqString</c> gives the level the row is built with; the
///         message template is the row's string, empty or not; the service is the row's
///         string, or NOTHING when the page holds none for it — a built row has null there.</item>
///   <item>A property that is not there, or is nil, is nothing: no key part, no value.</item>
///   <item>A text is decoded as the event's reader decodes it, once for each text of the page.</item>
///   <item>A number as a KEY is the text <see cref="IndexValueForms.WritePlainText(long, Span{char})"/>
///         writes, which is the invariant text <see cref="FilterScan.TextOf"/> makes of it; a bool is
///         <c>true</c> or <c>false</c>.</item>
///   <item>A field of the exception is the string <see cref="ExceptionInfo.ReadField"/> gives the
///         event, read off the same bytes (<see cref="ExceptionInfo.TryReadFieldUtf8"/>): nothing
///         for a row with no exception, and a row whose payload does not read is the event's.
///         Whether there is an exception is the bool <see cref="LogEvent.HasException"/> is.</item>
///   <item>The time and the ids are the texts the event's fields read as; an id that is zero is none.</item>
/// </list>
///
/// <para>One query, one source: it keeps the page it was last opened on. Not thread-safe.</para>
/// </summary>
internal sealed class ColumnSource
{
    private enum Origin : byte { Level, Service, Template, Property, ExceptionPresence, Exception, Timestamp, TraceId, SpanId, EventId }

    private const byte Decoded = 1, Parsed = 2, IsNumber = 4, Ranked = 8;
    private const int  LevelSlots = 256;

    private static readonly object BoxedTrue = true, BoxedFalse = false;

    private readonly Origin  _origin;
    private readonly byte[]? _key, _firstSegment;
    private readonly ExceptionInfo.Field _field;

    private PageValueKind[] _kinds  = [];
    private long[]          _values = [];
    private PageText        _text;

    // One entry for each text of the page's column, filled as rows ask.
    private string?[] _slotText   = [];
    private double[]  _slotNumber = [];
    private SortKey[] _slotRank   = [];
    private byte[]    _slotState  = [];
    private int       _slots;

    private readonly char[] _digits = new char[IndexValueForms.MaxNumberTextChars];

    // A field of the exception, the time and the ids are in no column of texts. Such a text is made
    // of a row when the row is asked about — a row the filter did not pass is never read — and
    // kept, as the characters an event's string would have, until another row is asked about: a row
    // is asked whether it reads, then for its key, then for its values.
    private PageColumns?  _page;
    private int           _row = -1;
    private PageValueKind _rowKind;
    private char[]        _chars = [];
    private int           _charCount;
    private string?       _rowText;

    private ColumnSource(Origin origin, byte[]? key = null, byte[]? firstSegment = null, ExceptionInfo.Field field = default)
    {
        _origin       = origin;
        _key          = key;
        _firstSegment = firstSegment;
        _field        = field;
    }

    /// <summary>
    /// Null for a property the columns cannot be asked by: a position in a list, a path that can only
    /// be walked.
    /// </summary>
    public static ColumnSource? TryCreate(string property)
    {
        if (!BuiltinFields.TryResolve(property, out var field))
            return PageFilter.TryNameColumn(property, out byte[]? key, out byte[]? firstSegment)
                ? new ColumnSource(Origin.Property, key, firstSegment)
                : null;

        return field switch
        {
            BuiltinField.Level           => new ColumnSource(Origin.Level),
            BuiltinField.ServiceName     => new ColumnSource(Origin.Service),
            BuiltinField.MessageTemplate => new ColumnSource(Origin.Template),
            BuiltinField.Timestamp       => new ColumnSource(Origin.Timestamp),
            BuiltinField.TraceId         => new ColumnSource(Origin.TraceId),
            BuiltinField.SpanId          => new ColumnSource(Origin.SpanId),
            BuiltinField.EventId         => new ColumnSource(Origin.EventId),

            BuiltinField.ExceptionType         => new ColumnSource(Origin.Exception, field: ExceptionInfo.Field.Type),
            BuiltinField.ExceptionMessage      => new ColumnSource(Origin.Exception, field: ExceptionInfo.Field.Message),
            BuiltinField.ExceptionStack        => new ColumnSource(Origin.Exception, field: ExceptionInfo.Field.StackTrace),
            BuiltinField.InnerExceptionType    => new ColumnSource(Origin.Exception, field: ExceptionInfo.Field.InnerType),
            BuiltinField.InnerExceptionMessage => new ColumnSource(Origin.Exception, field: ExceptionInfo.Field.InnerMessage),
            BuiltinField.ExceptionExists       => new ColumnSource(Origin.ExceptionPresence),

            _ => null,
        };
    }

    /// <summary>Whether a value is made of one row at a time, and is in no slot of a column. Of these only an exception may not read.</summary>
    private bool IsOfRow => _origin >= Origin.Exception;

    public void Open(PageColumns page)
    {
        if (IsOfRow)
        {
            _page = page;
            _row  = -1;
            return;
        }

        int rows = page.RowCount, before = _slots;
        if (_kinds.Length < rows)
        {
            _kinds  = new PageValueKind[Math.Max(rows, 4096)];
            _values = new long[_kinds.Length];
        }
        var kinds  = _kinds.AsSpan(0, rows);
        var values = _values.AsSpan(0, rows);

        switch (_origin)
        {
            case Origin.Level:
            {
                // The level a row is built with is the column's number as the byte a level is.
                var levels = page.Levels;
                for (int r = 0; r < rows; r++) values[r] = (byte)(LogLevel)levels[r];
                kinds.Fill(PageValueKind.Text);
                _text  = default;
                _slots = LevelSlots;
                break;
            }

            case Origin.Service:
            case Origin.Template:
                _text = _origin == Origin.Service ? page.Services : page.Templates;
                for (int r = 0; r < rows; r++) values[r] = _text.SlotOf(r);
                kinds.Fill(PageValueKind.Text);
                _slots = _text.Slots;
                break;

            case Origin.ExceptionPresence:
                for (int r = 0; r < rows; r++)
                    kinds[r] = ExceptionInfo.IsPresent(page.ExceptionOf(r).Span) ? PageValueKind.True : PageValueKind.False;
                _text  = default;
                _slots = 0;
                break;

            default:
                PageFilter.ReadColumn(page, _key!, _firstSegment, kinds, values, out _text);
                _slots = _text.Slots;
                break;
        }

        if (_slotState.Length < _slots)
        {
            int size = Math.Max(_slots, 256);
            _slotText   = new string?[size];
            _slotNumber = new double[size];
            _slotState  = new byte[size];
        }
        else
        {
            Array.Clear(_slotState, 0, _slots);
            // The texts of the page before are let go, all of them; a rank holds its text.
            Array.Clear(_slotText, 0, Math.Max(_slots, before));
            Array.Clear(_slotRank, 0, Math.Min(_slotRank.Length, Math.Max(_slots, before)));
        }
    }

    /// <summary>What <paramref name="row"/> holds: off the column, or — a value made of the row — off the row.</summary>
    private PageValueKind KindOf(int row)
    {
        if (!IsOfRow) return _kinds[row];
        if (row != _row) ReadRow(row);
        return _rowKind;
    }

    private void ReadRow(int row)
    {
        _row     = row;
        _rowText = null;
        _rowKind = PageValueKind.Text;
        if (_chars.Length < 64) _chars = new char[256];     // more than a time or an id takes

        switch (_origin)
        {
            case Origin.Timestamp:
                new DateTimeOffset(_page!.Timestamps[row], TimeSpan.Zero).TryFormat(_chars, out _charCount, "O");
                break;

            case Origin.TraceId:
                if (!_page!.TryGetTraceId(row, out ulong hi, out ulong lo) || (hi | lo) == 0) { _rowKind = PageValueKind.Absent; break; }
                hi.TryFormat(_chars, out _, "x16");
                lo.TryFormat(_chars.AsSpan(16), out _, "x16");
                _charCount = 32;
                break;

            case Origin.SpanId:
                ulong span = _page!.SpanId(row);
                if (span == 0) { _rowKind = PageValueKind.Absent; break; }
                span.TryFormat(_chars, out _charCount, "x16");
                break;

            case Origin.EventId:
                ((ulong)_page!.Ids[row]).TryFormat(_chars, out _charCount, provider: System.Globalization.CultureInfo.InvariantCulture);
                break;

            default:
                ReadException(row);
                break;
        }
    }

    /// <summary>
    /// The field of the exception of <paramref name="row"/>: nothing where the row has no
    /// exception or the field is not there, its characters where it reads, and
    /// <see cref="PageValueKind.Other"/> — the event's to read — where the payload does not.
    /// </summary>
    private void ReadException(int row)
    {
        if (!ExceptionInfo.TryReadFieldUtf8(_page!.ExceptionOf(row), _field, out var utf8, out bool isNull))
        {
            _rowKind = PageValueKind.Other;
            return;
        }
        if (isNull)
        {
            _rowKind = PageValueKind.Absent;
            return;
        }

        // The string a reader of the event decodes these bytes to; never more characters than bytes.
        if (_chars.Length < utf8.Length) _chars = new char[Math.Max(utf8.Length, _chars.Length * 2)];
        _charCount = Encoding.UTF8.GetChars(utf8, _chars);
    }

    /// <summary>False for a row whose value the columns do not hand out: it is the event's to read.</summary>
    public bool Readable(int row) => _origin > Origin.Exception || KindOf(row) != PageValueKind.Other;

    /// <summary>Whether the event has a value here at all.</summary>
    public bool Has(int row) => KindOf(row) switch
    {
        PageValueKind.Absent or PageValueKind.Nil => false,
        PageValueKind.Text => _origin != Origin.Service || TextOf(row) is not null,
        _ => true,
    };

    /// <summary>The text of a row of kind <see cref="PageValueKind.Text"/>; null where the event has none.</summary>
    public string? TextOf(int row)
    {
        if (IsOfRow) return _rowText ??= new string(_chars, 0, _charCount);

        int s = SlotOf(row);
        if ((_slotState[s] & Decoded) == 0)
        {
            string? text;
            if (_origin == Origin.Level) text = ((LogLevel)s).ToSeqString();
            else
            {
                var utf8 = _text.Utf8(s);
                text = _origin == Origin.Service && utf8.IsEmpty ? null : Encoding.UTF8.GetString(utf8);
            }
            _slotText[s]   = text;
            _slotState[s] |= Decoded;
        }
        return _slotText[s];
    }

    private int SlotOf(int row)
    {
        long slot = _values[row];
        if ((ulong)slot >= (ulong)_slots) throw new InvalidDataException("A page's row names a text its column does not have.");
        return (int)slot;
    }

    /// <summary>The value as the event hands it out, or null where it has none. A number is boxed: for a value that is shown or asked about.</summary>
    public object? ValueOf(int row) => KindOf(row) switch
    {
        PageValueKind.Text    => TextOf(row),
        PageValueKind.Integer => _values[row],
        PageValueKind.Double  => BitConverter.Int64BitsToDouble(_values[row]),
        PageValueKind.True    => BoxedTrue,
        PageValueKind.False   => BoxedFalse,
        _                     => null,
    };

    /// <summary>The row's value as the next part of a group key.</summary>
    public void AppendKey(int row, GroupKeyBuilder to)
    {
        switch (KindOf(row))
        {
            case PageValueKind.Text:
                if (IsOfRow) to.Part(_chars.AsSpan(0, _charCount));
                else if (TextOf(row) is { } text) to.Part(text);
                else to.Absent();
                break;

            case PageValueKind.Integer:
                to.Part(_digits.AsSpan(0, IndexValueForms.WritePlainText(_values[row], _digits)));
                break;

            case PageValueKind.Double:
                to.Part(_digits.AsSpan(0, IndexValueForms.WritePlainText(BitConverter.Int64BitsToDouble(_values[row]), _digits)));
                break;

            case PageValueKind.True:  to.Part("true");  break;
            case PageValueKind.False: to.Part("false"); break;

            default: to.Absent(); break;        // not there, or nil
        }
    }

    /// <summary>The value as the number an <see cref="AggregationQuery"/> makes of it (<see cref="AggregationExecutor.TryNumber"/>); false for one that is none.</summary>
    public bool TryNumber(int row, out double number)
    {
        switch (KindOf(row))
        {
            case PageValueKind.Integer: number = _values[row]; return true;
            case PageValueKind.True:    number = 1; return true;
            case PageValueKind.False:   number = 0; return true;

            case PageValueKind.Double:
                number = BitConverter.Int64BitsToDouble(_values[row]);
                return double.IsFinite(number);

            case PageValueKind.Text when TextOf(row) is { } text:
            {
                if (IsOfRow) return AggregationExecutor.TryNumber(text, out number);

                // A text that reads as a number, asked once for each text of the page.
                int s = SlotOf(row);
                if ((_slotState[s] & Parsed) == 0)
                {
                    bool reads = AggregationExecutor.TryNumber(text, out double parsed);
                    _slotNumber[s] = parsed;
                    _slotState[s] |= reads ? (byte)(Parsed | IsNumber) : Parsed;
                }
                number = _slotNumber[s];
                return (_slotState[s] & IsNumber) != 0;
            }
        }
        number = 0;
        return false;
    }

    /// <summary>
    /// What a table is ordered by where it is ordered by this: a level and a time by what they mean
    /// (<see cref="SelectFieldReader.ReadSortKey"/>), any other value as <see cref="RankOf"/>.
    /// </summary>
    public SortKey SortKeyOf(int row) => _origin switch
    {
        Origin.Level     => SortKey.Of(_values[row]),
        Origin.Timestamp => SortKey.Of(_page!.Timestamps[row]),
        _                => RankOf(row),
    };

    /// <summary><see cref="SortKey.Of(object?)"/> of the value, a text's found once for each text of the page.</summary>
    public SortKey RankOf(int row)
    {
        switch (KindOf(row))
        {
            case PageValueKind.Integer: return SortKey.Of(_values[row]);
            case PageValueKind.Double:  return SortKey.Of(BitConverter.Int64BitsToDouble(_values[row]));
            case PageValueKind.True:    return SortKey.Of(BoxedTrue);
            case PageValueKind.False:   return SortKey.Of(BoxedFalse);

            case PageValueKind.Text when !IsOfRow:
            {
                int s = SlotOf(row);
                if ((_slotState[s] & Ranked) == 0)
                {
                    if (_slotRank.Length < _slotState.Length) _slotRank = new SortKey[_slotState.Length];
                    _slotRank[s]   = SortKey.Of((object?)TextOf(row));
                    _slotState[s] |= Ranked;
                }
                return _slotRank[s];
            }

            case PageValueKind.Text: return SortKey.Of((object?)TextOf(row));
            default:                 return SortKey.Of(null);
        }
    }

    /// <summary>The value as a measure of a group ranks it: a flag as the number it is counted as, any other as one of the two above.</summary>
    public SortKey MeasureOf(int row, bool ordered)
    {
        if (ordered && _origin == Origin.Timestamp) return SortKeyOf(row);     // no text is made of it
        return KindOf(row) switch
        {
            PageValueKind.True  => SortKey.Of(1L),
            PageValueKind.False => SortKey.Of(0L),
            _                   => ordered ? SortKeyOf(row) : RankOf(row),
        };
    }
}

/// <summary>The sources of one query, each property once, however many of its columns read it.</summary>
internal sealed class ColumnSources
{
    private readonly List<string>       _names   = [];
    private readonly List<ColumnSource> _sources = [];

    public int Count => _sources.Count;

    /// <summary>Null for a property the columns cannot be asked by.</summary>
    public ColumnSource? Find(string property)
    {
        int known = _names.IndexOf(property);
        if (known >= 0) return _sources[known];
        if (ColumnSource.TryCreate(property) is not { } source) return null;
        _names.Add(property);
        _sources.Add(source);
        return source;
    }

    public void Open(PageColumns page)
    {
        foreach (var source in _sources) source.Open(page);
    }

    /// <summary>Whether every value asked of the row is one the columns hand out. One that is not leaves the row to its event, before anything is counted for it.</summary>
    public bool Readable(int row)
    {
        foreach (var source in _sources)
            if (!source.Readable(row)) return false;
        return true;
    }
}
