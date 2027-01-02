using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.Unicode;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Storage;

namespace Ameto.Query.Filtering;

/// <summary>
/// The part of a filter a page of a cold segment can answer from its columns
/// (<see cref="PageRowFilter"/>): a row it rules out is never built.
///
/// <para>The filter's tree is kept as it is — and, or, not — and every leaf answers for each row
/// of the page one of three things: it holds, it does not, or the columns do not say. A leaf that
/// reads one property (<see cref="ValueTest"/>) answers for the rows whose property is one value
/// the page hands out — nothing, a bool, a number, a text — and leaves the others: a list, which
/// matches by any element; a name the event has twice; an event the page keeps whole. A leaf on
/// the level, the service, the message template, the timestamp or a trace id answers for every
/// row. A leaf on a field of the exception — its type, its message, its stack trace, the type and
/// the message of its inner one, whether there is one — answers for every row whose exception
/// reads, from the bytes the row would be built with (<see cref="ExceptionLeaf"/>). Free text
/// says only where it does NOT hold: of the rows none of whose values the columns show has a
/// term in it (<see cref="FreeTextLeaf"/>). Any other leaf — a function, an id or the timestamp
/// read as text — answers for none. The three answers combine as three-valued logic does,
/// so a <c>not</c> is exact where its operand is, and an <c>or</c> rules a row out only where
/// both sides do.</para>
///
/// <para>Every answer given is the evaluator's own (see <see cref="ValueTest"/> and the
/// <c>…Holds</c> members of <see cref="FilterEvaluator"/>), given of the value the row is built
/// with (<see cref="PageColumns.ReadProperty"/>), so a row ruled out here is a row
/// <see cref="CompiledFilter.Matches"/> would have turned down. A row left standing is built and
/// put to it as before: a read of rows trusts nothing here as a match.</para>
///
/// <para>The other answer, "it holds", is given too, by the same leaves and of the same values,
/// and a reader that wants something OF the matching rows and not the rows takes it at its word
/// (<see cref="TryBuildVouching"/>, <see cref="PageRowFilter.Judge"/>): a row every leaf it hangs
/// on answered for is a row <see cref="CompiledFilter.Matches"/> would have matched.</para>
/// </summary>
internal sealed class PageFilter : PageRowFilter
{
    private readonly Node _root;
    private readonly bool _vouches;

    private PageFilter(Node root, bool vouches)
    {
        _root    = root;
        _vouches = vouches;
    }

    /// <summary>Null when the columns can rule out no row of this filter's.</summary>
    public static PageFilter? TryBuild(FilterNode root)
    {
        // Only "does not hold" is asked of the root, so a part of the tree that can never say it
        // is not read at all.
        Node tree = Prune(Build(root), needYes: false, needNo: true);
        return tree is Unknown ? null : new PageFilter(tree, vouches: false);
    }

    /// <summary>
    /// The same reading with both answers kept: it rules out what <see cref="TryBuild"/>'s does,
    /// and it says which rows match for certain (<see cref="Judge"/>). Null when the columns can
    /// vouch for no row of this filter's — free text or a function standing where every match
    /// must pass it.
    /// </summary>
    public static PageFilter? TryBuildVouching(FilterNode root)
    {
        Node tree = Prune(Build(root), needYes: true, needNo: true);
        return tree.CanYes ? new PageFilter(tree, vouches: true) : null;
    }

    public override void Narrow(PageColumns page, Span<ulong> rows)
    {
        int words = rows.Length;
        ulong[] arena = LargeArrayPool<ulong>.Shared.Rent(2 * words * _root.Depth);
        var scan = new Scan(page, words, arena, Wanted(rows));
        try
        {
            _root.Judge(ref scan, 0);
            var no = scan.No(0);
            for (int i = 0; i < words; i++) rows[i] &= ~no[i];
        }
        finally
        {
            scan.Release();
            LargeArrayPool<ulong>.Shared.Return(arena);
        }
    }

    public override void Judge(PageColumns page, Span<ulong> rows, Span<ulong> sure)
    {
        // The tree that only rules out has lost the parts that could only vouch, and an "and"
        // with one of its sides gone would vouch for that side alone.
        if (!_vouches)
        {
            base.Judge(page, rows, sure);
            return;
        }

        int words = rows.Length;
        ulong[] arena = LargeArrayPool<ulong>.Shared.Rent(2 * words * _root.Depth);
        var scan = new Scan(page, words, arena, Wanted(rows));
        try
        {
            _root.Judge(ref scan, 0);
            Span<ulong> yes = scan.Yes(0), no = scan.No(0);
            for (int i = 0; i < words; i++)
            {
                rows[i] &= ~no[i];
                sure[i]  = yes[i];
            }
        }
        finally
        {
            scan.Release();
            LargeArrayPool<ulong>.Shared.Return(arena);
        }
    }

    private static int Wanted(ReadOnlySpan<ulong> rows)
    {
        int n = 0;
        for (int i = 0; i < rows.Length; i++) n += BitOperations.PopCount(rows[i]);
        return n;
    }

    /// <summary>
    /// Free text reads a page's texts only for a read that wants at least one row in this many of
    /// the page. Building a row costs about what reading a few hundred bytes of text does, and a
    /// page's texts are hundreds of kilobytes.
    /// </summary>
    internal const int FreeTextWantedShare = 16;

    /// <summary>
    /// Columns of text that free text read through for its terms, by any filter in this process.
    /// A DIAGNOSTIC like <see cref="TextsJudgedOneByOne"/>, for the claim that a page was NOT
    /// read: one of which a few rows were wanted, or none could be turned down.
    /// </summary>
    internal static long TextColumnsRead;

    /// <summary>
    /// Texts of property columns that free text judged one by one, by any filter in this process:
    /// what it pays for a column whose texts, taken together, do hold a term. A DIAGNOSTIC like
    /// <c>SegmentReader.RowsMaterialised</c>, for a claim the rows do not show: that a column no
    /// text of which has the term was turned down whole.
    /// </summary>
    internal static long TextsJudgedOneByOne;

    /// <summary>The codes of a nil and of every extension, one byte each: nil; ext 8, 16 and 32; fixext 1 to 16.</summary>
    private static readonly SearchValues<byte> NilOrExtension =
        SearchValues.Create([0xC0, 0xC7, 0xC8, 0xC9, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8]);

    /// <summary>
    /// Whether a value kept as its bytes may read with <c>LogEventSerializer.NullElementText</c>
    /// in it: whether an element of a list in it may be a nil, an extension, or a container
    /// the reader does not follow. A nil and an extension are each a byte of their own code
    /// in the value. A container the reader does not follow lies in
    /// <c>LogEventSerializer.MaxValueNesting</c> others, a few of which may be above the value
    /// and the rest of which each put a header of their own into its bytes: fewer bytes that
    /// could be such a header than HALF that depth, and there is no such container. "No" is
    /// exact; "yes" is a byte that may as well be a part of a text, of a number or of bytes,
    /// and costs the row a read by the evaluator.
    /// </summary>
    internal static bool MayReadAsNull(ReadOnlySpan<byte> value)
    {
        if (value.IndexOfAny(NilOrExtension) >= 0) return true;

        const int deep = LogEventSerializer.MaxValueNesting / 2;
        if (value.Length < deep) return false;

        int headers = 0;
        for (int i = 0; i < value.Length; i++)
        {
            byte b = value[i];
            // fixmap and fixarray, then array16, array32, map16, map32.
            if ((uint)(b - 0x80) < 0x20 || (uint)(b - 0xDC) < 4) headers++;
        }
        return headers >= deep;
    }

    // ── One walk of the tree over one page ─────────────────────────────────

    /// <summary>
    /// What a walk works in: for every level of the tree two sets of rows, one bit a row — the
    /// rows a node says hold and the rows it says do not — and the scratch a leaf judges text in.
    /// All of it rented for the walk; the filter itself keeps nothing.
    /// </summary>
    private ref struct Scan
    {
        public readonly PageColumns Page;
        public readonly int Rows, Words;

        /// <summary>The rows the read wants of the page: a leaf that reads much of the page may not be worth it for a few.</summary>
        public readonly int Wanted;

        private readonly ulong[] _arena;
        private char[]? _chars;
        private byte[]? _slots;

        public Scan(PageColumns page, int words, ulong[] arena, int wanted)
        {
            Wanted = wanted;
            Page   = page;
            Rows   = page.RowCount;
            Words  = words;
            _arena = arena;
            if ((long)words * 64 < Rows) throw new ArgumentException("Fewer bits than the page has rows.", nameof(words));
        }

        public readonly Span<ulong> Yes(int depth) => _arena.AsSpan(2 * depth * Words, Words);
        public readonly Span<ulong> No(int depth)  => _arena.AsSpan((2 * depth + 1) * Words, Words);

        /// <summary>
        /// The characters of a text of the page: what a reader of the event gets for these bytes,
        /// a string decoded with U+FFFD where the bytes are not UTF-8. Good until the next call.
        /// </summary>
        public ReadOnlySpan<char> Decode(ReadOnlySpan<byte> utf8)
        {
            // Never more characters than bytes, whatever the bytes are.
            if (_chars is null || _chars.Length < utf8.Length)
            {
                if (_chars is not null) LargeArrayPool<char>.Shared.Return(_chars);
                _chars = null;
                _chars = LargeArrayPool<char>.Shared.Rent(Math.Max(utf8.Length, 256));
            }
            var status = Utf8.ToUtf16(utf8, _chars, out _, out int written, replaceInvalidSequences: true);
            if (status != OperationStatus.Done) throw new InvalidOperationException($"A text of {utf8.Length} bytes did not decode: {status}.");
            return _chars.AsSpan(0, written);
        }

        /// <summary>One answer for each slot of a column of text, none given yet. Good until the next call.</summary>
        public Span<byte> SlotAnswers(int slots)
        {
            if (_slots is null || _slots.Length < slots)
            {
                if (_slots is not null) LargeArrayPool<byte>.Shared.Return(_slots);
                _slots = null;
                _slots = LargeArrayPool<byte>.Shared.Rent(Math.Max(slots, 64));
            }
            var answers = _slots.AsSpan(0, slots);
            answers.Clear();
            return answers;
        }

        public void Release()
        {
            if (_chars is not null) LargeArrayPool<char>.Shared.Return(_chars);
            if (_slots is not null) LargeArrayPool<byte>.Shared.Return(_slots);
            _chars = null;
            _slots = null;
        }
    }

    private const byte NotAsked = 0, HoldsNot = 1, Holds = 2;

    private abstract class Node
    {
        /// <summary>Whether the node can say of any row that it holds, and that it does not.</summary>
        public bool CanYes = true, CanNo = true;

        /// <summary>The levels of <see cref="Scan"/>'s sets a walk of this node needs.</summary>
        public int Depth = 1;

        /// <summary>
        /// Writes the rows this node holds for into <c>scan.Yes(depth)</c> and the rows it does
        /// not hold for into <c>scan.No(depth)</c>. A row in neither is one the columns do not
        /// answer for; no row is in both, and no bit past the last row is set.
        /// </summary>
        public abstract void Judge(ref Scan scan, int depth);
    }

    /// <summary>A part of the filter the columns say nothing about.</summary>
    private sealed class Unknown : Node
    {
        public static readonly Unknown Instance = new();
        private Unknown() => CanYes = CanNo = false;

        public override void Judge(ref Scan scan, int depth)
        {
            scan.Yes(depth).Clear();
            scan.No(depth).Clear();
        }
    }

    /// <summary>No filter at all: every row matches.</summary>
    private sealed class Everything : Node
    {
        public static readonly Everything Instance = new();
        private Everything() => CanNo = false;

        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth);
            yes.Fill(ulong.MaxValue);
            // No bit past the last row; and the words past the last row's own are zero.
            int whole = scan.Rows >> 6, rest = scan.Rows & 63;
            if (whole < yes.Length)
            {
                yes[whole] = rest == 0 ? 0 : (1UL << rest) - 1;
                yes[(whole + 1)..].Clear();
            }
            scan.No(depth).Clear();
        }
    }

    private sealed class Both : Node
    {
        public readonly Node Left, Right;

        public Both(Node left, Node right)
        {
            Left   = left;
            Right  = right;
            CanYes = left.CanYes && right.CanYes;
            CanNo  = left.CanNo || right.CanNo;
            Depth  = Math.Max(left.Depth, right.Depth + 1);
        }

        public override void Judge(ref Scan scan, int depth)
        {
            Left.Judge(ref scan, depth);
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);

            // Every row turned down already: the other side cannot bring one back.
            if (Count(no) == scan.Rows) return;

            Right.Judge(ref scan, depth + 1);
            Span<ulong> yes2 = scan.Yes(depth + 1), no2 = scan.No(depth + 1);
            for (int i = 0; i < yes.Length; i++)
            {
                yes[i] &= yes2[i];
                no[i]  |= no2[i];
            }
        }
    }

    private sealed class Either : Node
    {
        public readonly Node Left, Right;

        public Either(Node left, Node right)
        {
            Left   = left;
            Right  = right;
            CanYes = left.CanYes || right.CanYes;
            CanNo  = left.CanNo && right.CanNo;
            Depth  = Math.Max(left.Depth, right.Depth + 1);
        }

        public override void Judge(ref Scan scan, int depth)
        {
            Left.Judge(ref scan, depth);
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            if (Count(yes) == scan.Rows) return;

            Right.Judge(ref scan, depth + 1);
            Span<ulong> yes2 = scan.Yes(depth + 1), no2 = scan.No(depth + 1);
            for (int i = 0; i < yes.Length; i++)
            {
                yes[i] |= yes2[i];
                no[i]  &= no2[i];
            }
        }
    }

    private sealed class Negation : Node
    {
        public readonly Node Inner;

        public Negation(Node inner)
        {
            Inner  = inner;
            CanYes = inner.CanNo;
            CanNo  = inner.CanYes;
            Depth  = inner.Depth;
        }

        public override void Judge(ref Scan scan, int depth)
        {
            Inner.Judge(ref scan, depth);
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            for (int i = 0; i < yes.Length; i++) (yes[i], no[i]) = (no[i], yes[i]);
        }
    }

    private static int Count(ReadOnlySpan<ulong> rows)
    {
        int n = 0;
        for (int i = 0; i < rows.Length; i++) n += BitOperations.PopCount(rows[i]);
        return n;
    }

    // ── Leaves ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A predicate over the level. One answer for each of the six levels and one for every byte
    /// past them, which all read alike (see <see cref="HeaderPredicate"/>'s note on that bit):
    /// as a bare keyword no level equals such a byte, and by name every one is "Information".
    /// </summary>
    private sealed class LevelLeaf : Node
    {
        private const int Levels = 6, PastLevels = Levels;
        private readonly bool[] _holds = new bool[PastLevels + 1];

        public LevelLeaf(Func<LogLevel, bool> holds)
        {
            for (int l = 0; l <= PastLevels; l++) _holds[l] = holds((LogLevel)l);
        }

        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var levels = scan.Page.Levels;
            for (int r = 0; r < scan.Rows; r++)
            {
                // The level the row is built with: the column's number as the byte a level is.
                int level = (int)(LogLevel)levels[r];
                if (level > PastLevels) level = PastLevels;
                if (_holds[level]) yes[r >> 6] |= 1UL << (r & 63);
                else               no[r >> 6]  |= 1UL << (r & 63);
            }
        }
    }

    private sealed class TimeLeaf(TimeCompareNode node) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var ticks = scan.Page.Timestamps;
            for (int r = 0; r < scan.Rows; r++)
            {
                if (FilterEvaluator.TimeHolds(node, ticks[r])) yes[r >> 6] |= 1UL << (r & 63);
                else                                            no[r >> 6]  |= 1UL << (r & 63);
            }
        }
    }

    private sealed class TraceLeaf(TraceIdCompareNode node) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var page = scan.Page;
            for (int r = 0; r < scan.Rows; r++)
            {
                bool holds;
                if (node.IsSpan) holds = FilterEvaluator.SpanIdHolds(node, page.SpanId(r));
                else
                {
                    // An event with no trace id has zeros for one, which is what the row is built with.
                    page.TryGetTraceId(r, out ulong hi, out ulong lo);
                    holds = FilterEvaluator.TraceIdHolds(node, hi, lo);
                }
                if (holds) yes[r >> 6] |= 1UL << (r & 63);
                else       no[r >> 6]  |= 1UL << (r & 63);
            }
        }
    }

    /// <summary>
    /// A predicate over the service or the message template: a text every row has, judged once
    /// for each text the page holds. A row with no service is built with none (null), not with an
    /// empty one; a template is always a string.
    /// </summary>
    private sealed class HeaderTextLeaf(ValueTest test, bool service) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            PageText text    = service ? scan.Page.Services : scan.Page.Templates;
            var      answers = scan.SlotAnswers(text.Slots);
            for (int r = 0; r < scan.Rows; r++)
            {
                int slot = text.SlotOf(r);
                if ((uint)slot >= (uint)answers.Length) throw new InvalidDataException("A page's row names a text its column does not have.");

                byte answer = answers[slot];
                if (answer == NotAsked)
                {
                    var utf8 = text.Utf8(slot);
                    bool holds = service && utf8.IsEmpty ? test.ForNothing : test.ForText(scan.Decode(utf8));
                    answers[slot] = answer = holds ? Holds : HoldsNot;
                }
                if (answer == Holds) yes[r >> 6] |= 1UL << (r & 63);
                else                 no[r >> 6]  |= 1UL << (r & 63);
            }
        }
    }

    /// <summary>
    /// A predicate over a property of the event's map.
    ///
    /// <para>A plain name is the key the evaluator probes. A dotted one, <c>http.status</c>, the
    /// evaluator reads two ways (<see cref="FilterEvaluator.ReadProperty"/>): as a walk into the
    /// map under its first segment, and failing that as ONE key spelled with the dots, which is
    /// how every OTLP attribute arrives. The walk finds something only where the first segment
    /// holds a map or a list, and the page reports such a value as
    /// <see cref="PageValueKind.Other"/>; so wherever the first segment is anything else — not
    /// there, nil, a bool, a number, a text — the property is what the dotted key holds, and the
    /// rows where it is Other are left to the evaluator.</para>
    /// </summary>
    private sealed class PropertyLeaf(ValueTest test, byte[] key, byte[]? firstSegment) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var page = scan.Page;
            int rows = scan.Rows;

            // The rows a walk could find something in are noted in `yes` for the moment — the
            // first read's spans do not outlive the second — and taken out again as they are met.
            if (firstSegment is not null)
            {
                page.ReadProperty(firstSegment, out var heads, out _, out _);
                for (int r = 0; r < rows; r++)
                    if (heads[r] == PageValueKind.Other) yes[r >> 6] |= 1UL << (r & 63);
            }

            page.ReadProperty(key, out var kinds, out var values, out PageText text);
            Span<byte> answers = default;
            bool       asked   = false;

            for (int r = 0; r < rows; r++)
            {
                ulong bit = 1UL << (r & 63);
                if (firstSegment is not null && (yes[r >> 6] & bit) != 0)
                {
                    yes[r >> 6] &= ~bit;
                    continue;
                }

                bool holds;
                switch (kinds[r])
                {
                    case PageValueKind.Absent:
                    case PageValueKind.Nil:     holds = test.ForNothing; break;
                    case PageValueKind.False:   holds = test.ForFalse; break;
                    case PageValueKind.True:    holds = test.ForTrue; break;
                    case PageValueKind.Integer: holds = test.ForInteger(values[r]); break;
                    case PageValueKind.Double:  holds = test.ForDouble(BitConverter.Int64BitsToDouble(values[r])); break;

                    case PageValueKind.Text:
                    {
                        if (!asked)
                        {
                            answers = scan.SlotAnswers(text.Slots);
                            asked   = true;
                        }
                        long slot = values[r];
                        if ((ulong)slot >= (ulong)answers.Length) throw new InvalidDataException("A page's row names a text its column does not have.");

                        byte answer = answers[(int)slot];
                        if (answer == NotAsked)
                            answers[(int)slot] = answer = test.ForText(scan.Decode(text.Utf8((int)slot))) ? Holds : HoldsNot;
                        holds = answer == Holds;
                        break;
                    }

                    default: continue;      // Other: the columns do not say
                }

                if (holds) yes[r >> 6] |= bit;
                else       no[r >> 6]  |= bit;
            }
        }
    }

    /// <summary>
    /// A predicate over one field of the event's exception: <c>@x.type = 'System.TimeoutException'</c>,
    /// <c>contains(@x.message, 'refused')</c>, <c>has(@x)</c>.
    ///
    /// <para>The page keeps an exception as the bytes it arrived as, which are the bytes a row is
    /// built with, and the evaluator reads a field out of those (<see cref="ExceptionInfo.ReadField"/>).
    /// So does this, without the row and without the string
    /// (<see cref="ExceptionInfo.TryReadFieldUtf8"/>): a row with no exception has no payload,
    /// and so no field; a row whose field reads is judged by its text; a row whose payload does
    /// not read — on which the evaluator throws — is left to it.</para>
    /// </summary>
    private sealed class ExceptionLeaf(ValueTest test, ExceptionInfo.Field field) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var  page    = scan.Page;
            bool nothing = test.ForNothing;
            for (int r = 0; r < scan.Rows; r++)
            {
                // A payload that does not read: the row is in neither set, and the event answers.
                if (!ExceptionInfo.TryReadFieldUtf8(page.ExceptionOf(r), field, out var utf8, out bool isNull)) continue;

                if (isNull ? nothing : test.ForText(scan.Decode(utf8))) yes[r >> 6] |= 1UL << (r & 63);
                else no[r >> 6] |= 1UL << (r & 63);
            }
        }
    }

    /// <summary>
    /// A predicate over whether the event has an exception, <c>@x.exists = true</c>: the bool the
    /// evaluator reads off the payload's first bytes (<see cref="LogEvent.HasException"/>), read
    /// off the same bytes. Every row is answered for.
    /// </summary>
    private sealed class ExceptionPresenceLeaf(ValueTest test) : Node
    {
        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            var  page    = scan.Page;
            bool without = test.ForFalse, present = test.ForTrue;
            for (int r = 0; r < scan.Rows; r++)
            {
                if (ExceptionInfo.IsPresent(page.ExceptionOf(r).Span) ? present : without) yes[r >> 6] |= 1UL << (r & 63);
                else no[r >> 6] |= 1UL << (r & 63);
            }
        }
    }

    /// <summary>
    /// Bare text: every term somewhere in the event — in its message template, in its
    /// exception's type or message, or in a text among its properties, in a list or a map of them
    /// too (<c>FilterEvaluator</c>'s free text).
    ///
    /// <para>The columns say where a term is NOT. The template is a column, and a text of the
    /// properties is in a column of bytes: a column of text, or — a text inside a list, or inside
    /// a map deeper than a page pulls apart — between the other bytes of a value kept as it
    /// arrived, where MessagePack has it as the bytes it is. The exception is kept as the bytes
    /// a row is built with, and its type and message are searched in them by the evaluator's own
    /// search (<see cref="ExceptionInfo.RootTextContains"/>); bytes that do not read, on which
    /// the evaluator throws, may hold any term. Only the rows that have one are visited
    /// (<see cref="PageColumns.MarkRowsWithException"/>): of most pages that is few, or none.
    /// What no column shows — a row kept whole — is on rows the page can name
    /// (<see cref="PageColumns.MarkRowsKeptWhole"/>). So a row that is not one of those, whose
    /// template does not hold the term, whose exception does not, and none of whose values
    /// does, cannot hold it; and a row that lacks ONE term is not a match.
    /// Every other row is left to the evaluator, and no row is vouched for: a column may hold
    /// what the event does not show to free text — the value a later one of the same name
    /// replaces, a key or a number that reads as the term among the bytes of a list.</para>
    ///
    /// <para>A column is asked as a whole first: its values taken together, decoded once, do not
    /// hold the term — then none of them does, and no slot is judged. That is exact for a term
    /// without U+FFFD: bytes that are not UTF-8 decode to that character, alone or with their
    /// neighbours, so a term that has none of it matches only inside one text's well-formed
    /// bytes, which decode alike wherever they stand — after another value, or after the bytes
    /// MessagePack puts before a text. A term that HAS it is put to every slot of a column of
    /// text; of a value kept as its bytes nothing can be said for such a term, and every row
    /// that has one may hold it.</para>
    ///
    /// <para>ONE TEXT IS IN NO BYTE OF A VALUE: the reader's own. An element of a list that is a
    /// nil, an extension or a container nested past what the reader follows reads as the text
    /// <c>&lt;null&gt;</c> (<c>LogEventSerializer.NullElementText</c>), and free text finds a term
    /// in it as in any other. So for a term that text holds, a value kept as its bytes is asked
    /// one thing more — whether it could have such an element (<see cref="MayReadAsNull"/>) —
    /// and a row that has one that could is left to the evaluator.</para>
    ///
    /// <para>All of that reads every text of the page, which is not worth a few rows: of a page
    /// the read wants less than one row in <see cref="FreeTextWantedShare"/> of — the rows an
    /// index named, the edge of a window — nothing is said, and those rows are built as before.</para>
    /// </summary>
    private sealed class FreeTextLeaf : Node
    {
        private readonly string[] _terms;
        private readonly bool[]   _together;   // the term may be looked for in a column's texts taken together
        private readonly bool[]   _rendered;   // the term is in the text the reader gives an element it does not read

        public FreeTextLeaf(string[] terms)
        {
            _terms    = terms;
            _together = new bool[terms.Length];
            _rendered = new bool[terms.Length];
            for (int t = 0; t < terms.Length; t++)
            {
                _together[t] = !terms[t].Contains('\uFFFD');
                _rendered[t] = FilterEvaluator.TermIn(LogEventSerializer.NullElementText, terms[t]);
            }
            CanYes = false;
        }

        public override void Judge(ref Scan scan, int depth)
        {
            Span<ulong> yes = scan.Yes(depth), no = scan.No(depth);
            yes.Clear();
            no.Clear();

            int n = _terms.Length;
            if (n == 0) return;
            if ((long)scan.Wanted * FreeTextWantedShare < scan.Rows) return;

            var page  = scan.Page;
            int rows  = scan.Rows, words = scan.Words;

            // For each term the rows that MAY hold it, and before them the rows kept whole, which
            // no column shows and which may hold any.
            ulong[] sets = LargeArrayPool<ulong>.Shared.Rent((n + 1) * words);
            bool[]  hits = LargeArrayPool<bool>.Shared.Rent(n);
            try
            {
                Span<ulong> unread = sets.AsSpan(n * words, words);
                unread.Clear();
                page.MarkRowsKeptWhole(unread);
                for (int t = 0; t < n; t++) unread.CopyTo(sets.AsSpan(t * words, words));

                // The exception: its type and its message, searched in the bytes the row would be
                // built with — of the rows that have one, which the page names where it named the
                // rows kept whole, every term having those by now.
                Span<ulong> with = unread;
                with.Clear();
                page.MarkRowsWithException(with);
                for (int w = 0; w < words; w++)
                {
                    for (ulong left = with[w]; left != 0; left &= left - 1)
                    {
                        ulong bit   = left & (0UL - left);
                        var payload = page.ExceptionOf((w << 6) + BitOperations.TrailingZeroCount(left));
                        for (int t = 0; t < n; t++)
                        {
                            if (ExceptionInfo.TryRootTextContains(payload, _terms[t], out bool holds) && !holds) continue;
                            sets[t * words + w] |= bit;
                        }
                    }
                }

                // The template: a text every row has, judged once for each the page holds.
                PageText templates = page.Templates;
                for (int t = 0; t < n; t++)
                {
                    Span<ulong> may     = sets.AsSpan(t * words, words);
                    var         answers = scan.SlotAnswers(templates.Slots);
                    for (int r = 0; r < rows; r++)
                    {
                        int slot = templates.SlotOf(r);
                        if ((uint)slot >= (uint)answers.Length) throw new InvalidDataException("A page's row names a text its column does not have.");

                        byte answer = answers[slot];
                        if (answer == NotAsked)
                            answers[slot] = answer = FilterEvaluator.TermIn(scan.Decode(templates.Utf8(slot)), _terms[t]) ? Holds : HoldsNot;
                        if (answer == Holds) may[r >> 6] |= 1UL << (r & 63);
                    }
                }

                // The values of the properties, a column of bytes at a time.
                int columns = page.PropertyColumnCount;
                for (int c = 0; c < columns; c++)
                {
                    if (!page.TryGetBytesColumn(c, out PageText text, out bool raw)) continue;

                    Interlocked.Increment(ref TextColumnsRead);
                    bool any      = false;
                    var  together = scan.Decode(text.AllUtf8);
                    for (int t = 0; t < n; t++)
                        any |= hits[t] = !_together[t] || (raw && _rendered[t]) || FilterEvaluator.TermIn(together, _terms[t]);
                    if (!any) continue;

                    int slots = text.Slots;
                    for (int t = 0; t < n; t++)
                    {
                        if (!hits[t]) continue;

                        var  marks = scan.SlotAnswers(slots);
                        bool found = false;
                        if (raw && !_together[t])
                        {
                            // Bytes that are not UTF-8 at the end of a text decode with the bytes
                            // after it: which value has U+FFFD in a text, its bytes do not say.
                            marks.Fill(Holds);
                            found = slots > 0;
                        }
                        else
                        {
                            Interlocked.Add(ref TextsJudgedOneByOne, slots);
                            bool rendered = raw && _rendered[t];
                            for (int s = 0; s < slots; s++)
                            {
                                var value = text.Utf8(s);
                                if (!(rendered && MayReadAsNull(value)) && !FilterEvaluator.TermIn(scan.Decode(value), _terms[t])) continue;
                                marks[s] = Holds;
                                found    = true;
                            }
                        }
                        if (found) page.MarkRowsHolding(c, marks, sets.AsSpan(t * words, words));
                    }
                }

                // A row is turned down where one term is nowhere it could be.
                for (int t = 0; t < n; t++)
                {
                    Span<ulong> may = sets.AsSpan(t * words, words);
                    for (int i = 0; i < words; i++) no[i] |= ~may[i];
                }

                // No bit past the last row.
                int whole = rows >> 6, rest = rows & 63;
                if (whole < words)
                {
                    no[whole] &= rest == 0 ? 0 : (1UL << rest) - 1;
                    no[(whole + 1)..].Clear();
                }
            }
            finally
            {
                LargeArrayPool<ulong>.Shared.Return(sets);
                LargeArrayPool<bool>.Shared.Return(hits);
            }
        }
    }

    // ── Construction ────────────────────────────────────────────────────────

    /// <summary>Longest dotted name read as one key; the evaluator's own ceiling (<c>ReadFlatKey</c>).</summary>
    private const int MaxFlatKeyChars = 512;

    private static Node Build(FilterNode node)
    {
        switch (node)
        {
            case AndNode and:               return new Both(Build(and.Left), Build(and.Right));
            case OrNode or:                 return new Either(Build(or.Left), Build(or.Right));
            case NotNode not:               return new Negation(Build(not.Operand));
            case MatchAllNode:              return Everything.Instance;
            case LevelNode keyword:         return new LevelLeaf(level => level == keyword.Level);
            case TimeCompareNode time:      return new TimeLeaf(time);
            case TraceIdCompareNode trace:  return new TraceLeaf(trace);
            case FreeTextNode text:         return new FreeTextLeaf(text.Terms);
        }

        if (ValueTest.TryBuild(node, out string property) is not { } test) return Unknown.Instance;

        if (BuiltinFields.TryResolve(property, out var field))
        {
            return field switch
            {
                // The level by name: what the evaluator compares is the name ToSeqString gives.
                BuiltinField.Level           => new LevelLeaf(level => FilterEvaluator.HoldsFor(node, level.ToSeqString())),
                BuiltinField.ServiceName     => new HeaderTextLeaf(test, service: true),
                BuiltinField.MessageTemplate => new HeaderTextLeaf(test, service: false),

                BuiltinField.ExceptionType         => new ExceptionLeaf(test, ExceptionInfo.Field.Type),
                BuiltinField.ExceptionMessage      => new ExceptionLeaf(test, ExceptionInfo.Field.Message),
                BuiltinField.ExceptionStack        => new ExceptionLeaf(test, ExceptionInfo.Field.StackTrace),
                BuiltinField.InnerExceptionType    => new ExceptionLeaf(test, ExceptionInfo.Field.InnerType),
                BuiltinField.InnerExceptionMessage => new ExceptionLeaf(test, ExceptionInfo.Field.InnerMessage),
                BuiltinField.ExceptionExists       => new ExceptionPresenceLeaf(test),

                // The ids as text, the timestamp as text: built with the row.
                _                            => Unknown.Instance,
            };
        }

        return TryNameColumn(property, out byte[]? key, out byte[]? firstSegment)
            ? new PropertyLeaf(test, key, firstSegment)
            : Unknown.Instance;
    }

    /// <summary>
    /// The key a page keeps a property of the event's map under, for a name that is not one of
    /// the built-in fields; false for a name the columns cannot be asked by.
    ///
    /// <para>A plain name is the key the evaluator probes. A dotted one, <c>http.status</c>, it
    /// reads two ways (<see cref="FilterEvaluator.ReadProperty"/>): as a walk into the map under
    /// its first segment, and failing that as ONE key spelled with the dots, which is how every
    /// OTLP attribute arrives. The walk finds something only where the first segment holds a map
    /// or a list, and a page reports such a value as <see cref="PageValueKind.Other"/>; so
    /// wherever <paramref name="firstSegment"/> is anything else — not there, nil, a bool, a
    /// number, a text — the property is what <paramref name="key"/> holds, and the rows where it
    /// is Other are the evaluator's (<see cref="ReadColumn"/>).</para>
    /// </summary>
    internal static bool TryNameColumn(
        string property,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? key,
        out byte[]? firstSegment)
    {
        key          = null;
        firstSegment = null;

        // A position in a list, Tags[0], is a walk and nothing else.
        if (property.Contains(PropertyPath.IndexMarker)) return false;

        int dot = property.IndexOf(PropertyPath.Separator);
        if (dot < 0) return TryEncode(property, out key);

        if (property.Length > MaxFlatKeyChars || !PropertyPath.MayBeFlatKey(property)) return false;
        string flat = property.Replace(PropertyPath.Separator, '.');
        return TryEncode(flat, out key) && TryEncode(property[..dot], out firstSegment);
    }

    /// <summary>
    /// What every row of <paramref name="page"/> holds under a property named by
    /// <see cref="TryNameColumn"/>, into the caller's spans, one entry a row: as
    /// <see cref="PageColumns.ReadProperty(ReadOnlySpan{byte}, Span{PageValueKind}, Span{long}, out PageText)"/>
    /// gives it, with the rows a walk into the first segment could find something in made
    /// <see cref="PageValueKind.Other"/> — the rows the dotted key does not speak for.
    /// </summary>
    internal static void ReadColumn(
        PageColumns page, byte[] key, byte[]? firstSegment, Span<PageValueKind> kinds, Span<long> values, out PageText text)
    {
        page.ReadProperty(key, kinds, values, out text);
        if (firstSegment is null) return;

        page.ReadProperty(firstSegment, out var heads, out _, out _);
        for (int r = 0; r < heads.Length; r++)
            if (heads[r] == PageValueKind.Other) kinds[r] = PageValueKind.Other;
    }

    /// <summary>
    /// The name as the bytes a page keeps it in. A name that is not well-formed UTF-16 has no such
    /// bytes, and is left to the evaluator rather than encoded with a replacement character that a
    /// stored name could equal.
    /// </summary>
    private static bool TryEncode(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? utf8)
    {
        try
        {
            utf8 = Strict.GetBytes(name);
            return true;
        }
        catch (EncoderFallbackException)
        {
            utf8 = null;
            return false;
        }
    }

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The tree without the parts that cannot give what is asked of them: of the root only "does
    /// not hold" is (<paramref name="needNo"/>), under a <c>not</c> the two swap, and a subtree
    /// that can never give the one asked for is not read at all — so <c>Elapsed &gt; 5 and
    /// (Path = '/a' or "free text")</c> reads one column of a page and not two.
    /// </summary>
    private static Node Prune(Node node, bool needYes, bool needNo)
    {
        if (!(needYes && node.CanYes) && !(needNo && node.CanNo)) return Unknown.Instance;

        switch (node)
        {
            case Negation not:
            {
                Node inner = Prune(not.Inner, needYes: needNo, needNo: needYes);
                return inner is Unknown ? inner : new Negation(inner);
            }

            case Both both:
            {
                Node left = Prune(both.Left, needYes, needNo), right = Prune(both.Right, needYes, needNo);
                if (left is Unknown && right is Unknown) return Unknown.Instance;
                // With one side silent an "and" holds for no row it can name, and fails where the
                // other side fails: when only failing is asked, the other side is the whole of it.
                if (!needYes && left is Unknown)  return right;
                if (!needYes && right is Unknown) return left;
                return new Both(left, right);
            }

            case Either either:
            {
                Node left = Prune(either.Left, needYes, needNo), right = Prune(either.Right, needYes, needNo);
                if (left is Unknown && right is Unknown) return Unknown.Instance;
                if (!needNo && left is Unknown)  return right;
                if (!needNo && right is Unknown) return left;
                return new Either(left, right);
            }

            default:
                return node;
        }
    }
}
