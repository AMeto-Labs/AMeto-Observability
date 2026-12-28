using System.Buffers;
using System.Globalization;
using MessagePack;

namespace Ameto.Testing;

/// <summary>
/// Attributes and filters of few names and few values, so that they meet often: numbers and texts that read as them, lists,
/// maps in maps, names with dots in them, empty ones, nothing, and what is past a <c>long</c>.
/// </summary>
internal static class RandomSpanFilters
{
    private static readonly string[] Keys  = ["a", "b", "a.b", "tags", "a.b.c", "", "a."];
    private static readonly string[] Names = ["a", "b", "a.b", "a.b.c", "tags", "tags[0]", "tags[%]", "a[%].b", "b.x", "Ключ", "a['']", "['']", "a[''].b", "tags[%]['']"];
    private static readonly string[] Words = ["x", "X", "5", "5.0", "05", "1e3", "true", "", "nan", "-0", "ключ", "9007199254740993"];

    /// <summary>The attributes of a span. Of <paramref name="kinds"/> kinds of values, 10 being all there are: the first seven are plain ones.</summary>
    public static byte[] Attributes(Random rng, int kinds = 10)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        int count  = rng.Next(5);
        w.WriteMapHeader(count);
        for (int i = 0; i < count; i++)
        {
            w.Write(Keys[rng.Next(Keys.Length)]);      // twice the same, now and then: the later one counts
            Value(ref w, rng, kinds, 0);
        }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Value(ref MessagePackWriter w, Random rng, int kinds, int depth)
    {
        switch (rng.Next(depth > 2 ? 7 : kinds))
        {
            case 0:  w.Write(Words[rng.Next(Words.Length)]); break;
            case 1:  w.Write(rng.Next(4)); break;
            case 2:  w.Write(rng.Next(3) * 5); break;
            case 3:  w.Write(rng.Next(3) == 0 ? double.NaN : rng.Next(3) * 2.5); break;
            case 4:  w.Write(rng.Next(2) == 0); break;
            case 5:  w.Write(9007199254740992L + rng.Next(4)); break;
            case 6:  w.WriteNil(); break;
            case 7:  w.WriteArrayHeader(2); Value(ref w, rng, kinds, depth + 1); Value(ref w, rng, kinds, depth + 1); break;
            case 8:  w.WriteMapHeader(2); w.Write("b"); Value(ref w, rng, kinds, depth + 1); w.Write("x"); Value(ref w, rng, kinds, depth + 1); break;
            default: w.Write(ulong.MaxValue - (ulong)rng.Next(3)); break;
        }
    }

    public static string Name(Random rng)    => rng.Next(3) switch { 0 => "GET", 1 => "put", _ => "x" };
    public static string Service(Random rng) => rng.Next(3) switch { 0 => "shop", 1 => "pay", _ => "" };

    public static string Filter(Random rng, int depth = 0)
    {
        if (depth < 3 && rng.Next(3) == 0)
            return rng.Next(5) switch
            {
                0      => $"not ({Filter(rng, depth + 1)})",
                1 or 2 => $"({Filter(rng, depth + 1)} and {Filter(rng, depth + 1)})",
                _      => $"({Filter(rng, depth + 1)} or {Filter(rng, depth + 1)})",
            };
        string name = Names[rng.Next(Names.Length)];
        return rng.Next(14) switch
        {
            0 => $"has({name})",
            1 => $"{name} {(rng.Next(2) == 0 ? "=" : "!=")} null",
            2 => $"{name} in [{Literal(rng)}, {Literal(rng)}]",
            3 => $"{name} like '{(rng.Next(2) == 0 ? "x%" : "%5%")}'",
            4 => $"@service = '{(rng.Next(2) == 0 ? "shop" : "PAY")}'",
            5 => rng.Next(2) == 0 ? "@status = 'error'" : "@kind = 'client'",
            6 => $"@name in ['get', 'PUT', {Literal(rng)}]",
            7 => $"@duration {Operator(rng)} {rng.Next(8)}",
            8 => rng.Next(2) == 0 ? "@parent = null" : "@parent != null",
            _ => $"{name} {Operator(rng)} {Literal(rng)}",
        };
    }

    private static string Operator(Random rng) => rng.Next(8) switch { 0 => "!=", 1 => "<", 2 => "<=", 3 => ">", 4 => ">=", _ => "=" };

    private static string Literal(Random rng) => rng.Next(6) switch
    {
        0 => rng.Next(4).ToString(CultureInfo.InvariantCulture),
        1 => (rng.Next(3) * 5).ToString(CultureInfo.InvariantCulture),
        2 => rng.Next(2) == 0 ? "2.5" : "9007199254740993",
        3 => rng.Next(2) == 0 ? "true" : "false",
        _ => $"'{Words[rng.Next(Words.Length)]}'",
    };
}
