namespace Ameto.Query.Filtering;

/// <summary>
/// The fields a span has of its own, beside those it shares with an event (<c>@t</c>, <c>@tr</c>, <c>@sp</c>, <c>@service</c>).
/// Its attributes go by their own names, as an event's properties do.
///
/// <para>No aliases without the <c>@</c>: <c>Name</c> and <c>Duration</c> are names an attribute may have.</para>
/// </summary>
public static class SpanFields
{
    /// <summary>What the span did: <c>GET /orders/{id}</c>.</summary>
    public const string Name = "@name";

    /// <summary>In milliseconds, with what is left of one.</summary>
    public const string Duration = "@duration";

    /// <summary><c>Unset</c>, <c>Ok</c> or <c>Error</c>.</summary>
    public const string Status = "@status";

    /// <summary><c>Server</c>, <c>Client</c>, <c>Internal</c>, <c>Producer</c>, <c>Consumer</c> or <c>Unspecified</c>.</summary>
    public const string Kind = "@kind";

    /// <summary>The span this one was called from; none for the first of a trace.</summary>
    public const string Parent = "@parent";

    internal static bool IsOwn(string path) => path is Name or Duration or Status or Kind or Parent;

    internal static readonly string[] All = [Name, Duration, Status, Kind, Parent];

    /// <summary>
    /// The keys of a span's attributes a reader of these properties looks at; null for any of them, as the properties are. A
    /// field of the span itself is no attribute. <c>http.route</c> is two: the attribute of that name, and one called
    /// <c>http</c> that has a <c>route</c> in it.
    /// </summary>
    public static IReadOnlyCollection<string>? AttributesOf(IReadOnlyCollection<string>? properties)
    {
        if (properties is null) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in properties)
        {
            if (IsOwn(path) || BuiltinFields.TryResolve(path, out _)) continue;
            int first = path.IndexOf(PropertyPath.Separator);
            keys.Add(first < 0 ? path : PropertyPath.SegmentValue(path.AsSpan(0, first)).ToString());
            if (PropertyPath.MayBeFlatKey(path)) keys.Add(path.Replace(PropertyPath.Separator, '.'));
        }
        return keys;
    }

    /// <summary>Whether a field of the events is one a span has too.</summary>
    internal static bool Shares(BuiltinField field) =>
        field is BuiltinField.Timestamp or BuiltinField.TraceId or BuiltinField.SpanId or BuiltinField.ServiceName;

    /// <summary>
    /// Why a query that reads spans alone cannot ask for <paramref name="path"/>, or null when it can. A field a span does not
    /// have would be null in every row, which reads as an answer. Beside the events it is one: the events have the field.
    /// </summary>
    /// <param name="byName">The path was written with <see cref="PropertyPath.PropertiesWord"/>, and so names an attribute.</param>
    internal static string? WhyNot(string path, bool byName)
    {
        if (BuiltinFields.TryResolve(path, out var field))
            return Shares(field) ? null : "is a field of the events, and a span " + field switch
            {
                BuiltinField.Level           => "has no level: its @status is Unset, Ok or Error",
                BuiltinField.MessageTemplate => "has no message: its @name says what it did",
                BuiltinField.EventId         => "goes by its @sp",
                _                            => "has no exception: @status = 'Error' finds the spans that failed",
            };

        if (IsOwn(path)) return byName ? $"is the span's own field: write {path} alone" : null;
        return path.StartsWith('@')
            ? "is no field of a span, which has @t, @tr, @sp, @service, @name, @duration, @status, @kind and @parent; its attributes go by their own names"
            : null;
    }
}
