namespace Ameto.Query.Filtering;

/// <summary>
/// WHICH PROPERTIES A QUERY LOOKS AT, as it names them. A source that keeps every property by itself, as the
/// trace store does, need not put together what nobody reads (<see cref="Ameto.Core.QueryRequest.PropertiesRead"/>).
///
/// <para>Never too few: null says "any of them", and is the answer wherever this does not know.</para>
/// </summary>
internal static class QueryReads
{
    /// <summary>The paths a filter names, an event's own fields among them. Null when it looks for a word in every property.</summary>
    public static HashSet<string>? By(FilterNode root)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var left  = new Stack<FilterNode>();
        left.Push(root);
        while (left.TryPop(out var node))
            switch (node)
            {
                case AndNode and: left.Push(and.Right); left.Push(and.Left); break;
                case OrNode or:   left.Push(or.Right);  left.Push(or.Left);  break;
                case NotNode not: left.Push(not.Operand); break;
                default:
                    if (Of(node) is not { } named) return null;
                    paths.UnionWith(named);
                    break;
            }
        return paths;
    }

    /// <summary>The columns of a query and what it is ordered by. <c>select *</c> shows every property.</summary>
    public static HashSet<string>? By(SelectQuery query)
    {
        if (query.IsStar) return null;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in query.Columns) paths.Add(column.Property);
        foreach (var key in query.OrderBy) paths.Add(key.Column.Property);
        return paths;
    }

    /// <summary>The keys and the values of a table, and what the values are counted <c>where</c>.</summary>
    public static HashSet<string>? By(GroupQuery query)
    {
        if (query.Apart is not null) return null;   // it is given the whole event
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in query.Keys) paths.Add(key.Property);
        foreach (var value in query.Values)
        {
            if (value.Field is { } field) paths.Add(field.Property);
            if (value.Where is not { } where) continue;
            if (By(where.Root) is not { } named) return null;
            paths.UnionWith(named);
        }
        return paths;
    }

    private static string[]? Of(FilterNode node) => node switch
    {
        MatchAllNode or LevelNode or TimeCompareNode or NowCompareNode => [],

        CompareNode n                     => n.RightProperty is { } right ? [n.Property, right] : [n.Property],
        TraceIdCompareNode n              => [n.Property],
        InNode n                          => [n.Property],
        InSetNode n                       => [n.Property],
        HasNode n                         => [n.Property],
        IsDefinedNode n                   => [n.Property],
        LikeNode n                        => [n.Property],
        StartsWithNode n                  => [n.Property],
        ContainsNode n                    => [n.Property],
        EndsWithNode n                    => [n.Property],
        RegexMatchNode n                  => [n.Property],
        RegexExtractCompareNode n         => [n.Property],
        LengthCompareNode n               => [n.Property],
        ToJsonCompareNode n               => [n.Property],
        FromJsonCompareNode n             => [n.Property],
        FromJsonPathCompareNode n         => [n.Property],
        FromJsonPathInNode n              => [n.Property],
        FromJsonPathHasNode n             => [n.Property],
        FromJsonPathLikeNode n            => [n.Property],
        FromJsonPathStringPredicateNode n => [n.Property],
        FromXmlCompareNode n              => [n.Property],
        FromBase64CompareNode n           => [n.Property],
        ToBase64CompareNode n             => [n.Property],
        CoalesceCompareNode n             => [.. n.Args.OfType<CoalescePropertyArgNode>().Select(static a => a.Property)],
        ConcatCompareNode n               => [.. n.Args.OfType<ConcatPropertyArgNode>().Select(static a => a.Property)],
        ToLowerCompareNode n              => [n.Property],
        ToUpperCompareNode n              => [n.Property],
        ToNumberCompareNode n             => [n.Property],
        SubstringCompareNode n            => [n.Property],
        IndexOfCompareNode n              => [n.Property],
        ReplaceCompareNode n              => [n.Property],
        TypeOfCompareNode n               => [n.Property],
        ElementAtCompareNode n            => [n.Property],
        KeysCompareNode n                 => [n.Property],
        ValuesCompareNode n               => [n.Property],
        RoundCompareNode n                => [n.Property],
        BucketCompareNode n               => [n.Property],
        DateTimeCompareNode n             => [n.Property],
        DatePartCompareNode n             => [n.Property],
        TimeOfDayCompareNode n            => [n.Property],
        TimeSpanCompareNode n             => [n.Property],
        TotalMillisecondsCompareNode n    => [n.Property],
        ToTimeStringCompareNode n         => [n.Property],
        ToIsoStringCompareNode n          => [n.Property],
        ToHexStringCompareNode n          => [n.Property],
        OffsetInCompareNode n             => [n.InstantProperty],
        ArrivedCompareNode n              => [n.Property],
        _                                 => null,   // plain words are looked for everywhere
    };
}
