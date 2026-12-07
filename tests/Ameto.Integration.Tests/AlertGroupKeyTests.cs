using System.Security.Cryptography;
using System.Text;
using Ameto.Alerts;

namespace Ameto.Integration.Tests;

/// <summary>
/// A group's key, as <see cref="AlertGroup.Of"/> (a log or a metric rule's) and
/// <see cref="AlertGroup.OfTrace"/> (a trace rule's) name and hash it: a part up to
/// <see cref="AlertGroup.MaxPartLength"/> characters as it is, a longer one shown cut to its first
/// <see cref="AlertGroup.KeptPrefixLength"/> characters and the hash of the whole part; a log or a
/// metric group under the id of its whole key, as every release named it, a trace group under the
/// id of its cut key.
/// </summary>
public sealed class AlertGroupKeyTests
{
    private static readonly string Long = new string('a', 250) + new string('b', 50);   // 300 characters

    /// <summary>The id <c>42f09136</c> gives a key: SHA-256 of the whole composite's UTF-8, built whole.</summary>
    private static string IdBefore(params string?[] parts)
    {
        var composite = new StringBuilder();
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) composite.Append('\u0001');
            composite.Append(parts[i] ?? "\u0002");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(composite.ToString()))[..8]);
    }

    [Fact]
    public void A_part_of_up_to_256_characters_is_kept_as_it_is_under_the_id_it_always_had()
    {
        string part = new('x', AlertGroup.MaxPartLength);
        var g = AlertGroup.Of(["checkout", part, null]);

        Assert.Equal(new[] { "checkout", part, null }, g.Parts);
        Assert.Equal(AlertGroup.IdOf("checkout\u0001" + part + "\u0001\u0002"), g.Id);
        Assert.Equal("checkout · " + part + " · (none)", g.Label);
        Assert.Null(g.Whole);
    }

    /// <summary>A part's cut form, built here from what it is: its first <paramref name="kept"/> characters, "… #", and 16 hex digits of the SHA-256 of the whole part's UTF-8.</summary>
    private static string CutOf(string part, int kept) =>
        part[..kept] + "… #" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(part))[..8]);

    [Fact]
    public void A_part_of_257_characters_is_cut()
    {
        string part = new string('x', 256) + "y";
        var g = AlertGroup.Of([part]);

        Assert.Equal(CutOf(part, 200), g.Parts[0]);
        Assert.Equal(219, g.Parts[0]!.Length);
        Assert.Equal(IdBefore(part), g.Id);           // the id every release gave it
        Assert.Equal(g.Parts[0]![^16..], g.Id);       // which its cut form ends in
        Assert.Equal(new[] { part }, g.Whole);
    }

    [Fact]
    public void A_log_or_metric_group_with_a_long_part_is_shown_cut_under_the_id_of_its_whole_key()
    {
        var g = AlertGroup.Of(["checkout", Long]);

        string cut = g.Parts[1]!;
        Assert.Equal(219, cut.Length);
        Assert.StartsWith(new string('a', AlertGroup.KeptPrefixLength) + "… #", cut, StringComparison.Ordinal);
        Assert.Equal(AlertGroup.IdOf(Long), cut[^16..]);   // the same SHA-256, 16 hex digits
        Assert.Equal("checkout", g.Parts[0]);
        Assert.Equal("checkout · " + cut, g.Label);
        // The id is the one every release gave the key; the row is written with the key it hashes.
        Assert.Equal(IdBefore("checkout", Long), g.Id);
        Assert.Equal(new[] { "checkout", Long }, g.Whole);
        Assert.Equal(g.Id, AlertGroup.Of(g.Whole!).Id);
    }

    [Fact]
    public void A_log_or_metric_group_has_the_id_42f09136_gave_its_key_whatever_the_key_holds()
    {
        string other = new string('é', 260) + "😀";
        string?[][] keys =
        [
            [Long], [Long, null], [null, Long], ["", Long, ""], [Long, other], [other, Long, "eu"],
            // A lone surrogate at either side of a separator, and at the very end.
            [new string('x', 300) + "\uD83D", "\uDE00" + new string('y', 300)],
            [new string('x', 300), "\uD83D"],
            ["\uDE00", new string('z', 400) + "\uD83D"],
        ];
        foreach (var key in keys)
            Assert.Equal(IdBefore(key), AlertGroup.Of(key).Id);
    }

    [Fact]
    public void A_single_long_part_has_the_hash_its_cut_form_ends_in_for_its_id()
    {
        var g = AlertGroup.Of([Long]);

        Assert.Equal(IdBefore(Long), g.Id);
        Assert.Equal(g.Id, g.Parts[0]![^16..]);
    }

    [Fact]
    public void Two_long_values_that_share_their_first_200_characters_stay_two_groups()
    {
        string other = new string('a', 250) + new string('c', 50);
        var a = AlertGroup.Of([Long]);
        var b = AlertGroup.Of([other]);

        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.Label, b.Label);
        Assert.False(a.Equals(b));
        Assert.False(AlertGroup.OfTrace([Long]).Equals(AlertGroup.OfTrace([other])));
    }

    [Fact]
    public void Two_long_values_that_differ_only_past_the_cut_in_a_character_outside_ASCII_stay_two_groups()
    {
        // The hash is of the whole value's UTF-8: an encoding that cannot tell é from ё would name both alike.
        string a = new string('a', 250) + "é" + new string('b', 10), b = new string('a', 250) + "ё" + new string('b', 10);

        Assert.NotEqual(AlertGroup.Of([a]).Parts[0], AlertGroup.Of([b]).Parts[0]);
        Assert.NotEqual(AlertGroup.Of([a]).Id, AlertGroup.Of([b]).Id);
        Assert.NotEqual(AlertGroup.OfTrace([a]).Id, AlertGroup.OfTrace([b]).Id);
        // A short value is its own text, in any script: two that differ in one letter are two groups.
        Assert.NotEqual(AlertGroup.Of(["café"]).Id, AlertGroup.Of(["cafè"]).Id);
    }

    [Fact]
    public void A_log_or_metric_value_that_is_the_cut_form_of_a_longer_one_is_a_group_of_its_own_shown_alike()
    {
        var whole = AlertGroup.Of([Long, "eu"]);
        var literal = AlertGroup.Of(whole.Parts);   // a value written to read as the cut form

        Assert.Equal(whole.Parts, literal.Parts);
        Assert.Equal(whole.Label, literal.Label);
        Assert.NotEqual(whole.Id, literal.Id);
        Assert.False(whole.Equals(literal));
        Assert.Equal(IdBefore(whole.Parts.ToArray()), literal.Id);   // its own text's id, as any short key's
        Assert.Null(literal.Whole);
    }

    [Fact]
    public void A_trace_group_is_named_by_its_cut_key_which_read_back_is_the_same_group()
    {
        var g = AlertGroup.OfTrace([Long, "eu"]);
        var again = AlertGroup.OfTrace(g.Parts);

        Assert.Equal(AlertGroup.Of([Long, "eu"]).Parts, g.Parts);
        Assert.Equal(IdBefore(g.Parts.ToArray()), g.Id);   // the cut key's id, not the whole key's
        Assert.NotEqual(IdBefore(Long, "eu"), g.Id);
        Assert.Equal(g.Id, again.Id);
        Assert.True(g.Equals(again));
        Assert.Null(g.Whole);
    }

    [Fact]
    public void A_group_a_rule_tracks_holds_its_cut_key_alone()
    {
        var g = AlertGroup.Of(["checkout", Long]);
        var tracked = g.Tracked;

        Assert.Null(tracked.Whole);
        Assert.Equal((g.Id, g.Label), (tracked.Id, tracked.Label));
        Assert.Equal(g.Parts, tracked.Parts);
        Assert.True(g.Equals(tracked));
        var shortKey = AlertGroup.Of(["checkout"]);
        Assert.Same(shortKey, shortKey.Tracked);
    }

    [Fact]
    public void A_held_group_is_known_by_the_id_it_was_given_and_shown_by_its_key_cut()
    {
        var held = AlertGroup.Held("0123456789abcdef", ["checkout", Long]);

        Assert.Equal("0123456789abcdef", held.Id);
        Assert.Equal(AlertGroup.Of(["checkout", Long]).Parts, held.Parts);
        Assert.Equal("checkout · " + held.Parts[1], held.Label);
        Assert.Null(held.Whole);
        Assert.False(held.Equals(AlertGroup.Of(["checkout", Long])));
    }

    [Fact]
    public void A_surrogate_pair_is_not_split_at_the_cut()
    {
        string part = new string('a', 199) + "😀" + new string('b', 100);   // the 200th unit opens the pair
        string cut = AlertGroup.Of([part]).Parts[0]!;

        Assert.Equal(CutOf(part, 199), cut);
        Assert.Equal(218, cut.Length);
        Assert.DoesNotContain(cut, c => char.IsSurrogate(c));
    }

    [Fact]
    public void A_surrogate_pair_that_ends_at_the_cut_is_kept_whole()
    {
        string part = new string('a', AlertGroup.KeptPrefixLength - 2) + "😀" + new string('b', 100);
        string cut = AlertGroup.Of([part]).Parts[0]!;

        Assert.StartsWith(new string('a', AlertGroup.KeptPrefixLength - 2) + "😀… #", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void A_part_that_folds_case_is_one_identity_in_any_spelling_and_keeps_the_one_it_was_read_in()
    {
        bool[] service = [false, true];
        var upper = AlertGroup.OfTrace(["/pay", "Checkout"], service);
        var lower = AlertGroup.OfTrace(["/pay", "checkout"], service);

        Assert.Equal(upper.Id, lower.Id);
        Assert.True(upper.Equals(lower));
        Assert.Equal(AlertGroup.IdOf("/pay\u0001CHECKOUT"), upper.Id);
        Assert.Equal(("/pay · Checkout", "/pay · checkout"), (upper.Label, lower.Label));
        Assert.Equal(new[] { "/pay", "checkout" }, lower.Parts);
        // Read back from its row and folded as the read folds it: the same group.
        Assert.Equal(lower.Id, AlertGroup.OfTrace(lower.Parts, service).Id);
        // A part that does not fold is its text: a name or an attribute in another case is another group.
        Assert.NotEqual(AlertGroup.OfTrace(["/PAY", "checkout"], service).Id, lower.Id);
        Assert.NotEqual(AlertGroup.OfTrace(["/pay", "checkout"]).Id, lower.Id);
        // An absent part folds to nothing: still apart from the empty string and from any value.
        Assert.NotEqual(AlertGroup.OfTrace(["/pay", null], service).Id, AlertGroup.OfTrace(["/pay", ""], service).Id);
    }

    [Fact]
    public void A_mask_folds_the_part_it_names_and_not_the_one_before_it()
    {
        // A rule by [".http.route", "service"]: the route is its text, the service folds.
        bool[] mask = [false, true];
        var a = AlertGroup.OfTrace(["/Pay", "Checkout"], mask);

        Assert.Equal(a.Id, AlertGroup.OfTrace(["/Pay", "CHECKOUT"], mask).Id);
        Assert.NotEqual(a.Id, AlertGroup.OfTrace(["/PAY", "Checkout"], mask).Id);
        Assert.Equal(AlertGroup.IdOf("/Pay\u0001CHECKOUT"), a.Id);
        // Read back by a mask the other way round, the route would fold and the service would not.
        Assert.NotEqual(a.Id, AlertGroup.OfTrace(["/Pay", "Checkout"], [true, false]).Id);
    }

    [Fact]
    public void A_rules_keys_alone_say_which_part_folds_and_a_key_that_does_not_parse_folds_nothing_without_a_throw()
    {
        Assert.Equal(new[] { false, true }, AlertTraceQuery.FoldedOf([".http.route", "service"]));
        Assert.Equal(new[] { true, false }, AlertTraceQuery.FoldedOf(["Service.Name", ".http.route"]));
        Assert.Empty(AlertTraceQuery.FoldedOf([".http.route", "name"]));   // no service: nothing folds
        Assert.Empty(AlertTraceQuery.FoldedOf(null));
        // A restart reads the keys as it starts: one that does not parse — or is not there — folds nothing, and throws nothing.
        Assert.Equal(new[] { false, true }, AlertTraceQuery.FoldedOf(["{{", "service"]));
        Assert.Equal(new[] { false, true }, AlertTraceQuery.FoldedOf([null!, "service"]));
        Assert.False(AlertTraceQuery.TryBuild("{}", new AlertMeasure { Kind = AlertMeasureKind.Count }, [null!], out _, out var error, out var field));
        Assert.Equal("groupBy", field);
        Assert.NotNull(error);
    }

    [Fact]
    public void A_long_part_that_folds_case_is_cut_to_one_identity_in_any_spelling()
    {
        string mixed = "Checkout-" + new string('X', 300);
        string lower = mixed.ToLowerInvariant();
        bool[] service = [true];
        var a = AlertGroup.OfTrace([mixed], service);
        var b = AlertGroup.OfTrace([lower], service);

        Assert.Equal(a.Id, b.Id);
        Assert.Equal(219, a.Parts[0]!.Length);
        Assert.StartsWith("Checkout-XXX", a.Parts[0], StringComparison.Ordinal);   // the spelling it was read in
        Assert.StartsWith("checkout-xxx", b.Parts[0], StringComparison.Ordinal);
        Assert.EndsWith("… #" + AlertGroup.IdOf(mixed.ToUpperInvariant()), a.Parts[0], StringComparison.Ordinal);
        // Its row, read back and folded again: the same group.
        Assert.Equal(a.Id, AlertGroup.OfTrace(a.Parts, service).Id);
        Assert.Equal(a.Id, AlertGroup.OfTrace(b.Parts, service).Id);
    }
}
