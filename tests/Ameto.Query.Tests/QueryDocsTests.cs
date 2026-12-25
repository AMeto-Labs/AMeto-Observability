using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// What <c>docs/FILTER_EXPRESSIONS.md</c> tells a reader to type is typed as it stands there, so each example of a
/// query, of an aggregation and of the last section is read by the parser that will read it for them.
/// </summary>
public sealed class QueryDocsTests
{
    [Theory]
    [InlineData("## Queries", 12)]
    [InlineData("## Aggregation", 4)]
    [InlineData("## Examples", 7)]
    public void Every_example_is_one_the_language_reads(string heading, int atLeast)
    {
        var examples = Examples(heading);
        var refused  = new List<string>();
        foreach (string example in examples)
        {
            bool query = example.StartsWith("select", StringComparison.Ordinal) || example.StartsWith("from ", StringComparison.Ordinal);
            try
            {
                if (query) AggregationParser.ParseStatement(example);
                else       FilterParser.ParseWithSubqueries(example);
            }
            catch (FormatException ex) { refused.Add($"{example}\n  → {ex.Message}"); }
        }

        Assert.True(refused.Count == 0, string.Join("\n", refused));
        Assert.True(examples.Count >= atLeast, $"{examples.Count} examples were found under '{heading}'");
    }

    /// <summary>
    /// The fenced lines under a heading, comments off. A query may go over several lines: its next one is a line that is
    /// indented or that starts with a clause the lines before it do not have yet.
    /// </summary>
    private static List<string> Examples(string heading)
    {
        var found = new List<string>();
        bool inside = false, fenced = false, open = false;
        foreach (string raw in File.ReadLines(DocPath()))
        {
            string line = raw.TrimEnd();
            if (!fenced && line.StartsWith("## ", StringComparison.Ordinal)) inside = line == heading;
            if (!inside) continue;
            if (line.StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; open = false; continue; }
            if (!fenced) continue;

            int comment = line.StartsWith('#') ? 0 : line.IndexOf("  #", StringComparison.Ordinal);
            if (comment >= 0) line = line[..comment].TrimEnd();
            if (line.Length == 0) { open = false; continue; }

            if (open && Continues(line, found[^1])) found[^1] += "\n" + line;
            else found.Add(line);
            open = true;
        }
        return found;
    }

    private static bool Continues(string line, string before)
    {
        if (line[0] == ' ') return true;
        if (!before.StartsWith("select", StringComparison.Ordinal)) return false;
        string? clause = Array.Find(["from", "where", "group", "order", "limit"], c => line.StartsWith(c + " ", StringComparison.Ordinal));
        // 'from' after a line that has one is the next example; any other clause goes on with the query.
        return clause is not null && (clause != "from" || !before.Split('\n')[^1].Contains(" from ", StringComparison.Ordinal));
    }

    private static string DocPath()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string path = Path.Combine(d.FullName, "docs", "FILTER_EXPRESSIONS.md");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("docs/FILTER_EXPRESSIONS.md is not above the test's folder");
    }
}
