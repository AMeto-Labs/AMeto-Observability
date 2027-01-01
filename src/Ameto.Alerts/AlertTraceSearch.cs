using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// THE SEARCH OF A RULE THAT COUNTS TRACES: the fields of the Traces page's Filter mode, as its address has them. The rule
/// counts what the page lists for them, so they are read where the page's own are (<see cref="TraceListFilter.TryRead"/>), and
/// nothing of theirs is read here.
/// </summary>
public sealed record AlertTraceSearch
{
    /// <summary>Some span of the trace is of it.</summary>
    public string? Service       { get; init; }

    /// <summary>In the name of the root span.</summary>
    public string? Name          { get; init; }

    /// <summary>Unset, Ok or Error.</summary>
    public string? Status        { get; init; }

    /// <summary>Of the root span, in milliseconds, as its maximum is.</summary>
    public double? MinDurationMs { get; init; }
    public double? MaxDurationMs { get; init; }

    /// <summary>Of the root span: a class, <c>5xx</c>, or a code.</summary>
    public string? HttpStatus    { get; init; }

    /// <summary>What is asked for, or the sentence that refuses it, in the words the page's own search is refused in.</summary>
    public bool TryRead(out TraceListFilter filter, [NotNullWhen(false)] out string? refusal) =>
        TraceListFilter.TryRead(Service, Name, Status, TextOf(MinDurationMs), TextOf(MaxDurationMs), HttpStatus, out filter, out refusal);

    /// <summary>
    /// The same search in one spelling: what is blank is absent, a status and a class of HTTP statuses are written as the page
    /// writes them.
    /// </summary>
    public AlertTraceSearch Tidied() => this with
    {
        Service    = string.IsNullOrWhiteSpace(Service) ? null : Service,   // the spaces around it are asked for too
        Name       = string.IsNullOrWhiteSpace(Name) ? null : Name,
        Status     = Enum.TryParse<SpanStatusCode>(Status?.Trim(), ignoreCase: true, out var status) ? status.ToString() : null,
        HttpStatus = string.IsNullOrWhiteSpace(HttpStatus) ? null : HttpStatus.Trim().ToLowerInvariant(),
    };

    /// <summary>
    /// The fields that are set, as the list of rules writes them: <c>“pay” · checkout · Error · ≥ 200 ms · 5xx</c>. Empty when
    /// none is.
    /// </summary>
    [JsonIgnore]
    public string Words
    {
        get
        {
            var words = new List<string>(5);
            if (Name is not null)    words.Add($"“{Name}”");
            if (Service is not null) words.Add(Service);
            if (Status is not null)  words.Add(Status == nameof(SpanStatusCode.Ok) ? "OK" : Status);
            switch (TextOf(MinDurationMs), TextOf(MaxDurationMs))
            {
                case (string least, string most): words.Add($"{least}–{most} ms"); break;
                case (string least, null):        words.Add($"≥ {least} ms"); break;
                case (null, string most):         words.Add($"≤ {most} ms"); break;
            }
            if (HttpStatus is not null) words.Add(HttpStatus);
            return string.Join(" · ", words);
        }
    }

    /// <summary>
    /// The nearest TraceQL has to it, which finds spans and not traces: those of the root, or of the service when one is asked
    /// for. It is what a release without these fields made of them, and what it reads of such a rule when it is gone back to.
    /// Empty when no field is set. Written as <c>traceqlFromFilters</c> of the client writes it, but for the spelling of a
    /// number's exponent.
    /// </summary>
    public string NearQuery()
    {
        var  query     = new StringBuilder();
        bool isOfRoots = Service is null && (Name is not null || MinDurationMs is not null || MaxDurationMs is not null || HttpStatus is not null);
        if (isOfRoots)           And("nestedSetParent < 0");
        if (Service is not null) And("service = " + TraceQLString.Quote(Service));
        if (Status is not null)  And("status = " + Status.ToLowerInvariant());
        if (Name is not null)    And("name =~ " + PatternOf(Name));
        if (MinDurationMs is not (null or 0)) And($"duration >= {TextOf(MinDurationMs)}ms");
        if (MaxDurationMs is not null)        And($"duration <= {TextOf(MaxDurationMs)}ms");
        if (HttpStatus is [var hundreds, 'x', 'x']) And($".http.status_code >= {hundreds}00 && .http.status_code < {(char)(hundreds + 1)}00");
        else if (HttpStatus is not null)            And(".http.status_code = " + HttpStatus);
        return query.Length == 0 ? "" : query.Append(" }").ToString();

        void And(string condition) => query.Append(query.Length == 0 ? "{ " : " && ").Append(condition);
    }

    /// <summary>
    /// The Traces page with this search over some time, in the parameters that <c>filtersToParams</c> of the client names. The time
    /// is in UTC, as nothing is known here of the clock of whoever opens it, and to the second, as the page's own is: the
    /// whole of it, and up to a second more at each end.
    /// </summary>
    public string LinkOn(string publicUrl, DateTimeOffset from, DateTimeOffset to)
    {
        var link = new StringBuilder(publicUrl).Append("/traces?");
        And("svc",    Service);
        And("name",   Name);
        And("status", Status);
        And("min",    TextOf(MinDurationMs));
        And("max",    TextOf(MaxDurationMs));
        And("http",   HttpStatus);
        link.Append("range=custom&cfrom=").Append(Second(from)).Append("&cto=").Append(Second(to.AddTicks(TimeSpan.TicksPerSecond - 1)));
        return link.ToString();

        void And(string name, string? value)
        {
            if (value is not null) link.Append(name).Append('=').Append(Uri.EscapeDataString(value)).Append('&');
        }

        static string Second(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>The shortest text that reads back as this number, with a point whatever the language of the host.</summary>
    private static string? TextOf(double? number) => number?.ToString("R", CultureInfo.InvariantCulture);

    private static readonly SearchValues<char> Signs = SearchValues.Create("\\^$.*+?()[]{}|");

    /// <summary>Anything with this text in it. In backticks where it has a backslash, which stands for itself there.</summary>
    private static string PatternOf(string text)
    {
        var pattern = new StringBuilder(".*", text.Length + 8);
        foreach (char c in text) _ = Signs.Contains(c) ? pattern.Append('\\').Append(c) : pattern.Append(c);
        string all = pattern.Append(".*").ToString();
        return all.Contains('\\') && !all.AsSpan().ContainsAny('`', '\r', '\n') ? $"`{all}`" : TraceQLString.Quote(all);
    }
}
