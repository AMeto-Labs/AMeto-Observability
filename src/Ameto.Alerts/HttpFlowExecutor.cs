using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>
/// Runs an <see cref="HttpFlowChannel"/>: sequential HTTP steps sharing a variable context.
/// <c>{{var}}</c> tokens in URL / header key+value / body are substituted from the context;
/// each step can capture a response value (JSONPath / XPath / header / regex / status) into a
/// variable for later steps. A non-2xx response or a failed extraction stops the flow (logged).
///
/// <para><b>The alert's values are escaped for the place they go into.</b> <c>alert.*</c> carries
/// data from the rule's source — a group's key is a request path, a span attribute, a metric label,
/// set by whoever sent it — so each value is written as text of the place it lands in: URL-encoded in
/// the URL and in a <c>form</c> body, a JSON string's content in a <c>json</c> body, entities in an
/// <c>xml</c> body, and with no control characters in a header (a line break there stops the request
/// from going out at all) — URL-encoded there when it holds a character outside ASCII, which a header
/// cannot carry. A <c>text</c> body takes it as it is. Secrets and the values captured from
/// earlier steps go in as written: they are the admin's own, and may be a whole URL or a ready-made
/// fragment.</para>
/// </summary>
internal static partial class HttpFlowExecutor
{
    public static async Task RunAsync(
        HttpFlowChannel ch,
        IReadOnlyDictionary<string, string> alertVars,
        HttpClient http,
        ILogger logger,
        CancellationToken ct)
    {
        // Context: alert.* vars (escaped by place) + secret.* (already decrypted in the in-memory
        // rule) + captured vars (both as written).
        var vars = new Dictionary<string, FlowVar>(StringComparer.Ordinal);
        foreach (var (k, v) in alertVars) vars[k] = new FlowVar(v, FromAlert: true);
        foreach (var (k, v) in ch.Secrets) vars["secret." + k] = new FlowVar(v, FromAlert: false);

        for (int i = 0; i < ch.Steps.Count; i++)
        {
            var step  = ch.Steps[i];
            var label = string.IsNullOrWhiteSpace(step.Name) ? $"#{i + 1}" : step.Name;

            HttpResponseMessage resp;
            string body;
            try
            {
                var url = Substitute(step.Url, vars, Place.Url);
                using var req = new HttpRequestMessage(new HttpMethod(step.Method.ToUpperInvariant()), url);
                foreach (var h in step.Headers)
                {
                    var key = Substitute(h.Key, vars, Place.Header);
                    if (key.Length == 0) continue;
                    req.Headers.TryAddWithoutValidation(key, Substitute(h.Value, vars, Place.Header));
                }
                SetBody(req, step, vars);

                resp = await http.SendAsync(req, ct);
                body = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "HTTP flow step '{Step}' request failed", label);
                return;
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    logger.LogWarning("HTTP flow stopped at step '{Step}': status {Status}", label, (int)resp.StatusCode);
                    return;
                }

                foreach (var ext in step.Extracts)
                {
                    if (string.IsNullOrWhiteSpace(ext.Var)) continue;
                    var value = Extract(ext, resp, body);
                    if (value is null)
                    {
                        logger.LogWarning("HTTP flow stopped: step '{Step}' could not extract '{Var}' via {Source}", label, ext.Var, ext.Source);
                        return;
                    }
                    vars[ext.Var] = new FlowVar(value, FromAlert: false);
                }
            }
        }
    }

    // ── Body ──────────────────────────────────────────────────────────────────────

    private static void SetBody(HttpRequestMessage req, HttpFlowStep step, Dictionary<string, FlowVar> vars)
    {
        if (step.BodyType is "none" || string.IsNullOrEmpty(step.Body)) return;
        var (mediaType, place) = step.BodyType switch
        {
            "json" => ("application/json", Place.JsonBody),
            "xml"  => ("application/xml", Place.XmlBody),
            "form" => ("application/x-www-form-urlencoded", Place.FormBody),
            _      => ("text/plain", Place.TextBody),
        };
        req.Content = new StringContent(Substitute(step.Body, vars, place), Encoding.UTF8, mediaType);
    }

    // ── Variable substitution ───────────────────────────────────────────────────

    [GeneratedRegex(@"\{\{\s*([\w.\-]+)\s*\}\}")]
    private static partial Regex VarPattern();

    /// <summary>A variable's value, and whether it came from the alert — and so is escaped by place.</summary>
    private readonly record struct FlowVar(string Value, bool FromAlert);

    /// <summary>Where a substituted value lands, which says what it must be written as.</summary>
    internal enum Place : byte { Url, Header, JsonBody, XmlBody, FormBody, TextBody }

    /// <summary>
    /// Replaces <c>{{name}}</c> with its variable value — the alert's escaped for <paramref name="place"/>,
    /// the rest as written; unknown names → empty.
    /// </summary>
    private static string Substitute(string? template, Dictionary<string, FlowVar> vars, Place place)
    {
        if (string.IsNullOrEmpty(template)) return template ?? string.Empty;
        return VarPattern().Replace(template, m =>
            !vars.TryGetValue(m.Groups[1].Value, out var v) ? string.Empty
            : v.FromAlert ? Escape(v.Value, place)
            : v.Value);
    }

    /// <summary>A value written as text of <paramref name="place"/>, so that nothing in it reads as that place's syntax.</summary>
    internal static string Escape(string value, Place place) => place switch
    {
        Place.Url or Place.FormBody => Uri.EscapeDataString(value),
        Place.Header                => HeaderText(value),
        Place.JsonBody              => JsonStringContent(value),
        Place.XmlBody               => XmlText(value),
        _                           => value,
    };

    /// <summary>
    /// A header value is one line of ASCII — anything else and the request does not go out at all.
    /// A CR or LF ends the line, so every control character becomes a space (<see cref="OneLine"/>).
    /// A character outside ASCII is one the handler will not send ("Request headers must contain only
    /// ASCII characters"), and a rule's name, a service or a route may well hold one; so a value that
    /// does goes URL-encoded as a whole, as in a URL — its UTF-8 percent-encoded, '%' included — which
    /// decodes back to exactly the value. A value of ASCII only goes as it is, as it always did.
    /// </summary>
    private static string HeaderText(string s)
    {
        s = OneLine(s);
        foreach (char c in s)
            if (c > '\u007f') return Uri.EscapeDataString(s);
        return s;
    }

    /// <summary>
    /// A header value is one line: a CR or LF in it makes the request fail to send. Every control
    /// character becomes a space; a tab, which a header may hold, stays.
    /// </summary>
    private static string OneLine(string s)
    {
        bool clean = true;
        foreach (char c in s)
            if (IsHeaderControl(c)) { clean = false; break; }
        if (clean) return s;
        return string.Create(s.Length, s, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++) dst[i] = IsHeaderControl(src[i]) ? ' ' : src[i];
        });
    }

    private static bool IsHeaderControl(char c) => (c < ' ' && c != '\t') || c == '\u007f';

    /// <summary>
    /// The content of a JSON string (RFC 8259, section 7) — what goes between its quotes: a quote and a
    /// backslash escaped, a control character as its short escape or <c>\u00XX</c>, the rest as it is.
    /// </summary>
    private static string JsonStringContent(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"':  sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n");  break;
                case '\r': sb.Append("\\r");  break;
                case '\t': sb.Append("\\t");  break;
                case '\b': sb.Append("\\b");  break;
                case '\f': sb.Append("\\f");  break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// XML character data, read back the same in an element and in an attribute: the five markup characters
    /// as entities; a tab and a line break as character references (an attribute's value would read them as
    /// spaces, an element's would fold CR LF); a character XML 1.0 does not allow (another control character,
    /// a lone surrogate) as U+FFFD.
    /// </summary>
    private static string XmlText(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '&':  sb.Append("&amp;");  break;
                case '<':  sb.Append("&lt;");   break;
                case '>':  sb.Append("&gt;");   break;
                case '"':  sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                case '\t': sb.Append("&#9;");   break;
                case '\n': sb.Append("&#10;");  break;
                case '\r': sb.Append("&#13;");  break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                    {
                        sb.Append(c).Append(s[i + 1]);
                        i++;
                    }
                    else sb.Append(XmlConvert.IsXmlChar(c) ? c : '\uFFFD');
                    break;
            }
        }
        return sb.ToString();
    }

    // ── Extraction ───────────────────────────────────────────────────────────────

    private static string? Extract(HttpExtract ext, HttpResponseMessage resp, string body) => ext.Source switch
    {
        "json"   => SelectJsonPath(body, ext.Expr),
        "xml"    => SelectXPath(body, ext.Expr),
        "regex"  => RegexExtract(body, ext.Expr),
        "status" => ((int)resp.StatusCode).ToString(),
        "header" => resp.Headers.TryGetValues(ext.Expr, out var hv) || resp.Content.Headers.TryGetValues(ext.Expr, out hv)
                        ? string.Join(",", hv) : null,
        _        => null,
    };

    private static string? RegexExtract(string body, string pattern)
    {
        try
        {
            var m = Regex.Match(body, pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
            if (!m.Success) return null;
            return m.Groups.Count > 1 ? m.Groups[1].Value : m.Value; // first capture group, else whole match
        }
        catch { return null; }
    }

    private static string? SelectXPath(string xml, string xpath)
    {
        try
        {
            var nav  = new XPathDocument(new StringReader(xml)).CreateNavigator();
            var node = nav.SelectSingleNode(xpath);
            return node?.Value;
        }
        catch { return null; }
    }

    /// <summary>
    /// JSONPath subset: root <c>$</c>, child <c>.key</c> / <c>['key']</c> / <c>["key"]</c>,
    /// and array index <c>[n]</c> (negative = from end). Covers token-extraction cases.
    /// </summary>
    private static string? SelectJsonPath(string json, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var cur = doc.RootElement;
            foreach (var seg in TokenizePath(path))
            {
                if (seg.Index is int idx)
                {
                    if (cur.ValueKind != JsonValueKind.Array) return null;
                    int len = cur.GetArrayLength();
                    int i = idx < 0 ? len + idx : idx;
                    if (i < 0 || i >= len) return null;
                    cur = cur[i];
                }
                else
                {
                    if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(seg.Key!, out var next)) return null;
                    cur = next;
                }
            }
            return cur.ValueKind switch
            {
                JsonValueKind.String => cur.GetString(),
                JsonValueKind.Null   => null,
                _                    => cur.GetRawText(),
            };
        }
        catch { return null; }
    }

    private static IEnumerable<(string? Key, int? Index)> TokenizePath(string path)
    {
        int i = 0;
        int n = path.Length;
        if (i < n && path[i] == '$') i++;
        while (i < n)
        {
            char c = path[i];
            if (c == '.')
            {
                i++;
                int start = i;
                while (i < n && path[i] != '.' && path[i] != '[') i++;
                if (i > start) yield return (path[start..i], null);
            }
            else if (c == '[')
            {
                i++;
                if (i < n && (path[i] == '\'' || path[i] == '"'))
                {
                    char q = path[i++];
                    int start = i;
                    while (i < n && path[i] != q) i++;
                    yield return (path[start..i], null);
                    if (i < n) i++;            // closing quote
                    if (i < n && path[i] == ']') i++;
                }
                else
                {
                    int start = i;
                    while (i < n && path[i] != ']') i++;
                    if (int.TryParse(path[start..i], out var idx)) yield return (null, idx);
                    if (i < n) i++;            // closing ]
                }
            }
            else i++; // skip stray chars
        }
    }
}
