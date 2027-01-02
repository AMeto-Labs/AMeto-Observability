using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Alerts;

/// <summary>
/// One group of a rule split by groups: the values of its group-by keys, in order.
///
/// <para>The identity is <see cref="Composite"/> — the parts joined the way the aggregation joins
/// them (U+0001 between parts, U+0002 for a part the event did not carry), so <c>['a','b']</c> and
/// <c>['ab']</c> stay apart and "absent" never meets the empty string. <see cref="Id"/> is a short
/// hash: of the composite — save for a log or a metric group with a part cut, whose id is the hash
/// of its whole key and whose composite carries that id after its cut parts (below). The id is what
/// the API, an acknowledgement, a silence and a PagerDuty dedup key name, since the composite holds
/// control characters no URL or chat message should carry.</para>
///
/// <para><b>A long part is cut</b> where a person or a receiver meets it (<see cref="Shorten"/>): a
/// key's value is data — an attribute or a property of any length, a label — and a group's parts go
/// into the API, the history and every notification. A log or a metric group's id is still the hash
/// of its whole key, as it was before parts were cut (<see cref="Of"/>), and its row holds the whole
/// key, written once; a trace group's id is the hash of its cut key (<see cref="OfTrace"/>) — no
/// trace rule was split before parts were cut. A group none of whose parts is longer than
/// <see cref="MaxPartLength"/> is named and hashed as it always was.</para>
///
/// <para><b>A part that folds case</b> — a trace group's service, which the trace engine keys and
/// compares in any case (<see cref="StringComparer.OrdinalIgnoreCase"/>) — is in the identity in
/// upper case (<see cref="string.ToUpperInvariant"/>), and in <see cref="Parts"/> and
/// <see cref="Label"/> as it was read. So a service is one group whichever of its spellings a read
/// meets — <c>Checkout</c> while the window holds it, <c>checkout</c> once it does not — and the row a
/// restart reads back gives the same id when its part is folded again. The two foldings agree on
/// every letter but a rare few. The long ſ upper-cases to S while the engine's comparison keeps it
/// apart from s: services the engine tells apart by such a letter alone are one group here. And
/// upper-casing follows the host's ICU, while the comparison has a table of its own: on a host whose
/// ICU lacks a mapping the table has — a few recent letters — a service spelled with one could change
/// its group with the spelling a read meets. No other part folds: a log group's or a metric group's
/// identity is its text.</para>
/// </summary>
public sealed class AlertGroup : IEquatable<AlertGroup>
{
    private const char Separator = '\u0001';
    private const char Absent    = '\u0002';
    /// <summary>In <see cref="Composite"/>, between a cut key and the id of the whole key.</summary>
    private const char WholeId   = '\u0003';
    /// <summary>In <see cref="Composite"/>, before the id of a group a row stands for (<see cref="Held"/>).</summary>
    private const char HeldId    = '\u0004';

    /// <summary>The longest part a group keeps as it is; a longer one is cut (<see cref="Shorten"/>).</summary>
    public const int MaxPartLength = 256;

    /// <summary>The characters of a longer part a group keeps, before the hash of the whole part.</summary>
    public const int KeptPrefixLength = 200;

    /// <summary>The one group of a rule that has none.</summary>
    public static readonly AlertGroup None = new([], "", "", "", null);

    /// <summary>The key's values as a person and a receiver see them: each one cut (<see cref="Shorten"/>).</summary>
    public IReadOnlyList<string?> Parts     { get; }
    /// <summary>
    /// What two groups are one by: the parts as the id reads them — and, for a log or a metric group
    /// with a cut part, its cut parts with the id of the whole key, so that two keys that cut alike
    /// stay two groups.
    /// </summary>
    public string                 Composite { get; }
    /// <summary>16 hex characters of SHA-256 over the key the group's kind hashes (<see cref="Of"/>, <see cref="OfTrace"/>).</summary>
    public string                 Id        { get; }
    /// <summary>The parts for a person: joined by " · ", an absent one shown as "(none)".</summary>
    public string                 Label     { get; }
    /// <summary>
    /// A log or a metric group read with a part longer than <see cref="MaxPartLength"/>: the key's
    /// values whole, as read — the key its id is the hash of, and what its row is written with when
    /// the rule first tracks it. Null for any other group, and for one a rule tracks
    /// (<see cref="Tracked"/>): it holds its cut parts alone.
    /// </summary>
    public IReadOnlyList<string?>? Whole    { get; }

    private AlertGroup(IReadOnlyList<string?> parts, string composite, string id, string label, IReadOnlyList<string?>? whole)
    {
        Parts = parts; Composite = composite; Id = id; Label = label; Whole = whole;
    }

    /// <summary>This group without its <see cref="Whole"/> key: the one a rule keeps in memory.</summary>
    public AlertGroup Tracked => Whole is null ? this : new AlertGroup(Parts, Composite, Id, Label, null);

    /// <summary>
    /// The group of a log or a metric rule's key values: each part cut as <see cref="Shorten"/> cuts it,
    /// and the id the hash of the whole key — the id the group has had since rules were first split,
    /// so a group tracked by an earlier release goes on under it, and its row, written with the
    /// whole key, gives it back after a restart in any release. A value that is itself the cut form
    /// of a longer one is a group of its own, shown as the longer one is.
    /// </summary>
    public static AlertGroup Of(IReadOnlyList<string?> parts)
    {
        if (parts.Count == 0) return None;
        var kept = new string?[parts.Count];
        bool cut = false;
        for (int i = 0; i < parts.Count; i++)
        {
            kept[i] = Shorten(parts[i], fold: false);
            cut |= !ReferenceEquals(kept[i], parts[i]);
        }
        if (!cut)
        {
            string c = CompositeOf(kept);
            return new AlertGroup(kept, c, IdOf(c), LabelOf(kept), null);
        }
        // A single part is the whole composite: its cut form ends in the hash its id is.
        string id = parts.Count == 1 ? kept[0]![^16..] : WholeIdOf(parts);
        return new AlertGroup(kept, string.Concat(CompositeOf(kept), WholeId.ToString(), id), id, LabelOf(kept), parts.ToArray());
    }

    /// <summary>
    /// The group of a trace rule's key values: each part cut as <see cref="Shorten"/> cuts it, and the
    /// id the hash of the cut key — a part that folds case upper-cased in it (see the class remarks).
    /// A value that is the cut form of a longer one names the group the longer one does.
    /// </summary>
    /// <param name="folded">For each part, whether it folds case — a span's service. Shorter than
    /// <paramref name="parts"/>, or empty: the rest do not.</param>
    public static AlertGroup OfTrace(IReadOnlyList<string?> parts, ReadOnlySpan<bool> folded = default)
    {
        if (parts.Count == 0) return None;
        var kept = new string?[parts.Count];
        string?[]? identity = null;   // the parts as the identity reads them, once one folds
        for (int i = 0; i < parts.Count; i++)
        {
            bool fold = i < folded.Length && folded[i];
            kept[i] = Shorten(parts[i], fold);
            if (fold && kept[i] is { } k) (identity ??= new string?[parts.Count])[i] = k.ToUpperInvariant();
        }
        if (identity is not null)
            for (int i = 0; i < parts.Count; i++) identity[i] ??= kept[i];
        string c = CompositeOf(identity ?? kept);
        return new AlertGroup(kept, c, IdOf(c), LabelOf(kept), null);
    }

    /// <summary>
    /// The group a stored row stands for when its key does not give the id it was tracked by under
    /// the rule as it is now: held under that id, shown by its key cut, until the rule's first check
    /// closes it.
    /// </summary>
    public static AlertGroup Held(string id, IReadOnlyList<string?> key)
    {
        var kept = new string?[key.Count];
        for (int i = 0; i < kept.Length; i++) kept[i] = Shorten(key[i], fold: false);
        return new AlertGroup(kept, string.Concat(HeldId.ToString(), id), id, LabelOf(kept), null);
    }

    /// <summary>
    /// A part as a group shows it: as it is, up to <see cref="MaxPartLength"/> characters; past
    /// that, its first <see cref="KeptPrefixLength"/>, an ellipsis and 16 hex digits of the SHA-256 of
    /// the whole part — <c>"&lt;its first 200 characters&gt;… #3f2a9c0d11e4b5a6"</c>. Two long values that
    /// share their first 200 characters are shown apart. A part cut is itself short enough to be kept
    /// as it is. A surrogate pair is not split at the cut.
    /// </summary>
    public static string? Shorten(string? part) => Shorten(part, fold: false);

    /// <summary>Whether a part is one <see cref="Shorten(string?)"/> has cut: what it was, or what its end was, it does not say.</summary>
    public static bool IsCut(string part) =>
        part.Length is KeptPrefixLength - 1 + CutMark or KeptPrefixLength + CutMark && part.AsSpan(part.Length - CutMark).StartsWith("… #");

    /// <summary>The characters a cut part ends with: an ellipsis, a space, a number sign and 16 hex digits.</summary>
    private const int CutMark = 19;

    /// <summary>
    /// <see cref="Shorten(string?)"/>, for a part that folds case: the hash is of the whole part in
    /// upper case, so two spellings of one long service cut to parts that fold to one identity.
    /// </summary>
    private static string? Shorten(string? part, bool fold)
    {
        if (part is null || part.Length <= MaxPartLength) return part;
        int cut = char.IsHighSurrogate(part[KeptPrefixLength - 1]) ? KeptPrefixLength - 1 : KeptPrefixLength;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(fold ? part.ToUpperInvariant() : part), hash);
        return string.Concat(part.AsSpan(0, cut), "… #", Convert.ToHexStringLower(hash[..8]));
    }

    /// <summary>
    /// <see cref="IdOf"/> of the whole key's composite, hashed part by part: the composite of a key
    /// with a long part is not built. Each part's UTF-8 is the composite's: the separators are
    /// characters of their own, so no surrogate pair spans two parts.
    /// </summary>
    private static string WholeIdOf(IReadOnlyList<string?> parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ReadOnlySpan<byte> separator = [(byte)Separator], absent = [(byte)Absent];
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) sha.AppendData(separator);
            if (parts[i] is not { } p) { sha.AppendData(absent); continue; }
            byte[] utf8 = LargeArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(p));
            try { sha.AppendData(utf8, 0, Encoding.UTF8.GetBytes(p, utf8)); }
            finally { LargeArrayPool<byte>.Shared.Return(utf8); }
        }
        Span<byte> hash = stackalloc byte[32];
        sha.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash[..8]);
    }

    private static string CompositeOf(IReadOnlyList<string?> parts)
    {
        var composite = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) composite.Append(Separator);
            if (parts[i] is { } p) composite.Append(p); else composite.Append(Absent);
        }
        return composite.ToString();
    }

    private static string LabelOf(IReadOnlyList<string?> parts)
    {
        var label = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) label.Append(" · ");
            label.Append(parts[i] ?? "(none)");
        }
        return label.ToString();
    }

    /// <summary>The id of a composite — the same function for a group read now and one restored from disk.</summary>
    public static string IdOf(string composite)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(composite), hash);
        return Convert.ToHexStringLower(hash[..8]);
    }

    public bool Equals(AlertGroup? other) => other is not null && string.Equals(Composite, other.Composite, StringComparison.Ordinal);
    public override bool Equals(object? obj) => Equals(obj as AlertGroup);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Composite);
    public override string ToString() => Label;
}

/// <summary>Where a trace rule's numbers came from.</summary>
public enum AlertReadRoad
{
    /// <summary>
    /// The list of traces, walked as the Traces page's is, for a rule that counts them (<see cref="AlertRule.IsTraceCount"/>).
    /// No limit of spans or rows.
    /// </summary>
    Traces,
    /// <summary>
    /// The window's per-service statistics, for a rule they can answer: every span that started in
    /// the window, counted with no span limit — exact when they could place every span they counted
    /// by its start and read the whole window; otherwise they say what they could not vouch for
    /// (<see cref="AlertReading.OutsideAtMost"/>, <see cref="AlertReading.UnreadData"/>), and the
    /// reading decides only what that allows.
    /// </summary>
    Stats,
    /// <summary>The window's spans, newest first, up to <see cref="AlertEvaluator.MaxTraceSpans"/>.</summary>
    Spans,
    /// <summary>
    /// Before a read, of a rule the statistics can answer (<see cref="AlertEvaluator.TraceRoadOf"/>):
    /// the statistics when they vouch for the window; its spans when they do not and one span read
    /// takes the window; and the statistics, saying what they could not vouch for, when it cannot.
    /// A reading is never this.
    /// </summary>
    StatsOrSpans,
}

/// <summary>One group's value in a reading. NaN: the window held nothing to compute it from.</summary>
public readonly record struct AlertGroupValue(AlertGroup Group, double Value)
{
    /// <summary>
    /// The window may hold none of the group's spans: a statistics read counted them, every one of
    /// which may have started outside it, and no span read placed one of them in it
    /// (<see cref="AlertReading.OutsideAtMost"/>). The group is in the reading, with a value or with
    /// none, but a check does not see it there: its last sighting stays, and no time is added to its
    /// absence either.
    /// </summary>
    public bool MayBeMissing { get; init; }
}

/// <summary>
/// What a rule read from one window: a value per group — one, under <see cref="AlertGroup.None"/>,
/// for a rule without groups — or the statement that it could not read.
///
/// <para>The live check, the editor's preview and the history check all take their numbers from
/// this — one reading, one code (<see cref="AlertEvaluator.ReadAsync"/>).</para>
/// </summary>
public sealed class AlertReading
{
    /// <summary>As <see cref="AlertValue.Availability"/>: Available, or the store's reason it could not answer truly.</summary>
    public QueryAvailability Availability { get; init; } = QueryAvailability.Available;

    /// <summary>The store answered and the reading may be acted on (see <see cref="Busy"/>, <see cref="Error"/>).</summary>
    public bool IsAvailable => Availability == QueryAvailability.Available && !Busy && !OutOfTime && Error is null;

    /// <summary>The values the window held, worst first. A group of a split rule that is absent here had no event in the window.</summary>
    public IReadOnlyList<AlertGroupValue> Values { get; init; } = [];

    /// <summary>
    /// The numbers are not the whole window's: the read ran out of time, reached its event cap, or
    /// met more distinct groups than an aggregation keeps — or, a trace read, stopped at its span
    /// limit or met trace data it could not read (<see cref="Sampled"/>). A count is then a floor;
    /// any other measure is a value over part of the window.
    /// </summary>
    public bool    Partial       { get; init; }
    public string? PartialReason { get; init; }

    /// <summary>
    /// A partial read that is a SAMPLE of the window rather than a scan cut short: a span read that
    /// stopped at its span limit — the window's newest spans, every one after the point it stopped
    /// at, and some at it when it cut that instant — or a trace read, of its spans or of the
    /// statistics, that did not read part of the
    /// window's data (<see cref="UnreadData"/>). Its error rate, percentiles, max and mean are
    /// those of the spans it read and decide, firing and resolving, with <see cref="ReadNote"/>
    /// saying how they were read; its count is still a floor. A log read cut short is never one:
    /// what it holds of the window is no measure of the rest.
    /// </summary>
    public bool    Sampled       { get; init; }

    /// <summary>No search slot was free: the server is at its search limit. Nothing was read.</summary>
    public bool    Busy          { get; init; }

    /// <summary>
    /// A span read ran out of the rule's budget and was abandoned: nothing to act on. A check passes
    /// the rule by, as one with no search slot, and says so in its state (<c>skipped: budget</c>).
    /// </summary>
    public bool    OutOfTime     { get; init; }

    /// <summary>The rule could not be read at all — its filter does not parse. The message is the parser's.</summary>
    public string? Error         { get; init; }

    /// <summary>Events read, for the preview's cost line; 0 where the road does not count them.</summary>
    public long    Scanned       { get; init; }

    /// <summary>Distinct groups the window held — which can exceed <see cref="Values"/> once a rule's limit applied.</summary>
    public int     GroupsFound   { get; init; }

    /// <summary>
    /// A trace rule's read stopped at its span limit: the N of "by the newest N spans of the window",
    /// which the editor and a notification say. Null when the read was whole, or not a span read.
    /// </summary>
    public int?    SpansRead     { get; init; }

    /// <summary>
    /// A trace read that did not read part of the window's data. A span read: a segment the store
    /// cannot read, or one it could not open on either of two asks — the scan went on to the older
    /// segments, so the spans read are the window but that part, with no newest stretch of it and no
    /// bound on how long one ran. A statistics read: part of the window they could not read — a
    /// segment or its statistics lost or unreadable, a file the store's start left behind — whose
    /// spans are missing from the counts, not estimated. Said as <see cref="DataUnreadReason"/>,
    /// beside "by the newest N spans" when a span read stopped at its limit too.
    /// </summary>
    public bool    UnreadData    { get; init; }

    /// <summary>What a notification and the server log say of <see cref="UnreadData"/>.</summary>
    public const string DataUnreadReason = "part of the window's trace data could not be read";

    /// <summary>What they say of a count that stopped when the rule's budget was over.</summary>
    public const string OutOfTimeReason = "its evaluation budget expired";

    /// <summary>
    /// A statistics read that could not place every span it counted by its own start: how many of the
    /// spans the rule counted may have started outside the window — at most; most of them are usually
    /// inside. The engine counts a stored segment, or a block of one, whole across an edge of the
    /// window when its statistics carry nothing to cut it by (written by a release before they did) or
    /// the read has cut as many blocks as one read may. 0 for a read that placed every span, and for
    /// a span read.
    /// <para>A value is then known only between bounds — a count between itself less this and
    /// itself, an error rate, a percentile or a max between what removing that many spans can make
    /// of it — and is decided only where the threshold lies outside them: the reading holds it as
    /// counted there, and holds no value where the threshold lies within (<see cref="OutsideReason"/>
    /// says why, in a notification and the server log).</para>
    /// </summary>
    public long    OutsideAtMost { get; init; }

    /// <summary>What a notification and the server log say of <see cref="OutsideAtMost"/>.</summary>
    public static string OutsideReason(long outside) =>
        $"up to {outside.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} of the spans counted may have started outside the window";

    /// <summary>
    /// A span read that stopped at its limit: how much of the window those spans cover — from the
    /// point the read stopped at to the window's end, "its last 42 s". Null when the read was whole,
    /// or not a span read; a read that only left part of the window's data unread covers no time of
    /// its own: it went on past that part to the older segments.
    /// </summary>
    public TimeSpan? SampleCovers { get; init; }

    /// <summary>
    /// A span read that stopped at its limit: no span it read can have run longer than this, in ms.
    /// Each one started at or after the point the read stopped at — at it only when the read cut that
    /// instant — and had ended by the read — a span is stored once it ends — so the bound is the time
    /// from that point to the read: to the window's end for a check, to the moment of the replay for a
    /// history point, whose window is in the past and whose long spans have long since ended. A rule
    /// on span durations whose threshold is at least this cannot see it passed in such a sample — save
    /// a "≥" threshold equal to it, which a span of a cut instant exactly this long reaches (see
    /// <c>AlertEvaluator.SampleCannotReach</c>).
    /// </summary>
    public double? SampleLongestMs { get; init; }

    /// <summary>Where a trace rule's numbers came from; null for a log or metric rule.</summary>
    public AlertReadRoad? Road   { get; init; }

    /// <summary>
    /// What a notification says of a read that was not whole and exact: "by the newest N spans of the
    /// window — its last 42 s" for a span read that stopped at its limit, "part of the window's trace
    /// data could not be read" for a trace read that did not read part of the window's data, both for
    /// a read that did both, "part of the window: …" for a log read — and, for a statistics read that
    /// could not place every span it counted, "up to N of the spans counted may have started outside
    /// the window", after the rest. Null when the read was whole and exact.
    /// </summary>
    public string? ReadNote
    {
        get
        {
            string? partial = SpansRead is { } n
                ? $"by the newest {n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} spans of the window"
                  + (SampleCovers is { } c ? $" — its last {Duration(c)}" : "")
                  + (UnreadData ? $"; {DataUnreadReason}" : "")
                : Sampled ? PartialReason
                : Partial ? $"part of the window: {PartialReason}" : null;
            if (OutsideAtMost <= 0) return partial;
            string outside = OutsideReason(OutsideAtMost);
            return partial is null ? outside : $"{partial}; {outside}";
        }
    }

    /// <summary>
    /// A time as a notification says it: "40 ms", "4.2 s", "42 s", "3 min 20 s", "2 h 5 min" —
    /// rounded down, so a sample is never said to cover more than it does.
    /// </summary>
    public static string Duration(TimeSpan t)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (t < TimeSpan.FromSeconds(1)) return $"{Math.Max(1, (long)t.TotalMilliseconds).ToString(inv)} ms";
        if (t < TimeSpan.FromSeconds(10)) return $"{(Math.Floor(t.TotalSeconds * 10) / 10).ToString("0.#", inv)} s";
        if (t < TimeSpan.FromMinutes(1)) return $"{((long)t.TotalSeconds).ToString(inv)} s";
        if (t < TimeSpan.FromHours(1))
            return t.Seconds > 0 ? $"{((long)t.TotalMinutes).ToString(inv)} min {t.Seconds.ToString(inv)} s" : $"{((long)t.TotalMinutes).ToString(inv)} min";
        return t.Minutes > 0 ? $"{((long)t.TotalHours).ToString(inv)} h {t.Minutes.ToString(inv)} min" : $"{((long)t.TotalHours).ToString(inv)} h";
    }

    public static AlertReading Unavailable(QueryAvailability why) => new() { Availability = why };
    public static AlertReading Refused()                         => new() { Busy = true };
    public static AlertReading Expired()                         => new() { OutOfTime = true };
    public static AlertReading Failed(string error)              => new() { Error = error };

    public static AlertReading Single(double value) => new() { Values = [new AlertGroupValue(AlertGroup.None, value)], GroupsFound = 1 };

    /// <summary>
    /// The value the rule compares when it is not split: the worst finite group's — the largest
    /// for a rule that fires above its threshold, the smallest below — or NaN when no group has one.
    /// </summary>
    public double Worst(AlertRule rule)
    {
        double worst = double.NaN;
        foreach (var v in Values)
        {
            if (!double.IsFinite(v.Value)) continue;
            if (double.IsNaN(worst) || (rule.FiresAbove ? v.Value > worst : v.Value < worst)) worst = v.Value;
        }
        return worst;
    }
}

/// <summary>
/// A log rule as the Logs page would ask it: <c>select {measure} where {filter} group by {keys}</c>,
/// parsed by the page's own parser (<see cref="AggregationParser"/>) and run by the page's own
/// executor. Nothing here reads a filter, a property path or a group key by rules of its own.
/// </summary>
public static class AlertLogQuery
{
    /// <summary>
    /// Builds and parses the rule's <c>select</c>. False with the parser's message — or the
    /// round-trip check's — when it cannot be built; <paramref name="field"/> then names the part of
    /// the rule at fault: <c>filter</c>, <c>measure</c> or <c>groupBy</c>.
    ///
    /// <para><b>The round trip.</b> The parser finds the end of the where-clause by looking for
    /// <c>group by</c> or <c>limit &lt;n&gt;</c> at the top level. A free-text filter holding those
    /// words would be cut short and the rest read as clauses; so the clause the parser kept must be
    /// the rule's filter, whole, and the columns and keys must be the rule's, or the rule is
    /// refused rather than read differently from how it was written.</para>
    /// </summary>
    /// <param name="text">The <c>select</c> as the Logs page would show it — what "Open in Logs" carries.</param>
    /// <param name="query">The query to execute: the parsed one, with every group kept (the page's own limit is 100 rows).</param>
    public static bool TryBuild(
        string? filter, AlertMeasure? measure, string[]? groupBy,
        out string text, out AggregationQuery? query, out string? error, out string? field)
    {
        var m = measure ?? new AlertMeasure();
        query = null; error = null; field = null;
        text  = "";

        if (!m.IsLogMeasure)
            return Fail("A log rule measures count, countOf, sum, min, max or avg.", "measure", out error, out field);
        string? property = m.Property?.Trim();
        if (m.Kind == AlertMeasureKind.Count && !string.IsNullOrEmpty(property))
            return Fail("A count of events takes no property — choose \"count with a property\" to count the events that carry one.", "measure", out error, out field);
        if (m.Kind != AlertMeasureKind.Count && string.IsNullOrEmpty(property))
            return Fail($"{Name(m.Kind)} needs a property to work on.", "measure", out error, out field);

        string? f = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        var keys  = (groupBy ?? []).Select(k => k?.Trim() ?? "").ToArray();
        if (keys.Any(string.IsNullOrEmpty))
            return Fail("A group-by key is empty.", "groupBy", out error, out field);
        if (keys.Length > AggregationParser.MaxGroupKeys)
            return Fail($"At most {AggregationParser.MaxGroupKeys} keys can be grouped by.", "groupBy", out error, out field);
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            return Fail("The same key is grouped by twice.", "groupBy", out error, out field);

        string aggregate = m.Kind switch
        {
            AlertMeasureKind.Count   => "count(*)",
            AlertMeasureKind.CountOf => $"count({property})",
            AlertMeasureKind.Sum     => $"sum({property})",
            AlertMeasureKind.Min     => $"min({property})",
            AlertMeasureKind.Max     => $"max({property})",
            _                        => $"avg({property})",
        };
        var sb = new StringBuilder("select ").Append(aggregate);
        if (f is not null) sb.Append(" where ").Append(f);
        if (keys.Length > 0) sb.Append(" group by ").Append(string.Join(", ", keys));
        text = sb.ToString();

        AggregationQuery parsed;
        try { parsed = AggregationParser.Parse(text); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Which part the parser's message is about. The filter first — the message is then the
            // compiler's own, as the Logs page gives it — then the measure on its own, then the
            // filter inside the select (free-text words that end its where-clause); what is left is
            // a group-by key.
            if (f is not null && !FilterCompiles(f, out var filterError))
                return Fail(filterError!, "filter", out error, out field);
            try { AggregationParser.Parse("select " + aggregate); }
            catch (Exception mex) when (mex is not OutOfMemoryException) { return Fail(mex.Message, "measure", out error, out field); }
            if (f is not null && !WhereClauseHolds(aggregate, f))
                return Fail(CutShort, "filter", out error, out field);
            return Fail(ex.Message, keys.Length > 0 ? "groupBy" : "measure", out error, out field);
        }

        if (!string.Equals(parsed.FilterText, f, StringComparison.Ordinal))
            return Fail(CutShort, "filter", out error, out field);
        if (parsed.Aggregates.Count != 1 || parsed.Keys.Count != keys.Length)
            return Fail("The measure and the group-by keys must each be one property.", keys.Length > 0 ? "groupBy" : "measure", out error, out field);

        // Counted, a key can still carry a clause the parser takes along — '@service limit 5' is
        // one key and a limit, the limit then dropped — or a rename, '@service as svc'. So each key
        // is read on its own, as the page reads one, and must be the very property the select
        // groups by, under its own name; and the measure must not be renamed either.
        for (int i = 0; i < keys.Length; i++)
            if (OneKeyPath(keys[i]) is not { } path || !string.Equals(path, parsed.Keys[i].Property, StringComparison.Ordinal))
                return Fail($"'{keys[i]}' is not one property to group by: write the property alone, with no 'as' or 'limit'.",
                    "groupBy", out error, out field);
        var column = parsed.Aggregates[0];
        string plainName = column.Property is null ? "count" : $"{column.Kind.ToString().ToLowerInvariant()}({PropertyPath.ToDisplay(column.Property)})";
        if (!string.Equals(column.Alias, plainName, StringComparison.Ordinal))
            return Fail("The measure is one property, not renamed.", "measure", out error, out field);

        query = new AggregationQuery
        {
            Aggregates = parsed.Aggregates,
            Keys       = parsed.Keys,
            FilterText = parsed.FilterText,
            Limit      = AggregationParser.MaxGroups,   // every group the scan keeps: the rule picks its own
        };
        return true;
    }

    private const string CutShort =
        "This filter cannot be measured or split into groups: in a select, words like 'group by' or "
      + "'limit 5' in a free-text search end the where-clause. Write the search as an expression — "
      + "for example ci_contains(@mt, 'rate limit 5').";

    /// <summary>
    /// A group-by key read on its own — <c>select count(*) group by {key} limit 1</c> — as the path the
    /// page resolves it to; null when it is not exactly one property: it does not parse, it brings a
    /// limit of its own (the one appended then makes two), or an <c>as</c> renames it.
    /// </summary>
    private static string? OneKeyPath(string key)
    {
        try
        {
            var q = AggregationParser.Parse($"select count(*) group by {key} limit 1");
            if (q.Keys.Count != 1 || q.Limit != 1 || q.FilterText is not null) return null;
            var k = q.Keys[0];
            return string.Equals(k.Alias, PropertyPath.ToDisplay(k.Property), StringComparison.Ordinal) ? k.Property : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>
    /// A property the page's parser has read, as a rule keeps it: the name a person knows it by where that reads back as the
    /// same property, and otherwise with each name in brackets — <c>1.ServiceId</c> is no property, and
    /// <c>@Properties['1'].ServiceId</c> is.
    /// </summary>
    public static string RuleText(string property)
    {
        string plain = PropertyPath.ToDisplay(property);
        if (string.Equals(OneKeyPath(plain), property, StringComparison.Ordinal)) return plain;
        string named = PropertyPath.ToNamed(property);
        return string.Equals(OneKeyPath(named), property, StringComparison.Ordinal) ? named : plain;
    }

    /// <summary>Whether <c>select {aggregate} where {filter}</c> parses with the whole filter as its where-clause.</summary>
    private static bool WhereClauseHolds(string aggregate, string filter)
    {
        try { return string.Equals(AggregationParser.Parse($"select {aggregate} where {filter}").FilterText, filter, StringComparison.Ordinal); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// <summary>Whether a plain filter compiles — the check the Logs page's own validate endpoint makes — and the compiler's message when not.</summary>
    public static bool FilterCompiles(string filter, out string? error)
    {
        try { CompiledFilter.Compile(filter); error = null; return true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex.Message; return false; }
    }

    private static string Name(AlertMeasureKind kind) => kind switch
    {
        AlertMeasureKind.CountOf => "A count with a property",
        AlertMeasureKind.Sum     => "A sum",
        AlertMeasureKind.Min     => "A minimum",
        AlertMeasureKind.Max     => "A maximum",
        AlertMeasureKind.Avg     => "An average",
        _                        => "A count",
    };

    private static bool Fail(string message, string part, out string? error, out string? field)
    {
        error = message; field = part;
        return false;
    }
}
