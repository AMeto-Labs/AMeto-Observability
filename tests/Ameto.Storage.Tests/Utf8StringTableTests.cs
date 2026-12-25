using System.Text;
using Ameto.Core;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// The table a read and a merge keep one instance of every template and service name in
/// (<see cref="Utf8StringTable"/>) is bounded by its entries, by the text it holds, and keeps no
/// long text at all. Before the text was counted it held 65 536 values of any length for as long
/// as a merge ran: with a rendered message of a kilobyte on every row, 130 MB that no price of a
/// merge knew of.
/// </summary>
public sealed class Utf8StringTableTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void AValueMetAgainIsTheInstanceTheTableHolds()
    {
        var table = new Utf8StringTable();

        string first = table.Get(Utf8("Order {n} placed"))!;
        Assert.Equal("Order {n} placed", first);
        Assert.Same(first, table.Get(Utf8("Order {n} placed")));
        Assert.NotSame(first, table.Get(Utf8("Order {n} shipped")));
        Assert.Equal(2, table.Count);
        Assert.Equal("Order {n} placed".Length + "Order {n} shipped".Length, table.Chars);

        // One instance an entry: what the table hands out is what it keeps, as key and as value.
        foreach (var (key, value) in table.Entries) Assert.Same(key, value);

        Assert.Null(table.Get(default));
        Assert.Equal(2, table.Count);
    }

    /// <summary>
    /// A value the table holds is found by its BYTES, straight off the page: a meeting decodes
    /// nothing and allocates nothing. Found by the text they read as, a thousand meetings would
    /// decode a thousand strings to hand back the one kept.
    /// </summary>
    [Fact]
    public void AValueMetAgainIsFoundByItsBytes_AndNothingIsDecoded()
    {
        var    table = new Utf8StringTable();
        byte[] bytes = Utf8("Order {n} of {customer} placed at {when} by {user}");
        string kept  = table.Get(bytes)!;

        var read = AllocationWindows.Measure(below: 1024, _ =>
        {
            for (int i = 0; i < 1_000; i++) table.Get(bytes);
        });
        Assert.True(read.Fewest < 1024, $"a thousand meetings of a kept value allocated {read.Fewest} B");
        Assert.Same(kept, table.Get(bytes));
    }

    /// <summary>
    /// A text of more bytes than <see cref="Utf8StringTable.MaxKeptBytes"/> is handed out and not
    /// kept: asked twice it is two strings, and the table holds neither. One of exactly that many
    /// bytes is kept. The bound is in bytes as the text lies in the page, whatever its letters.
    /// </summary>
    [Fact]
    public void ALongTextIsHandedOutAndNotKept()
    {
        var table = new Utf8StringTable();

        byte[] atTheBound = Utf8(new string('a', Utf8StringTable.MaxKeptBytes));
        Assert.Same(table.Get(atTheBound), table.Get(atTheBound));
        Assert.Equal(1, table.Count);

        byte[] over  = Utf8(new string('b', Utf8StringTable.MaxKeptBytes + 1));
        string once  = table.Get(over)!, again = table.Get(over)!;
        Assert.Equal(new string('b', Utf8StringTable.MaxKeptBytes + 1), once);
        Assert.Equal(once, again);
        Assert.NotSame(once, again);
        Assert.Equal(1, table.Count);
        Assert.Equal(Utf8StringTable.MaxKeptBytes, table.Chars);

        // Half as many letters of two bytes each are as many bytes: the same side of the bound.
        byte[] cyrillicOver = Utf8(new string('я', Utf8StringTable.MaxKeptBytes / 2 + 1));
        Assert.NotSame(table.Get(cyrillicOver), table.Get(cyrillicOver));
        byte[] cyrillicAt = Utf8(new string('я', Utf8StringTable.MaxKeptBytes / 2));
        Assert.Same(table.Get(cyrillicAt), table.Get(cyrillicAt));
        Assert.Equal(Utf8StringTable.MaxKeptBytes + Utf8StringTable.MaxKeptBytes / 2, table.Chars);   // counted in characters
    }

    /// <summary>
    /// The longest text the template pool takes is kept here too: a template that long is one
    /// instance for all its events in the hot tier, and under a lower bound every row of it was
    /// decoded anew by every read and every merge.
    /// </summary>
    [Fact]
    public void ATemplateAsLongAsThePoolTakesIsKept()
    {
        var table = new Utf8StringTable();

        // Three bytes a unit: the most bytes a pooled text has.
        byte[] longest = Utf8(new string('語', StringInternPool.DefaultMaxPooledTextChars));
        Assert.Equal(Utf8StringTable.MaxKeptBytes, longest.Length);
        Assert.Same(table.Get(longest), table.Get(longest));
        Assert.Equal(1, table.Count);
    }

    /// <summary>
    /// Bytes that are not well-formed UTF-8 are the text they read as, a U+FFFD for every bad
    /// sequence, and that text is kept ONCE: the bytes themselves match no kept text (a text is
    /// found by the bytes it is written as), so every meeting decodes them — and finds what they
    /// read as. It used to be put in again each time, a second instance under the first one's key,
    /// and counted again towards the table's bound.
    /// </summary>
    [Fact]
    public void BytesThatAreNotUtf8AreTheTextTheyReadAs_KeptOnce()
    {
        var table = new Utf8StringTable();
        byte[] broken = [(byte)'a', 0xFF, (byte)'b'];

        string first = table.Get(broken)!;
        Assert.Equal("a\uFFFDb", first);
        Assert.Same(first, table.Get(broken));
        Assert.Same(first, table.Get(Utf8("a\uFFFDb")));                  // by the bytes the text is written as
        Assert.Same(first, table.Get([(byte)'a', 0xC0, (byte)'b']));      // and by another spelling of the same damage
        Assert.Equal(1, table.Count);
        Assert.Equal(3, table.Chars);
        foreach (var (key, value) in table.Entries) Assert.Same(key, value);
    }

    /// <summary>
    /// The text the table holds never passes <see cref="Utf8StringTable.MaxChars"/>: the value
    /// that would take it past empties the table and is the first of the next filling. Values of
    /// 4 000 characters: 262 of them are 1 048 000 characters, and the 263rd would be 576 over.
    /// </summary>
    [Fact]
    public void TheTableIsEmptiedBeforeItsTextPassesItsBound()
    {
        var table = new Utf8StringTable();
        string Value(int i) => i.ToString("D8") + new string('x', 3_992);

        for (int i = 0; i < 262; i++) table.Get(Utf8(Value(i)));
        Assert.Equal(262, table.Count);
        Assert.Equal(262 * 4_000, table.Chars);
        Assert.True(table.Chars <= Utf8StringTable.MaxChars);
        string held = table.Get(Utf8(Value(0)))!;
        Assert.Same(held, table.Get(Utf8(Value(0))));

        table.Get(Utf8(Value(262)));
        Assert.Equal(1, table.Count);
        Assert.Equal(4_000, table.Chars);
        Assert.NotSame(held, table.Get(Utf8(Value(0))));   // let go with the rest, and kept anew
        Assert.Equal(2, table.Count);
    }

    /// <summary>A value that fills the table exactly to its bound is kept with the rest: the bound is passed, not met.</summary>
    [Fact]
    public void ATableFullToItsBoundExactlyIsNotEmptied()
    {
        var table = new Utf8StringTable();
        string Value(int i) => i.ToString("D8") + new string('x', 4_088);   // 4 096 characters, 256 of them the bound

        for (int i = 0; i < 256; i++) table.Get(Utf8(Value(i)));
        Assert.Equal(256, table.Count);
        Assert.Equal(Utf8StringTable.MaxChars, table.Chars);

        table.Get(Utf8("one more"));
        Assert.Equal(1, table.Count);
    }

    /// <summary>Short values fill the table by their number: <see cref="Utf8StringTable.MaxEntries"/> are held, and the next empties it.</summary>
    [Fact]
    public void TheTableIsEmptiedAtItsEntries()
    {
        var table = new Utf8StringTable();
        Span<byte> digits = stackalloc byte[8];

        for (int i = 0; i < Utf8StringTable.MaxEntries; i++)
        {
            Assert.True(i.TryFormat(digits, out int n));
            table.Get(digits[..n]);
        }
        Assert.Equal(Utf8StringTable.MaxEntries, table.Count);
        Assert.True(table.Chars < Utf8StringTable.MaxChars);

        table.Get("one more"u8);
        Assert.Equal(1, table.Count);
        Assert.Equal(8, table.Chars);
    }
}
