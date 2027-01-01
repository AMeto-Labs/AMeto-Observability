using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// What the page index files of a row whose PROPERTIES cannot be read to their end: truncated, or
/// holding something msgpack does not allow. The walk over such a row must not throw — the segment
/// writer calls <c>Add</c> for every row it writes, so a throw fails the whole flush or merge that
/// carries this one — and it must leave the row's header and the rows beside it as they are.
///
/// <para>The walk also files what it read before the damage. That is more than a scan needs: the
/// scan's own read of a key goes through the whole map and answers "not there" for a damaged one.
/// Too much is the safe side — a page read for nothing, never a row lost.</para>
///
/// <para>A row a page throughout, so that "the pages a question leaves" reads as rows.</para>
/// </summary>
public sealed class PageIndexDamagedPropertiesTests
{
    /// <summary>
    /// The damage, by name: what stands where the value after the key <c>Broken</c> should. Between
    /// them they end the walk in each of the three ways the reader has of refusing its bytes —
    /// <see cref="EndOfStreamException"/>, <see cref="MessagePackSerializationException"/> and
    /// <see cref="OverflowException"/>.
    /// </summary>
    private static readonly Dictionary<string, byte[]> Damage = new()
    {
        ["nothing, the map is cut short"]        = [],
        ["a code msgpack never uses"]            = [0xC1],
        ["that code one map down"]               = [0x81, 0xA4, (byte)'D', (byte)'e', (byte)'e', (byte)'p', 0xC1],
        ["a string longer than what is left"]    = [0xDB, 0x00, 0x00, 0x01, 0x00, (byte)'x'],
        ["a number cut in the middle"]           = [0xD3, 0x00, 0x00, 0x00],
        ["an array of more than there is"]       = [0xDD, 0x00, 0x01, 0x00, 0x00, 0x01],
        ["an array of 2^31, past what an int counts"] = [0xDD, 0x80, 0x00, 0x00, 0x00],
    };

    public static TheoryData<string> DamageNames => [.. Damage.Keys];

    [Theory]
    [MemberData(nameof(DamageNames))]
    public void A_damaged_row_keeps_what_was_read_before_the_damage_and_its_neighbours_keep_everything(string damage)
    {
        byte[] damaged = [.. ExceptionShapes.Pack(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("Order"); w.Write("before-the-damage");
            w.Write("Broken");
        }), .. Damage[damage]];

        byte[] section = Build(
            (LogLevel.Information, "Ledger", ExceptionShapes.MapBytes(("Order", "first"), ("Total", 17))),
            (LogLevel.Error, "Billing", damaged),
            (LogLevel.Information, "Ledger", ExceptionShapes.MapBytes(("Order", "last"), ("Total", 18))));

        Assert.Equal([1], Pages(section, 3, ("Order", "before-the-damage")));
        // The header is not the map's: a row is found by its level and its service whatever its map holds.
        Assert.Equal([1], Pages(section, 3, (ClefFields.Level, "Error")));
        Assert.Equal([1], Pages(section, 3, (ClefFields.ServiceName, "Billing")));

        Assert.Equal([0], Pages(section, 3, ("Order", "first")));
        Assert.Equal([0], Pages(section, 3, ("Total", 17)));
        Assert.Equal([2], Pages(section, 3, ("Order", "last")));
        Assert.Equal([2], Pages(section, 3, ("Total", 18)));
    }

    /// <summary>
    /// The walk reads a payload in place, and behind it lies the next row's — in the hot tier's
    /// arena and in a merge's block alike. A map whose last byte is missing must not be completed
    /// with a byte of what follows it.
    /// </summary>
    [Fact]
    public void A_payload_cut_by_one_byte_is_not_completed_from_the_memory_behind_it()
    {
        byte[] whole = ExceptionShapes.MapBytes(("Order", "before-the-damage"), ("Tail", "needle"));

        // The whole row beside it is there for the key: of a key no row of the group filed, the index
        // proves nothing and keeps every page.
        byte[] section = Build(
            (LogLevel.Information, "Ledger", whole),
            (LogLevel.Information, "Ledger", whole.AsMemory(0, whole.Length - 1)));

        Assert.Equal([0, 1], Pages(section, 2, ("Order", "before-the-damage")));
        Assert.Equal([0], Pages(section, 2, ("Tail", "needle")));
    }

    // ── Fixture ───────────────────────────────────────────────────────────────

    private static byte[] Build(params (LogLevel Level, string Service, ReadOnlyMemory<byte> Properties)[] rows)
    {
        using var builder = new PageIndexBuilder();
        for (int i = 0; i < rows.Length; i++)
        {
            var (level, service, properties) = rows[i];
            var ev = new SegmentEventRef(new EventId(0u, (uint)i).RawValue, 1_000 + i, level, 0, 0, 0,
                                         "settlement of {Order}", service, properties.Span);
            builder.Add((uint)i, in ev);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    /// <summary>The pages that may hold a row with this value under this key.</summary>
    private static int[] Pages(byte[] section, int pages, (string Property, object? Value) equal)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index), "the section does not open");
        var question = PageIndexQuestion.Build(index.Shape, [equal], false, null, null, []);
        Assert.False(question.AsksNothing, "the question asks the section nothing");

        var bits = new ulong[(pages + 63) >> 6];
        index.Narrow(question, bits);
        return [.. Enumerable.Range(0, pages).Where(p => (bits[p >> 6] & (1UL << (p & 63))) != 0)];
    }
}
