using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;

namespace Ameto.Indexing.Tests;

/// <summary>
/// A question to a page index as a TREE (<see cref="PageIndexQuestion.Maker"/>): a page is left
/// when it may meet every part of an <c>and</c> and one branch or another of an <c>or</c>, and a
/// part nothing can be asked about is left out of an <c>and</c> and takes an <c>or</c> with it.
///
/// <para>Eight pages, each with a user and a status of its own and a few things besides. What a
/// leaf alone leaves is asked first, and a tree is then held to what its leaves leave, put
/// together as sets: a page's filters answer for a hash the same whatever asks.</para>
/// </summary>
public sealed class PageIndexQuestionTreeTests
{
    private const int PageCount = 8;

    private static readonly string[] Users = ["alice", "bob", "carol", "dave", "erin", "frank", "grace", "heidi"];

    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.MapBytes(fields);

    private static readonly byte[] Section = BuildSection();

    private static byte[] BuildSection()
    {
        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null);
        uint ordinal = 0;
        for (int p = 0; p < PageCount; p++)
        {
            var fields = new List<(string, object?)>
            {
                ("User", Users[p]),
                ("Status", p % 2 == 0 ? 200 : 404),
                ("Path", $"/api/orders/{p}{p}{p}{p}{p}/items"),
            };
            if (p == 2) fields.Add(("Note", "a needle in the haystack"));
            if (p == 5) fields.Add(("Note", "only a needle here"));
            // A map: the name is one of the event's own keys, and nothing is filed under it.
            if (p == 6) fields.Add(("Order", Props(("Total", 15))));

            string template = p < 4 ? "request handled" : p == 7 ? "cache miss for {Path}" : "Settlement FAILED for {Order}";
            var    level    = p == 3 ? LogLevel.Error : p == 4 ? LogLevel.Warning : LogLevel.Information;
            var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, level, 0, 0, 0,
                                         template, p == 1 ? "Billing" : null, Props([.. fields]), default);
            builder.Add(ordinal++, in ev);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    private delegate PageIndexQuestion.Demand? Asking(PageIndexQuestion.Maker maker);

    private static readonly int[] EveryPage = [.. Enumerable.Range(0, PageCount)];

    /// <summary>The pages a tree leaves; every page when it asks nothing.</summary>
    private static int[] Pages(Asking ask) => Pages(ask, out _);

    private static int[] Pages(Asking ask, out PageIndexQuestion question)
    {
        Assert.True(PageIndexSection.TryOpen(Section, PageCount, out var index));
        var maker = new PageIndexQuestion.Maker(index.Shape);
        question  = maker.Ask(ask(maker));

        // A question that asks nothing is put to the section like any other, and leaves every page.
        var bits = new ulong[1];
        int left = index.Narrow(question, bits);
        if (question.AsksNothing) Assert.Equal(PageCount, left);
        var held = new List<int>();
        for (int p = 0; p < 64; p++)
            if ((bits[0] & (1UL << p)) != 0) held.Add(p);
        Assert.Equal(left, held.Count);
        Assert.All(held, static p => Assert.InRange(p, 0, PageCount - 1));
        return [.. held];
    }

    private static PageIndexQuestion.Demand? User(PageIndexQuestion.Maker m, params object?[] names) => m.Equal("User", names, ["User"]);
    private static PageIndexQuestion.Demand? Status(PageIndexQuestion.Maker m, params object?[] codes) => m.Equal("Status", codes, ["Status"]);

    // ── One of several values ─────────────────────────────────────────────────

    [Fact]
    public void One_of_several_values_leaves_the_pages_that_hold_any_of_them()
    {
        Assert.Equal([0], Pages(static m => User(m, "alice")));
        Assert.Equal([0, 2, 7], Pages(static m => User(m, "alice", "carol", "HEIDI")));
        Assert.Equal([1], Pages(static m => User(m, "nobody", "bob", "nobody-else")));
        Assert.Empty(Pages(static m => User(m, "nobody", "nobody-else")));
        Assert.Equal([0, 2, 4, 6], Pages(static m => Status(m, 200L, 500L)));
        Assert.Equal(EveryPage, Pages(static m => Status(m, 200L, "404")));
    }

    [Fact]
    public void One_of_several_templates_leaves_the_pages_of_any_of_them()
    {
        Assert.Equal([7], Pages(static m => m.Template(["cache miss for {Path}"])));
        Assert.Equal([0, 1, 2, 3, 7], Pages(static m => m.Template(["cache miss for {Path}", "REQUEST HANDLED"])));
        Assert.Empty(Pages(static m => m.Template(["no such template", "nor this"])));
    }

    [Fact]
    public void One_of_several_levels_leaves_the_pages_of_any_of_them()
    {
        Assert.Equal([3, 4], Pages(static m => m.Equal([(ClefFields.Level, "Error"), (ClefFields.Level, "Warning")])));
        Assert.Empty(Pages(static m => m.Equal([(ClefFields.Level, "Fatal"), (ClefFields.Level, "Debug")])));
    }

    // ── One branch or another ──────────────────────────────────────────────────

    [Fact]
    public void An_or_leaves_the_pages_either_branch_leaves()
    {
        Assert.Equal([0, 3], Pages(static m => m.Any([User(m, "alice"), User(m, "dave")])));
        Assert.Equal([1, 2, 3, 5, 7], Pages(static m => m.Any([User(m, "carol"), Status(m, 404L)])));
        Assert.Equal([4], Pages(static m => m.Any([User(m, "nobody"), User(m, "erin")])));
        Assert.Empty(Pages(static m => m.Any([User(m, "nobody"), Status(m, 500L)])));
    }

    [Fact]
    public void An_or_of_texts_and_values_leaves_the_pages_of_either()
    {
        Assert.Equal([2, 5], Pages(static m => m.Text(["needle"])));
        Assert.Equal([2], Pages(static m => m.Text(["haystack"])));
        Assert.Equal([0, 2, 5], Pages(static m => m.Any([m.Text(["needle"]), User(m, "alice")])));
        Assert.Equal([2, 3], Pages(static m => m.Any([m.Text(["haystack"]), m.Text(["orders/33333"])])));
        Assert.Empty(Pages(static m => m.Any([m.Text(["no-such-text"]), User(m, "nobody")])));
    }

    [Fact]
    public void An_or_with_a_branch_that_asks_nothing_asks_nothing()
    {
        Assert.Equal(EveryPage, Pages(static m => m.Any([User(m, "alice"), null]), out var first));
        Assert.True(first.AsksNothing);
        Assert.Equal(EveryPage, Pages(static m => m.Any([null, User(m, "alice")]), out var last));
        Assert.True(last.AsksNothing);

        // A text too short to have a trigram is such a branch; so is an or of nothing.
        Assert.True(Ask(static m => m.Any([User(m, "alice"), m.Text(["ab"])])).AsksNothing);
        Assert.True(Ask(static m => m.Any([])).AsksNothing);
        Assert.True(Ask(static m => m.Any([m.Any([User(m, "alice"), null]), User(m, "bob")])).AsksNothing);
    }

    private static PageIndexQuestion Ask(Asking ask)
    {
        Pages(ask, out var question);
        return question;
    }

    // ── And with or ───────────────────────────────────────────────────────────

    [Fact]
    public void The_parts_of_an_and_must_be_met_by_one_page()
    {
        Assert.Equal([2], Pages(static m => m.All([User(m, "carol"), Status(m, 200L)])));
        Assert.Empty(Pages(static m => m.All([User(m, "carol"), Status(m, 404L)])));
        Assert.Equal([2], Pages(static m => m.All([m.Text(["needle"]), m.Text(["haystack"])])));
        Assert.Empty(Pages(static m => m.All([m.Text(["haystack"]), m.Text(["only a needle"])])));
        Assert.Equal([5], Pages(static m => m.All([m.Text(["needle"]), Status(m, 404L), m.Text(["only"])])));
    }

    [Fact]
    public void An_and_goes_on_without_a_part_that_asks_nothing()
    {
        Assert.Equal([2], Pages(static m => m.All([null, User(m, "carol"), null])));
        Assert.Equal([2], Pages(static m => m.All([User(m, "carol"), m.Any([User(m, "alice"), null])])));
        Assert.Equal([2], Pages(static m => m.All([User(m, "carol"), m.Text(["ab"])])));
        Assert.True(Ask(static m => m.All([null, null])).AsksNothing);
        Assert.True(Ask(static m => m.All([])).AsksNothing);
        Assert.True(Ask(static m => m.All([m.Any([User(m, "alice"), null])])).AsksNothing);
    }

    [Fact]
    public void An_and_under_an_or_is_one_branch_and_an_or_under_an_and_one_part()
    {
        // alice has 200, not 404; bob has 404: the first branch leaves no page, the second its own.
        Assert.Equal([6], Pages(static m => m.Any([m.All([User(m, "alice"), Status(m, 404L)]), User(m, "grace")])));
        Assert.Equal([0, 6], Pages(static m => m.Any([m.All([User(m, "alice"), Status(m, 200L)]), User(m, "grace")])));
        Assert.Equal([0], Pages(static m => m.All([Status(m, 200L), m.Any([User(m, "alice"), User(m, "bob")])])));
        Assert.Equal([0, 5], Pages(static m => m.All([
            m.Any([User(m, "alice"), m.Text(["only a needle"])]),
            m.Any([Status(m, 200L), User(m, "frank")])])));
        Assert.Empty(Pages(static m => m.All([
            m.Any([User(m, "alice"), User(m, "carol")]),
            m.Any([Status(m, 404L), m.Text(["11111"])])])));
    }

    // ── What the group's own lists settle ───────────────────────────────────────

    [Fact]
    public void A_property_no_row_of_the_group_has_leaves_no_page_for_its_equality_alone()
    {
        Asking ghost = static m => m.Equal("Ghost", ["x"], ["Ghost"]);
        Assert.Empty(Pages(ghost));
        Assert.Empty(Pages(static m => m.All([User(m, "alice"), m.Equal("Ghost", ["x"], ["Ghost"])])));

        // Under an or the other branch is still to be met — by its own pages, not by every page.
        Assert.Equal([1], Pages(static m => m.Any([m.Equal("Ghost", ["x"], ["Ghost"]), User(m, "bob")])));
        Assert.Equal([1], Pages(static m => m.Any([User(m, "bob"), m.Equal("Ghost", ["x"], ["Ghost"])])));
        Assert.Empty(Pages(static m => m.Any([m.Equal("Ghost", ["x"], ["Ghost"]), m.Equal("Phantom", [1L], ["Phantom"])])));
        Assert.Empty(Pages(static m => m.Any([m.Equal("Ghost", ["x"], ["Ghost"]), User(m, "nobody")])));
    }

    [Fact]
    public void A_property_the_group_has_and_files_nothing_under_may_be_on_any_page()
    {
        // "Order" is a map on one row: a key of the row's own, with nothing filed under its name.
        Asking order = static m => m.Equal("Order", ["x"], ["Order"]);
        Assert.Equal(EveryPage, Pages(order, out var alone));
        Assert.False(alone.AsksNothing);

        // An and is left to its other parts, an or says every page.
        Assert.Equal([0], Pages(static m => m.All([m.Equal("Order", ["x"], ["Order"]), User(m, "alice")])));
        Assert.Equal(EveryPage, Pages(static m => m.Any([m.Equal("Order", ["x"], ["Order"]), User(m, "alice")])));
        Assert.Equal(EveryPage, Pages(static m => m.Any([User(m, "nobody"), m.Equal("Order", ["x"], ["Order"])])));
        Assert.Equal([2], Pages(static m => m.All([
            m.Any([m.Equal("Order", ["x"], ["Order"]), User(m, "alice")]),
            User(m, "carol")])));

        // With no keys to ask the group for, the same holds of a property it does not have at all.
        Assert.Equal(EveryPage, Pages(static m => m.Equal("Ghost", ["x"])));
        Assert.Equal(EveryPage, Pages(static m => m.Any([m.Equal("Ghost", ["x"]), User(m, "alice")])));
    }

    /// <summary>
    /// A group none of whose rows has the property is settled by its own list, and no page of it
    /// is asked: here every page's filter says "maybe" to whatever it is asked — sized for one
    /// entry, given hundreds — and the group is left all the same.
    /// </summary>
    [Fact]
    public void A_group_without_the_property_is_settled_before_any_page_is_asked()
    {
        const int pages = 3;
        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null) { MaxPageEntries = 1 };
        for (uint p = 0; p < pages; p++)
        {
            var fields = new (string, object?)[200];
            for (int k = 0; k < fields.Length; k++) fields[k] = ($"K{k}", $"v{p}-{k}");
            var ev = new SegmentEventRef(new EventId(0u, p).RawValue, 1_000 + p, LogLevel.Information, 0, 0, 0,
                                         "filled", null, Props(fields), default);
            builder.Add(p, in ev);
            builder.EndPage();
        }
        byte[] section = builder.Serialise();
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index));

        int Left(Asking ask)
        {
            Assert.True(PageIndexSection.TryOpen(section, pages, out var opened));
            var maker = new PageIndexQuestion.Maker(opened.Shape);
            return opened.Narrow(maker.Ask(ask(maker)), new ulong[1]);
        }

        // The filters do say maybe to anything: a value no page holds, under a key every page has.
        Assert.Equal(pages, Left(static m => m.Equal("K0", ["no such value"], ["K0"])));

        Assert.Equal(0, Left(static m => m.Equal("Ghost", ["x"], ["Ghost"])));
        Assert.Equal(0, Left(static m => m.Any([m.Equal("Ghost", ["x"], ["Ghost"]), m.Equal("Phantom", ["y"], ["Phantom"])])));
        Assert.Equal(0, Left(static m => m.All([m.Equal("K0", ["no such value"], ["K0"]), m.Equal("Ghost", ["x"], ["Ghost"])])));
        Assert.True(index.ListsEveryName);
    }

    // ── A tree is its leaves, put together ─────────────────────────────────────

    private static readonly Asking?[] Leaves =
    [
        static m => User(m, "alice"), static m => User(m, "bob", "carol"), static m => User(m, "nobody"),
        static m => User(m, "dave", "erin", "frank", "nobody"), static m => Status(m, 200L), static m => Status(m, 404L),
        static m => Status(m, 500L), static m => m.Text(["needle"]), static m => m.Text(["haystack"]), static m => m.Text(["orders/4"]),
        static m => m.Text(["no-such-text"]), static m => m.Template(["request handled"]), static m => m.Template(["cache miss for {Path}", "x"]),
        static m => m.Equal([(ClefFields.Level, "Error"), (ClefFields.Level, "Warning")]), static m => m.Equal(ClefFields.ServiceName, ["billing"]),
        static m => m.Equal("Ghost", ["x"], ["Ghost"]), static m => m.Equal("Order", ["x"], ["Order"]), static m => m.Equal("Ghost", ["x"]),
        null, null,
    ];

    private abstract record Tree;
    private sealed record Leaf(int Index) : Tree;
    private sealed record Node(bool All, Tree[] Parts) : Tree;

    private static Tree Grow(Random random, int depth)
    {
        if (depth == 0 || random.Next(3) == 0) return new Leaf(random.Next(Leaves.Length));
        var parts = new Tree[1 + random.Next(4)];
        for (int i = 0; i < parts.Length; i++) parts[i] = Grow(random, depth - 1);
        return new Node(random.Next(2) == 0, parts);
    }

    private static PageIndexQuestion.Demand? Make(Tree tree, PageIndexQuestion.Maker maker)
    {
        if (tree is Leaf leaf) return Leaves[leaf.Index]?.Invoke(maker);
        var node  = (Node)tree;
        var parts = new PageIndexQuestion.Demand?[node.Parts.Length];
        for (int i = 0; i < parts.Length; i++) parts[i] = Make(node.Parts[i], maker);
        return node.All ? maker.All(parts) : maker.Any(parts);
    }

    /// <summary>The pages a tree owes: its leaves' own pages, met for an "and" and joined for an "or". Nothing asked is every page.</summary>
    private static ulong Owed(Tree tree, ulong[] ofLeaf)
    {
        if (tree is Leaf leaf) return ofLeaf[leaf.Index];
        var   node = (Node)tree;
        ulong all  = (1UL << PageCount) - 1, set = node.All ? all : 0;
        foreach (var part in node.Parts)
            set = node.All ? set & Owed(part, ofLeaf) : set | Owed(part, ofLeaf);
        return set;
    }

    private static string Written(Tree tree) => tree is Leaf leaf
        ? leaf.Index.ToString()
        : $"{(((Node)tree).All ? "All" : "Any")}({string.Join(", ", ((Node)tree).Parts.Select(Written))})";

    [Fact]
    public void A_tree_leaves_the_pages_its_leaves_leave_put_together()
    {
        var ofLeaf = new ulong[Leaves.Length];
        for (int i = 0; i < Leaves.Length; i++)
        {
            int at = i;
            foreach (int page in Pages(m => Leaves[at]?.Invoke(m))) ofLeaf[i] |= 1UL << page;
        }
        // The leaves are not all alike: some leave a page or two, some none, some all.
        Assert.Contains(ofLeaf, static set => set == 0);
        Assert.Contains(ofLeaf, static set => set == (1UL << PageCount) - 1);
        Assert.True(ofLeaf.Distinct().Count() >= 12, "the leaves leave too few different sets of pages");

        var random = new Random(251225);
        int some = 0, none = 0, every = 0;
        for (int n = 0; n < 2_000; n++)
        {
            var   tree = Grow(random, depth: 1 + n % 4);
            ulong left = 0;
            foreach (int page in Pages(m => Make(tree, m))) left |= 1UL << page;

            ulong owed = Owed(tree, ofLeaf);
            Assert.True(owed == left, $"{Written(tree)}: owed {owed:x2}, left {left:x2}");

            if (left == 0) none++;
            else if (left == (1UL << PageCount) - 1) every++;
            else some++;
        }
        Assert.True(some >= 300 && none >= 100 && every >= 300, $"some {some}, none {none}, every {every}");
    }

    // ── The question itself ───────────────────────────────────────────────────

    [Fact]
    public void More_equalities_than_a_group_answers_for_on_the_stack_are_answered_for_all_the_same()
    {
        // 80 branches: the last one is the only one a page holds. A page's filter says "maybe" to a
        // value it does not hold once in a while, so what the or owes is what its branches leave
        // one by one — heidi's page, and whichever page mistakes a nobody for its own.
        static string Name(int i) => i == 79 ? "heidi" : $"nobody-{i}";

        var owed = new SortedSet<int>();
        for (int i = 0; i < 80; i++)
        {
            int at = i;
            owed.UnionWith(Pages(m => User(m, Name(at))));
        }
        Assert.Contains(7, owed);
        Assert.True(owed.Count < PageCount, "every page says maybe to some nobody: the or proves nothing");

        Asking many = static m =>
        {
            var branches = new PageIndexQuestion.Demand?[80];
            for (int i = 0; i < branches.Length; i++) branches[i] = User(m, Name(i));
            return m.Any(branches);
        };
        Assert.Equal([.. owed], Pages(many, out var question));
        Assert.Equal(80, question.Size.Equalities);
    }

    [Fact]
    public void A_question_counts_what_it_asks()
    {
        Pages(static m => m.All([User(m, "alice", "bob"), m.Any([Status(m, 200L), m.Text(["needle"])]), m.Text(["haystack"])]), out var question);
        Assert.Equal(2, question.Size.Equalities);
        Assert.True(question.Size.Trigrams >= "needle".Length - 2 + "haystack".Length - 2, $"{question.Size.Trigrams} trigrams");

        // One demand in two places of a tree is one equality of the question.
        Asking twice = static m =>
        {
            var alice = User(m, "alice");
            return m.All([alice, m.Any([alice, Status(m, 404L)])]);
        };
        Assert.Equal([0], Pages(twice, out var shared));
        Assert.Equal(2, shared.Size.Equalities);

        Assert.Equal((0, 0, 0), Ask(static _ => null).Size);
    }

    [Fact]
    public void The_texts_of_an_and_are_asked_as_one()
    {
        Pages(static m => m.All([m.Text(["needle"]), m.Text(["needle"]), m.Text(["a needle"])]), out var merged);
        Pages(static m => m.Text(["a needle"]), out var one);
        // The same trigrams asked once, whichever text they came from.
        Assert.Equal(one.Size.Trigrams, merged.Size.Trigrams);
        Assert.Equal(one.Size.Grams, merged.Size.Grams);
    }

    [Fact]
    public void A_maker_makes_one_question_of_its_own_demands()
    {
        Assert.True(PageIndexSection.TryOpen(Section, PageCount, out var index));
        var shape = index.Shape;

        var maker = new PageIndexQuestion.Maker(shape);
        maker.Ask(maker.Equal("User", ["alice"]));
        Assert.Throws<InvalidOperationException>(() => maker.Ask(null));

        var other   = new PageIndexQuestion.Maker(shape);
        var foreign = new PageIndexQuestion.Maker(shape).Equal("User", ["alice"]);
        Assert.Throws<ArgumentException>(() => other.All([foreign]));
        Assert.Throws<ArgumentException>(() => other.Any([foreign]));
        Assert.Throws<ArgumentException>(() => other.Ask(foreign));
    }

    /// <summary>
    /// A section folded with another table is asked through ASCII alone, and ONE value of a
    /// demand that cannot be asked takes the demand with it: a page asked for the others alone
    /// would be passed over with the row in it.
    /// </summary>
    [Fact]
    public void One_value_that_cannot_be_believed_leaves_nothing_to_ask_of_its_demand()
    {
        Assert.True(PageIndexSection.TryOpen(Section, PageCount, out var index));
        var foreign = index.Shape with { FoldFingerprint = index.Shape.FoldFingerprint ^ 1 };

        var maker = new PageIndexQuestion.Maker(foreign);
        Assert.NotNull(maker.Equal("User", ["alice", "bob"]));
        Assert.Null(maker.Equal("User", ["alice", "Алиса"]));
        Assert.Null(maker.Equal("User", ["Алиса", "alice"]));

        Assert.NotNull(maker.Equal([(ClefFields.Level, "Error"), (ClefFields.Level, "Warning")]));
        Assert.Null(maker.Equal([(ClefFields.Level, "Error"), (ClefFields.Level, "Ошибка")]));
        Assert.Null(maker.Equal([(ClefFields.Level, "Ошибка"), (ClefFields.Level, "Error")]));

        Assert.NotNull(maker.Template(["request handled", "cache miss for {Path}"]));
        Assert.Null(maker.Template(["request handled", "запрос обработан"]));

        // And under an or the branch that cannot be asked takes the or with it.
        Assert.Null(maker.Any([maker.Equal("User", ["alice"]), maker.Equal("User", ["Алиса"])]));
        Assert.NotNull(maker.All([maker.Equal("User", ["alice"]), maker.Equal("User", ["Алиса"])]));
    }

    [Fact]
    public void Nothing_is_asked_of_no_value_and_no_text()
    {
        Assert.True(Ask(static m => m.Equal("User", [])).AsksNothing);
        Assert.True(Ask(static m => m.Equal(ReadOnlySpan<(string, object?)>.Empty)).AsksNothing);
        Assert.True(Ask(static m => m.Template([])).AsksNothing);
        Assert.True(Ask(static m => m.Text([])).AsksNothing);
        Assert.True(Ask(static m => m.Text(["ab", "c"])).AsksNothing);
    }
}
