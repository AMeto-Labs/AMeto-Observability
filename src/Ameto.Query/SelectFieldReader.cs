using System.Text.Json;
using System.Xml.Linq;
using System.Xml.XPath;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>What an XPath found, and where (<see cref="SelectColumn.WithPlace"/>).</summary>
/// <param name="Path">
/// The names from the root down to the node, without their prefixes: of an attribute its own is the last, and of a text the
/// element's it stands in.
/// </param>
/// <param name="Text">The node's text, or its markup when it is an element with others in it.</param>
internal sealed record FoundInXml(string[] Path, string Text, bool IsMarkup);

/// <summary>A value with the row it is of (<see cref="SelectColumn.WithRow"/>): a span or an event, and of which service.</summary>
internal sealed record FromRow(object Value, bool OfSpan, string? Service);

/// <summary>
/// Reads the values a query selects or orders by off one event at a time.
///
/// <para>A property is read as a predicate reads it (<see cref="FilterEvaluator.ReadProperty"/>), and
/// a document inside one by the same readers and the same rules the <c>fromJson</c> and
/// <c>fromXml</c> predicates use, so a column never shows a value a filter on it would not find.
/// What differs is a CONTAINER: a predicate has no use for an object or an element with children, and
/// a column shows it whole.</para>
///
/// <para>A document is parsed once per event however many columns ask of it. Not thread-safe: one
/// query, one reader.</para>
/// </summary>
internal sealed class SelectFieldReader : IDisposable
{
    private readonly List<(string Property, JsonDocument? Document)> _json = new(2);
    private readonly List<(string Property, XPathNavigator? Document)> _xml = new(2);
    private readonly Dictionary<string, XPathExpression> _xpaths = new(StringComparer.Ordinal);
    private LogEvent _event = null!;

    /// <summary>Moves on to the next event. What was read off the last one stays valid.</summary>
    public void MoveTo(LogEvent ev)
    {
        Forget();
        _event = ev;
    }

    public void Dispose() => Forget();

    private void Forget()
    {
        foreach (var (_, document) in _json) document?.Dispose();
        _json.Clear();
        _xml.Clear();
    }

    /// <summary>
    /// The value of a column, or null where the event has none: a string, a number, a bool, a map or
    /// an array of them, or a <see cref="JsonElement"/> of its own for a piece of a JSON document.
    /// </summary>
    public object? Read(SelectColumn column)
    {
        object? value = ReadValue(column);
        return column.WithRow && value is not null ? new FromRow(value, _event is SpanEvent, _event.ServiceName) : value;
    }

    /// <summary>The same without the row, whatever the column says.</summary>
    public object? ReadValue(SelectColumn column) => column.Kind switch
    {
        SelectColumnKind.Json => ReadJson(column),
        SelectColumnKind.Xml  => ReadXml(column),
        _                     => ReadProperty(column.Property),
    };

    private object? ReadProperty(string property)
    {
        object? value = FilterEvaluator.ReadProperty(_event, property);
        // An event id is past what a browser's number holds exactly, so it goes out as text here as
        // it does in an event's own JSON.
        return value is ulong id && BuiltinFields.TryResolve(property, out var field) && field == BuiltinField.EventId
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value;
    }

    /// <summary>What the event is ordered by. Two built-in fields are ordered by what they mean, not by their text.</summary>
    public SortKey ReadSortKey(SelectColumn column)
    {
        if (column.Kind == SelectColumnKind.Property && BuiltinFields.TryResolve(column.Property, out var field))
        {
            if (field == BuiltinField.Timestamp) return SortKey.Of(_event.Timestamp.UtcTicks);
            if (field == BuiltinField.Level && _event is not SpanEvent)
                return SortKey.Of((long)_event.Level);   // Error after Warning, not before Information
        }
        return ReadNumber(column, out var number) != FilterEvaluator.ScalarProbe.Unavailable ? number : SortKey.Of(Read(column));
    }

    // ── Without an object made for the row ────────────────────────────────────
    //
    // A table of a million rows looks at a value of each and keeps a few: a number to add up, a text to find
    // the row's group by, or only that there is one. These give those as they lie. What the first and the last
    // do not answer is read by ReadValue, and what they answer is what would have come of it.

    /// <summary><c>SortKey.Of(ReadValue(column))</c> of a number, or of nothing.</summary>
    public FilterEvaluator.ScalarProbe ReadNumber(SelectColumn column, out SortKey number)
    {
        if (_event is SpanEvent span && column.Kind == SelectColumnKind.Property && column.Property == SpanFields.Duration)
        {
            number = SortKey.Of(span.Milliseconds);
            return FilterEvaluator.ScalarProbe.Value;
        }

        number = SortKey.Of(null);
        if (column.Key is not { } key) return FilterEvaluator.ScalarProbe.Unavailable;
        var found = FilterEvaluator.ReadNumber(_event, column.Property, key, out double real, out Int128 integer, out bool isInteger);
        if (found == FilterEvaluator.ScalarProbe.Value) number = isInteger ? SortKey.Of(real, integer) : SortKey.Of(real);
        return found;
    }

    /// <summary><c>ReadValue(column) is not null</c>.</summary>
    public bool Has(SelectColumn column) => column.Kind == SelectColumnKind.Property
        ? FilterEvaluator.IsThere(_event, column.Property, column.Key)
        : ReadValue(column) is not null;

    /// <summary><c>FilterScan.TextOf(ReadValue(column))</c>, written into <paramref name="destination"/>.</summary>
    public FilterEvaluator.ScalarProbe ReadText(SelectColumn column, Span<char> destination, out int length)
    {
        length = 0;
        return column.Key is { } key
            ? FilterEvaluator.ReadText(_event, column.Property, key, destination, out length)
            : FilterEvaluator.ScalarProbe.Unavailable;
    }

    // ── JSON ──────────────────────────────────────────────────────────────────

    private object? ReadJson(SelectColumn column)
    {
        int seen = 0;
        for (int i = 0; i < _json.Count; i++)
        {
            if (!string.Equals(_json[i].Property, column.Property, StringComparison.Ordinal)) continue;
            seen++;
            if (_json[i].Document is { } document && TryFind(document, column.JsonPath, out object? value)) return value;
        }
        if (seen > 0) return null;

        ForEachText(column.Property, text =>
        {
            JsonDocument? document = null;
            if (FilterEvaluator.LooksLikeJson(text))
            {
                try { document = JsonDocument.Parse(text); }
                catch (Exception e) when (e is not OutOfMemoryException) { /* not JSON after all */ }
            }
            _json.Add((column.Property, document));
        });
        if (_json.Count == 0 || _json[^1].Property != column.Property) _json.Add((column.Property, null));
        return ReadJson(column);
    }

    private static bool TryFind(JsonDocument document, string[] path, out object? value)
    {
        value = null;
        if (FilterEvaluator.WalkJsonElementPath(document.RootElement, path) is not { } found) return false;
        try
        {
            value = found.ValueKind switch
            {
                JsonValueKind.String => found.GetString(),
                JsonValueKind.True   => true,
                JsonValueKind.False  => false,
                JsonValueKind.Null   => null,
                JsonValueKind.Number when found.TryGetInt64(out long integer) => integer,
                // A copy of its own: the document it stands in goes back to the pool with the next
                // event. A number that is no integer keeps its digits as they were written.
                _ => found.Clone(),
            };
            return true;
        }
        catch (InvalidOperationException) { return false; }   // half a surrogate pair is no text
    }

    // ── XML ───────────────────────────────────────────────────────────────────

    private object? ReadXml(SelectColumn column)
    {
        int seen = 0;
        for (int i = 0; i < _xml.Count; i++)
        {
            if (!string.Equals(_xml[i].Property, column.Property, StringComparison.Ordinal)) continue;
            seen++;
            if (_xml[i].Document is { } document && TryFind(document, column, out object? value)) return value;
        }
        if (seen > 0) return null;

        ForEachText(column.Property, text =>
        {
            XPathNavigator? document = null;
            // Looked at before it is parsed: ordering by a field reads every event in the window.
            if (DepthBoundXmlReader.MayBeXml(text))
            {
                try
                {
                    using var reader = new DepthBoundXmlReader(text);
                    document = XDocument.Load(reader).CreateNavigator();
                }
                catch (Exception e) when (e is not OutOfMemoryException) { /* not XML after all */ }
            }
            _xml.Add((column.Property, document));
        });
        if (_xml.Count == 0 || _xml[^1].Property != column.Property) _xml.Add((column.Property, null));
        return ReadXml(column);
    }

    private bool TryFind(XPathNavigator document, SelectColumn column, out object? value)
    {
        value = null;
        try
        {
            if (!_xpaths.TryGetValue(column.XPath, out var expression))
                _xpaths.Add(column.XPath, expression = XPathExpression.Compile(column.XPath));

            object result = document.Evaluate(expression);
            if (result is not XPathNodeIterator nodes)
            {
                value = result;   // count(//item), string(//code), boolean(//error)
                return true;
            }
            if (!nodes.MoveNext() || nodes.Current is not { } node) return false;

            value = node.UnderlyingObject switch
            {
                XElement { HasElements: true } element => element.ToString(SaveOptions.DisableFormatting),
                XDocument whole                        => whole.ToString(SaveOptions.DisableFormatting),
                _                                      => node.Value,
            };
            if (column.WithPlace)
                value = new FoundInXml(PathOf(node), (string)value, node.UnderlyingObject is XDocument or XElement { HasElements: true });
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    private static string[] PathOf(XPathNavigator node)
    {
        var path = new List<string>(8);
        var at   = node.UnderlyingObject switch
        {
            XDocument whole      => whole.Root,
            XAttribute attribute => attribute.Parent,
            XElement element     => element,
            XObject other        => other.Parent,
            _                    => null,
        };
        if (node.UnderlyingObject is XAttribute { Name.LocalName: var name }) path.Add(name);
        for (; at is not null; at = at.Parent) path.Add(at.Name.LocalName);
        path.Reverse();
        return [.. path];
    }

    /// <summary>The texts of a property: the one it holds, or each one of an array, as a predicate matches any of them.</summary>
    private void ForEachText(string property, Action<string> read)
    {
        switch (FilterEvaluator.ReadProperty(_event, property))
        {
            case string text: read(text); break;
            case object?[] array:
                foreach (object? item in array)
                    if (item is string text) read(text);
                break;
        }
    }
}

/// <summary>
/// A value as <c>order by</c> compares it: numbers first, by magnitude; then text, without regard to
/// case; then what has no order, maps and arrays; and last of all no value.
///
/// <para>Text that reads as a number IS one, as it is to a predicate: an amount is logged as
/// <c>"10.000000"</c> as often as not, and ordered as text it would stand before <c>"9.50"</c>.</para>
/// </summary>
internal readonly struct SortKey
{
    private enum Rank : byte { Number, Text, Unordered, Nothing }

    private readonly Rank    _rank;
    private readonly double  _number;
    private readonly Int128  _whole;    // settles what one double stands for: order numbers past 2^53
    private readonly string? _text;

    private SortKey(Rank rank, double number = 0, Int128 whole = default, string? text = null)
    {
        _rank   = rank;
        _number = number;
        _whole  = whole;
        _text   = text;
    }

    public static SortKey Of(long value) => new(Rank.Number, value, value);

    /// <summary>As <see cref="Of(object?)"/> of the same number.</summary>
    /// <param name="nearest">The double nearest to it.</param>
    public static SortKey Of(double nearest, Int128 value) => new(Rank.Number, nearest, value);

    /// <summary>The key of a double, unboxed: what <see cref="Of(object?)"/> gives for it.</summary>
    public static SortKey Of(double value)
    {
        if (double.IsNaN(value)) return new(Rank.Unordered);
        Ameto.Indexing.IndexValueForms.TryIntegral(value, out Int128 whole);
        return new(Rank.Number, value, whole);
    }

    public static SortKey Of(object? value)
    {
        switch (value)
        {
            case null: return new(Rank.Nothing);
            case bool b: return new(Rank.Text, text: b ? "true" : "false");
            case JsonElement { ValueKind: JsonValueKind.Number } number: value = number.GetRawText(); break;
            case FoundInXml found: value = found.Text; break;
            case FromRow row: return Of(row.Value);
        }

        if (Ameto.Indexing.IndexValueForms.TryReadDouble(value, out double d) && !double.IsNaN(d)
            && (value is not string || double.IsFinite(d)))
        {
            Ameto.Indexing.IndexValueForms.TryReadInteger(value, out Int128 whole);
            return new(Rank.Number, d, whole);
        }
        return value is string s ? new(Rank.Text, text: s) : new(Rank.Unordered);
    }

    public bool IsNumber => _rank == Rank.Number;

    /// <summary>The text compared, for a key that is one: what the key keeps in memory.</summary>
    public string? Text => _text;

    /// <summary>A number or a text: something there is a least and a greatest of.</summary>
    public bool HasOrder => _rank < Rank.Unordered;

    public bool TryGetNumber(out double number)
    {
        number = _number;
        return IsNumber;
    }

    /// <summary>The number as a value of a table: an integer whole, where it is one a <c>long</c> holds.</summary>
    public object? ToNumber() =>
        !IsNumber                                                                          ? null
        : _whole != 0 && _whole >= long.MinValue && _whole <= long.MaxValue || _number == 0 ? (long)_whole
        : _number;

    /// <summary>Which of the two comes first. What has no order comes after what has, in either direction.</summary>
    public static int Compare(in SortKey a, in SortKey b, bool descending)
    {
        if (a._rank != b._rank)
        {
            int byRank = a._rank.CompareTo(b._rank);
            return descending && a._rank < Rank.Unordered && b._rank < Rank.Unordered ? -byRank : byRank;
        }

        int order;
        switch (a._rank)
        {
            case Rank.Number:
                order = a._number.CompareTo(b._number);
                if (order == 0) order = a._whole.CompareTo(b._whole);
                break;
            case Rank.Text:
                order = string.Compare(a._text, b._text, StringComparison.OrdinalIgnoreCase);
                if (order == 0) order = string.CompareOrdinal(a._text, b._text);
                break;
            default:
                return 0;
        }
        return descending ? -order : order;
    }
}
