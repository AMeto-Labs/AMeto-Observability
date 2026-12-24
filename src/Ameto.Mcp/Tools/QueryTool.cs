using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Mcp.Tools;

/// <summary>
/// <c>logs_query</c>: a whole query of the language the Query page speaks — fields of events as a table, or a row for each
/// group of events with the values it takes from them. The query is judged and narrowed by <see cref="QueryGuard"/>, runs as
/// it does there, and every cell is masked on its way out.
/// </summary>
internal sealed class QueryTool(IQueryExecutor executor, StorageEngine storage, McpStore store)
{
    private const string Stamp = "yyyy-MM-dd HH:mm:ss";

    /// <summary>The most characters of one value, where the values stand one under another; in a grid a cell has its own width.</summary>
    private const int MaxValue = 4_000, MinValue = 200;

    public async Task<ToolResult> RunAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);

        string? asWritten = call.Str("query");
        var leftOut  = new MaskStats();
        var prepared = QueryGuard.Prepare(asWritten, call.Policy, store.Vault, call.Profile, call.MaxEvents, leftOut);
        if (prepared.Statement is not { } statement) return ToolResult.Refused(prepared.Kind, prepared.Error!, asWritten);

        var table = await new StatementExecutor(executor, storage).ExecuteAsync(statement, from, to, ct);

        var stats  = new MaskStats();
        var hidden = new List<MaskStats>(table.Rows.Count);   // of each row: what is counted is what is sent
        var rows   = new List<string?[]>(table.Rows.Count);
        foreach (object?[] row in table.Rows)
        {
            var own   = new MaskStats(stats);
            var cells = new string?[row.Length];
            for (int i = 0; i < cells.Length; i++) cells[i] = prepared.Columns[i](row[i], own);
            rows.Add(cells);
            hidden.Add(own);
        }

        // Written first and put under the notes after: how many rows fit is one of them.
        var body  = new StringBuilder();
        int shown = Write(body, [.. table.Columns.Select(static c => EventTable.Cell(c.Name))], rows, call.BudgetChars);
        bool cut  = shown < rows.Count;
        foreach (var own in hidden.Take(shown)) stats.Merge(own);

        var sb = new StringBuilder(body.Length + 400);
        sb.Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC · ")
          .Append(table.Scanned).Append(" events read · ");
        int found = table.Grouped ? table.GroupsFound : rows.Count;
        sb.Append(found).Append(table.Grouped ? found == 1 ? " group\n" : " groups\n" : found == 1 ? " row\n" : " rows\n");

        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (table.PartialReason is { } reason)
            sb.Append("note: PARTIAL — ").Append(reason)
              .Append(table.Grouped ? ". The numbers are floors, not totals, and a group may lack values.\n" : ". Rows may be missing.\n");
        if (cut)
            sb.Append("note: only the first ").Append(shown).Append(" of ").Append(rows.Count)
              .Append(" rows are below: the answer reached its size budget. Select fewer fields, or set a smaller limit.\n");
        if (table.Grouped && found > rows.Count)
            sb.Append("note: the query's limit, or this profile's, left out ").Append(found - rows.Count).Append(" of the ").Append(found).Append(" groups.\n");
        else if (!table.Grouped && table.More && table.PartialReason is null)
            sb.Append("note: more events match than these rows (an answer has at most ").Append(call.MaxEvents)
              .Append("). Narrow the query, or raise its limit.\n");
        LogTools.AppendLeftOut(sb, leftOut);
        stats.Merge(leftOut);
        if (rows.Count == 0) sb.Append(table.Grouped ? "No groups in this window.\n" : "No events match in this window.\n");
        else sb.Append('\n').Append(body);

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : cut || table.PartialReason is not null ? ToolResult.Trimmed : ToolResult.Ok,
            // A group shows an event when it takes a value from one, as QueryGuard has it for the limit.
            Events = !table.Grouped || statement.Groups?.Values.Any(static v => v.Kind >= GroupValueKind.First) == true ? shown : 0,
            Stats  = stats,
            Filter = asWritten,
        };
    }

    /// <summary>
    /// Writes the rows, as many as fit, and says how many: a grid while every value is short, and otherwise — a request's
    /// body is not a cell — each row on its own, a value to a line.
    /// </summary>
    private static int Write(StringBuilder sb, string[] header, List<string?[]> rows, int budget)
    {
        if (rows.Count == 0) return 0;

        if (rows.TrueForAll(static row => Array.TrueForAll(row, static cell => cell is null || cell.Length <= EventTable.MaxCell)))
        {
            foreach (var row in rows)
                for (int i = 0; i < row.Length; i++)
                    if (row[i] is { } value) row[i] = EventTable.Cell(value);

            int width = 1;
            for (int i = 0; i < header.Length; i++) width += 2 + rows.Max(row => Math.Max(header[i].Length, row[i]?.Length ?? 4));
            int fit = Math.Clamp(budget / width - 1, 1, rows.Count);
            EventTable.WriteGrid(sb, header, rows.GetRange(0, fit));
            return fit;
        }

        int longest = Math.Clamp(budget / header.Length - 20, MinValue, MaxValue);
        for (int r = 0; r < rows.Count; r++)
        {
            int start = sb.Length;
            sb.Append('[').Append(r + 1).Append("]\n");
            for (int i = 0; i < header.Length; i++)
                sb.Append(header[i]).Append(" = ").Append(rows[r][i] is { } value ? EventTable.OneLine(value, longest) : "null").Append('\n');
            if (r > 0 && sb.Length > budget)
            {
                sb.Length = start;
                return r;
            }
        }
        return rows.Count;
    }
}
