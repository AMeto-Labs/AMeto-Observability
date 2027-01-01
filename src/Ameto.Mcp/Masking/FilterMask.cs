using System.Globalization;
using Ameto.Mcp.Tools;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Masking;

/// <summary>
/// A filter that was kept, as the AI may read it: every value in it is hidden as an answer hides the value of the field it is
/// compared with. A token the filter was written with was replaced by its value when it was kept, a person may have typed a
/// value in, and a rule may be newer than the filter: so it is asked here, by the rules of the moment, of each value.
///
/// <para>A value of a hidden field is its token, which a filter can be written with again; the rest go past the detectors.</para>
/// </summary>
/// <param name="policyOf">The rules for what reads a source.</param>
internal sealed class FilterMask(Func<QuerySource, MaskingPolicy> policyOf, IReadOnlyList<string> services, MaskStats stats)
{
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
            : FilterGuard.IsWrittenText(field) && value is string text ? policy.MaskText(text, stats)
            : value;

        object? InPlace(string path, object? value)
        {
            if (value is null or bool) return value;   // there are two of them, and whoever wrote the filter wrote this one
            string shown = policy.MaskValue(policy.PlaceOf(path, services), value, stats)!;
            // Whatever an answer shows of it, or nothing: a token is what stands in a filter.
            if (policy.HidesField(path, services))
                return policy.TokenOfText(Convert.ToString(value, CultureInfo.InvariantCulture)!, isNumber: value is not string);
            // A number that shows is the number it was, however an answer spells it.
            return value is string || shown.Contains(MaskToken.Prefix, StringComparison.Ordinal) ? shown : value;
        }
    }
}
