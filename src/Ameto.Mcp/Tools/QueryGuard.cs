using System.Globalization;
using System.Text.Json;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Mcp.Masking;
using Ameto.Query;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Tools;

/// <summary>
/// What stands between a query the AI wrote and the engine: <see cref="FilterGuard"/> for a whole statement of the language.
///
/// <para>Every condition in it — the <c>where</c>, one inside an aggregate, one of a subquery — is judged as a filter is,
/// and what runs is made of what was judged. A hidden field may be selected, grouped by and counted, for its values leave
/// as tokens. It may not be summed or ranged, and nothing may be put in order by it: an order says of two hidden values
/// which is the greater.</para>
///
/// <para><b>A cell shows a value as a search shows it</b>, by the rules for the row it is of — an event or a span, and of
/// which service — and a group is of rows that show its key alike (<see cref="KeyForms"/>). Where the rules are the same for
/// all the rows of a table, no value needs its own.</para>
/// </summary>
internal static class QueryGuard
{
    /// <summary>The most groups one answer holds, as in <c>logs_aggregate</c>.</summary>
    public const int MaxGroups = 200;

    /// <summary>A cell as the AI gets it; null where there is no value.</summary>
    internal delegate string? Shown(object? value, MaskStats stats);

    /// <summary>A query ready to run, and for each column of its table how a cell of it is shown.</summary>
    internal sealed record Prepared(QueryStatement? Statement, IReadOnlyList<Shown> Columns, string? Error = null, RefusalKind Kind = RefusalKind.None)
    {
        public static Prepared Refused(string error, RefusalKind kind = RefusalKind.Input) => new(null, [], error, kind);
    }

    /// <summary>A refusal on its way out of the walk over a query.</summary>
    private sealed class RefusedException(string why, RefusalKind kind) : Exception(why)
    {
        public RefusalKind Kind { get; } = kind;
    }

    private static RefusedException Input(string why)   => new(why, RefusalKind.Input);
    private static RefusedException Hidden(string why)  => new(why, RefusalKind.Masking);
    private static RefusedException Outside(string why) => new(why, RefusalKind.Scope);

    /// <param name="policy">The logs rules.</param>
    /// <param name="maxRows">The most events one answer of the profile holds.</param>
    /// <param name="leftOut">Counts the values that took no part in a sum, an average, a least or a greatest value.</param>
    /// <param name="traces">The traces rules, for a profile that may read spans; without them a query reads events alone.</param>
    public static Prepared Prepare(
        string? text, MaskingPolicy policy, TokenVault vault, McpProfile profile, int maxRows, MaskStats? leftOut = null, MaskingPolicy? traces = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Prepared.Refused("'query' is empty. Example: select @t, @service, @mt from events where @l = 'Error' limit 20");
        if (text.Length > FilterGuard.MaxFilterChars)
            return Prepared.Refused($"The query is {text.Length} characters long; a call may carry at most {FilterGuard.MaxFilterChars}.");
        if (FilterGuard.TooDeep(text))
            return Prepared.Refused($"The query nests parentheses more than {FilterGuard.MaxNesting} deep.");

        QueryStatement asWritten;
        try { asWritten = AggregationParser.ParseStatement(text); }
        catch (Exception e) when (e is not OutOfMemoryException) { return Prepared.Refused($"Invalid query: {FilterGuard.Said(e)}"); }

        if (traces is null && (asWritten.Reads & ~QuerySource.Events) != 0) return Prepared.Refused(FilterGuard.EventsOnly, RefusalKind.Scope);

        try { return new Walk(asWritten, policy, traces, vault, profile, leftOut ?? new MaskStats()).Statement(maxRows); }
        catch (RefusedException refused) { return Prepared.Refused(refused.Message, refused.Kind); }
    }

    /// <summary>The rules for a table that reads a source, by the logs rules and — for a profile that may read spans — those of the traces.</summary>
    internal static MaskingPolicy PolicyOf(QuerySource source, MaskingPolicy logs, MaskingPolicy? traces) =>
        traces is null ? logs : MaskingPolicy.ForTable(source, logs, traces);

    /// <summary>What the conditions of a query of <paramref name="source"/> are judged by; <paramref name="policy"/> is that of its table.</summary>
    internal static FilterGuard.Terms TermsOf(
        QuerySource source, MaskingPolicy policy, MaskingPolicy logs, MaskingPolicy? traces, TokenVault vault, McpProfile profile,
        Func<FilterNode?, QuerySource, FilterNode?>? within) =>
        new(policy, vault, profile.Services, traces is null ? null : of => of == source ? policy : PolicyOf(of, logs, traces), within);

    private sealed class Walk(
        QueryStatement query, MaskingPolicy logs, MaskingPolicy? traces, TokenVault vault, McpProfile profile, MaskStats leftOut)
    {
        /// <summary>The rules a question of the table is judged by: of what it is made of, whatever its subqueries read.</summary>
        private readonly MaskingPolicy policy = PolicyOf(query.Source, logs, traces);
        /// <summary>The rows of it, as far as the rules tell them apart.</summary>
        private readonly RowKinds _rows = new(
            PolicyOf(query.Source, logs, traces),
            ofEvents: query.Source == QuerySource.Spans  ? null : logs,
            ofSpans:  query.Source == QuerySource.Events ? null : PolicyOf(QuerySource.Spans, logs, traces),
            profile.Services);
        private readonly IReadOnlyList<string> _services = profile.Services;
        private readonly DocumentSearch _search = new();   // of all the columns together
        private int _words;    // plain words in all the conditions together

        private FilterNode InScope(FilterNode? condition, QuerySource source) => FilterGuard.Narrowed(condition, profile, source);

        public Prepared Statement(int maxRows)
        {
            string filter = FilterGuard.Compose(Condition(query.FilterText, InScope), profile, source: query.Source);

            if (query.Rows is { } rows) return Rows(rows, filter, maxRows);
            if (query.Groups is { } groups) return Groups(groups, filter, maxRows);

            var measured = FilterGuard.Measured(query.Aggregation!, filter, policy, profile, leftOut);
            if (measured.Query is not { } aggregation) throw new RefusedException(measured.Error!, measured.Kind);
            return new Prepared(QueryStatement.Of(aggregation, query.AggregationColumns, query.Reads), [.. query.AggregationColumns.Select(c =>
                c.IsKey ? KeyOf(new SelectColumn { Kind = SelectColumnKind.Property, Property = aggregation.Keys[c.Index].Property, Alias = "", WithRow = aggregation.Apart is not null })
                : aggregation.Aggregates[c.Index] is { Kind: not AggregateKind.Count, Property: { } property } ? NumberOf(FilterGuard.RulePath(property))
                : Counted)]);
        }

        private FilterNode? Condition(string? text, Func<FilterNode?, QuerySource, FilterNode?>? within)
        {
            var terms     = TermsOf(query.Source, policy, logs, traces, vault, profile, within);
            var condition = FilterGuard.Prepare(text, query.Source, terms, ref _words);
            return condition.Error is null ? condition.Node : throw new RefusedException(condition.Error, condition.Kind);
        }

        private Prepared Rows(SelectQuery rows, string filter, int maxRows)
        {
            if (rows.IsStar)
                throw Input(query.Source == QuerySource.Events
                    ? "Name the fields to select, for example: select @t, @l, @mt, StatusCode from events limit 20. " +
                      $"{BuiltInTools.Fields} lists the properties a service logs, and {BuiltInTools.Search} shows whole events."
                    : "Name the fields to select, for example: select @t, @service, @name, @duration, @status from spans limit 20. " +
                      $"{BuiltInTools.TracesFields} lists the attributes spans carry.");
            foreach (var column in rows.Columns) MaySee(column);
            foreach (var key in rows.OrderBy)
            {
                MaySee(key.Column);
                MayOrder(key.Column);
            }
            var columns = rows.Columns.Select(AsRead).ToList();
            return new Prepared(QueryStatement.Of(new SelectQuery
            {
                Columns = columns, FilterText = filter, Source = rows.Source, OrderBy = rows.OrderBy, Limit = Math.Clamp(rows.Limit, 1, maxRows),
            }, query.Reads), columns.ConvertAll(FieldOf));
        }

        private Prepared Groups(GroupQuery groups, string filter, int maxRows)
        {
            foreach (var key in groups.Keys)
            {
                MaySee(key);
                if (key.Kind == SelectColumnKind.Xml) OneText(key, "'group by'");
            }

            var values = groups.Values.Select(Value).ToList();
            foreach (var order in groups.OrderBy)
            {
                var column = groups.Columns[order.Column];
                if (column.IsKey) MayOrder(groups.Keys[column.Index]);
                else if (values[column.Index] is { Kind: >= GroupValueKind.First, Field: { } field }) MayOrder(field);
            }

            // Of a field a rule keeps as stored every value is taken, as every value of it is shown. Of two columns over the
            // same values, one that is left out of both is one value.
            var kept  = new HashSet<GroupValue>(ReferenceEqualityComparer.Instance);
            var first = new HashSet<GroupValue>(ReferenceEqualityComparer.Instance);
            foreach (var value in values.Where(static v => v.IsMeasure))
            {
                if (IsKept(value.Field!)) kept.Add(value);
                if (!first.Any(value.AsksSameAs)) first.Add(value);
            }

            // A row that takes a value from one event shows that event, as a row of a search does.
            bool picks = values.Exists(static v => v.Kind >= GroupValueKind.First);
            var  forms = groups.Keys.All(static key => IsBuiltIn(key, out _)) ? null : KeyForms.For(_rows);
            var  keys  = forms is null ? groups.Keys : [.. groups.Keys.Select(key => IsBuiltIn(key, out _) ? key : OfItsRow(key))];
            var  shown = new Dictionary<SelectColumn, KeyForms.Key>(ReferenceEqualityComparer.Instance);
            if (forms is not null)
                foreach (var key in keys.Where(static key => key.WithRow)) shown.TryAdd(key, forms.Of(PathOf(key), DocumentOf(key)));
            return new Prepared(QueryStatement.Of(new GroupQuery
            {
                Keys       = keys,
                Apart      = forms is null ? null : (key, text, ofSpan, service) => shown.TryGetValue(key, out var form) ? form.In(ofSpan, service, text) : null,
                Values     = values,
                Columns    = groups.Columns,
                FilterText = filter,
                Source     = groups.Source,
                OrderBy    = groups.OrderBy,
                TiesByKey  = groups.Keys.All(static key => key.Kind == SelectColumnKind.Property && FilterGuard.IsShownAsStored(key.Property)),
                Admits     = (column, value) => kept.Contains(column) || Admits(column, value, first.Contains(column) ? leftOut : null),
                Limit      = Math.Clamp(groups.Limit, 1, picks ? Math.Min(MaxGroups, maxRows) : MaxGroups),
            }, query.Reads), [.. groups.Columns.Select(c => c.IsKey ? KeyOf(keys[c.Index]) : ValueOf(values[c.Index]))]);
        }

        // ── What may be asked ─────────────────────────────────────────────────

        private void MaySee(SelectColumn column)
        {
            if (FilterGuard.TellsOfAnUnseenService(column.Property, query.Source, _services)) throw Outside(FilterGuard.ParentLimited);
        }

        private GroupValue Value(GroupValue value)
        {
            var field = value.Field;
            if (field is not null) MaySee(field);
            if (field is not null && value.IsMeasure)
            {
                if (IsHidden(field))
                    throw Hidden($"{Spell(field)} is a hidden field: it can be counted and shown as a token, not summed, averaged or ranged.");
                if (field.Kind == SelectColumnKind.Xml)
                {
                    OneText(field, "a least or a greatest value");
                    if (value.Kind is not (GroupValueKind.Min or GroupValueKind.Max) && !IsKept(field))
                        throw Input($"XML holds texts, and sum, avg and the percentiles are made of numbers a service logged as numbers. Take the values with list({Spell(field)}).");
                }
            }
            else if (field is not null) field = AsRead(field);
            // The least text is one of a row as the first is; a number is judged as one, whatever rows it is made of.
            if (field is not null && value.Kind is GroupValueKind.Min or GroupValueKind.Max && !IsBuiltIn(field, out _)) field = OfItsRow(field);

            return new GroupValue
            {
                Kind  = value.Kind,
                Field = field,
                Where = value.Where is { Expression: { } text } && Condition(text, within: null) is { } where
                    ? Compiled(FilterGuard.Write(where, query.Source))
                    : null,
                Alias = value.Alias,
            };
        }

        private CompiledFilter Compiled(string condition) =>
            CompiledFilter.OfTree(condition, FilterParser.ParseCondition(condition, query.Source));

        private void MayOrder(SelectColumn column)
        {
            if (IsHidden(column))
                throw Hidden($"{Spell(column)} is a hidden field: an order would tell which of its values is the greater. Order by another column.");
            if (column.Kind == SelectColumnKind.Xml) OneText(column, "'order by'");
        }

        private bool IsHidden(SelectColumn column) => column.Kind switch
        {
            SelectColumnKind.Json                         => policy.HidesField(PathOf(column), _services),
            // Where the XPath leaves the element open, which one it is is known only when it is found (see AsRead).
            SelectColumnKind.Xml when !Xml(column).IsExact => policy.HidesField(FilterGuard.RulePath(column.Property), _services),
            SelectColumnKind.Xml                          => policy.HidesField(PathOf(column), _services),
            _                                             => FilterGuard.IsHidden(policy, column.Property, _services),
        };

        private bool IsKept(SelectColumn column) => !IsBuiltIn(column, out _) && policy.KeepsEverywhere(PathOf(column), _services);

        private static bool IsBuiltIn(SelectColumn column, out BuiltinField field)
        {
            field = default;
            return column.Kind == SelectColumnKind.Property && BuiltinFields.TryResolve(column.Property, out field);
        }

        private static DocumentPath.XmlPlace Xml(SelectColumn column) =>
            DocumentPath.OfXPath(column.XPath) ?? throw Input(DocumentPath.NotPlain(column.XPath));

        /// <summary>
        /// The one text an XPath has to lead to where its value is compared: an element may have others in it, hidden ones
        /// too, and its own text is all of theirs together.
        /// </summary>
        private static void OneText(SelectColumn column, string what)
        {
            if (!Xml(column).IsOneText) throw Input(DocumentPath.NotOneText(column.Property, column.XPath, what));
        }

        /// <summary>The path of the property that holds the document the column looks into, if it looks into one.</summary>
        private static string? DocumentOf(SelectColumn column) =>
            column.Kind == SelectColumnKind.Property ? null : FilterGuard.RulePath(column.Property);

        /// <summary>A column of values as they are read: with the row each is of, and of XML with the place it was found at.</summary>
        private SelectColumn AsRead(SelectColumn column)
        {
            if (IsBuiltIn(column, out _)) return column;
            if (column.Kind != SelectColumnKind.Xml) return OfItsRow(column);
            Xml(column);
            return OfItsRow(column, withPlace: true);
        }

        private SelectColumn OfItsRow(SelectColumn column, bool withPlace = false) => new()
        {
            Kind = column.Kind, Property = column.Property, JsonPath = column.JsonPath, XPath = column.XPath, Alias = column.Alias,
            WithPlace = withPlace, WithRow = _rows.AreSeveral,
        };

        /// <summary>
        /// Whether a sum, an average, a least or a greatest value may take a stored one. The numbers are the policy's to judge
        /// (<see cref="MaskingPolicy.AdmitsToAggregate"/>); a text may be the least of its group where it is no number, whose
        /// spelling would be lost.
        /// </summary>
        private bool Admits(GroupValue column, object value, MaskStats? counted)
        {
            if (value is string text && column.Kind is GroupValueKind.Min or GroupValueKind.Max && !IndexValueForms.TryReadDouble(text, out _)) return true;
            if (value is JsonElement number)
                value = number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out double d) ? d : double.NaN;
            return policy.AdmitsToAggregate(value, counted);
        }

        private static string Spell(SelectColumn column) => column.Kind switch
        {
            SelectColumnKind.Json => DocumentPath.Spell(column.Property, column.JsonPath),
            SelectColumnKind.Xml  => DocumentPath.Spell(column.Property, column.XPath),
            _                     => PropertyPath.ToDisplay(column.Property),
        };

        /// <summary>Where the column reads, as the rules spell it; of XML, as far as its XPath says.</summary>
        private static string PathOf(SelectColumn column) => column.Kind switch
        {
            SelectColumnKind.Json => DocumentPath.OfJson(column.Property, column.JsonPath),
            SelectColumnKind.Xml  => Xml(column).Of(column.Property),
            _                     => FilterGuard.RulePath(column.Property),
        };

        // ── How a cell is shown ───────────────────────────────────────────────

        private static string? Counted(object? value, MaskStats stats) =>
            value is null ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("0", CultureInfo.InvariantCulture);

        private Shown NumberOf(string path) => (value, stats) =>
            value is null ? null : policy.MaskNumber(path, Convert.ToDouble(value, CultureInfo.InvariantCulture), stats, _services);

        /// <summary>A value, and the kind of its row. Where that matters, one that came without it could only be judged by some other's rules.</summary>
        private (object Value, RowKinds.Kind Kind) Taken(object value) =>
            value is FromRow row ? (row.Value, _rows.Of(row.OfSpan, row.Service))
            : !_rows.AreSeveral  ? (value, _rows.All[0])
            : throw new InvalidOperationException("A value of a table came without its row.");

        private Shown KeyOf(SelectColumn key)
        {
            if (IsBuiltIn(key, out var field)) return (value, stats) => Builtin(field, value is FromRow row ? row.Value : value, stats);
            string path  = PathOf(key);
            var    rules = Once(kind => (Policy: _rows.PolicyOf(kind.OfSpan), Rules: _rows.RulesFor(kind, DocumentOf(key))));
            return (value, stats) =>
            {
                if (value is null) return null;
                var (text, kind) = Taken(value);
                return rules(kind).Policy.MaskGroupKey(path, text as string, stats, rules(kind).Rules);
            };
        }

        private Shown FieldOf(SelectColumn column)
        {
            if (IsBuiltIn(column, out var field)) return (value, stats) => Builtin(field, value, stats);
            var placeOf = PlacesOf(column);
            return (value, stats) =>
            {
                if (value is null) return null;
                var (taken, kind)  = Taken(value);
                var (rules, place) = placeOf(kind);
                return column.WithPlace ? Found(rules, place, taken, stats) : rules.MaskValue(place, taken, stats);
            };
        }

        /// <summary>For each kind of row a column is read from, the rules for it and the place they judge.</summary>
        private Func<RowKinds.Kind, (MaskingPolicy Rules, MaskingPolicy.Place Place)> PlacesOf(SelectColumn column)
        {
            string path = column.WithPlace ? FilterGuard.RulePath(column.Property) : PathOf(column);
            return Once(kind =>
            {
                var rules = _rows.PolicyOf(kind.OfSpan);
                return (rules, rules.PlaceOf(path, _rows.RulesFor(kind, DocumentOf(column)), _search));
            });
        }

        private static Func<RowKinds.Kind, T> Once<T>(Func<RowKinds.Kind, T> make)
        {
            var made = new Dictionary<RowKinds.Kind, T>();
            return kind =>
            {
                if (!made.TryGetValue(kind, out var one)) made.Add(kind, one = make(kind));
                return one;
            };
        }

        private Shown ValueOf(GroupValue value)
        {
            if (value.Kind == GroupValueKind.Count || value.Field is not { } field) return Counted;
            var one = FieldOf(field);
            if (value.Kind == GroupValueKind.List)
            {
                if (!field.WithPlace && !IsBuiltIn(field, out _))
                {
                    var placeOf = PlacesOf(field);
                    return (list, stats) => list is not object?[] items ? null : MaskingPolicy.Json(json =>
                    {
                        json.WriteStartArray();
                        foreach (object? item in items)
                        {
                            var (taken, kind)  = Taken(item!);
                            var (rules, place) = placeOf(kind);
                            rules.WriteElement(json, place, taken, stats);
                        }
                        json.WriteEndArray();
                    });
                }
                return (list, stats) => list is not object?[] items ? null : MaskingPolicy.Json(json =>
                {
                    json.WriteStartArray();
                    foreach (object? item in items) json.WriteStringValue(one(item, stats));
                    json.WriteEndArray();
                });
            }
            if (!value.IsMeasure || IsBuiltIn(field, out _)) return one;
            var number = NumberOf(PathOf(field));
            return (shown, stats) => shown is long or double ? number(shown, stats) : one(shown, stats);
        }

        /// <summary>What an XPath found, judged by the place it was found at.</summary>
        private static string? Found(MaskingPolicy rules, MaskingPolicy.Place property, object value, MaskStats stats)
        {
            if (value is not FoundInXml { Path.Length: > 0 } found)
                throw new InvalidOperationException("A value of a document came without its place.");
            var place = property;
            for (int i = 0; i < found.Path.Length - 1; i++) place = place.Under(found.Path[i]);
            return found.IsMarkup
                ? rules.MaskMarkup(place, found.Path[^1], found.Text, stats)
                : rules.MaskValue(place.Under(found.Path[^1]), found.Text, stats);
        }

        /// <summary>A built-in field, which no rule hides. Those that are a text a service wrote go past the detectors, as in a search.</summary>
        private string? Builtin(BuiltinField field, object? value, MaskStats stats)
        {
            string? text = value switch
            {
                null           => null,
                bool flag      => flag ? "true" : "false",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _              => value.ToString(),
            };
            return text is null ? null : field switch
            {
                _ when FilterGuard.IsWrittenText(field) => policy.MaskText(text, stats),
                BuiltinField.Timestamp when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                    => at.UtcDateTime.ToString(Instant, CultureInfo.InvariantCulture),
                _ => text,
            };
        }

        private const string Instant = "yyyy-MM-dd HH:mm:ss.fff";
    }
}
