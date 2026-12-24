using System.Collections;
using Ameto.Core;
using Ameto.Indexing;

namespace Ameto.Query.Filtering;

/// <summary>
/// <c>@tr in (select @tr where ['1'].ServiceId = 9)</c> as it was written: the values of one property
/// over the events that match a filter of their own.
///
/// <para>No event can be asked this until that other question has been answered, so the node is never
/// evaluated: <see cref="FilterScan"/> runs the inner query and puts an <see cref="InSetNode"/> in its
/// place. Everything that asks a filter of one event at a time — a live tail, an alert rule — is
/// refused such a filter by the parser (<see cref="FilterParser.Parse(string?)"/>).</para>
/// </summary>
public sealed class InSubqueryNode : FilterNode
{
    /// <summary>The property compared.</summary>
    public string     Property { get; }
    /// <summary>The property whose values the inner query collects.</summary>
    public string     Selected { get; }
    /// <summary>The filter of the inner query.</summary>
    public FilterNode Where    { get; }
    /// <summary>What the inner query reads: what it names, or what the query around it does.</summary>
    public QuerySource Source  { get; }

    public InSubqueryNode(string property, string selected, FilterNode where, QuerySource source = QuerySource.Events)
    {
        Property = property;
        Selected = selected;
        Where    = where;
        Source   = source;
    }
}

/// <summary>
/// A property against a set of values a subquery found. It means what an <see cref="InNode"/> of the
/// same values means — text for text, in any case — through a hash instead of a walk, as the set
/// holds thousands where a written list holds a few.
/// </summary>
public sealed class InSetNode : FilterNode
{
    private readonly HashSet<string> _values;
    private readonly HashSet<(ulong Hi, ulong Lo)>? _traces;   // for @tr: no text is made of the id of every event scanned

    public string Property { get; }

    /// <summary>The values, each once.</summary>
    public IReadOnlyList<string> Values { get; }

    public InSetNode(string property, IReadOnlyList<string> values)
    {
        Property = property;
        Values   = values;
        _values  = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);

        if (!BuiltinFields.TryResolve(property, out var field) || field != BuiltinField.TraceId) return;
        _traces = new HashSet<(ulong, ulong)>(values.Count);
        foreach (string value in values)
            // What is no trace id as an event renders one equals none: 32 digits, nothing around them.
            if (value.Length == 32 && TraceIdHelper.TryParseTraceId(value, out ulong hi, out ulong lo))
                _traces.Add((hi, lo));
    }

    internal bool Matches(LogEvent ev)
    {
        if (_traces is not null)
            return (ev.TraceIdHi | ev.TraceIdLo) != 0 && _traces.Contains((ev.TraceIdHi, ev.TraceIdLo));

        object? value = FilterEvaluator.ReadProperty(ev, Property);
        if (value is null) return false;
        if (value is not IList list || value is byte[]) return Has(value);
        foreach (object? item in list)
            if (Has(item)) return true;
        return false;
    }

    private bool Has(object? value) =>
        _values.Contains(value as string ?? (value is null ? "" : IndexValueForms.PlainText(value)));
}
