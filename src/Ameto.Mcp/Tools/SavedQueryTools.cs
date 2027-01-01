using System.Globalization;
using System.Text;
using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The tools about the queries the AI keeps for people: <c>queries_save</c>, which writes, and <c>queries_list</c>. A profile
/// reads back its own and no other's. What may be kept, and how its text is read, is <see cref="KeptQuery"/>'s to say.
/// </summary>
internal sealed class SavedQueryTools(McpStore store, AiQueryStore queries)
{
    public ToolResult Run(string tool, ToolCall call) => tool switch
    {
        BuiltInTools.QueriesList => List(call),
        BuiltInTools.QueriesSave => Save(call),
        _                        => ToolResult.Refused(RefusalKind.Input, $"There is no tool named '{tool}'."),
    };

    private ToolResult Save(ToolCall call)
    {
        string? query = call.Str("query");
        if (ReadName(call.Str("name"), "name", "query", AiQueryStore.MaxNameLength, out string name) is { } bad) return ToolResult.Refused(RefusalKind.Input, bad, query);
        if (query is not null && Unseen(query, lines: true) is { } unseen)
            return ToolResult.Refused(RefusalKind.Input, $"The query holds {unseen}, which does not show. People have to read the query that runs: write it without.", query);

        var kept = KeptQuery.Keep(query, call.Policy, TracesOf(call), store.Vault, call.Profile);
        if (kept.Text is not { } text) return ToolResult.Refused(kept.Kind, kept.Error!, query);
        if ((kept.Reads & QuerySource.Events) != 0 && !call.ReadsLogs)
            return ToolResult.Refused(RefusalKind.Scope, "The query reads log events, and this profile has no tool that reads the logs. Save one that reads from spans alone.", query);

        var outcome = queries.Save(call.Profile, name, text, kept.Asked!, kept.Reads, call.Now);
        if (outcome == AiQueryStore.Outcome.TooMany)
            return ToolResult.Refused(RefusalKind.Limit,
                $"This profile keeps {AiQueryStore.MaxPerProfile} queries, the most it may. Save under the name of one of them, to replace it ({BuiltInTools.QueriesList} names them), " +
                "or ask the person to have an admin remove some on the Query page.", query);

        var sb = new StringBuilder(200);
        sb.Append(outcome == AiQueryStore.Outcome.Replaced ? "Saved in the place of the query this profile had under that name: “" : "Saved: “").Append(name)
          .Append("”. People find it on the Query page, in the list “From AI”.");
        if (kept.Narrowed) sb.Append(" It was limited to what this profile reads: ").Append(ServiceScope.Names(call.Profile)).Append('.');
        return new ToolResult { Text = sb.ToString(), Filter = query, Events = 1, Saved = $"query “{name}”" };
    }

    private ToolResult List(ToolCall call)
    {
        var mine = queries.Of(call.Profile.Id);
        if (mine.Count == 0) return new ToolResult { Text = "This profile has saved no queries." };

        var stats = new MaskStats();
        var sb    = new StringBuilder();
        int shown = 0;
        foreach (var query in mine)
        {
            var own   = new MaskStats(stats);
            int start = sb.Length;
            sb.Append('\n').Append(FilterMask.Text(query.Name, call.Policy, own)).Append("  (saved ")
              .Append(query.SavedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC)\n");
            var (text, why) = KeptQuery.Show(query.Asked, call.ReadsLogs ? call.Policy : null, TracesOf(call), call.Profile, own);
            sb.Append(text ?? $"(not shown: {why})").Append('\n');
            if (shown > 0 && sb.Length > call.BudgetChars)
            {
                sb.Length = start;
                break;
            }
            shown++;
            stats.Merge(own);
        }

        string head = $"{mine.Count} of at most {AiQueryStore.MaxPerProfile} queries saved by this profile, the last saved first\n";
        if (shown < mine.Count) head += $"note: only the first {shown} are below: the answer reached its size budget.\n";
        return new ToolResult { Text = head + sb, Events = shown, Stats = stats, Status = shown < mine.Count ? ToolResult.Trimmed : ToolResult.Ok };
    }

    private static MaskingPolicy? TracesOf(ToolCall call) => call.MayQuerySpans ? call.TracesPolicy : null;

    /// <summary>
    /// The name of something kept for people, or another word about it, or what is wrong with it. It is one line of text that
    /// shows all it holds: a mark that turns the direction of the writing would have a list read as it is not.
    /// </summary>
    internal static string? ReadName(string? given, string argument, string what, int most, out string text)
    {
        text = given ?? "";
        return text.Length > most              ? $"'{argument}' is {text.Length} characters long; it may have at most {most}."
             : Unseen(text) is { } unseen      ? $"'{argument}' holds a line break or a character that does not show ({unseen}). Give it as one line of plain text."
             : text.EnumerateRunes().All(static c => Rune.IsWhiteSpace(c) || IsJoiner(c) || Rune.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark)
                                               ? $"'{argument}' is empty: say in a few words what the {what} is for."
             : text.Contains(FilterMask.Hidden, StringComparison.Ordinal)
                                               ? $"'{argument}' holds {FilterMask.Hidden}, which stands where this profile may not read a value. Write it as it was, or without that."
             : null;
    }

    /// <summary>
    /// The first character of a text that does not show, by its number: one of control or of format, such as those that turn the
    /// direction of a line, or a letter that is blank. Null for none.
    /// </summary>
    /// <param name="lines">It may have lines and tabs.</param>
    internal static string? Unseen(string text, bool lines = false)
    {
        foreach (var c in text.EnumerateRunes())
            if (!(lines && c.Value is '\n' or '\r' or '\t') && !IsJoiner(c)
                && (Rune.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    || c.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0))
                return $"U+{c.Value:X4}";
        return null;
    }

    /// <summary>The two that join letters or keep them apart: Persian is written with one, and a family in emoji with the other.</summary>
    private static bool IsJoiner(Rune c) => c.Value is 0x200C or 0x200D;
}
