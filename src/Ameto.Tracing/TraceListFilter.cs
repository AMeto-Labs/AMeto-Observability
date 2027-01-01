using System.Diagnostics.CodeAnalysis;

namespace Ameto.Tracing;

/// <summary>
/// WHICH TRACES ARE ASKED FOR, by the fields of the Traces page: a trace has to meet all of those that are set. The list, its
/// stream and an alert rule that counts what the list shows read the fields here, so none of them takes a value the others
/// refuse, or reads it otherwise.
/// </summary>
/// <param name="Service">Some span of the trace is of it, in any case.</param>
/// <param name="Name">The root span's name has it in it, in any case.</param>
/// <param name="Status">Error of a trace with a failed span; of any other, the root's.</param>
/// <param name="MinDurationNanos">Of the root. A trace without one has no duration, and is in no bounds.</param>
/// <param name="MaxDurationNanos">Of the root.</param>
/// <param name="HttpStatus">Of the root.</param>
public readonly record struct TraceListFilter(
    string?          Service          = null,
    string?          Name             = null,
    SpanStatusCode?  Status           = null,
    long?            MinDurationNanos = null,
    long?            MaxDurationNanos = null,
    HttpStatusRange? HttpStatus       = null)
{
    /// <summary>
    /// The fields as they are written — or the sentence that refuses them (D7). A status or a duration bound the server could not
    /// apply as written used to be dropped without a word, so the search ran wider than the one
    /// asked: "at most 0.5 ms" listed every trace, and so did <c>status=Eror</c>. A bound is now
    /// applied exactly, 0 included (<see cref="DurationBound"/>), a status is one of the three names,
    /// and an HTTP status a class or a code (#211: a typo in it matched no trace, and the list came
    /// back empty); anything else is refused, naming the field. An empty field is an absent one.
    /// </summary>
    /// <param name="status">Unset, Ok or Error, in any case.</param>
    /// <param name="minDurationMs">A number of milliseconds: 250, 0.5 or 1e-3.</param>
    /// <param name="httpStatus">A class, 1xx to 5xx, or a status from 100 to 599.</param>
    public static bool TryRead(
        string? service, string? name, string? status, string? minDurationMs, string? maxDurationMs, string? httpStatus,
        out TraceListFilter filter, [NotNullWhen(false)] out string? refusal)
    {
        filter = default;

        SpanStatusCode? statusCode = null;
        string statusText = status?.Trim() ?? "";
        if (statusText.Length > 0)
        {
            // The names alone: Enum.TryParse also took "2", "Ok, Error" and "7" — the last two a
            // status no span has, so the list came back empty — and dropped a typo.
            if      (statusText.Equals("Unset", StringComparison.OrdinalIgnoreCase)) statusCode = SpanStatusCode.Unset;
            else if (statusText.Equals("Ok",    StringComparison.OrdinalIgnoreCase)) statusCode = SpanStatusCode.Ok;
            else if (statusText.Equals("Error", StringComparison.OrdinalIgnoreCase)) statusCode = SpanStatusCode.Error;
            else
            {
                refusal = $"status \"{statusText}\" is none of Unset, Ok and Error";
                return false;
            }
        }

        if (!TryReadHttpStatus(httpStatus?.Trim() ?? "", out HttpStatusRange? http, out refusal)) return false;

        if (!TryReadDurationBound(minDurationMs, "minDurationMs", out string? minText, out long minAtLeast, out long minAtMost, out refusal)
         || !TryReadDurationBound(maxDurationMs, "maxDurationMs", out string? maxText, out long maxAtLeast, out long maxAtMost, out refusal))
            return false;

        // A span lasts a whole number of nanoseconds: none lasts at least the minimum's next one
        // up and at most the maximum's one below when the first is the greater.
        if (minText is not null && maxText is not null && minAtLeast > maxAtMost)
        {
            // Either rounding of the minimum above the same of the maximum: the minimum is the
            // greater number. Neither: both lie inside one nanosecond, (k, k + 1) — whichever is
            // the greater, there is nothing to say about their order that the clause does not.
            string why = minAtMost > maxAtMost || minAtLeast > maxAtLeast
                ? "minDurationMs is above maxDurationMs"
                : "minDurationMs and maxDurationMs both fall inside one nanosecond, and a span lasts a whole number of nanoseconds";
            refusal = $"No span lasts at least {minText} ms and at most {maxText} ms: {why}";
            return false;
        }

        filter = new TraceListFilter(
            Service          : string.IsNullOrWhiteSpace(service) ? null : service,
            Name             : string.IsNullOrWhiteSpace(name) ? null : name,
            Status           : statusCode,
            MinDurationNanos : minText is null ? null : minAtLeast,
            MaxDurationNanos : maxText is null ? null : maxAtMost,
            HttpStatus       : http);
        refusal = null;
        return true;
    }

    /// <summary>
    /// An HTTP status, trimmed: a class <c>1xx</c> to <c>5xx</c>, in any case, or a code of three
    /// digits, 100 to 599 — absent when empty, refused otherwise.
    /// </summary>
    private static bool TryReadHttpStatus(
        string text, out HttpStatusRange? range, [NotNullWhen(false)] out string? refusal)
    {
        range = null;
        refusal = null;
        if (text.Length == 0) return true;

        if (text is [>= '1' and <= '5', _, _])
        {
            int hundreds = (text[0] - '0') * 100;
            if (text[1] is 'x' or 'X' && text[2] is 'x' or 'X')
            {
                range = new HttpStatusRange(hundreds, hundreds + 99);
                return true;
            }
            if (char.IsAsciiDigit(text[1]) && char.IsAsciiDigit(text[2]))
            {
                int code = hundreds + (text[1] - '0') * 10 + (text[2] - '0');
                range = new HttpStatusRange(code, code);
                return true;
            }
        }
        refusal = $"httpStatus \"{text}\" is neither a class of HTTP statuses, 1xx to 5xx, nor a status from 100 to 599";
        return false;
    }

    /// <summary>
    /// One duration bound: absent (<paramref name="text"/> <c>null</c>), read — rounded both ways, see
    /// <see cref="DurationBound.Read"/> — or refused.
    /// </summary>
    private static bool TryReadDurationBound(
        string? written, string field,
        out string? text, out long atLeastNanos, out long atMostNanos,
        [NotNullWhen(false)] out string? refusal)
    {
        refusal = null;
        atLeastNanos = atMostNanos = 0;
        text = null;
        if (string.IsNullOrWhiteSpace(written)) return true;
        text = written.Trim();

        switch (DurationBound.Read(text, out atLeastNanos, out atMostNanos))
        {
            case DurationBound.Reading.Read:
                return true;
            case DurationBound.Reading.Negative:
                refusal = $"{field} \"{text}\" is negative, and a span's duration cannot be";
                return false;
            case DurationBound.Reading.TooLarge:
                refusal = $"{field} \"{text}\" is above {DurationBound.MaxMilliseconds} ms, the longest a span's duration can be";
                return false;
            default:
                refusal = $"{field} \"{text}\" is not a number of milliseconds: write it as 250, 0.5 or 1e-3";
                return false;
        }
    }
}
