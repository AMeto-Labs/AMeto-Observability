using Ameto.Alerts;

namespace Ameto.Integration.Tests;

/// <summary>
/// A group's key, as <see cref="AlertGroup.Of"/> names and hashes it: a part up to
/// <see cref="AlertGroup.MaxPartLength"/> characters as it is — under the id it always had — and a
/// longer one cut to its first <see cref="AlertGroup.KeptPrefixLength"/> characters and the hash of
/// the whole part; and the row a store wrote before parts were cut, read back.
/// </summary>
public sealed class AlertGroupKeyTests
{
    private static readonly string Long = new string('a', 250) + new string('b', 50);   // 300 characters

    [Fact]
    public void A_part_of_up_to_256_characters_is_kept_as_it_is_under_the_id_it_always_had()
    {
        string part = new('x', AlertGroup.MaxPartLength);
        var g = AlertGroup.Of(["checkout", part, null]);

        Assert.Equal(new[] { "checkout", part, null }, g.Parts);
        // The id is the hash of the whole composite, as before parts were cut: an upgrade keeps it.
        Assert.Equal(AlertGroup.IdOf("checkout\u0001" + part + "\u0001\u0002"), g.Id);
        Assert.Equal("checkout · " + part + " · (none)", g.Label);
    }

    [Fact]
    public void A_part_of_257_characters_is_cut()
    {
        string part = new('x', AlertGroup.MaxPartLength + 1);
        string cut = AlertGroup.Of([part]).Parts[0]!;

        Assert.Equal(219, cut.Length);
        Assert.StartsWith(new string('x', AlertGroup.KeptPrefixLength) + "… #", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void A_longer_part_keeps_its_first_200_characters_and_the_hash_of_the_whole_part()
    {
        var g = AlertGroup.Of(["checkout", Long]);

        string cut = g.Parts[1]!;
        Assert.Equal(219, cut.Length);
        Assert.StartsWith(new string('a', AlertGroup.KeptPrefixLength) + "… #", cut, StringComparison.Ordinal);
        Assert.Equal(AlertGroup.IdOf(Long), cut[^16..]);   // the same SHA-256, 16 hex digits
        Assert.Equal("checkout", g.Parts[0]);
        Assert.Equal("checkout · " + cut, g.Label);
        Assert.NotEqual(AlertGroup.IdOf("checkout\u0001" + Long), g.Id);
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
    }

    [Fact]
    public void Two_long_values_that_differ_only_past_the_cut_in_a_character_outside_ASCII_stay_two_groups()
    {
        // The hash is of the whole value's UTF-8: an encoding that cannot tell é from ё would name both alike.
        string a = new string('a', 250) + "é" + new string('b', 10), b = new string('a', 250) + "ё" + new string('b', 10);

        Assert.NotEqual(AlertGroup.Of([a]).Parts[0], AlertGroup.Of([b]).Parts[0]);
        Assert.NotEqual(AlertGroup.Of([a]).Id, AlertGroup.Of([b]).Id);
        // A short value is its own text, in any script: two that differ in one letter are two groups.
        Assert.NotEqual(AlertGroup.Of(["café"]).Id, AlertGroup.Of(["cafè"]).Id);
    }

    [Fact]
    public void A_cut_key_read_back_is_the_same_group()
    {
        var g = AlertGroup.Of([Long, "eu"]);
        var again = AlertGroup.Of(g.Parts);

        Assert.Equal(g.Id, again.Id);
        Assert.Equal(g.Parts, again.Parts);
        Assert.True(g.Equals(again));
    }

    [Fact]
    public void A_surrogate_pair_is_not_split_at_the_cut()
    {
        string part = new string('a', AlertGroup.KeptPrefixLength - 1) + "😀" + new string('b', 100);
        string cut = AlertGroup.Of([part]).Parts[0]!;

        Assert.StartsWith(new string('a', AlertGroup.KeptPrefixLength - 1) + "… #", cut, StringComparison.Ordinal);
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
    public void A_row_written_whole_before_the_cut_is_known_by_its_old_id_and_shown_cut()
    {
        string oldId = AlertGroup.IdOf("checkout\u0001" + Long);
        var before = AlertGroup.WrittenWhole(["checkout", Long], oldId);

        Assert.NotNull(before);
        Assert.Equal(oldId, before.Id);
        var now = AlertGroup.Of(["checkout", Long]);
        Assert.Equal(now.Parts, before.Parts);
        Assert.Equal(now.Label, before.Label);
        Assert.NotEqual(now.Id, before.Id);
        Assert.False(now.Equals(before));   // two groups: the one closed, the one that goes on
    }

    [Fact]
    public void A_row_that_is_not_one_written_whole_is_not_taken_for_one()
    {
        // No part longer than the limit: nothing was cut, so a mismatched id is no old id.
        Assert.Null(AlertGroup.WrittenWhole(["checkout"], AlertGroup.IdOf("payments")));
        // A long part, but an id the whole key does not hash to either.
        Assert.Null(AlertGroup.WrittenWhole([Long], AlertGroup.IdOf("payments")));
    }

    [Fact]
    public void A_part_that_folds_case_is_one_identity_in_any_spelling_and_keeps_the_one_it_was_read_in()
    {
        bool[] service = [false, true];
        var upper = AlertGroup.Of(["/pay", "Checkout"], service);
        var lower = AlertGroup.Of(["/pay", "checkout"], service);

        Assert.Equal(upper.Id, lower.Id);
        Assert.True(upper.Equals(lower));
        Assert.Equal(AlertGroup.IdOf("/pay\u0001CHECKOUT"), upper.Id);
        Assert.Equal(("/pay · Checkout", "/pay · checkout"), (upper.Label, lower.Label));
        Assert.Equal(new[] { "/pay", "checkout" }, lower.Parts);
        // Read back from its row and folded as the read folds it: the same group.
        Assert.Equal(lower.Id, AlertGroup.Of(lower.Parts, service).Id);
        // A part that does not fold is its text: a name or an attribute in another case is another group.
        Assert.NotEqual(AlertGroup.Of(["/PAY", "checkout"], service).Id, lower.Id);
        Assert.NotEqual(AlertGroup.Of(["/pay", "checkout"]).Id, lower.Id);
        // An absent part folds to nothing: still apart from the empty string and from any value.
        Assert.NotEqual(AlertGroup.Of(["/pay", null], service).Id, AlertGroup.Of(["/pay", ""], service).Id);
    }

    [Fact]
    public void A_long_part_that_folds_case_is_cut_to_one_identity_in_any_spelling()
    {
        string mixed = "Checkout-" + new string('X', 300);
        string lower = mixed.ToLowerInvariant();
        bool[] service = [true];
        var a = AlertGroup.Of([mixed], service);
        var b = AlertGroup.Of([lower], service);

        Assert.Equal(a.Id, b.Id);
        Assert.Equal(219, a.Parts[0]!.Length);
        Assert.StartsWith("Checkout-XXX", a.Parts[0], StringComparison.Ordinal);   // the spelling it was read in
        Assert.StartsWith("checkout-xxx", b.Parts[0], StringComparison.Ordinal);
        Assert.EndsWith("… #" + AlertGroup.IdOf(mixed.ToUpperInvariant()), a.Parts[0], StringComparison.Ordinal);
        // Its row, read back and folded again: the same group.
        Assert.Equal(a.Id, AlertGroup.Of(a.Parts, service).Id);
        Assert.Equal(a.Id, AlertGroup.Of(b.Parts, service).Id);
    }
}
