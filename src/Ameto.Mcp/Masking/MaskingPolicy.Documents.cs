using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Masking;

/// <summary>
/// How much one answer may compare names with rules inside documents. An event is written by whoever is logged, and
/// a document made of thousands of names, or of long ones deep inside one another, would keep the answer busy for
/// minutes. What is met after the bound is hidden, as what is nested too deep is.
/// </summary>
internal sealed class DocumentSearch
{
    /// <summary>Characters of names held against patterns: about a second's work, and some ten times what a page of large bodies takes.</summary>
    private const long Most = 200_000_000;

    public long Done { get; private set; }

    /// <summary>Whether there is still room for so much work.</summary>
    public bool Take(long work) => (Done += work) <= Most;
}

/// <summary>
/// The rules inside a value: a JSON or an XML document a property holds as text, and a value a query took out of an event.
///
/// <para>A document is judged as an object is. What stands in the document of <c>Body</c> under <c>order</c>, <c>pin</c> has
/// the path <c>Body.order.pin</c>; a position in a list is no part of it, and of an XML element or attribute the name without
/// its prefix is. So a rule hides <c>pin</c> whether the service logged an object or the text of one.</para>
/// </summary>
public sealed partial class MaskingPolicy
{
    /// <summary>What stands where a value was that has no token to show: one a rule removes, and an object hidden whole.</summary>
    internal const string HiddenText = "(hidden)";

    /// <summary>What a document ends with that could not be read to its end, when something in it is hidden: the rest is not sent.</summary>
    internal const string CutMark = "…(cut)";

    /// <summary>Documents inside one another that are looked through; one deeper is hidden whole.</summary>
    private const int MaxDocumentsInside = 6;

    /// <summary>
    /// Whose events a value is of: one event's service, as in a search, or any of several, as in a question; for a cell of a
    /// table see <see cref="RowRules"/>.
    /// </summary>
    private readonly record struct Reach(string? Service, IReadOnlyList<string>? Services, bool Any, RowRules Rules = default)
    {
        public bool Covers(Rule rule)
        {
            if (rule.Services.Length == 0) return true;
            if (!Any) return InScope(rule.Services, Service);
            if (Services is not { Count: > 0 }) return true;
            foreach (string service in Services)
                if (InScope(rule.Services, service)) return true;
            return false;
        }
    }

    /// <summary>A path longer than this is hidden without being held against the rules.</summary>
    private const int MaxPath = 2_000;

    /// <summary>
    /// A place values are found at, with what the rules do there. The places under it are made as they are met and kept: a
    /// document names the same few many times over. Not thread-safe: one answer, its own places.
    /// </summary>
    internal sealed class Place
    {
        /// <summary>Places kept under one that nothing is above: more are made anew each time they are met.</summary>
        private const int MostKept = 2_000;

        private readonly MaskingPolicy _policy;
        private readonly Reach         _reach;
        private readonly Place         _top;
        private Dictionary<string, Place>? _under;
        private int _kept;

        /// <summary>The bound of the answer the place is made for.</summary>
        public DocumentSearch Search { get; }

        public string   Path     { get; }
        public Decision Decision { get; }
        public string?  RuleId   { get; }

        /// <summary>In some service, or in some reading of the path, no rule shows a part of the value: it is the detectors' there.</summary>
        public bool LooseToo { get; }

        /// <summary>The path can be read more ways than are tried, is too long, or was met past the bound of the search.</summary>
        public bool Unread { get; }

        /// <summary>A rule hides it, in some service at least, and not Strict mode alone. Said of a table's place only: nothing asks it of an event's.</summary>
        public bool Ruled { get; }

        /// <summary>The value is not sent as it is, by a rule or by Strict mode.</summary>
        public bool Hidden => Decision > Decision.Keep;

        /// <summary>Whether a rule is one for the events the value may be of.</summary>
        public bool IsFor(Rule rule) => _reach.Covers(rule);

        private Place(MaskingPolicy policy, string path, Reach reach, DocumentSearch search, Place? top = null)
        {
            _policy = policy;
            _reach  = reach;
            _top    = top ?? this;
            Search  = search;
            Path    = path;
            if (path.Length > MaxPath || !search.Take(policy.WorkOf(path, reach)))
            {
                Decision = Decision.Hash;
                Unread   = true;
                return;
            }
            if (!reach.Any)
            {
                Decision = policy.Decide(path, reach.Service, out string? rule);
                RuleId   = rule;
                return;
            }
            Verdict verdict = policy.Judge(path, reach.Rules);
            LooseToo = verdict.LooseSomewhere;
            Unread   = verdict.Unread;
            RuleId   = verdict.RuleId;
            Ruled    = verdict.RuledSomewhere;
            Decision = verdict.Hides != Decision.None ? verdict.Hides
                     : verdict.KeptEverywhere         ? Decision.Keep
                     : Decision.Open;
        }

        internal static Place InEvent(MaskingPolicy policy, string path, string? service, DocumentSearch search) =>
            new(policy, path, new Reach(service, null, Any: false), search);

        internal static Place InTable(MaskingPolicy policy, string path, in RowRules rules, DocumentSearch search) =>
            new(policy, path, new Reach(null, rules.Services, Any: true, rules), search);

        public Place Under(string name)
        {
            if (_under is not null && _under.TryGetValue(name, out var place)) return place;
            place = new Place(_policy, MaskingPolicy.Under(Path, name), _reach, Search, _top);
            if (_top._kept < MostKept)
            {
                _top._kept++;
                (_under ??= new Dictionary<string, Place>(StringComparer.Ordinal)).Add(name, place);
            }
            return place;
        }
    }

    /// <summary>
    /// What deciding about a path takes, near enough: each path above it is held against every rule, and a pattern with a
    /// star against all its characters; for a table so in every service the rules tell apart and every reading of the path.
    /// </summary>
    private long WorkOf(string path, Reach reach)
    {
        long work = (path.AsSpan().Count('.') + 1L) * (4L * _rules.Length + (long)_starred * path.Length);
        if (!reach.Any) return work;
        int kinds     = KindsIn(reach.Services) + (reach.Rules.Keepers is null ? 0 : KindsIn(reach.Rules.Keepers));
        int positions = path.Split('.').Skip(1).Count(static segment => PropertyPath.TryReadPosition(segment, out _));
        return work * kinds << Math.Min(positions, MaxPositions);

        int KindsIn(IReadOnlyList<string>? services) => services is { Count: > 0 } ? services.Count : _serviceKinds.Length;
    }

    /// <summary>
    /// The place of a column of a table: a cell is judged as a table's key is
    /// (<see cref="MaskGroupKey(string, string, MaskStats, RowRules)"/>), by the rules for the event it is of.
    /// </summary>
    internal Place PlaceOf(string path, RowRules rules, DocumentSearch search) => Place.InTable(this, path, rules, search);

    /// <summary>The same by what is done to the value in any of the services; none named is every service.</summary>
    internal Place PlaceOf(string path, IReadOnlyList<string>? services = null, DocumentSearch? search = null) =>
        PlaceOf(path, new RowRules(services ?? []), search ?? new DocumentSearch());

    /// <summary>
    /// Whether the values of one field may be looked for in another by a profile that reads <paramref name="services"/>:
    /// <c>P in (select Q where …)</c>. Only where what is found shows no more of a value than the field it was taken from:
    /// both hidden whole wherever they are read, or neither hidden and none of them shown, somewhere, past the detectors
    /// that look through the other. The same is asked of what stands inside a document of either.
    /// </summary>
    /// <param name="others">The policy of the other field, which is another one where the subquery reads another source.</param>
    internal bool FieldsMayMeet(string path, MaskingPolicy others, string other, IReadOnlyList<string>? services = null)
    {
        Verdict a = Judge(path, services), b = others.Judge(other, services);
        if (a.Hides != Decision.None || b.Hides != Decision.None) return a.HiddenWholeEverywhere && b.HiddenWholeEverywhere;
        if (!HidesAlikeInside(path, others, other, services)) return false;
        return a.KeptEverywhere && b.KeptEverywhere || !a.ShownSomewhere && !b.ShownSomewhere || _detectors == MaskDetectors.None;
    }

    // ── A document in a text ──────────────────────────────────────────────────

    /// <summary>
    /// The text with every value a rule hides inside it replaced, when it is a document and has one; otherwise the text
    /// itself. The detectors are not asked here: they look through whatever text is sent, this one like any other.
    /// </summary>
    private string WithoutHidden(string text, Place at, MaskStats stats) =>
        MayHide(text) ? HideInside(text, at, stats, inside: 1) ?? text : text;

    /// <summary>Whether there can be anything to hide inside a text: there is a rule that hides, and the text begins as a document does.</summary>
    private bool MayHide(string text) => _hides && MayBeDocument(text);

    private static int StartOf(string text) => text.AsSpan().IndexOfAnyExcept(" \t\r\n\uFEFF");

    internal static bool MayBeDocument(string text) => StartOf(text) is >= 0 and var start && text[start] is '{' or '[' or '"' or '<';

    /// <summary>The document with what the rules hide in it replaced, or null when they hide nothing or it is none.</summary>
    private string? HideInside(string text, Place at, MaskStats stats, int inside)
    {
        if (!MayBeDocument(text)) return null;
        if (inside > MaxDocumentsInside)
        {
            stats.Add(MaskReason.Detector, MaskStats.TooDeep);
            return HiddenText;
        }
        text = text[StartOf(text)..];
        return text[0] == '<' ? HideInXml(text, at, stats, inside) : HideInJson(text, at, stats, inside);
    }

    /// <summary>The same of a text in a document. One a <c>keep</c> names is sent as stored, as a property's is.</summary>
    private string? HideInText(string text, Place at, MaskStats stats, int inside) =>
        at.Decision == Decision.Keep ? null : HideInside(text, at, stats, inside + 1);

    /// <summary>
    /// Read as a stream and not as a tree, so that a document cut short — by the service that logged it, or by a limit on
    /// its way here — is still looked through as far as it goes. No filter reads a field of such a one, but its text is shown.
    /// </summary>
    private string? HideInJson(string text, Place at, MaskStats stats, int inside)
    {
        byte[] utf8   = Encoding.UTF8.GetBytes(text);
        var    output = new ArrayBufferWriter<byte>(Math.Max(256, utf8.Length));
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true, MaxDepth = int.MaxValue,
        });
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            MaxDepth = int.MaxValue, AllowMultipleValues = true, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Allow,
        });

        bool hid = false, whole = false;
        var  containers = new Stack<Place>();
        var  last       = at;   // the last one named
        try
        {
            while (reader.Read())
            {
                var     place = containers.TryPeek(out var container) ? container : at;
                string? name  = null;
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    name  = TextOf(ref reader);
                    last  = place = place.Under(name);
                    hid  |= place.Hidden;
                    do reader.Read(); while (reader.TokenType == JsonTokenType.Comment && CommentIsRead(ref reader, place));
                    if (place.Hidden)
                    {
                        WriteHidden(json, ref reader, name, place, stats);
                        continue;
                    }
                }
                else if (reader.TokenType == JsonTokenType.Comment)
                {
                    CommentIsRead(ref reader, place);
                    continue;
                }

                if (name is not null) json.WritePropertyName(name);
                else if (containers.Count == 0 && json.BytesCommitted + json.BytesPending > 0)
                {
                    // One document after another, a line to each: the writer would put a comma between them.
                    json.Flush();
                    output.Write("\n"u8);
                    json.Reset();
                }
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject or JsonTokenType.StartArray when containers.Count >= MaxDepth:
                        hid = true;
                        stats.Add(MaskReason.Detector, MaskStats.TooDeep);
                        json.WriteStringValue(HiddenText);
                        reader.Skip();
                        break;
                    case JsonTokenType.StartObject: json.WriteStartObject(); containers.Push(place); break;
                    case JsonTokenType.StartArray:  json.WriteStartArray();  containers.Push(place); break;
                    case JsonTokenType.EndObject:   json.WriteEndObject();   containers.Pop();       break;
                    case JsonTokenType.EndArray:    json.WriteEndArray();    containers.Pop();       break;
                    case JsonTokenType.String:
                    {
                        if (HideInText(TextOf(ref reader), place, stats, inside) is { } masked)
                        {
                            hid = true;
                            json.WriteStringValue(masked);
                        }
                        // As it is written: half a character, which has no text, too.
                        else json.WriteRawValue(utf8.AsSpan((int)reader.TokenStartIndex, (int)(reader.BytesConsumed - reader.TokenStartIndex)), skipInputValidation: true);
                        break;
                    }
                    default: json.WriteRawValue(reader.ValueSpan, skipInputValidation: true); break;
                }
            }
            whole = true;
        }
        catch (JsonException) { /* it ends here, or was none from here on */ }

        if (hid)
        {
            json.Flush();
            string shown = Encoding.UTF8.GetString(output.WrittenSpan);
            return whole ? shown : shown + CutMark;
        }
        if (whole) return null;
        // From the last thing read on: with a quote lost before it, that is a text which ends where a name begins.
        string rest = Encoding.UTF8.GetString(utf8.AsSpan((int)reader.TokenStartIndex));
        return CutBefore(rest, [at, .. containers.Reverse(), last], text.Length - rest.Length, text, stats);

        // A comment is often a piece of the document that was put out of use, its values still there. None is written again;
        // one with a hidden name in it is reason enough to write the document anew. True: there is a next token to be read.
        bool CommentIsRead(ref Utf8JsonReader reader, Place place)
        {
            hid |= FirstHiddenName(reader.GetComment(), [place]) is not null;
            return true;
        }
    }

    /// <summary>What a rule leaves of the value at the reader, with its name; nothing at all under a <c>remove</c>.</summary>
    private void WriteHidden(Utf8JsonWriter json, ref Utf8JsonReader reader, string name, Place place, MaskStats stats)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            if (place.Decision != Decision.Remove) json.WriteNull(name);
            return;
        }

        string shown;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray when place.Decision == Decision.KeepLast4:
                // Of a list, each of its elements (see WriteCut).
                json.WriteStartArray(name);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    if (reader.TokenType == JsonTokenType.Comment) { }
                    else if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject) { reader.Skip(); json.WriteStringValue(HiddenText); }
                    else json.WriteStringValue(HideScalar(ref reader, place, stats));
                json.WriteEndArray();
                return;

            case JsonTokenType.StartArray or JsonTokenType.StartObject:
                reader.Skip();
                Count(place, stats);
                shown = HiddenText;
                break;

            default: shown = HideScalar(ref reader, place, stats); break;
        }
        if (place.Decision != Decision.Remove) json.WriteString(name, shown);
    }

    private string HideScalar(ref Utf8JsonReader reader, Place place, MaskStats stats) => reader.TokenType switch
    {
        JsonTokenType.String => Hide(TextOf(ref reader), isNumber: false, place, stats),
        JsonTokenType.Number => Hide(NumberText(Encoding.UTF8.GetString(reader.ValueSpan), out _), isNumber: true, place, stats),
        JsonTokenType.Null   => "null",
        _                    => HideFlag(reader.TokenType == JsonTokenType.True, place, stats),
    };

    /// <summary>A text or a name at the reader. An escape that stands for half a character has no text, and is left as it is written.</summary>
    private static string TextOf(ref Utf8JsonReader reader)
    {
        try { return reader.GetString() ?? ""; }
        catch (InvalidOperationException) { return Encoding.UTF8.GetString(reader.ValueSpan); }
    }

    private string? HideInXml(string text, Place at, MaskStats stats, int inside)
    {
        var beside = new List<string>();
        var (root, whole) = ReadXml(text, beside);
        bool hid = false;
        if (root is not null)
        {
            hid = DeclaresEntities(text) || beside.Exists(piece => FirstHiddenName(piece, [at]) is not null);
            Walk(root, at.Under(root.Name.LocalName));
        }
        if (hid)
        {
            string shown;
            try { shown = root!.ToString(SaveOptions.DisableFormatting); }
            catch (Exception e) when (e is XmlException or ArgumentException or InvalidOperationException) { return HiddenText; }
            return whole ? shown : shown + CutMark;
        }
        return whole ? null : CutBefore(text, [at], 0, text, stats);

        void Walk(XElement element, Place place)
        {
            foreach (var attribute in element.Attributes().ToList())
            {
                if (attribute.IsNamespaceDeclaration) continue;
                var own = place.Under(attribute.Name.LocalName);
                if (own.Hidden)
                {
                    hid = true;
                    attribute.Value = Hide(attribute.Value, isNumber: false, own, stats);
                    if (own.Decision == Decision.Remove) attribute.Remove();
                }
                else if (HideInText(attribute.Value, own, stats, inside) is { } masked)
                {
                    hid = true;
                    attribute.Value = masked;
                }
            }

            if (place.Hidden)
            {
                hid = true;
                if (element.HasElements)
                {
                    Count(place, stats);
                    element.ReplaceNodes(HiddenText);
                }
                else if (element.Value.Length > 0) element.ReplaceNodes(Hide(element.Value, isNumber: false, place, stats));
                else element.RemoveNodes();   // a comment may be all there is
                if (place.Decision == Decision.Remove && element.Parent is not null) element.Remove();
                return;
            }

            // A text is one, however many pieces it is written in: "]]>" inside a CDATA section takes two of them.
            var texts = element.Nodes().OfType<XText>().ToList();
            if (texts.Count > 1 && HideInText(string.Concat(texts.Select(static text => text.Value)), place, stats, inside) is { } joined)
            {
                hid = true;
                texts[0].Value = joined;
                foreach (var text in texts.Skip(1)) text.Remove();
            }

            foreach (var node in element.Nodes().ToList())
            {
                if (node is XElement child) Walk(child, place.Under(child.Name.LocalName));
                else if (node is XText own && HideInText(own.Value, place, stats, inside) is { } masked)
                {
                    hid = true;
                    own.Value = masked;
                }
                // As in JSON: the values of what was put out of use are still there.
                else if (node is XComment comment && FirstHiddenName(comment.Value, [place]) is not null)
                {
                    hid = true;
                    comment.Remove();
                }
            }
        }
    }

    /// <summary>Whether a DOCTYPE has declarations of its own. They are passed over by the reader, and so not sent: an entity is a name with a value.</summary>
    private static bool DeclaresEntities(string text)
    {
        int at = text.IndexOf("<!DOCTYPE", StringComparison.Ordinal);
        return at >= 0 && text.AsSpan(at).IndexOfAny('[', '>') is var end && end >= 0 && text[at + end] == '[';
    }

    /// <summary>The elements of a document as far as it can be read: one cut short is a tree with its last branches unfinished.</summary>
    /// <param name="beside">Takes what is no part of the tree: the comments outside the root, and the instructions to a program anywhere.</param>
    private static (XElement? Root, bool Whole) ReadXml(string text, List<string> beside)
    {
        XElement? root = null, at = null;
        try
        {
            using var reader = new DepthBoundXmlReader(text);
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                    {
                        var  element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                        bool empty   = reader.IsEmptyElement;
                        if (at is not null) at.Add(element); else root = element;
                        while (reader.MoveToNextAttribute())
                            element.Add(new XAttribute(XName.Get(reader.LocalName, reader.Prefix.Length == 0 ? "" : reader.NamespaceURI), reader.Value));
                        if (!empty) at = element;
                        break;
                    }
                    case XmlNodeType.EndElement: at = at?.Parent; break;
                    case XmlNodeType.CDATA:      at?.Add(new XCData(reader.Value)); break;
                    case XmlNodeType.ProcessingInstruction: beside.Add($"<{reader.Name} {reader.Value}"); break;
                    case XmlNodeType.Comment when at is null: beside.Add(reader.Value); break;
                    case XmlNodeType.Comment:                 at.Add(new XComment(reader.Value)); break;
                    case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                        at?.Add(new XText(reader.Value));
                        break;
                }
            }
            return (root, true);
        }
        catch (Exception e) when (e is XmlException or ArgumentException or InvalidOperationException) { return (root, false); }
    }

    // ── The part of a document that does not read ─────────────────────────────

    /// <summary>
    /// The text up to the first name in its unread part that a rule hides, or null when there is none. What stands there is
    /// no document any more, but a name with a value after it is still what the rule is about.
    /// </summary>
    /// <param name="rest">The part that does not read, which is the text from <paramref name="from"/> on.</param>
    /// <param name="places">Where its names may stand.</param>
    private string? CutBefore(string rest, IReadOnlyList<Place> places, int from, string text, MaskStats stats)
    {
        if (FirstHiddenName(rest, places) is not { } hidden) return null;
        if (hidden.RuleId is null) stats.Add(MaskReason.Detector, MaskStats.TooDeep);
        else stats.Add(MaskReason.Rule, hidden.Path, hidden.RuleId);
        return string.Concat(text.AsSpan(0, from + hidden.At), CutMark);
    }

    // ── A value of a table ────────────────────────────────────────────────────

    /// <summary>
    /// A value a query took out of an event, as a cell: a text, a number, an object or a list, or a piece of a JSON document.
    /// Null where there is none.
    /// </summary>
    internal string? MaskValue(Place place, object? value, MaskStats stats)
    {
        if (IsNothing(value)) return null;
        if (!IsContainer(value!)) return Scalar(value!, place, stats, out _);
        if (place.Hidden && !(place.Decision == Decision.KeepLast4 && ItemsOf(value!) is not null))
        {
            Count(place, stats);
            return HiddenText;
        }
        return Json(json => Write(json, value, place, stats, depth: 1));
    }

    /// <summary>One of the values gathered from several rows, hidden as it would be alone: an element of a JSON array.</summary>
    internal void WriteElement(Utf8JsonWriter json, Place place, object? value, MaskStats stats) => Write(json, value, place, stats, depth: 2);

    /// <summary>The markup of an element with others in it; <paramref name="above"/> is the place the element stands in.</summary>
    internal string MaskMarkup(Place above, string name, string markup, MaskStats stats)
    {
        var place = above.Under(name);
        if (place.Hidden)
        {
            Count(place, stats);
            return HiddenText;
        }
        // Kept or not: a rule on something in the element is about that, as it is about a property of an object that is kept.
        return MaskText(WithoutHidden(markup, above, stats), stats);
    }

    internal static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer, JsonOptions)) write(json);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool IsNothing(object? value) => value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };

    private static bool IsContainer(object value) => value switch
    {
        string or byte[] => false,
        JsonElement e    => e.ValueKind is JsonValueKind.Object or JsonValueKind.Array,
        _                => value is IEnumerable,
    };

    private static IEnumerable<object?>? ItemsOf(object value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Select(static item => (object?)item),
        JsonElement or IDictionary                       => null,
        IEnumerable items                                => items.Cast<object?>(),
        _                                                => null,
    };

    private static IEnumerable<(string Name, object? Value)> FieldsOf(object value) => value switch
    {
        JsonElement e => e.EnumerateObject().Select(static p => (p.Name, (object?)p.Value)),
        IReadOnlyDictionary<string, object?> map => map.Select(static p => (p.Key, p.Value)),
        _ => [],
    };

    private void Write(Utf8JsonWriter json, object? value, Place place, MaskStats stats, int depth)
    {
        if (IsNothing(value))
        {
            json.WriteNullValue();
            return;
        }
        if (!IsContainer(value!))
        {
            string text = Scalar(value!, place, stats, out bool asWritten);
            if (asWritten) json.WriteRawValue(text, skipInputValidation: true); else json.WriteStringValue(text);
            return;
        }

        var items = ItemsOf(value!);
        if (depth > MaxDepth)
        {
            stats.Add(MaskReason.Detector, MaskStats.TooDeep);
            json.WriteStringValue(HiddenText);
        }
        else if (place.Hidden && (items is null || place.Decision != Decision.KeepLast4))
        {
            Count(place, stats);
            json.WriteStringValue(HiddenText);
        }
        else if (items is not null)
        {
            json.WriteStartArray();
            foreach (object? item in items) Write(json, item, place, stats, depth + 1);
            json.WriteEndArray();
        }
        else
        {
            json.WriteStartObject();
            foreach (var (name, item) in FieldsOf(value!))
            {
                var child = place.Under(name);
                if (child.Decision == Decision.Remove) { Count(child, stats); continue; }
                json.WritePropertyName(Name(name, stats));
                Write(json, item, child, stats, depth + 1);
            }
            json.WriteEndObject();
        }
    }

    /// <summary>One value that is neither an object nor a list. <paramref name="asWritten"/>: the text is a JSON number, a true or a false.</summary>
    private string Scalar(object value, Place place, MaskStats stats, out bool asWritten)
    {
        asWritten = false;
        string written;
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.String } e: return Text(StringOf(e), place, stats);
            case string s:                                          return Text(s, place, stats);

            case bool or JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False }:
                bool flag = value is true or JsonElement { ValueKind: JsonValueKind.True };
                // Strict mode lets a true and a false pass, as in a search (see Cell).
                if (place.Hidden && (place.Ruled || place.Unread)) return HideFlag(flag, place, stats);
                asWritten = true;
                return flag ? "true" : "false";

            case byte[]:
                if (place.Hidden) Count(place, stats);
                return "(bytes)";

            case JsonElement e:       written = e.GetRawText(); break;
            case float or double:     written = Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture); break;
            case IFormattable number: written = number.ToString(null, CultureInfo.InvariantCulture); break;
            default:                  return Text(value.ToString() ?? "", place, stats);
        }

        string text = NumberText(written, out long? integer);
        if (place.Hidden) return Hide(text, isNumber: true, place, stats);
        if (place.Decision != Decision.Keep)
        {
            if (integer is { } n && SensitiveValueDetectors.IsSensitiveNumber(n, _detectors, out var kind))
            {
                stats.Add(MaskReason.Detector, SensitiveValueDetectors.IdOf(kind));
                return TokenOfText(text, isNumber: true);
            }
            // Digits past what a number type holds, which only a document has: looked through as a text of them is.
            if (integer is null && !text.AsSpan().ContainsAnyExceptInRange('0', '9')) return MaskText(text, stats);
        }
        asWritten = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real);
        return text;
    }

    private string Text(string text, Place place, MaskStats stats) =>
        place.Hidden                          ? Hide(text, isNumber: false, place, stats)
        : place.Decision == Decision.Keep     ? text
        : MaskText(WithoutHidden(text, place, stats), stats);

    private static string StringOf(JsonElement e)
    {
        try { return e.GetString() ?? ""; }
        catch (InvalidOperationException) { return e.GetRawText().Trim('"'); }   // half a character, see TextOf
    }

    /// <summary>
    /// A number as a search writes it (<see cref="ReadNumber"/>), so that one number has one token: a whole number by its
    /// digits, <c>5.0</c> too.
    /// </summary>
    private static string NumberText(string written, out long? integer)
    {
        integer = null;
        if (long.TryParse(written, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole)) integer = whole;
        else if (double.TryParse(written, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                 && d == Math.Floor(d) && Math.Abs(d) <= ExactIntegers) integer = (long)d;
        return integer is { } n ? n.ToString(CultureInfo.InvariantCulture) : written;
    }

    // ── What is left of a hidden value ────────────────────────────────────────

    private static void Count(Place place, MaskStats stats)
    {
        if (place.Unread) stats.Add(MaskReason.Detector, MaskStats.TooDeep);
        else stats.Add(place.RuleId is null ? MaskReason.Strict : MaskReason.Rule, place.Path, place.RuleId);
    }

    /// <summary>A text or a number, by the same cuts and tokens a search (<see cref="Cell"/>) and a table's key (<see cref="MaskGroupKey(string, string, MaskStats, RowRules)"/>) leave of it.</summary>
    private string Hide(string text, bool isNumber, Place place, MaskStats stats)
    {
        Count(place, stats);
        // Unread, it may be a value that is shown wherever there is room to read it, and its token would be the one another
        // service shows of the same value.
        return place.Unread || place.Decision == Decision.Remove                                  ? HiddenText
             : place.Decision == Decision.KeepLast4 && !(place.LooseToo && DetectorsFindIn(text)) ? LastFour(text)
             : TokenOfText(text, isNumber);
    }

    /// <summary>A true or a false. Its token is not remembered: there are two of them (see <see cref="TokenMayMeet"/>).</summary>
    private string HideFlag(bool flag, Place place, MaskStats stats)
    {
        Count(place, stats);
        return place.Unread || place.Decision == Decision.Remove ? HiddenText
             : place.Decision == Decision.KeepLast4 ? LastFour(flag ? "true" : "false")
             : TokenOfText(flag ? "true" : "false", isNumber: false, remember: false);
    }
}
