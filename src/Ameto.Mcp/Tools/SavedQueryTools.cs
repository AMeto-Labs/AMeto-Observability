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
        if (query is not null && HoldsUnseen(query, lines: true)) return ToolResult.Refused(RefusalKind.Input, "query: " + Unseen, query);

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
        return text.Length == 0    ? $"'{argument}' is empty: say in a few words what the {what} is for."
             : text.Length > most  ? $"'{argument}' is {text.Length} characters long; it may have at most {most}."
             : HoldsUnseen(text)   ? $"'{argument}' holds a line break or a character that does not show. Give it as one line of plain text."
             : null;
    }

    /// <summary>What is said of a filter or a query with such a character in it: whoever approves it or runs it would read another text than the one that works.</summary>
    internal const string Unseen = "it holds a character that does not show, such as one that turns the direction of the writing. What is kept for people has to read as it is.";

    /// <summary>Whether a text holds a control character or one of format, such as those that turn the direction of a line.</summary>
    /// <param name="lines">It may have lines and tabs.</param>
    internal static bool HoldsUnseen(string text, bool lines = false) => text.Any(c => !(lines && c is '\n' or '\r' or '\t') && IsUnseen(c));

    private static bool IsUnseen(char c) => char.GetUnicodeCategory(c)
        is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C' or '\u200B' or '\uFEFF';
}
