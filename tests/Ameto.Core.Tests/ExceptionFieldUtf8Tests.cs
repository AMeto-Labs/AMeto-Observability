using System.Text;
using Ameto.Core;
using Ameto.Testing;
using MessagePack;
using Xunit;
using static Ameto.Testing.ExceptionShapes;

namespace Ameto.Core.Tests;

/// <summary>
/// <see cref="ExceptionInfo.TryReadFieldUtf8"/> is <see cref="ExceptionInfo.ReadField"/> without
/// the string. A page of a segment judges a predicate on <c>@x.type</c> by it, and an aggregation
/// groups by it, for rows no event is built of — so what the one answers the other must, over
/// every shape the wire accepts (<see cref="ExceptionShapes"/>). Where
/// <see cref="ExceptionInfo.ReadField"/> throws, this one says it does not read, and its caller
/// reads the event: the fault is then the event's to raise, as it was.
/// </summary>
public sealed class ExceptionFieldUtf8Tests
{
    private static readonly ExceptionInfo.Field[] Fields =
    [
        ExceptionInfo.Field.Type, ExceptionInfo.Field.Message, ExceptionInfo.Field.StackTrace,
        ExceptionInfo.Field.InnerType, ExceptionInfo.Field.InnerMessage,
    ];

    public static TheoryData<string> Shapes() => [.. Payloads.Keys];

    private static void AssertReadsAs(string? expected, byte[] bytes, ExceptionInfo.Field field, string shape)
    {
        Assert.True(ExceptionInfo.TryReadFieldUtf8(bytes, field, out var utf8, out bool isNull), $"{shape}: {field} is not read");
        Assert.True(expected is null == isNull, $"{shape}: {field} is read as {(isNull ? "nothing" : "a text")}");
        if (expected is null) Assert.True(utf8.IsEmpty, $"{shape}: {field} is nothing, with bytes");
        else Assert.Equal(expected, Encoding.UTF8.GetString(utf8));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Every_field_is_the_text_ReadField_gives(string shape)
    {
        byte[] bytes = Payloads[shape];
        foreach (var field in Fields) AssertReadsAs(ExceptionInfo.ReadField(bytes, field), bytes, field, shape);
    }

    /// <summary>The premise of the theory above: the shapes do hold every field as a text and as nothing.</summary>
    [Fact]
    public void The_shapes_hold_every_field_both_ways()
    {
        foreach (var field in Fields)
        {
            int texts = 0, nothing = 0, defaulted = 0;
            foreach (byte[] bytes in Payloads.Values)
            {
                Assert.True(ExceptionInfo.TryReadFieldUtf8(bytes, field, out var utf8, out bool isNull));
                if (isNull) nothing++;
                else if (utf8.SequenceEqual("Exception"u8) && !bytes.AsSpan().Overlaps(utf8)) defaulted++;
                else texts++;
            }
            Assert.True(texts >= 3 && nothing >= 3, $"{field}: {texts} texts, {nothing} times nothing");
            // A type that is not there is "Exception", and so is the type of a legacy string; no other field has a default.
            bool isType = field is ExceptionInfo.Field.Type or ExceptionInfo.Field.InnerType;
            Assert.True(isType ? defaulted >= 2 : defaulted == 0, $"{field}: {defaulted} defaults");
        }
    }

    [Fact]
    public void No_payload_is_no_field()
    {
        foreach (var field in Fields)
        {
            Assert.True(ExceptionInfo.TryReadFieldUtf8(ReadOnlyMemory<byte>.Empty, field, out var utf8, out bool isNull));
            Assert.True(isNull);
            Assert.True(utf8.IsEmpty);
        }
    }

    /// <summary>The text is the payload's own bytes: nothing is copied, nothing is decoded.</summary>
    [Fact]
    public void A_text_is_the_bytes_of_the_payload()
    {
        byte[] bytes = Payloads["canonical"];
        foreach (var field in Fields)
        {
            Assert.True(ExceptionInfo.TryReadFieldUtf8(bytes, field, out var utf8, out bool isNull));
            Assert.False(isNull);
            Assert.True(bytes.AsSpan().Overlaps(utf8), $"{field} is a copy");
        }

        // What is not UTF-8 is handed over as it is: the reader of the bytes decodes it as a reader of the event does.
        byte[] invalid = Payloads["invalid utf8"];
        Assert.True(ExceptionInfo.TryReadFieldUtf8(invalid, ExceptionInfo.Field.Message, out var raw, out _));
        Assert.True(raw.IndexOf((byte)0xFF) >= 0);
        Assert.Equal(ExceptionInfo.ReadField(invalid, ExceptionInfo.Field.Message), Encoding.UTF8.GetString(raw));
    }

    // ── What ReadField throws on ───────────────────────────────────────────

    public static TheoryData<string, byte[]> Faulty()
    {
        var data = new TheoryData<string, byte[]>();
        foreach (object?[] row in ExceptionBytesContractTests.Malformed()) data.Add((string)row[0]!, (byte[])row[1]!);

        // The last value under a key is the one read: a fault before it is skipped over, a fault in it is one.
        data.Add("message twice, the last no string",  MapBytes(("type", "T"), ("msg", "first"), ("msg", 5)));
        data.Add("message twice, the first no string", MapBytes(("type", "T"), ("msg", 5), ("msg", "last")));
        data.Add("type twice, the last no string",     MapBytes(("type", "First"), ("type", true), ("msg", "m")));
        data.Add("inner integer message",              MapBytes(("type", "T"), ("inner", MapBytes(("type", "I"), ("msg", 7)))));
        data.Add("inner bool type, a message",         MapBytes(("type", "T"), ("inner", MapBytes(("type", false), ("msg", "im")))));
        data.Add("inner cut short",                    MapBytes(("type", "T"), ("inner", MapBytes(("type", "I"), ("msg", "inner message"))))[..^5]);
        data.Add("stack a list",                       Pack((ref MessagePackWriter w) => { w.WriteMapHeader(2); w.Write("type"); w.Write("T"); w.Write("stk"); w.WriteArrayHeader(1); w.Write("line"); }));
        return data;
    }

    [Theory]
    [MemberData(nameof(Faulty))]
    public void A_field_ReadField_throws_on_is_not_read_and_any_other_is_the_same(string shape, byte[] bytes)
    {
        foreach (var field in Fields)
        {
            string? expected = null;
            var fault = Record.Exception(() => { expected = ExceptionInfo.ReadField(bytes, field); });
            if (fault is null)
            {
                AssertReadsAs(expected, bytes, field, shape);
                continue;
            }

            Assert.False(ExceptionInfo.TryReadFieldUtf8(bytes, field, out var utf8, out bool isNull), $"{shape}: {field} is read, and ReadField throws {fault.GetType().Name}");
            Assert.True(isNull);
            Assert.True(utf8.IsEmpty);
        }
    }

    /// <summary>The premise of the theory above: both of its branches are taken, and one payload takes both.</summary>
    [Fact]
    public void The_faulty_payloads_fault_in_some_fields_and_read_in_others()
    {
        int thrown = 0, read = 0;
        foreach (object?[] row in Faulty())
        foreach (var field in Fields)
        {
            byte[] bytes = (byte[])row[1]!;
            if (Record.Exception(() => { ExceptionInfo.ReadField(bytes, field); }) is null) read++;
            else thrown++;
        }
        Assert.True(thrown >= 30 && read >= 20, $"{thrown} faults, {read} answers");

        byte[] one = MapBytes(("type", "T"), ("msg", true));
        Assert.True(ExceptionInfo.TryReadFieldUtf8(one, ExceptionInfo.Field.Type, out var type, out _));
        Assert.True(type.SequenceEqual("T"u8));
        Assert.False(ExceptionInfo.TryReadFieldUtf8(one, ExceptionInfo.Field.Message, out _, out _));
    }

    // ── The root's type and message, searched for a term ───────────────────

    private static readonly string[] Terms = ["T", "m", "exception", "boom", "last", "first", "bad", "\uFFFD", "ключ", "System", "plain", "zzzz"];

    /// <summary>
    /// <see cref="ExceptionInfo.TryRootTextContains"/> is <see cref="ExceptionInfo.RootTextContains"/>
    /// where that answers. A page of a segment turns rows down for free text by it, with no event
    /// built, so the two must say the same of every shape.
    /// </summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void A_term_is_in_the_root_where_RootTextContains_finds_it(string shape)
    {
        byte[] bytes = Payloads[shape];
        foreach (string term in Terms)
        {
            bool expected = ExceptionInfo.RootTextContains(bytes, term);
            Assert.True(ExceptionInfo.TryRootTextContains(bytes, term, out bool contains), $"{shape}: not read for '{term}'");
            Assert.True(expected == contains, $"{shape}: '{term}' is {(contains ? "found" : "not found")}");
        }
    }

    /// <summary>
    /// Where <see cref="ExceptionInfo.RootTextContains"/> throws, the search says it does not
    /// read and finds nothing; where it answers — a term the type holds is found before a faulty
    /// message is looked at — the answer is the same.
    /// </summary>
    [Theory]
    [MemberData(nameof(Faulty))]
    public void A_root_RootTextContains_throws_on_is_not_read(string shape, byte[] bytes)
    {
        foreach (string term in Terms)
        {
            bool expected = false;
            var fault = Record.Exception(() => { expected = ExceptionInfo.RootTextContains(bytes, term); });

            bool read = ExceptionInfo.TryRootTextContains(bytes, term, out bool contains);
            Assert.True(read == fault is null, $"{shape}: '{term}' is {(read ? "read" : "not read")}, and RootTextContains {(fault is null ? "answers" : "throws " + fault.GetType().Name)}");
            Assert.True(contains == expected, $"{shape}: '{term}'");
        }
    }

    /// <summary>The premise of the two theories above: a term is found and is not, and a faulty payload faults and answers.</summary>
    [Fact]
    public void The_terms_are_found_and_not_and_the_faulty_payloads_fault_and_answer()
    {
        int found = 0, missed = 0;
        foreach (byte[] bytes in Payloads.Values)
        foreach (string term in Terms)
        {
            if (ExceptionInfo.RootTextContains(bytes, term)) found++;
            else missed++;
        }
        Assert.True(found >= 40 && missed >= 40, $"{found} found, {missed} not");

        int thrown = 0, answered = 0, foundBeforeTheFault = 0;
        foreach (object?[] row in Faulty())
        foreach (string term in Terms)
        {
            byte[] bytes = (byte[])row[1]!;
            bool contains = false;
            if (Record.Exception(() => { contains = ExceptionInfo.RootTextContains(bytes, term); }) is not null) thrown++;
            else answered++;
            if (contains) foundBeforeTheFault++;
        }
        Assert.True(thrown >= 20 && answered >= 20 && foundBeforeTheFault >= 5, $"{thrown} faults, {answered} answers, {foundBeforeTheFault} of them found");

        byte[] one = MapBytes(("type", "T"), ("msg", true));
        Assert.True(ExceptionInfo.TryRootTextContains(one, "t", out bool inType));
        Assert.True(inType);
        Assert.False(ExceptionInfo.TryRootTextContains(one, "m", out bool inMessage));
        Assert.False(inMessage);
    }

    [Fact]
    public void Searching_the_root_allocates_nothing()
    {
        ReadOnlyMemory<byte> bytes = Payloads["canonical"];
        int found = 0;
        void Search()
        {
            if (ExceptionInfo.TryRootTextContains(bytes, "boom", out bool boom) && boom) found++;
            if (ExceptionInfo.TryRootTextContains(bytes, "zzzz", out bool none) && none) found++;
        }

        for (int i = 0; i < 100; i++) Search();
        found = 0;
        // Searched in up to five windows, the fewest held to nothing (AllocationWindows).
        var searching = AllocationWindows.Measure(below: 1, _ => { for (int i = 0; i < 1_000; i++) Search(); });
        Assert.True(searching.Fewest == 0, $"2 000 searches allocated on the heap in every window: {searching}");
        Assert.True(found >= 1_000);
    }

    [Fact]
    public void Reading_a_field_allocates_nothing()
    {
        ReadOnlyMemory<byte> bytes = Payloads["canonical"];
        long seen = 0;
        void Read()
        {
            foreach (var field in Fields)
                if (ExceptionInfo.TryReadFieldUtf8(bytes, field, out var utf8, out _)) seen += utf8.Length;
        }

        for (int i = 0; i < 100; i++) Read();
        // Read in up to five windows, the fewest held to nothing (AllocationWindows).
        var reading = AllocationWindows.Measure(below: 1, _ => { for (int i = 0; i < 1_000; i++) Read(); });
        Assert.True(reading.Fewest == 0, $"5 000 fields read allocated on the heap in every window: {reading}");
        Assert.True(seen > 0);
    }
}
