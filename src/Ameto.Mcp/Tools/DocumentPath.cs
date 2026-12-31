using System.Text.RegularExpressions;
using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Tools;

/// <summary>
/// Where in a document a query reads, as the masking rules spell it: the property's own path, then the names walked down to
/// the value. A position written in brackets is one of the names here, and the policy's to take both ways
/// (<c>MaskingPolicy.Readings</c>).
/// </summary>
internal static partial class DocumentPath
{
    /// <summary><c>fromJson(P).a.b</c>: the path of <c>b</c>.</summary>
    public static string OfJson(string property, IReadOnlyList<string> steps)
    {
        string path = FilterGuard.RulePath(property);
        foreach (string step in steps) path = MaskingPolicy.Under(path, step);
        return path;
    }

    /// <summary>What an XPath leads to.</summary>
    /// <param name="Steps">The names on the way, those that are given.</param>
    /// <param name="IsExact">False when a <c>//</c> or a <c>*</c> leaves open which element it is.</param>
    /// <param name="EndsInText">It ends at a text or an attribute, and not at an element, whose value is the texts of all inside it.</param>
    public readonly record struct XmlPlace(IReadOnlyList<string> Steps, bool IsExact, bool EndsInText)
    {
        /// <summary>One known text: what it is can be asked of the rules before a document is read, and nothing else is read with it.</summary>
        public bool IsOneText => IsExact && EndsInText;

        public string Of(string property) => OfJson(property, Steps);
    }

    /// <summary>
    /// One step of a location path: <c>text()</c>, an attribute or an element by its name, <c>*</c>, and a position after it.
    /// With no bound on its time: it stops at the next slash, or at the quote that ends a name, and reads what is before it a few times at the most, and a thread
    /// that a busy machine stops would pass a bound over any path, and fail a query that has nothing wrong with it.
    /// </summary>
    [GeneratedRegex(
        """\G(?<sep>//?)?((?<text>text\(\s*\))|(?<at>@)?(\*\s*\[\s*local-name\(\s*\)\s*=\s*('(?<local>[^']+)'|"(?<local>[^"]+)")\s*\]|(?<any>\*)|(?<name>[\p{L}_][\p{L}\p{N}_.\-]*)))(\s*\[\s*\d+\s*\])?(?=/|$)""",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, Timeout.Infinite)]
    private static partial Regex Step();

    /// <summary>
    /// Reads an XPath that is a plain way down a document. Null for any other. A condition inside it
    /// (<c>//Order[Pin = '1234']/Id</c>), a function, a way up or a union reads values its result does not show, and no
    /// rule would have been asked about them. Nor is there more than one <c>//</c>: each more is a search under everything
    /// the one before it found, and one document could keep a query busy past its time.
    /// </summary>
    public static XmlPlace? OfXPath(string xpath)
    {
        xpath = xpath.Trim();
        var  steps = new List<string>(4);
        bool exact = true, text = false, searched = false;
        for (int at = 0; at < xpath.Length; )
        {
            var step = Step().Match(xpath, at);
            // Nothing is under a text or an attribute, and only the first step may do without a slash.
            if (!step.Success || text || at > 0 && !step.Groups["sep"].Success) return null;
            bool search = step.Groups["sep"].Value == "//";
            if (search && searched) return null;
            searched |= search;
            exact    &= !search && !step.Groups["any"].Success;
            text   = step.Groups["text"].Success || step.Groups["at"].Success;
            if (step.Groups["local"].Success)     steps.Add(step.Groups["local"].Value);
            else if (step.Groups["name"].Success) steps.Add(step.Groups["name"].Value);
            at += step.Length;
        }
        // '/' alone, '/text()': the document as a whole, which is the property itself.
        return exact && steps.Count == 0 ? null : new XmlPlace(steps, exact, text);
    }

    public static string NotPlain(string xpath) =>
        $"'{xpath}' is not an XPath fromXml() takes here: it is a plain way down the document, such as '/Reply/Code', '//Code/text()', '/Reply/Item[2]/@id' " +
        "or //*[local-name()='Code'] for a name in a namespace, with '//' once at most. Conditions on other values, functions and unions are not available.";

    public static string NotOneText(string property, string xpath, string what) =>
        $"For {what} an XPath leads from the root to one text or attribute, for example fromXml({PropertyPath.ToDisplay(property)}, '/Reply/Code/text()') " +
        $"or '/Reply/@id', not '{xpath}': an element's value is the texts of all the elements in it.";

    public static string Spell(string property, IReadOnlyList<string> steps) =>
        $"fromJson({PropertyPath.ToDisplay(property)}){string.Concat(steps.Select(static s => "." + s))}";

    public static string Spell(string property, string xpath) => $"fromXml({PropertyPath.ToDisplay(property)}, '{xpath}')";
}
