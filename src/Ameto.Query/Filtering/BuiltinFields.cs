using System.Collections.Frozen;
using Ameto.Core;

namespace Ameto.Query.Filtering;

/// <summary>
/// Canonical identity of a built-in (CLEF header) filter field, independent of which
/// of its spellings the user typed.
/// </summary>
public enum BuiltinField : byte
{
    Level,
    MessageTemplate,
    ExceptionType,
    ExceptionMessage,
    ExceptionStack,
    InnerExceptionType,
    InnerExceptionMessage,
    ExceptionExists,
    Timestamp,
    TraceId,
    SpanId,
    EventId,
    ServiceName,
}

/// <summary>
/// The one place that knows what a built-in field is called on each side of the query.
///
/// <para>FOUR facts live together per field, and they must, because separating them is
/// exactly how the index-hint bug class arose: which filter-side spellings mean the field
/// (<see cref="TryResolve"/>, used by <see cref="FilterEvaluator"/>), which inverted-index
/// bucket <c>SegmentIndexBuilder</c> writes it to (<see cref="InvertedKey"/>, used by
/// <see cref="CompiledFilter"/> when it builds index hints), whether the field's VALUE
/// reaches the segment bloom filter (<see cref="IsBloomIndexed"/>), and whether its TEXT
/// reaches the trigram index (<see cref="IsTrigramIndexed"/>).</para>
///
/// <para>A field whose <see cref="InvertedKey"/> is null is stored in no inverted bucket at
/// any spelling — <c>@mt</c>, <c>@m</c>, the exception message/stack, <c>@t</c> and
/// <c>@id</c>. Emitting a hint for one of those asks the index a question it cannot answer,
/// and the index's "no such bucket" answer used to be read as "no matching events", which
/// silently dropped every cold segment. Null means "emit no hint, scan instead".
/// <c>@x.exists</c> is null for a reason of its own, given at its row: it has a bucket, but
/// one that marks presence and holds no values to hint by.</para>
///
/// <para>The same rule holds one index over: <c>SegmentTrigramIndex.Lookup</c> reads a
/// missing trigram in a POPULATED index as proof of absence, so a
/// <c>contains</c>/<c>startsWith</c>/<c>like</c> hint on a field whose text was never
/// trigrammed drops the segment just as fatally. <see cref="IsTrigramIndexed"/> is false for
/// every field the builder does not hand to the trigram index — which is all of them bar the
/// message template and the exception type and message.</para>
///
/// <para>Adding an alias here automatically teaches the evaluator to accept it AND teaches
/// the hint builder where it lives in the index, so the two cannot disagree by
/// construction. That also means a built-in SHADOWS a user property of the same name, as it
/// did before this table existed: <c>@service</c> and its alias <c>service.name</c> are the
/// header field, not a nested <c>service</c> map, and <c>@x.type</c> is the exception type, not a CLEF property that
/// happens to be spelled that way. Both tiers agree on the shadowing — the evaluator and the
/// hint builder read the same row — so it costs no rows, only that one spelling.</para>
/// </summary>
public static class BuiltinFields
{
    /// <summary>
    /// <see cref="PropertyPath.Separator"/> as a string, so encoded paths can be written
    /// as compile-time constants below. Kept in lock-step by
    /// <c>BuiltinFieldTableTests.Separator_MatchesPropertyPath</c>.
    /// </summary>
    private const string Sep = "\u0001";

    private readonly record struct Entry(
        BuiltinField Field,
        string?      InvertedKey,
        bool         BloomIndexed,
        bool         TrigramIndexed,
        string[]     Aliases);

    /// <summary>
    /// Aliases are matched ordinally and case-sensitively, matching the C# switch this
    /// table replaced. Each field lists the <c>@</c>-form, the PascalCase form, the encoded
    /// path form the parser produces for a dotted spelling (<c>@x.type</c> →
    /// <c>@x</c> U+0001 <c>type</c>) and — for the exception sub-fields — the literal-dot form the
    /// bracket escape hatch produces (<c>['@x.type']</c>), which is also the index's own
    /// bucket name.
    /// </summary>
    private static readonly Entry[] Table =
    [
        new(BuiltinField.Level, ClefFields.Level, BloomIndexed: true, TrigramIndexed: false,
            [ClefFields.Level, "Level"]),

        // Template reaches the trigram index and the bloom, but no inverted bucket.
        new(BuiltinField.MessageTemplate, null, BloomIndexed: true, TrigramIndexed: true,
            [ClefFields.MessageTemplate, "MessageTemplate", ClefFields.Message, "Message"]),

        new(BuiltinField.ExceptionType, ClefFields.ExceptionType, BloomIndexed: true, TrigramIndexed: true,
            [ClefFields.Exception, "Exception",
             "@x" + Sep + "type", "Exception" + Sep + "Type",
             ClefFields.ExceptionType]),

        // Trigram-indexed only — and not even bloomed, so an equality hint here is doubly fatal.
        new(BuiltinField.ExceptionMessage, null, BloomIndexed: false, TrigramIndexed: true,
            ["@x" + Sep + "message", "Exception" + Sep + "Message", "@x.message"]),

        // Persisted but touched by no index structure at all — not even the trigram index,
        // so `contains(@x.stack, …)` must scan.
        new(BuiltinField.ExceptionStack, null, BloomIndexed: false, TrigramIndexed: false,
            ["@x" + Sep + "stack", "Exception" + Sep + "StackTrace", "@x.stack"]),

        new(BuiltinField.InnerExceptionType, ClefFields.ExceptionInnerType, BloomIndexed: true, TrigramIndexed: false,
            ["@x" + Sep + "inner" + Sep + "type", "Exception" + Sep + "Inner" + Sep + "Type",
             ClefFields.ExceptionInnerType]),

        new(BuiltinField.InnerExceptionMessage, null, BloomIndexed: false, TrigramIndexed: false,
            ["@x" + Sep + "inner" + Sep + "message", "Exception" + Sep + "Inner" + Sep + "Message",
             "@x.inner.message"]),

        // Whether the event carries an exception at all: a bool on EVERY event, never null, so
        // `@x.exists = false` is `not has(@x)`. The builder does file an `@x.exists` bucket
        // (ClefFields.ExceptionExists) and the field still gets NO VALUE HINT from this table,
        // because that bucket is a presence marker, not a value bucket. It holds "true" and
        // nothing else, so its silence about `false` is not proof: a hint for
        // `@x.exists = false` would be answered "known bucket, no such value" and drop every
        // group that holds an exception — the groups whose other rows are exactly what was
        // asked for. And the bloom is handed the bucket's NAME, never a value.
        //
        // What the marker CAN answer is the one positive question, "which rows carry an
        // exception", and that hint is built apart from this table, for the predicates that
        // are that question and nothing more — `has(@x)`, `@x.exists = true`
        // (CompiledFilter.SelectsEventsWithAnException) — and honoured only by an index group
        // whose builder vouched that its marker is complete
        // (SegmentInvertedIndex.IsExceptionMarker). Everything else about the field scans.
        new(BuiltinField.ExceptionExists, null, BloomIndexed: false, TrigramIndexed: false,
            ["@x" + Sep + "exists", "Exception" + Sep + "Exists", ClefFields.ExceptionExists]),

        // Time pruning is segment min/max only; @t reaches no index structure.
        new(BuiltinField.Timestamp, null, BloomIndexed: false, TrigramIndexed: false,
            [ClefFields.Timestamp, "Timestamp"]),

        // Hex ids are bloomed and bucketed but never trigrammed: `contains(@tr, '0123')` —
        // the natural way to paste half a trace id — must scan, not prune.
        new(BuiltinField.TraceId, ClefFields.TraceId, BloomIndexed: true, TrigramIndexed: false,
            [ClefFields.TraceId, "TraceId"]),

        new(BuiltinField.SpanId, ClefFields.SpanId, BloomIndexed: true, TrigramIndexed: false,
            [ClefFields.SpanId, "SpanId"]),

        // The Snowflake event id is written to no index of any spelling.
        new(BuiltinField.EventId, null, BloomIndexed: false, TrigramIndexed: false,
            ["@id", "Id"]),

        // `@service` is the field's own name, like `@tr` and `@sp`, and the bucket the builder
        // files it in (old groups' `service.name` bucket is the readers' business — see
        // SegmentInvertedIndex.LegacyBucket). `service.name`, its name before, stays an alias
        // in both forms the parser can hand over: the bracket escape keeps it one opaque key,
        // the bare dotted spelling becomes an encoded path. "ServiceName" completes the
        // table's own convention — every other field answers to its PascalCase name.
        new(BuiltinField.ServiceName, ClefFields.ServiceName, BloomIndexed: true, TrigramIndexed: false,
            [ClefFields.ServiceName, ClefFields.LegacyServiceName, "service" + Sep + "name", "ServiceName"]),
    ];

    // Declaration order matters: static initialisers run top-to-bottom, and the two
    // builders below index by FieldCount.
    /// <summary>Number of distinct <see cref="BuiltinField"/> values — sizes the lookup arrays.</summary>
    private static readonly int FieldCount = Enum.GetValues<BuiltinField>().Length;

    private static readonly FrozenDictionary<string, BuiltinField> ByAlias = BuildAliasMap();
    private static readonly string?[] InvertedKeys = BuildInvertedKeys();
    private static readonly bool[]    BloomFlags   = BuildFlags(static e => e.BloomIndexed);
    private static readonly bool[]    TrigramFlags = BuildFlags(static e => e.TrigramIndexed);
    private static readonly FrozenSet<string> IndexBuckets = BuildIndexBuckets();

    private static FrozenDictionary<string, BuiltinField> BuildAliasMap()
    {
        var map = new Dictionary<string, BuiltinField>(48, StringComparer.Ordinal);
        foreach (var entry in Table)
            foreach (var alias in entry.Aliases)
                map[alias] = entry.Field;
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenSet<string> BuildIndexBuckets()
    {
        var buckets = new HashSet<string>(StringComparer.Ordinal) { ClefFields.ExceptionExists };
        foreach (var entry in Table)
            if (entry.InvertedKey is { } key) buckets.Add(key);
        return buckets.ToFrozenSet(StringComparer.Ordinal);
    }

    private static string?[] BuildInvertedKeys()
    {
        var keys = new string?[FieldCount];
        foreach (var entry in Table) keys[(int)entry.Field] = entry.InvertedKey;
        return keys;
    }

    /// <summary>Static-lambda projection — runs once at type init, no closure allocation.</summary>
    private static bool[] BuildFlags(Func<Entry, bool> select)
    {
        var flags = new bool[FieldCount];
        foreach (var entry in Table) flags[(int)entry.Field] = select(entry);
        return flags;
    }

    /// <summary>
    /// Resolves a filter-side property name to its built-in field. Returns false for user
    /// properties. Allocation-free: a frozen-dictionary probe, called per event by the
    /// evaluator and once per predicate at compile time by the hint builder.
    /// </summary>
    public static bool TryResolve(string property, out BuiltinField field) =>
        ByAlias.TryGetValue(property, out field);

    /// <summary>
    /// The inverted-index bucket <c>SegmentIndexBuilder</c> writes this field to, or null
    /// when the field is stored in no bucket (⇒ emit no hint and let the scan decide).
    /// </summary>
    public static string? InvertedKey(BuiltinField field) => InvertedKeys[(int)field];

    /// <summary>
    /// True for a hint key that names a field of the header and not a property a client sent:
    /// every bucket of this table (<see cref="InvertedKey"/>), and the marker of an exception's
    /// presence, whose hint is built apart from it. Such a key is read off no map of properties.
    /// </summary>
    public static bool IsIndexBucket(string hintKey) => IndexBuckets.Contains(hintKey);

    /// <summary>True when the field's VALUE is added to the segment bloom filter.</summary>
    public static bool IsBloomIndexed(BuiltinField field) => BloomFlags[(int)field];

    /// <summary>
    /// True when the field's TEXT is handed to <c>SegmentTrigramIndex</c>. False means a
    /// substring/prefix hint on this field is unanswerable — and unlike the inverted index,
    /// the trigram index reads its own silence as proof, so the hint must not be emitted.
    /// </summary>
    public static bool IsTrigramIndexed(BuiltinField field) => TrigramFlags[(int)field];
}
