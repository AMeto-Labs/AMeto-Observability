using System.Globalization;
using System.Text;
using Ameto.Mcp.Tools;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Masking;

/// <summary>
/// A filter that was kept, as the AI may read it: a value an answer would hide is hidden in it too, by the rules of the
/// moment. A person may have typed one in, and a rule may be newer than the filter.
///
/// <para><b>It is hidden as <see cref="Hidden"/>, and not as its token.</b> An answer gives a token for a value it found in
/// the data. Here the value may be one the AI typed in, and a list of a thousand made up would come back as their thousand
/// tokens: enough of them to read every token of a short field. A token that stands in the filter as it was written stays.</para>
/// </summary>
/// <param name="policyOf">The rules for what reads a source.</param>
internal sealed class FilterMask(Func<QuerySource, MaskingPolicy> policyOf, IReadOnlyList<string> services, MaskStats stats)
{
    /// <summary>What stands in the place of a value the AI may not read.</summary>
    public const string Hidden = "(hidden)";

    /// <summary>A text past the detectors, with <see cref="Hidden"/> where they would put a token.</summary>
    public static string Text(string text, MaskingPolicy policy, MaskStats stats) => WithoutNewTokens(policy.MaskText(text, stats), text);

    /// <summary>The tokens of <paramref name="shown"/> that <paramref name="written"/> does not hold were made of what it does.</summary>
    private static string WithoutNewTokens(string shown, string written)
    {
        if (ReferenceEquals(shown, written) || !shown.Contains(MaskToken.Prefix, StringComparison.Ordinal)) return shown;
        var sb = new StringBuilder(shown.Length);
        for (int at = 0; at < shown.Length;)
        {
            if (at + MaskToken.Length <= shown.Length && MaskToken.TryParse(shown.AsSpan(at, MaskToken.Length), out _)
                && !written.Contains(shown.Substring(at, MaskToken.Length), StringComparison.Ordinal))
            {
                sb.Append(Hidden);
                at += MaskToken.Length;
            }
            else sb.Append(shown[at++]);
        }
        return sb.ToString();
    }

    /// <exception cref="NotSupportedException">It holds a node no guarded filter does, whose values are not known.</exception>
    public FilterNode Hide(FilterNode node, QuerySource source)
    {
        var policy = policyOf(source);
        return Visit(node);

        FilterNode Visit(FilterNode at)
        {
            switch (at)
            {
                case AndNode or OrNode:
                {
                    var members = FilterGuard.Members(at);
                    FilterNode? chain = null;
                    for (int i = members.Count - 1; i >= 0; i--)
                    {
                        var member = Visit(members[i]);
                        chain = chain is null ? member : at is AndNode ? new AndNode(chain, member) : new OrNode(chain, member);
                    }
                    return chain!;
                }
                case NotNode n:                             return new NotNode(Visit(n.Operand));
                case CompareNode { RightProperty: not null }:
                case HasNode or IsDefinedNode or FromJsonPathHasNode or MatchAllNode:
                                                            return at;
                case CompareNode n:                         return new CompareNode(n.Property, n.Op, Of(n.Property, n.Value));
                case InNode n:                              return new InNode(n.Property, Array.ConvertAll(n.Values, value => Of(n.Property, value)));
                case LikeNode n:                            return new LikeNode(n.Property, TextOf(n.Property, n.Pattern));
                case StartsWithNode n:                      return new StartsWithNode(n.Property, TextOf(n.Property, n.Prefix), n.CaseInsensitive);
                case ContainsNode n:                        return new ContainsNode(n.Property, TextOf(n.Property, n.Text), n.CaseInsensitive);
                case EndsWithNode n:                        return new EndsWithNode(n.Property, TextOf(n.Property, n.Suffix), n.CaseInsensitive);
                case RegexMatchNode n:                      return new RegexMatchNode(n.Property, TextOf(n.Property, n.Pattern), n.IgnoreCase);
                case LengthCompareNode n:                   return new LengthCompareNode(n.Property, n.Op, Of(n.Property, n.Value));
                case FromJsonPathCompareNode n:             return new FromJsonPathCompareNode(n.Property, n.Path, n.Op, InPlace(DocumentPath.OfJson(n.Property, n.Path), n.Value));
                case FromJsonPathInNode n:
                {
                    string place = DocumentPath.OfJson(n.Property, n.Path);
                    return new FromJsonPathInNode(n.Property, n.Path, Array.ConvertAll(n.Values, value => InPlace(place, value)));
                }
                case FromJsonPathLikeNode n:                return new FromJsonPathLikeNode(n.Property, n.Path, (string)InPlace(DocumentPath.OfJson(n.Property, n.Path), n.Pattern)!);
                case FromJsonPathStringPredicateNode n:
                    return new FromJsonPathStringPredicateNode(n.Property, n.Path, (string)InPlace(DocumentPath.OfJson(n.Property, n.Path), n.Arg)!, n.CaseInsensitive, n.Kind);
                case FromXmlCompareNode n when DocumentPath.OfXPath(n.XPath) is { } xml:
                    return new FromXmlCompareNode(n.Property, n.XPath, n.Op, InPlace(xml.Of(n.Property), n.Value));
                case InSubqueryNode n:                      return new InSubqueryNode(n.Property, n.Selected, Hide(n.Where, n.Source), n.Source);
                default:                                    throw new NotSupportedException($"{at.GetType().Name} is not a node a kept filter holds.");
            }
        }

        string TextOf(string property, string text) => (string)Of(property, text)!;

        // A built-in field is in every answer as it is stored, but for a text a service wrote.
        object? Of(string property, object? value) =>
            !BuiltinFields.TryResolve(property, out var field) ? InPlace(FilterGuard.RulePath(property), value)
            : FilterGuard.IsWrittenText(field) && value is string text ? Text(text, policy, stats)
            : value;

        object? InPlace(string path, object? value)
        {
            if (value is null or bool) return value;   // there are two of them, and whoever wrote the filter wrote this one
            string written = Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (MaskToken.TryParse(written, out _)) return value;
            string shown = WithoutNewTokens(policy.MaskValue(policy.PlaceOf(path, services), value, stats)!, written);
            // Whatever an answer shows of it, the last four characters of a card too.
            if (policy.HidesField(path, services)) return Hidden;
            // A number that shows is the number it was, however an answer spells it.
            return value is string || shown.Contains(Hidden, StringComparison.Ordinal) ? shown : value;
        }
    }
}
