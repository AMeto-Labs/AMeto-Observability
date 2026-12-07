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
}
