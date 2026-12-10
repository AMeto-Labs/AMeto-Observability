namespace Ameto.Tracing.TraceQL;

/// <summary>
/// THE SERVICES A TRACEQL FILTER CAN SELECT A SPAN OF (Д1): a span scan reads those and no others —
/// a segment without one of them is not opened, a block without one is not unpacked, a row of another
/// service is stepped over before anything of it is decoded, and none of them counts to the scan's
/// budget. Either a finite set — "only these" — or the complement of one — "all but these";
/// <see cref="StringComparer.OrdinalIgnoreCase"/>, as <see cref="ServicePredicate"/> compares.
///
/// <para><b>Three sets per node, because TraceQL has three values.</b> For each node of the filter and a
/// span's service: <c>T</c> — the services where the node is always TRUE; <c>F</c> — where it is never
/// TRUE (false, or unknown); <c>AF</c> — where it is always FALSE, which <c>!</c> needs: <c>!A</c> is TRUE
/// only where <c>A</c> is FALSE, never where it is unknown.</para>
/// <list type="table">
/// <item><term><c>service = X</c></term><description>T {X}, F ¬{X}, AF ¬{X}</description></item>
/// <item><term><c>service != X</c></term><description>T ¬{X}, F {X}, AF {X}</description></item>
/// <item><term>any other leaf</term><description>∅, ∅, ∅ — it says nothing of the service</description></item>
/// <item><term><c>A &amp;&amp; B</c></term><description>T(A)∩T(B), F(A)∪F(B), AF(A)∪AF(B)</description></item>
/// <item><term><c>A || B</c></term><description>T(A)∪T(B), F(A)∩F(B), AF(A)∩AF(B)</description></item>
/// <item><term><c>!A</c></term><description>AF(A), T(A), T(A)</description></item>
/// </list>
/// <para>The scope is the complement of <c>F</c> of the whole filter: where it is <c>¬S</c>, only the
/// services <c>S</c> are read; where it is a finite <c>E</c>, the services <c>E</c> are not. A pattern on the
/// service (<c>=~</c>) gives no set: what it matches is not a list of names.</para>
///
/// <para><b>Linear in the filter.</b> Each node is visited once, for the one set its parent asks of it;
/// a chain of one connective is gathered without recursion, as the evaluator gathers it, and folded into
/// its largest operand — the union of a thousand <c>service =</c> copies each name about once, not a
/// thousand times.</para>
/// </summary>
internal sealed class SpanServiceScope
{
    /// <summary>Every service: the filter says nothing of the service, and every span is read.</summary>
    public static readonly SpanServiceScope Any = new(null, except: true);

    private readonly HashSet<string>? _names;   // null: empty
    private readonly bool             _except;  // true: every service but _names
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    private SpanServiceScope(HashSet<string>? names, bool except)
    {
        _names  = names is { Count: > 0 } ? names : null;
        _except = except;
        if (_names is not null) _lookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>True when every service is read — no set at all.</summary>
    public bool IsAny => _except && _names is null;

    /// <summary>True when no service can be selected: the scan reads nothing.</summary>
    public bool IsNone => !_except && _names is null;

    /// <summary>The only services read, or null when the scope is "all but" a set.</summary>
    public IReadOnlySet<string>? Only => _except ? null : (IReadOnlySet<string>?)_names ?? EmptyNames;

    /// <summary>The services not read, or null when the scope is "only" a set.</summary>
    public IReadOnlySet<string>? Except => _except ? (IReadOnlySet<string>?)_names ?? EmptyNames : null;

    private static readonly HashSet<string> EmptyNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a span of <paramref name="service"/> can be selected.</summary>
    public bool Admits(string service) => _names is null ? _except : _names.Contains(service) != _except;

    /// <summary>The same, for a service's text — a row's, decoded on the stack: nothing is allocated.</summary>
    public bool Admits(ReadOnlySpan<char> service) => _names is null ? _except : _lookup.Contains(service) != _except;

    /// <summary>Whether any of <paramref name="services"/> — a segment's, as its index lists them — can be selected.</summary>
    public bool AdmitsAny(string[] services)
    {
        foreach (var s in services)
            if (Admits(s)) return true;
        return false;
    }

    /// <summary>The scope of <paramref name="predicate"/>.</summary>
    public static SpanServiceScope Of(SpanPredicate predicate) => Of(predicate, out _);

    /// <summary>
    /// The scope of <paramref name="predicate"/>, and how many names the set operations moved or looked
    /// up on the way — what a test holds to the filter's size.
    /// </summary>
    internal static SpanServiceScope Of(SpanPredicate predicate, out long elementOps)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var work = new Work();
        var never = work.Compute(predicate, Column.F);
        elementOps = work.Ops;
        // F is where the filter is never TRUE: the scope is its complement.
        return never.Co ? new SpanServiceScope(never.Names, except: false)
                        : new SpanServiceScope(never.Names, except: true);
    }

    // ── The sets ──────────────────────────────────────────────────────────────

    private enum Column : byte { T, F, AF }

    /// <summary>A finite set of names (<see cref="Co"/> false) or its complement (true); null names — empty.</summary>
    private readonly record struct NameSet(HashSet<string>? Names, bool Co)
    {
        public int Count => Names?.Count ?? 0;
        public static NameSet Empty => new(null, false);
        public static NameSet All   => new(null, true);
        public static NameSet Of(string name, bool co) => new(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, co);
    }

    private sealed class Work
    {
        public long Ops;

        public NameSet Compute(SpanPredicate p, Column column)
        {
            switch (p)
            {
                case AndPredicate:
                case OrPredicate:
                {
                    bool and      = p is AndPredicate;
                    var operands  = Gather(p, and);
                    // Under && : T meets, F and AF join; under || the other way round.
                    bool meet = and ? column == Column.T : column != Column.T;
                    NameSet acc = Compute(operands[0], column);
                    for (int i = 1; i < operands.Count; i++)
                    {
                        var next = Compute(operands[i], column);
                        acc = meet ? Intersect(acc, next) : Union(acc, next);
                    }
                    return acc;
                }

                case NotPredicate not:
                    return Compute(not.Inner, column switch
                    {
                        Column.T => Column.AF,
                        _        => Column.T,   // F(!A) = AF(!A) = T(A)
                    });

                case ServicePredicate svc when svc.Op is TraceQLOp.Eq:
                    Ops++;
                    return column == Column.T ? NameSet.Of(svc.Value, co: false) : NameSet.Of(svc.Value, co: true);

                case ServicePredicate svc when svc.Op is TraceQLOp.Neq:
                    Ops++;
                    return column == Column.T ? NameSet.Of(svc.Value, co: true) : NameSet.Of(svc.Value, co: false);

                // Any other comparison of the service answers false for every span (ServicePredicate).
                case ServicePredicate:
                    return column == Column.T ? NameSet.Empty : NameSet.All;

                case TruePredicate:
                    return column == Column.T ? NameSet.All : NameSet.Empty;

                default:
                    return NameSet.Empty;
            }
        }

        /// <summary>A chain of one connective, its operands left to right — without recursion, so a long chain costs no stack.</summary>
        private static List<SpanPredicate> Gather(SpanPredicate chain, bool and)
        {
            var operands = new List<SpanPredicate>();
            var pending  = new Stack<SpanPredicate>();
            pending.Push(chain);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                switch (node)
                {
                    case AndPredicate a when and: pending.Push(a.Right); pending.Push(a.Left); break;
                    case OrPredicate o when !and: pending.Push(o.Right); pending.Push(o.Left); break;
                    default:                      operands.Add(node);                         break;
                }
            }
            return operands;
        }

        private NameSet Union(NameSet a, NameSet b)
        {
            if (!a.Co && !b.Co) return new(Join(a.Names, b.Names), false);         // A ∪ B
            if (a.Co && b.Co)   return new(Meet(a.Names, b.Names), true);          // ¬A ∪ ¬B = ¬(A ∩ B)
            return a.Co ? new(Minus(a.Names, b.Names), true)                       // ¬A ∪ B = ¬(A \ B)
                        : new(Minus(b.Names, a.Names), true);
        }

        private NameSet Intersect(NameSet a, NameSet b)
        {
            if (!a.Co && !b.Co) return new(Meet(a.Names, b.Names), false);         // A ∩ B
            if (a.Co && b.Co)   return new(Join(a.Names, b.Names), true);          // ¬A ∩ ¬B = ¬(A ∪ B)
            return a.Co ? new(Minus(b.Names, a.Names), false)                      // ¬A ∩ B = B \ A
                        : new(Minus(a.Names, b.Names), false);
        }

        /// <summary>A ∪ B, into the larger: each name of the smaller is moved once.</summary>
        private HashSet<string>? Join(HashSet<string>? a, HashSet<string>? b)
        {
            if (a is null) return b;
            if (b is null) return a;
            var (large, small) = a.Count >= b.Count ? (a, b) : (b, a);
            Ops += small.Count;
            foreach (var s in small) large.Add(s);
            return large;
        }

        /// <summary>A ∩ B, in the smaller: each of its names is looked up once in the larger.</summary>
        private HashSet<string>? Meet(HashSet<string>? a, HashSet<string>? b)
        {
            if (a is null || b is null) return null;
            var (large, small) = a.Count >= b.Count ? (a, b) : (b, a);
            Ops += small.Count;
            small.IntersectWith(large);
            return small;
        }

        /// <summary>A \ B, in A: the smaller side is walked.</summary>
        private HashSet<string>? Minus(HashSet<string>? a, HashSet<string>? b)
        {
            if (a is null || b is null) return a;
            if (b.Count <= a.Count)
            {
                Ops += b.Count;
                a.ExceptWith(b);
            }
            else
            {
                Ops += a.Count;
                a.RemoveWhere(b.Contains);
            }
            return a;
        }
    }
}
