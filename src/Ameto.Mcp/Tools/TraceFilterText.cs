using System.Globalization;
using System.Numerics;
using System.Text;
using Ameto.Mcp.Masking;
using Ameto.Tracing.TraceQL;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The text of a TraceQL filter out of its tree: for a filter that is KEPT, in a rule, where one that runs for the AI is run as
/// a tree (<see cref="TraceGuard"/>).
///
/// <para><b>Whatever is written is read back</b> (<see cref="Write"/>): it has to be the same tree, or there is no text. Two trees
/// are the same when they are spelled the same (<see cref="Spell"/>): a kind of value or of field each has a spelling of its own.</para>
/// </summary>
internal static class TraceFilterText
{
    /// <summary>The tree as a filter in braces, or null where the language cannot say it exactly.</summary>
    public static string? Write(SpanPredicate filter)
    {
        try
        {
            string body = Spell(filter);
            return ReadsAs(Braced(body), body) ? Braced(body) : null;
        }
        catch (NotSupportedException) { return null; }
    }

    /// <summary>
    /// A filter in braces as it was written, with a condition joined to it: the writer's own spelling of everything but the
    /// condition, where the whole reads back as both.
    /// </summary>
    public static string? Join(string written, SpanPredicate filter, SpanPredicate condition)
    {
        string inner = written.Trim()[1..^1].Trim();
        string both  = Spell(new AndPredicate(filter, condition));
        string text  = Braced($"{(filter is OrPredicate ? $"({inner})" : inner)} && {Spell(condition, inPair: true)}");
        return ReadsAs(text, both) ? text : Write(new AndPredicate(filter, condition));
    }

    private static string Braced(string body) => body.Length == 0 ? "{ }" : string.Concat("{ ", body, " }");

    private static bool ReadsAs(string text, string spelled)
    {
        try { return Spell(TraceQLParser.Parse(text)) == spelled; }
        catch (TraceQLException) { return false; }
    }

    /// <exception cref="NotSupportedException">It holds a condition no filter of a profile may hold.</exception>
    public static string Spell(SpanPredicate node, bool inPair = false)
    {
        string Pair(SpanPredicate left, string between, SpanPredicate right, bool isChain)
        {
            string text = $"{Spell(left, inPair: !isChain)} {between} {Spell(right, inPair: true)}";
            return inPair ? $"({text})" : text;
        }

        return node switch
        {
            TruePredicate when !inPair         => "",
            AndPredicate and                   => Pair(and.Left, "&&", and.Right, and.Left is AndPredicate),
            OrPredicate or                     => Pair(or.Left,  "||", or.Right,  or.Left  is OrPredicate),
            NotPredicate not                   => $"!({Spell(not.Inner)})",
            ServicePredicate service           => $"service {Sign(service.Op)} {TraceQLString.Quote(service.Value)}",
            NamePredicate name                 => $"name {Sign(name.Op)} {TraceQLString.Quote(name.Value)}",
            StatusPredicate status             => $"status {Sign(status.Op)} {status.Value.ToString().ToLowerInvariant()}",
            KindPredicate kind                 => $"kind {Sign(kind.Op)} {kind.Kind.ToString().ToLowerInvariant()}",
            DurationPredicate duration         => $"duration {Sign(duration.Op)} {Duration(duration.Nanos)}",
            RootSpanPredicate root             => root.Root ? "nestedSetParent < 0" : "nestedSetParent >= 0",
            HttpStatusCodePredicate status     => $".http.status_code {Sign(status.Op)} {status.Code}",
            HttpStatusPresencePredicate status => $".http.status_code {(status.Present ? "!=" : "=")} nil",
            AttributePresencePredicate one     => $".{one.Key} {(one.Present ? "!=" : "=")} nil",
            AttributePredicate one             => $"{Key(one)} {Sign(one.Op)} {Value(one.Value)}",
            RegexPredicate regex               =>
                $"{regex.Target switch { RegexTarget.Name => "name", RegexTarget.Service => "service", _ => "." + regex.Key }} {(regex.Negated ? "!~" : "=~")} {TraceQLString.Quote(regex.Pattern)}",
            _                                  => throw new NotSupportedException($"{node.GetType().Name} is not in a kept filter."),
        };
    }

    // With its dot this one, compared with a number, is the span's HTTP status; as a bare word it is the attribute.
    private static string Key(AttributePredicate one) =>
        one.Value.IsNumber && TraceGuard.HttpStatusKeys.Contains(one.Key) ? one.Key : "." + one.Key;

    private static string Sign(TraceQLOp op) => op switch
    {
        TraceQLOp.Eq => "=", TraceQLOp.Neq => "!=", TraceQLOp.Lt => "<", TraceQLOp.Lte => "<=", TraceQLOp.Gt => ">", _ => ">=",
    };

    private static string Value(in TraceQLValue value) =>
        !value.IsNumber    ? (value.IsIdent ? value.StringVal! : TraceQLString.Quote(value.StringVal!))
        : value.IsDuration ? Number(value.Number) + "ns"
        : Number(value.Number);

    private static string Number(double number) =>
        number == Math.Floor(number) && double.IsFinite(number) ? new BigInteger(number).ToString(CultureInfo.InvariantCulture)
                                                                : number.ToString("R", CultureInfo.InvariantCulture);

    private static string Duration(long nanos) =>
        nanos == 0                      ? "0ns"
        : nanos % 1_000_000_000 == 0    ? $"{nanos / 1_000_000_000}s"
        : nanos % 1_000_000 == 0        ? $"{nanos / 1_000_000}ms"
        : $"{nanos}ns";

    /// <summary>The filter with every value hidden in it that an answer would hide: <see cref="FilterMask"/> for spans.</summary>
    /// <exception cref="NotSupportedException">It holds a condition whose values are in no answer.</exception>
    public static SpanPredicate Hide(SpanPredicate node, MaskingPolicy policy, IReadOnlyList<string> services, MaskStats stats)
    {
        return Visit(node);

        SpanPredicate Visit(SpanPredicate at) => at switch
        {
            AndPredicate and => new AndPredicate(Visit(and.Left), Visit(and.Right)),
            OrPredicate or   => new OrPredicate(Visit(or.Left), Visit(or.Right)),
            NotPredicate not => new NotPredicate(Visit(not.Inner)),
            NamePredicate name => new NamePredicate(name.Op, TextAt(McpMaskRule.SpanName, name.Value)),
            HttpStatusCodePredicate status when TraceGuard.HttpStatusKeys.Any(key => policy.HidesField(key, services)) =>
                new AttributePredicate(TraceGuard.HttpStatusKeys[0], status.Op, TraceQLValue.FromString(FilterMask.Hidden)),
            AttributePredicate one => new AttributePredicate(one.Key, one.Op, ValueAt(MaskingPolicy.AttributePath(one.Key), one.Value)),
            RegexPredicate { Target: RegexTarget.Service } regex => regex,
            RegexPredicate regex => new RegexPredicate(regex.Target, regex.Key,
                TextAt(regex.Target == RegexTarget.Name ? McpMaskRule.SpanName : MaskingPolicy.AttributePath(regex.Key!), regex.Pattern), regex.Negated),
            SpanMorePredicate => throw new NotSupportedException("A span's events are in no answer."),
            _ => at,
        };

        string TextAt(string path, string text) =>
            MaskToken.TryParse(text, out _)      ? text
            : policy.HidesField(path, services)  ? FilterMask.Hidden
            : FilterMask.Text(text, policy, stats);

        TraceQLValue ValueAt(string path, TraceQLValue value)
        {
            string written = value.IsNumber ? Number(value.Number) : value.StringVal!;
            string shown   = TextAt(path, written);
            return shown == written ? value : TraceQLValue.FromString(shown);
        }
    }
}
