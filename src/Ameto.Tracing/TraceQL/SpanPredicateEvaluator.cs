namespace Ameto.Tracing.TraceQL;

/// <summary>
/// A TRACEQL FILTER, READY FOR THE SPANS OF ONE PAGE: every attribute it names is read out of a
/// span's msgpack map in ONE walk, however many of its predicates name one (#94).
///
/// <para><b>Why.</b> <see cref="AttributePredicate"/> finds its key with
/// <see cref="SpanAttributeBlob.TryFind"/>, and that walk cannot stop at the first hit: the LAST copy
/// of a key is the one that counts, because the OTLP mappers write the resource's attributes first
/// and the span's own after them, so that the span's shadow the resource's. Every attribute
/// predicate therefore read the whole map, and <c>{ .db.system = "x" &amp;&amp; .http.route = "y"
/// &amp;&amp; .peer.service = "z" }</c> was three walks of every span the page's scan handed back.
/// <see cref="SpanAttributeBlob.FindValues"/> already answers up to
/// <see cref="SpanAttributeBlob.MaxKeyAlternatives"/> keys in one walk, under the same rules. This
/// type collects the distinct keys a filter names once per page and asks it.</para>
///
/// <para><b>The same answer as each predicate alone</b>, and not by approximation:
/// <list type="bullet">
/// <item>the same last-copy-wins walk: <c>TryFind</c> walks on past a hit, <c>FindValues</c>
/// overwrites a key's slot at every later copy;</item>
/// <item>the same reading of a value nothing can compare (msgpack nil, an array, a nested map):
/// <c>TryFind</c> reports it found, with a kind <c>AttributePredicate.CompareAttr</c> answers unknown
/// for and <see cref="AttributePresencePredicate"/> counts as absent; <c>FindValues</c> clears its bit
/// for exactly those kinds, and a clear bit reads here as the same unknown and the same absent;</item>
/// <item>the same map that will not read: after a walk that throws part-way, each key is asked
/// alone when the span first needs it, which IS the old walk — see
/// <see cref="SpanAttributeBlob.TryFindValues"/> for the one value that makes the difference;</item>
/// <item>the same comparison, <c>AttributePredicate.CompareAttr</c> itself, and the same keys, the
/// predicates' own UTF-8 bytes — told apart by those bytes and not by the strings, because the walk
/// compares bytes: two strings that encode alike (a lone surrogate becomes U+FFFD) are one key to it,
/// and as two slots the second would never be found;</item>
/// <item>and a record with no blob — one built from a dictionary — evaluated by the AST, whole, as
/// before.</item>
/// </list>
/// The connectives below are the AST's truth tables, each folded over a whole chain of its
/// connective — the parser's left-deep <c>a &amp;&amp; b &amp;&amp; c</c> is one node here, asked left to right
/// and stopping where the binary nodes stop — and a subtree that names no attribute is handed to
/// the AST untouched. <c>SharedAttributeWalkTests</c> holds the two to one answer over random maps
/// (torn ones included) and random filters, long chains and mixed nesting among them.</para>
///
/// <para><b>Lazy, so a short circuit still saves the walk.</b> A span's map is walked when the first
/// attribute predicate is reached, not before: <c>{ duration &gt; 1s &amp;&amp; .a = "x" }</c> walks
/// nothing for a span the duration has already rejected. A span is walked once per batch reached,
/// where the per-predicate evaluation walked once per predicate reached — never more. A map the
/// shared walk cannot read costs its failed walk plus one per key the span is then asked about: at
/// most the per-predicate evaluation's walks, plus one per batch that failed. The one walk does a
/// little more per pair, comparing each map key with every key of its batch instead of one, which
/// is what a filter whose first predicate decides every span pays for the others:
/// <c>TraceQlSharedWalkProbe</c> prints that case beside the ones this is for.</para>
///
/// <para><b>More keys than one walk takes.</b> The distinct keys are numbered in order of first
/// appearance and walked <see cref="SpanAttributeBlob.MaxKeyAlternatives"/> at a time, each batch on
/// the first ask for one of its keys: a filter naming twenty keys costs a span at most three walks
/// instead of twenty, and the count never throws.</para>
///
/// <para><b>One per page, never shared.</b> The span being evaluated and the values found in it live
/// in the instance, so it is not safe for two threads at once; <see cref="TraceQLExecutor"/> builds
/// one for each page, on that page's own flow, and nothing keeps it afterwards.</para>
/// </summary>
internal sealed class SpanPredicateEvaluator
{
    private const int KeysPerWalk = SpanAttributeBlob.MaxKeyAlternatives;

    private readonly SpanPredicate _predicate;

    /// <summary>The filter over the shared walk; null when it names no attribute and the AST is all there is.</summary>
    private readonly Node? _root;

    /// <summary>The distinct keys, UTF-8, in order of first appearance. Batch <c>b</c> is <c>[b·KeysPerWalk, (b+1)·KeysPerWalk)</c>.</summary>
    private readonly byte[][] _keys = [];

    /// <summary>One slot per key: what the last walk of its batch found.</summary>
    private readonly SpanAttrValue[] _values = [];

    /// <summary>Per batch: the found-bits of its last walk, one per key of the batch.</summary>
    private readonly int[] _found = [];

    /// <summary>Per batch: the ordinal of the span its bits and slots belong to. Any other is stale.</summary>
    private readonly long[] _walkedFor = [];

    /// <summary>Per batch: the span whose shared walk of it failed. Its keys are then asked alone, each when first needed.</summary>
    private readonly long[] _aloneFor = [];

    /// <summary>Per key: the span it was last asked alone for.</summary>
    private readonly long[] _askedFor = [];

    /// <summary>
    /// What this evaluator's matches are timed against: its query's <see cref="TraceQLMatchBudget"/> —
    /// its own, or one its query's pages share. Null when the filter holds no regular expression, and
    /// nothing is timed.
    /// </summary>
    private readonly TraceQLMatchBudget? _budget;

    private ReadOnlyMemory<byte> _blob;   // the map of the span being evaluated
    private long _span;                   // that span's ordinal: 1 for the first, never reused
    private long _walks;

    /// <summary>An evaluator for one query's page, with a <see cref="TraceQLMatchBudget"/> of its own.</summary>
    public SpanPredicateEvaluator(SpanPredicate predicate) : this(predicate, share: true, budget: null) { }

    /// <summary>
    /// An evaluator whose matches are timed against <paramref name="budget"/>: the one budget of a query
    /// that runs page after page, each page with an evaluator of its own — the TraceQL stream's.
    /// </summary>
    internal SpanPredicateEvaluator(SpanPredicate predicate, TraceQLMatchBudget budget)
        : this(predicate, share: true, budget ?? throw new ArgumentNullException(nameof(budget))) { }

    private SpanPredicateEvaluator(SpanPredicate predicate, bool share, TraceQLMatchBudget? budget)
    {
        _predicate = predicate;
        _budget    = HoldsPattern(predicate) ? budget ?? new TraceQLMatchBudget() : null;
        LooksAtAttributes = MayLookAtAttributes(predicate);
        if (!share) return;

        List<byte[]>?            keys  = null;
        Dictionary<byte[], int>? slots = null;
        _root = Compile(predicate, ref keys, ref slots);
        if (keys is null) return;

        _keys       = [.. keys];
        _values     = new SpanAttrValue[_keys.Length];
        _askedFor   = new long[_keys.Length];
        int batches = (_keys.Length + KeysPerWalk - 1) / KeysPerWalk;
        _found      = new int[batches];
        _walkedFor  = new long[batches];
        _aloneFor   = new long[batches];
    }

    /// <summary>
    /// Test hook: an evaluator that shares nothing — every span goes to the AST and each attribute
    /// predicate walks the map for itself, as every page did before #94. The probe runs the same page
    /// through both, interleaved in one process, so its before and after are one machine's.
    /// </summary>
    internal static SpanPredicateEvaluator PerPredicateForTest(SpanPredicate predicate) =>
        new(predicate, share: false, budget: null);

    /// <summary>The predicate this evaluates — what the executor extracts its scan hints from.</summary>
    public SpanPredicate Predicate => _predicate;

    /// <summary>Test hook: walks of a span's map so far — one per batch reached per span, and one per key asked alone after a walk that failed.</summary>
    internal long WalksForTest => _walks;

    /// <summary>What this evaluator's matches are timed against, for a filter over columns that answers part of the same query; null for a filter with no regular expression.</summary>
    internal TraceQLMatchBudget? Budget => _budget;

    /// <summary>
    /// <see cref="SpanPredicate.Evaluate"/>'s three-valued answer for <paramref name="span"/>: true
    /// selects it, false rejects it, null is a span that cannot answer.
    /// </summary>
    /// <exception cref="TraceQLException">A regular expression ran past its clock on one of the span's
    /// values, or the query's matches ran past its <see cref="TraceQLMatchBudget"/>.</exception>
    public bool? Evaluate(SpanRecord span)
    {
        if (_budget is null) return EvaluateOne(span);

        // THE QUERY'S BUDGET, FOR THIS SPAN: every match made while answering it is timed against it.
        // One span's evaluation is synchronous, so the thread-static is this span's for its length.
        var outer = TraceQLMatchBudget.Enter(_budget);
        try     { return EvaluateOne(span); }
        finally { TraceQLMatchBudget.Leave(outer); }
    }

    private bool? EvaluateOne(SpanRecord span)
    {
        if (_root is null) return _predicate.Evaluate(span);

        // A record built from a dictionary — every fixture, the legacy migration — has no map to
        // walk, and the AST's dictionary path is the answer for it.
        var blob = span.AttributesBytes;
        if (blob.IsEmpty) return _predicate.Evaluate(span);

        _blob = blob;
        _span++;   // every batch is stale now: nothing found in the last span answers for this one
        return _root.Evaluate(span, this);
    }

    /// <summary>
    /// Whether the span's map holds slot <paramref name="slot"/>'s key with a value a predicate can
    /// read, walking the slot's batch first if this span has not had it walked — or, on a map that
    /// walk could not read, asking for this one key the first time the span needs it.
    /// </summary>
    private bool Found(int slot)
    {
        int batch = slot / KeysPerWalk;
        if (_walkedFor[batch] != _span) Walk(batch);

        int bit = 1 << (slot - batch * KeysPerWalk);
        if (_aloneFor[batch] == _span && _askedFor[slot] != _span) AskAlone(slot, batch, bit);
        return (_found[batch] & bit) != 0;
    }

    private void Walk(int batch)
    {
        int first = batch * KeysPerWalk;
        int count = Math.Min(KeysPerWalk, _keys.Length - first);

        _walks++;
        if (!SpanAttributeBlob.TryFindValues(_blob, _keys.AsSpan(first, count), _values.AsSpan(first, count), out int found))
            _aloneFor[batch] = _span;   // found stays 0: every key of the batch is asked alone, if and when it is asked

        _found[batch]     = found;
        _walkedFor[batch] = _span;
    }

    /// <summary>
    /// A MAP THE SHARED WALK COULD NOT READ TO ITS END, asked about ONE key — the first time this
    /// span needs it — exactly as that key's predicate asked it before. A torn map then answers "not
    /// found" for the key, as it does in one walk; a value that steps over cleanly but will not
    /// decode answers "not found" for its own key only, where one walk lost the whole batch to it.
    ///
    /// <para>ONE KEY AT A TIME, AND ONLY THE KEYS THE SPAN IS ASKED ABOUT (#123 review F3): asking
    /// the whole batch the moment its walk failed cost a span the shared walk plus a walk per key of
    /// the batch, where the per-predicate evaluation walked only for the predicates it reached — four
    /// walks for <c>{ .a = nil || .b = "y" || .c = "z" }</c> over a torn map, which it answers in
    /// one. Now it is at most that evaluation's walks plus the one that failed — fewer when the
    /// filter names a key twice, which is asked once.</para>
    /// </summary>
    private void AskAlone(int slot, int batch, int bit)
    {
        _askedFor[slot] = _span;
        _walks++;
        if (SpanAttributeBlob.TryFind(_blob, _keys[slot], out _values[slot])
            && _values[slot].Kind is not (SpanAttrKind.Null or SpanAttrKind.Other))
            _found[batch] |= bit;
    }

    // ── Compiling the filter ──────────────────────────────────────────────────

    /// <summary>
    /// The plan for <paramref name="p"/>, or null when nothing under it names an attribute — the
    /// caller then hands that subtree to the AST as it is.
    ///
    /// <para>BOUNDED BY NESTING, NOT BY LENGTH (#123 review F2). The parser builds a chain
    /// <c>a &amp;&amp; b &amp;&amp; c</c> left-deep, one binary node per term, and compiling it one node per
    /// call made this the deepest stack in a query: 660 KB in Debug for the 1 638 terms the 8 KB cap
    /// admits and 508 KB at tier 0, 2.4 and 2.9 times what the AST's own <c>Evaluate</c> needs for
    /// the same chain — and a stack overflow ends the process. A chain of one connective is gathered
    /// WITHOUT recursion (<see cref="Gather"/>) and compiled into one n-ary node, so this recurses
    /// once per change of connective or <c>!</c> — the parser's 64 levels of nesting at most —
    /// however many terms there are, and so does the plan when it is evaluated: both now stay inside
    /// the stack a fresh thread starts with, at 100 terms and at 1 638.
    /// <c>SharedAttributeWalkTests.A_chain_costs_no_more_stack_to_compile_or_evaluate_for_more_terms</c>
    /// holds them to it.</para>
    /// </summary>
    private static Node? Compile(SpanPredicate p, ref List<byte[]>? keys, ref Dictionary<byte[], int>? slots)
    {
        switch (p)
        {
            case AndPredicate or OrPredicate:
            {
                bool and      = p is AndPredicate;
                var  operands = Gather(p, and);
                var  plans    = new Node?[operands.Count];
                bool names    = false;
                for (int i = 0; i < plans.Length; i++)
                {
                    plans[i] = Compile(operands[i], ref keys, ref slots);   // never this connective: one level of nesting
                    names   |= plans[i] is not null;
                }
                if (!names) return null;

                // An operand that names no attribute is asked of the AST, in its place in the chain.
                var chain = new Node[plans.Length];
                for (int i = 0; i < chain.Length; i++) chain[i] = plans[i] ?? new Ast(operands[i]);
                return and ? new And(chain) : new Or(chain);
            }

            case NotPredicate not:
                return Compile(not.Inner, ref keys, ref slots) is { } inner ? new Not(inner) : null;

            case AttributePredicate attr:
                return new Compare(SlotOf(attr.KeyUtf8, ref keys, ref slots), attr.Op, attr.Value);

            case AttributePresencePredicate presence:
                return new Presence(SlotOf(presence.KeyUtf8, ref keys, ref slots), presence.Present);

            case RegexPredicate { Target: RegexTarget.Attribute } regex:
                return new RegexMatch(SlotOf(regex.KeyUtf8!, ref keys, ref slots), regex);

            default:
                // An intrinsic — duration, status, name, kind, service, the promoted HTTP status —
                // or a predicate this type does not know, which then reads what it reads its own way.
                return null;
        }
    }

    /// <summary>
    /// The operands of the chain of one connective rooted at <paramref name="chain"/>, left to right:
    /// every node of the same connective under it opened up — a left-deep chain as the parser builds
    /// one, and a group of the same connective in parentheses on either side — with an explicit
    /// stack, so a chain of any length costs one frame. Left to right is the AST's evaluation order,
    /// which is what keeps the n-ary node's short circuits exactly where the binary nodes' were.
    /// </summary>
    internal static List<SpanPredicate> Gather(SpanPredicate chain, bool and)
    {
        var operands = new List<SpanPredicate>();
        var pending  = new Stack<SpanPredicate>();
        pending.Push(chain);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case AndPredicate a when and:  pending.Push(a.Right); pending.Push(a.Left); break;
                case OrPredicate  o when !and: pending.Push(o.Right); pending.Push(o.Left); break;
                default:                       operands.Add(node); break;
            }
        }
        return operands;
    }

    /// <summary>
    /// Whether the filter may look at a span's attributes. When it does not, it can be asked of a span that has not been given
    /// them, and answers the same.
    /// </summary>
    public bool LooksAtAttributes { get; }

    /// <summary>Whether anything under the connectives does. What this type does not know says so itself (<see cref="SpanPredicate.AttributesRead"/>).</summary>
    private static bool MayLookAtAttributes(SpanPredicate predicate)
    {
        var pending = new Stack<SpanPredicate>();
        pending.Push(predicate);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case AndPredicate a: pending.Push(a.Right); pending.Push(a.Left); break;
                case OrPredicate  o: pending.Push(o.Right); pending.Push(o.Left); break;
                case NotPredicate n: pending.Push(n.Inner); break;
                case TruePredicate or DurationPredicate or StatusPredicate or KindPredicate or ServicePredicate or NamePredicate
                  or RootSpanPredicate or HttpStatusCodePredicate or HttpStatusPresencePredicate
                  or RegexPredicate { Target: RegexTarget.Name or RegexTarget.Service }: break;
                default:
                    if (node.AttributesRead is not { Utf8.Length: 0 }) return true;
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="predicate"/> holds a regular expression anywhere under its connectives —
    /// walked with an explicit stack, as <see cref="Gather"/> walks a chain, so a chain of any length
    /// costs one frame.
    /// </summary>
    private static bool HoldsPattern(SpanPredicate predicate)
    {
        var pending = new Stack<SpanPredicate>();
        pending.Push(predicate);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case RegexPredicate: return true;
                case AndPredicate a: pending.Push(a.Right); pending.Push(a.Left); break;
                case OrPredicate  o: pending.Push(o.Right); pending.Push(o.Left); break;
                case NotPredicate n: pending.Push(n.Inner); break;
            }
        }
        return false;
    }

    private static int SlotOf(byte[] keyUtf8, ref List<byte[]>? keys, ref Dictionary<byte[], int>? slots)
    {
        keys  ??= new List<byte[]>(4);
        slots ??= new Dictionary<byte[], int>(Utf8KeyComparer.Instance);
        if (!slots.TryGetValue(keyUtf8, out int slot))
        {
            slot = keys.Count;
            keys.Add(keyUtf8);
            slots.Add(keyUtf8, slot);
        }
        return slot;
    }

    /// <summary>Two keys are one when their BYTES are — what the walk compares. See the class summary.</summary>
    private sealed class Utf8KeyComparer : IEqualityComparer<byte[]>
    {
        public static readonly Utf8KeyComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] key)
        {
            var h = new HashCode();
            h.AddBytes(key);
            return h.ToHashCode();
        }
    }

    // ── The plan ──────────────────────────────────────────────────────────────

    private abstract class Node
    {
        public abstract bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk);
    }

    /// <summary>A subtree that names no attribute: the AST answers it, exactly as before.</summary>
    private sealed class Ast(SpanPredicate predicate) : Node
    {
        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk) => predicate.Evaluate(span);
    }

    /// <summary>
    /// <see cref="AndPredicate"/>'s table over a whole chain, folded left to right: the first false
    /// decides; otherwise unknown when any operand was unknown; otherwise true. That is the nested
    /// binary tables' answer for every assignment, and they stop at the same first false, so the same
    /// operands are asked — and walk the same maps.
    /// </summary>
    private sealed class And(Node[] operands) : Node
    {
        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk)
        {
            bool unknown = false;
            foreach (var operand in operands)
            {
                bool? v = operand.Evaluate(span, walk);
                if (v == false) return false;
                if (v is null) unknown = true;
            }
            return unknown ? null : true;
        }
    }

    /// <summary><see cref="OrPredicate"/>'s table over a whole chain: the mirror image — the first true decides.</summary>
    private sealed class Or(Node[] operands) : Node
    {
        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk)
        {
            bool unknown = false;
            foreach (var operand in operands)
            {
                bool? v = operand.Evaluate(span, walk);
                if (v == true) return true;
                if (v is null) unknown = true;
            }
            return unknown ? null : false;
        }
    }

    /// <summary><see cref="NotPredicate"/>'s table: unknown negates to unknown.</summary>
    private sealed class Not(Node inner) : Node
    {
        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk) => inner.Evaluate(span, walk) switch
        {
            true  => false,
            false => true,
            null  => null,
        };
    }

    /// <summary><see cref="AttributePredicate"/> over its slot: a key the walk did not find is unknown.</summary>
    private sealed class Compare(int slot, TraceQLOp op, TraceQLValue value) : Node
    {
        private readonly int          _slot  = slot;
        private readonly TraceQLOp    _op    = op;
        private readonly TraceQLValue _value = value;

        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk) =>
            walk.Found(_slot)
                ? AttributePredicate.CompareAttr(in walk._values[_slot], _op, in _value)
                : null;
    }

    /// <summary><see cref="AttributePresencePredicate"/> over its slot: always answers, never unknown.</summary>
    private sealed class Presence(int slot, bool present) : Node
    {
        private readonly int  _slot    = slot;
        private readonly bool _present = present;

        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk) => walk.Found(_slot) == _present;
    }

    /// <summary>
    /// A <see cref="RegexPredicate"/> on an attribute, over its slot: a key the walk did not find is
    /// unknown to <c>=~</c> and to <c>!~</c> alike, as it is to the predicate's own walk.
    /// </summary>
    private sealed class RegexMatch(int slot, RegexPredicate regex) : Node
    {
        private readonly int            _slot  = slot;
        private readonly RegexPredicate _regex = regex;

        public override bool? Evaluate(SpanRecord span, SpanPredicateEvaluator walk) =>
            walk.Found(_slot) ? _regex.Match(in walk._values[_slot]) : null;
    }
}
