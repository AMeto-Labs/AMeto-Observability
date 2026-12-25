using Ameto.Mcp.Masking;

namespace Ameto.Mcp.Tools;

/// <summary>
/// What tells the groups of a table apart beside its keys, where the rules are not the same for every service the profile
/// reads (<see cref="Ameto.Query.Filtering.GroupQuery.Apart"/>, <see cref="Ameto.Query.Filtering.AggregationQuery.Apart"/>):
/// <c>logs_aggregate</c> and <c>logs_query</c> show a key by the rules for the service of its events.
///
/// <para>A key that is shown as it is stored is one key in every service. One that is not is a key of the services that have
/// the same rules about it (<see cref="MaskingPolicy.RulesAbout"/>), whatever it is shown as: it may look the same under
/// other rules, and what the row holds beside it — the document the key is found in, a value found in the key — need not.</para>
/// </summary>
internal sealed class KeyForms
{
    /// <summary>
    /// Characters of the keys of which it is kept whether they are shown as stored, and not found out anew for the next event
    /// that has one: a key may be a whole document.
    /// </summary>
    internal const int MostText = 2_000_000;

    private readonly MaskingPolicy         _policy;
    private readonly IReadOnlyList<string> _services;
    private readonly string[]              _kinds;

    private KeyForms(MaskingPolicy policy, IReadOnlyList<string> services, string[] kinds)
    {
        _policy   = policy.Unremembering();
        _services = services;
        _kinds    = kinds;
    }

    /// <summary>Characters of the keys of which it is kept.</summary>
    internal int Held { get; private set; }

    /// <summary>Null where the rules are the same for every service the profile reads: one value is shown in one way.</summary>
    public static KeyForms? For(MaskingPolicy policy, IReadOnlyList<string> services) =>
        policy.KindsOf(services) is { Length: > 1 } kinds ? new KeyForms(policy, services, kinds) : null;

    /// <param name="document">The path of the property that holds the document the key is found in, if it is found in one.</param>
    public Key Of(string path, string? document = null) => new(this, path, document);

    /// <summary>One key of the table.</summary>
    internal sealed class Key
    {
        private readonly KeyForms _all;
        private readonly string   _path;
        private readonly Dictionary<string, RowRules> _rules;
        private readonly Dictionary<string, string>   _at, _within;   // of a value, and of one that may hold others
        private readonly Dictionary<(string Text, string Kind), bool> _asStored = [];

        public Key(KeyForms all, string path, string? document)
        {
            _all    = all;
            _path   = path;
            _rules  = all._kinds.ToDictionary(static kind => kind, kind => all._policy.RulesFor(kind, document, all._services));
            _at     = Alike(within: false);
            // Of a value that is hidden by a rule in all of them nothing is shown that stands in it.
            _within = Array.TrueForAll(all._kinds, kind => all._policy.IsHiddenByRule(path, kind)) ? _at : Alike(within: true);
        }

        /// <summary>For each kind of service the number of those with the same rules about the key; empty where all are the same.</summary>
        private Dictionary<string, string> Alike(bool within)
        {
            var groups = _all._kinds.GroupBy(kind => _all._policy.RulesAbout(_path, kind, within)).ToList();
            return groups.Count == 1 ? [] : groups.SelectMany(static (same, i) => same.Select(kind => (kind, i.ToString()))).ToDictionary();
        }

        /// <summary>
        /// What tells the key in an event of the service from the same one in others; null where nothing does. The same of one
        /// key whenever it is met: the bound of the search through documents, past which each is hidden whole, is here one
        /// key's and not that of all of them, or a group would be two, one of the events before it and one of those after.
        /// What a scan of many documents takes is held by the time a call is given.
        /// </summary>
        public string? In(string? service, string text)
        {
            var apart = MaskingPolicy.MayBeDocument(text) ? _within : _at;
            if (apart.Count == 0) return null;
            string kind = _all._policy.KindOf(service);
            return IsAsStored(kind, text) ? null : apart[kind];
        }

        private bool IsAsStored(string kind, string text)
        {
            if (_asStored.TryGetValue((text, kind), out bool known)) return known;
            var stats = new MaskStats();
            // Either may say it alone: a hidden key may be stored as the very text it is shown as, and not all that a document
            // loses is counted.
            bool stored = _all._policy.MaskGroupKey(_path, text, stats, _rules[kind]) == text && stats.Total == 0;

            int size = 100 + text.Length;
            if (size > MostText - _all.Held) return stored;
            _all.Held += size;
            _asStored.Add((text, kind), stored);
            return stored;
        }
    }
}
