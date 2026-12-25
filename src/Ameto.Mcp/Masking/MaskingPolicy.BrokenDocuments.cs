using System.Globalization;

namespace Ameto.Mcp.Masking;

/// <summary>
/// The rules in a text that begins as a document and does not read as one: cut short by the service that logged it or by a
/// limit on its way here, written with a mistake, or not JSON at all but the way an object is printed
/// (<c>{ Id = 5, Pin = 1234 }</c>).
///
/// <para>There are no fields in such a text, but a name with a value after it is still what a rule is about, so the text is
/// sent up to the first one a rule hides. What is a name is taken widely — any quotes or none, any of the signs a value is
/// put after, escaped once or many times over — because a name missed is a value shown, and one too many costs the rest of a
/// text that was broken already.</para>
/// </summary>
public sealed partial class MaskingPolicy
{
    /// <summary>A name longer than this is not looked for.</summary>
    private const int MaxName = 1_000;

    /// <summary>
    /// The first name in the text a rule hides, wherever under one of the <paramref name="places"/> it may stand; null when
    /// there is none. <c>At</c> is where the text is to end. No rule is named where it ends because the answer's search is at
    /// its bound (<see cref="DocumentSearch"/>).
    /// </summary>
    private (int At, string Path, string? RuleId)? FirstHiddenName(string text, IReadOnlyList<Place> places)
    {
        if (text.AsSpan().IndexOfAny(":={<&\\") < 0) return null;   // no sign a value is put after, and none written another way

        // "\token" is a tab and "oken" in a JSON text, and the end of a path and "token" in another: read both ways.
        var a = Scan(text, places, lettersAreSpaces: true);
        var b = text.Contains('\\') ? Scan(text, places, lettersAreSpaces: false) : null;
        return a is null || b is { } other && other.At < a.Value.At ? b : a;
    }

    private (int At, string Path, string? RuleId)? Scan(string text, IReadOnlyList<Place> places, bool lettersAreSpaces)
    {
        var (chars, from, length) = Unescape(text, lettersAreSpaces);
        ReadOnlySpan<char> plain = chars.AsSpan(0, length);
        var names = new NamesUnder(this, places);

        int last = -1, judged = -1;   // the last character that can be a name's, and the last such a name was taken from
        for (int i = 0; i < plain.Length; i++)
        {
            char c = plain[i];
            if (c == '<')
            {
                int end = i + 1;
                while (end < plain.Length && (IsNameChar(plain[end]) || plain[end] == ':')) end++;
                var tag = plain[(i + 1)..end];
                if (names.Hides(tag[(tag.LastIndexOf(':') + 1)..]) is { } hidden) return (from[i], hidden.Path, hidden.RuleId);
            }
            else if (c is ':' or '=' or '{' && last > judged)
            {
                judged = last;
                foreach (var (start, end) in NamesBefore(plain, i, last))
                {
                    if (names.Hides(plain[start..end]) is not { } hidden) continue;
                    int at = start;
                    while (at > 0 && plain[at - 1] is '"' or '\'' or '`' or '\\') at--;
                    return (from[at], hidden.Path, hidden.RuleId);
                }
            }
            if (!char.IsWhiteSpace(c) && !(c is '"' or '\'' or '`' or '\\' or ']' or ')' or '}' or ':' or '=' or '!' or '?' or '+')) last = i;
        }
        return null;
    }

    /// <summary>
    /// What may be the name of the value after a sign: the word before it, that word without the signs it begins with, all
    /// since the last mark of punctuation (<c>Card Number = 5</c>), and all that stands in quotes there.
    /// </summary>
    /// <param name="last">Where the word ends: only quotes, closing brackets and white space are between it and the sign.</param>
    private static List<(int Start, int End)> NamesBefore(ReadOnlySpan<char> text, int sign, int last)
    {
        var names = new List<(int, int)>(4);
        int end   = last + 1;
        void Add(int start)
        {
            if (start < end && end - start <= MaxName && !names.Contains((start, end))) names.Add((start, end));
        }

        int at = last;
        while (at >= 0 && IsNameChar(text[at])) at--;
        Add(at + 1);
        for (at++; at < end && !char.IsLetterOrDigit(text[at]); at++) { }
        Add(at);

        at = last;
        while (at >= 0 && !(text[at] is '{' or '}' or '[' or ']' or '(' or ')' or ',' or ';' or '<' or '>' or '&' or '|' or ':' or '='
                                     or '"' or '\'' or '`' or '\\' or '\n' or '\r')) at--;
        for (at++; at < end && char.IsWhiteSpace(text[at]); at++) { }
        // More words than that are a sentence and no name.
        if (at < end && text[at..end].Count(' ') <= 3) Add(at);

        int quote = text[end..sign].IndexOfAny('"', '\'', '`');
        if (quote >= 0)
        {
            end += quote;
            Add(text[..end].LastIndexOf(text[end]) + 1);
        }
        return names;
    }

    private static bool IsNameChar(char c) =>
        char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '@' or '$' or '#' || char.IsSurrogate(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    /// <summary>
    /// The text with the escapes of JSON and XML in it replaced by what they stand for, however many times over they were
    /// escaped — a document in a document in a document — and for each character where in the text it is from.
    /// </summary>
    private static (char[] Text, int[] From, int Length) Unescape(string text, bool lettersAreSpaces)
    {
        var chars = new char[text.Length];
        var from  = new int[text.Length];
        int count = 0;
        for (int i = 0; i < text.Length; )
        {
            int  start = i;
            char c     = text[i++];
            if (c == '\\')
            {
                while (i < text.Length && text[i] == '\\') i++;
                if (i < text.Length && text[i] is 'u' or 'x' && Hex(text, i + 1, text[i] == 'u' ? 4 : 2) is { } code)
                {
                    i += text[i] == 'u' ? 5 : 3;
                    c  = code;
                }
                else if (lettersAreSpaces && i < text.Length && text[i] is 'n' or 'r' or 't' or 'b' or 'f') i++;
            }
            else if (c == '&') c = Entity(text, ref i);
            chars[count]  = c;
            from[count++] = start;
        }
        return (chars, from, count);

        static char? Hex(string text, int at, int digits) =>
            at + digits <= text.Length && ushort.TryParse(text.AsSpan(at, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code)
                ? (char)code : null;

        // At what stands after the ampersand, and left there when it begins no entity.
        static char Entity(string text, ref int at)
        {
            while (text.AsSpan(at).StartsWith("amp;", StringComparison.Ordinal)) at += 4;
            int length = text.AsSpan(at, Math.Min(10, text.Length - at)).IndexOf(';');
            if (length <= 0) return '&';
            var name = text.AsSpan(at, length);
            char c = name switch { "lt" => '<', "gt" => '>', "quot" => '"', "apos" => '\'', _ => '&' };
            if (name[0] == '#')
            {
                bool hex = name.Length > 1 && name[1] is 'x' or 'X';
                if (ushort.TryParse(name[(hex ? 2 : 1)..], hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out ushort code))
                    c = (char)code;
            }
            if (c != '&' || name is "#38" or "#x26") at += length + 1;
            return c;
        }
    }

    /// <summary>
    /// Which names the rules hide in a text that does not say what stands in what. A name is hidden when some of the names
    /// before it, in their order, and it make a path a rule hides: nothing tells which of the objects are closed by then.
    /// Every pattern is followed character by character, all the ways it can match at once.
    /// </summary>
    private sealed class NamesUnder
    {
        private readonly string _path;
        private readonly DocumentSearch _search;
        private readonly long _length;   // of all the patterns
        private readonly List<(Rule Rule, bool[] Reached)> _rules = [];
        private readonly HashSet<string> _passed = new(StringComparer.Ordinal);

        public NamesUnder(MaskingPolicy policy, IReadOnlyList<Place> places)
        {
            _path   = places[^1].Path;
            _search = places[0].Search;
            _length = policy._rules.Sum(static rule => rule.Pattern.Length + 8L);
            if (!_search.Take(_length * places.Sum(static place => place.Path.Length + 1L))) return;
            foreach (var rule in policy._rules)
            {
                if (rule.Decision <= Decision.Keep || !places[0].IsFor(rule)) continue;
                var reached = new bool[rule.Pattern.Length + 1];
                foreach (var place in places) Join(reached, Beneath(rule.Pattern, rule.PathOf(place.Path)));
                _rules.Add((rule, reached));
            }
        }

        /// <summary>The rule that hides the name here, or null — and then the names after it may stand under it.</summary>
        public (string Path, string? RuleId)? Hides(ReadOnlySpan<char> name)
        {
            if (name.IsEmpty || _passed.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)) return null;
            if (!_search.Take(_length * name.Length)) return (_path, null);

            Rule? hides = null;
            var after = new bool[_rules.Count][];
            for (int i = 0; i < _rules.Count; i++)
            {
                var (rule, reached) = _rules[i];
                var at = (bool[])reached.Clone();
                foreach (var part in name.Split('.'))
                {
                    var segment = name[part];
                    Follow(rule.Pattern, at, segment);
                    if ((at[^1] || rule.LeafToo && Glob(rule.Pattern, segment)) && rule.Decision > (hides?.Decision ?? Decision.None)) hides = rule;
                    Follow(rule.Pattern, at, ".");
                }
                after[i] = at;
            }
            if (hides is not null) return (MaskingPolicy.Under(_path, name), hides.Id);

            bool further = false;
            for (int i = 0; i < _rules.Count; i++) further |= Join(_rules[i].Reached, after[i]);
            if (further) _passed.Clear();
            _passed.Add(name.ToString());
            return null;
        }

        /// <summary>The places in a pattern where a path that goes on under <paramref name="path"/> can be.</summary>
        public static bool[] Beneath(string pattern, string path)
        {
            var at = new bool[pattern.Length + 1];
            at[0] = true;
            Pass(pattern, at);
            Follow(pattern, at, path);
            Follow(pattern, at, ".");
            return at;
        }

        /// <summary>As <see cref="Glob"/> matches: a star is any run of characters, everything else itself in any case.</summary>
        private static void Follow(string pattern, bool[] at, ReadOnlySpan<char> text)
        {
            foreach (char c in text)
            {
                for (int i = pattern.Length; i >= 0; i--)
                    at[i] = i < pattern.Length && pattern[i] == '*' && at[i]
                         || i > 0 && at[i - 1] && pattern[i - 1] != '*' && char.ToUpperInvariant(pattern[i - 1]) == char.ToUpperInvariant(c);
                Pass(pattern, at);
            }
        }

        /// <summary>A star may be no character at all.</summary>
        private static void Pass(string pattern, bool[] at)
        {
            for (int i = 0; i < pattern.Length; i++) at[i + 1] |= at[i] && pattern[i] == '*';
        }

        private static bool Join(bool[] into, bool[] more)
        {
            bool grown = false;
            for (int i = 0; i < into.Length; i++)
            {
                grown   |= more[i] && !into[i];
                into[i] |= more[i];
            }
            return grown;
        }
    }

    /// <summary>
    /// Whether the rules hide the same inside a document of either field: with one on <c>Body.order.pin</c> a value found in
    /// <c>Body</c> is not looked for in a field that would show all of it.
    /// </summary>
    private bool HidesAlikeInside(string path, MaskingPolicy others, string other, IReadOnlyList<string>? services) =>
        ReferenceEquals(this, others) && path == other || HiddenInside(path, services).SetEquals(others.HiddenInside(other, services));

    /// <summary>The rules that may hide something inside a document of a field, each with the places in its pattern that a path under the field begins at.</summary>
    private HashSet<string> HiddenInside(string path, IReadOnlyList<string>? services)
    {
        var reach = new Reach(null, services, Any: true);
        var all   = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in _rules)
        {
            if (rule.Decision <= Decision.Keep || !reach.Covers(rule)) continue;
            var at = NamesUnder.Beneath(rule.Pattern, rule.PathOf(path));
            if (rule.LeafToo || Array.IndexOf(at, true) >= 0)
                all.Add(string.Concat(rule.Id, " ", string.Concat(at.Select(static reached => reached ? '1' : '0'))));
        }
        return all;
    }
}
