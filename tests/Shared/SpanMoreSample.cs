using System.Buffers;
using Ameto.Tracing;
using MessagePack;

namespace Ameto.Testing;

/// <summary>
/// WHAT A SPAN HAS BESIDES ITS ATTRIBUTES, as a test says it, and the bytes of it as <see cref="SpanMore"/> describes them, written here by that
/// description alone.
/// </summary>
internal sealed class SpanMoreSample
{
    public sealed record Event(long? At, string Name, params (string Key, object? Value)[] Attributes);

    public sealed record Link(TraceId Trace, SpanId Span, params (string Key, object? Value)[] Attributes);

    public string? Status;
    public List<Event> Events = [];
    public List<Link>  Links  = [];

    /// <summary>What the sender says that it dropped, and what the server left out: of the events, of the links.</summary>
    public long DroppedEvents, DroppedLinks, LeftOutEvents, LeftOutLinks;

    public static Event Exception(long at, string type, string message, string stack) =>
        new(at, "exception", ("exception.type", type), ("exception.message", message), ("exception.stacktrace", stack));

    public byte[] Bytes()
    {
        long[] counts = [DroppedEvents, DroppedLinks, LeftOutEvents, LeftOutLinks];
        int last  = Array.FindLastIndex(counts, static c => c != 0);
        int parts = last >= 0 ? 4 + last : Links.Count > 0 ? 3 : Events.Count > 0 ? 2 : Status is not null ? 1 : 0;
        if (parts == 0) return [];

        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.WriteArrayHeader(parts);
        w.Write(Status);
        if (parts > 1)
        {
            w.WriteArrayHeader(Events.Count);
            foreach (var e in Events)
            {
                w.WriteArrayHeader(3);
                if (e.At is { } at) w.Write(at);
                else                w.WriteNil();
                w.Write(e.Name);
                Write(ref w, e.Attributes);
            }
        }
        if (parts > 2)
        {
            w.WriteArrayHeader(Links.Count);
            var id = new byte[16];
            foreach (var link in Links)
            {
                w.WriteArrayHeader(3);
                link.Trace.WriteTo(id);
                w.Write(id);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(id, link.Span.RawValue);
                w.Write(id.AsSpan(0, 8));
                Write(ref w, link.Attributes);
            }
        }
        for (int part = 3; part < parts; part++) w.Write(counts[part - 3]);
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(ref MessagePackWriter w, (string Key, object? Value)[] attributes)
    {
        w.WriteMapHeader(attributes.Length);
        foreach (var (key, value) in attributes)
        {
            w.Write(key);
            switch (value)
            {
                case null:     w.WriteNil(); break;
                case string s: w.Write(s);   break;
                case bool b:   w.Write(b);   break;
                case int n:    w.Write(n);   break;
                case long n:   w.Write(n);   break;
                case double d: w.Write(d);   break;
                default: throw new ArgumentException(value.GetType().Name);
            }
        }
    }

    /// <summary>What the bytes say, read by the same description. Throws for what is none.</summary>
    public static SpanMoreSample Of(ReadOnlyMemory<byte> more)
    {
        var sample = new SpanMoreSample();
        if (more.IsEmpty) return sample;
        var r     = new MessagePackReader(more);
        int parts = r.ReadArrayHeader();
        sample.Status = r.ReadString();
        for (int left = parts > 1 ? r.ReadArrayHeader() : 0; left > 0; left--)
        {
            if (r.ReadArrayHeader() != 3) throw new InvalidDataException("an event is of three");
            sample.Events.Add(new Event(r.TryReadNil() ? null : r.ReadInt64(), r.ReadString()!, Pairs(ref r)));
        }
        for (int left = parts > 2 ? r.ReadArrayHeader() : 0; left > 0; left--)
        {
            if (r.ReadArrayHeader() != 3) throw new InvalidDataException("a link is of three");
            var trace = TraceId.Parse(r.ReadBytes()!.Value.ToArray());
            sample.Links.Add(new Link(trace, SpanId.Parse(r.ReadBytes()!.Value.ToArray()), Pairs(ref r)));
        }
        if (parts > 3) sample.DroppedEvents = r.ReadInt64();
        if (parts > 4) sample.DroppedLinks  = r.ReadInt64();
        if (parts > 5) sample.LeftOutEvents = r.ReadInt64();
        if (parts > 6) sample.LeftOutLinks  = r.ReadInt64();
        if (!r.End) throw new InvalidDataException("there is more behind it");
        return sample;
    }

    private static (string, object?)[] Pairs(ref MessagePackReader r)
    {
        var pairs = new (string, object?)[r.ReadMapHeader()];
        for (int i = 0; i < pairs.Length; i++)
        {
            string key = r.ReadString()!;
            pairs[i] = (key, r.NextMessagePackType switch
            {
                MessagePackType.Nil     => r.TryReadNil() ? null : throw new InvalidDataException(),
                MessagePackType.String  => r.ReadString(),
                MessagePackType.Boolean => r.ReadBoolean(),
                MessagePackType.Float   => r.ReadDouble(),
                MessagePackType.Integer => r.ReadInt64(),
                var other               => throw new InvalidDataException(other.ToString()),
            });
        }
        return pairs;
    }

    // ── At random ─────────────────────────────────────────────────────────────

    private static readonly string[] Texts = ["", "x", "The bank did not answer in 280 ms", "Банк не ответил за 280 мс", "注文 🚀", new('s', 700), new('ы', 320)];

    /// <summary>Some of all there may be of it, mostly little.</summary>
    public static SpanMoreSample Next(Random rng)
    {
        var sample = new SpanMoreSample { Status = rng.Next(3) == 0 ? null : Texts[rng.Next(1, Texts.Length)] };
        for (int left = rng.Next(4) switch { 0 => 0, 1 => rng.Next(40), _ => rng.Next(4) }; left > 0; left--)
            sample.Events.Add(rng.Next(3) == 0
                ? Exception(rng.NextInt64(-5, 10_000_000_000), Texts[rng.Next(Texts.Length)], Texts[rng.Next(Texts.Length)], "   at Shop.Orders.Run()\n   at Shop.Main() " + rng.Next(5))
                : new Event(rng.Next(5) == 0 ? null : rng.NextInt64(-1_000, 3_000_000_000), rng.Next(6) == 0 ? Texts[rng.Next(Texts.Length)] : "retry.scheduled", Pairs(rng)));
        for (int left = rng.Next(5) == 0 ? rng.Next(1, 20) : 0; left > 0; left--)
            sample.Links.Add(new Link(new TraceId((ulong)rng.NextInt64(), (ulong)rng.NextInt64()), new SpanId((ulong)rng.NextInt64()), Pairs(rng)));
        if (rng.Next(5) == 0) sample.DroppedEvents = rng.Next(300);
        if (rng.Next(9) == 0) sample.DroppedLinks  = rng.Next(300);
        if (rng.Next(9) == 0) sample.LeftOutEvents = rng.Next(300);
        if (rng.Next(9) == 0) sample.LeftOutLinks  = rng.Next(300);
        return sample;
    }

    /// <summary>For what carries them and is not to look at them: some as they should be, and others no reader would know.</summary>
    /// <param name="longest">Now and then, about as many.</param>
    public static byte[] BytesOf(Random rng, int longest = 200)
    {
        if (rng.Next(3) > 0) return Next(rng).Bytes();
        var bytes = new byte[rng.Next(12) == 0 ? longest - rng.Next(longest / 3) : rng.Next(60)];
        rng.NextBytes(bytes);
        return bytes;
    }

    private static (string, object?)[] Pairs(Random rng) =>
        [.. Enumerable.Range(0, rng.Next(4)).Select(i => ("key." + i, (object?)(rng.Next(6) switch
        {
            0 => null,
            1 => rng.Next(2) == 0,
            2 => rng.Next(-5, 100_000),
            3 => rng.NextInt64(),
            4 => rng.NextDouble(),
            _ => Texts[rng.Next(Texts.Length)],
        })))];
}
