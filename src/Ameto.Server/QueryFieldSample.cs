using System.Collections;
using System.Text;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Server;

/// <summary>A field of the logs, or an attribute of the spans, as the Query page lists and suggests it.</summary>
/// <param name="Path">As a query writes it: <c>@Properties['1'].Order.Amount</c>.</param>
/// <param name="Type">What most of its values are: text, number, bool, list or time.</param>
/// <param name="Share">The part of the events sampled that have it, 0 to 1.</param>
/// <param name="Document">xml or json, for a text that holds a document.</param>
/// <param name="Samples">
/// A few of those documents, no two of one shape as far as their first characters tell. The page reads the
/// paths inside them with the code that draws the tree of one, so that a path is spelled in one place.
/// </param>
internal sealed record QueryField(string Path, string Type, double Share, string? Document, IReadOnlyList<string>? Samples);

/// <summary>
/// The fields the newest events have, with what they hold. Fed one event at a time and bounded whatever
/// the events are: a property named by a value (a dictionary keyed by id) must not make a list of thousands.
/// </summary>
internal sealed class QueryFieldSample(QuerySource source = QuerySource.Events)
{
    public const int MaxFields = 400;

    private const int MaxDepth             = 6;
    private const int MaxSamples           = 4;
    private const int MaxDocumentLength    = 32 * 1024;
    private const int MaxDocumentsLength   = 1024 * 1024;   // of all the fields together

    private sealed class Seen
    {
        public int     Events, Texts, Numbers, Bools, Lists, Times, Xml, Json;
        public int     LastEvent = -1;
        public List<string>? Samples;
    }

    private readonly Dictionary<string, Seen> _fields = new(StringComparer.Ordinal);
    private int _events;
    private int _documentsLength;

    public int Events => _events;

    public void Add(LogEvent ev)
    {
        if (ev.Properties is { } properties) AddMap(properties, "", 0);
        _events++;
    }

    private void AddMap(IEnumerable<KeyValuePair<string, object?>> map, string prefix, int depth)
    {
        foreach (var (key, value) in map)
        {
            string path = prefix.Length == 0 ? key : prefix + PropertyPath.Separator + key;
            switch (value)
            {
                case null: continue;
                case IDictionary<string, object?> { Count: > 0 } inner when depth < MaxDepth:
                    AddMap(inner, path, depth + 1);
                    continue;
                default:
                    AddValue(path, value);
                    continue;
            }
        }
    }

    private void AddValue(string path, object value)
    {
        if (!_fields.TryGetValue(path, out var seen))
        {
            if (_fields.Count == MaxFields) return;
            _fields.Add(path, seen = new Seen());
        }
        if (seen.LastEvent != _events) { seen.LastEvent = _events; seen.Events++; }

        switch (value)
        {
            case string text:
                seen.Texts++;
                AddDocument(seen, text);
                break;
            case bool:                                       seen.Bools++;   break;
            case DateTime or DateTimeOffset:                 seen.Times++;   break;
            case IList and not byte[] or IDictionary:        seen.Lists++;   break;
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                seen.Numbers++;
                break;
            default:                                         seen.Texts++;   break;
        }
    }

    /// <summary>
    /// What a text starts like is enough to call it a document; whether it is a whole one the page finds
    /// out when it reads the samples.
    /// </summary>
    private void AddDocument(Seen seen, string text)
    {
        var head = text.AsSpan().TrimStart();
        if (head.Length < 2) return;
        bool xml  = head[0] == '<' && (char.IsLetter(head[1]) || head[1] is '_' or '?' or '!');
        bool json = !xml && (head[0] == '{' && head[1..].TrimStart() is ['"', ..] || head[0] == '[' && head[1..].TrimStart() is ['{' or '[' or '"', ..]);
        if (!xml && !json) return;
        if (xml) seen.Xml++; else seen.Json++;

        if (seen.Samples is { Count: >= MaxSamples } || text.Length > MaxDocumentLength || _documentsLength + text.Length > MaxDocumentsLength) return;
        seen.Samples ??= [];
        foreach (string have in seen.Samples)
            if (SameStart(have, text)) return;
        seen.Samples.Add(text);
        _documentsLength += text.Length;
    }

    /// <summary>A request and a reply differ in their first names; two requests do not.</summary>
    private static bool SameStart(string a, string b)
    {
        int n = Math.Min(24, Math.Min(a.Length, b.Length));
        return a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n));
    }

    /// <summary>Those most events have first, and by name among equals.</summary>
    public List<QueryField> ToList()
    {
        var list = new List<QueryField>(_fields.Count);
        foreach (var (path, seen) in _fields)
        {
            // A property called Message or Id: a query reads the name as the event's own field, so there is no way to it.
            if (BuiltinFields.TryResolve(path, out _)) continue;
            string? document = Math.Max(seen.Xml, seen.Json) * 2 <= seen.Texts ? null : seen.Xml >= seen.Json ? "xml" : "json";
            list.Add(new QueryField(
                source == QuerySource.Spans && IsReadBare(path) ? path : Spell(path),
                TypeOf(seen),
                Math.Round((double)seen.Events / Math.Max(_events, 1), 4),
                document,
                document is null ? null : seen.Samples));
        }
        list.Sort(static (a, b) => b.Share.CompareTo(a.Share) is var c and not 0 ? c : string.CompareOrdinal(a.Path, b.Path));
        return list;
    }

    /// <summary>
    /// The path so that a query reads it back: <see cref="PropertyPath.ToDisplay"/> is for a heading and
    /// writes <c>1.Id</c> where the language needs <c>@Properties['1'].Id</c>.
    /// </summary>
    internal static string Spell(string path)
    {
        var text = new StringBuilder(path.Length + 8);
        foreach (var part in path.Split(PropertyPath.Separator))
        {
            if (IsBareName(part)) text.Append(text.Length > 0 ? "." : "").Append(part);
            else                  text.Append(text.Length > 0 ? "" : PropertyPath.PropertiesWord).Append("['").Append(part.Replace("\\", "\\\\").Replace("'", "''")).Append("']");
        }
        return text.ToString();
    }

    /// <summary>
    /// Whether an attribute may be written with its dots alone, as everyone writes it: <c>http.route</c>. Read as a way down, it
    /// comes to the attribute of that name where there is no such way.
    /// </summary>
    private bool IsReadBare(string path)
    {
        string[] parts = path.Split('.');
        return parts.Length > 1 && !_fields.ContainsKey(parts[0]) && Array.TrueForAll(parts, IsBareName);
    }

    /// <summary>Whether a name may stand without its brackets; the parser is asked, which knows its own words.</summary>
    private static bool IsBareName(string name)
    {
        if (name.Length == 0 || char.IsAsciiDigit(name[0]) || name[0] == '@') return false;
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        try
        {
            return AggregationParser.ParseStatement($"select {name}, A from events").Rows is { Columns.Count: 2 } rows
                && rows.Columns[0].Property == name;
        }
        catch (FormatException) { return false; }
    }

    private static string TypeOf(Seen s)
    {
        int most = Math.Max(Math.Max(Math.Max(s.Texts, s.Numbers), Math.Max(s.Bools, s.Lists)), s.Times);
        return most == s.Numbers ? "number" : most == s.Texts ? "text" : most == s.Bools ? "bool" : most == s.Times ? "time" : "list";
    }
}
