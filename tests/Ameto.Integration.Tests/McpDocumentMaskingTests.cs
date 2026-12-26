using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;

namespace Ameto.Integration.Tests;

/// <summary>
/// A rule on a name inside a document: a JSON or an XML a service logged as text is masked as the object it spells would
/// be, wherever an answer shows it. None of these needs a host.
/// </summary>
public sealed class McpDocumentMaskingTests
{
    private const string Pin = "S3CR3T-7788";
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("a secret for tests, thirty-two b.");

    private static McpMaskRule Rule(string field, MaskAction action = MaskAction.Hash, params string[] services) =>
        new() { Id = Guid.NewGuid().ToString("N"), Field = field, Action = action, Services = services };

    private static MaskingPolicy Policy(params McpMaskRule[] rules) =>
        new(McpMaskingMode.Standard, rules, MaskDetectors.All, Secret, new TokenVault());

    private static MaskingPolicy Strict(params McpMaskRule[] rules) =>
        new(McpMaskingMode.Strict, rules, MaskDetectors.All, Secret, new TokenVault());

    /// <summary>The one property of an event as a search shows it.</summary>
    private static string Shown(MaskingPolicy policy, object? value, string name = "Body", string service = "pay-api", MaskStats? stats = null) =>
        policy.Mask(new LogEvent
        {
            Id              = new EventId(1_000, 1, 1),
            Timestamp       = new DateTimeOffset(EventIdGenerator.Epoch, TimeSpan.Zero).AddMilliseconds(1_000),
            Level           = LogLevel.Information,
            MessageTemplate = "x",
            Properties      = new() { [name] = value },
            ServiceName     = service,
        }, stats ?? new MaskStats()).Properties.Single().Value;

    private static string TokenOf(MaskingPolicy policy, object value) => Shown(policy, value, "Pin");

    /// <summary>
    /// The detectors look through a document after the rules have put their tokens in it. Of so many values the HMACs of some are
    /// digits a detector takes for a number of its own: none of these tokens is hidden again, and each is the value's in a property of its own.
    /// </summary>
    [Fact]
    public void ATokenInADocument_IsNoFindOfADetector()
    {
        var policy = Policy(Rule("Pin"));
        for (int i = 0; i < 20_000; i++)
        {
            string value = "value " + i, token = TokenOf(policy, value);
            var    stats = new MaskStats();
            Assert.Equal($$"""{"Pin":"{{token}}"}""", policy.MaskGroupKey("Body", $$"""{"Pin":"{{value}}"}""", stats));
            Assert.Equal($"<a><Pin>{token}</Pin></a>", policy.MaskGroupKey("Body", $"<a><Pin>{value}</Pin></a>", stats));
            Assert.Equal((2, 0), (stats.Total, stats.Count(MaskReason.Detector)));
        }
    }

    /// <summary>No eleven decimal digits in a row, and any other token as the HMAC has it.</summary>
    [Theory]
    [InlineData("123456789012", "h:12345e789012")]
    [InlineData("a12345678901", "h:a1234f678901")]
    [InlineData("12345678901f", "h:12345e78901f")]
    [InlineData("000000000000", "h:00000a000000")]
    [InlineData("999999999999", "h:99999b999999")]
    [InlineData("1a3456789012", "h:1a3456789012")]
    [InlineData("1234567890b2", "h:1234567890b2")]
    [InlineData("12345c789012", "h:12345c789012")]
    [InlineData("91c0e2aa5d17", "h:91c0e2aa5d17")]
    public void ATokenHasNoElevenDecimalDigitsInARow(string hmac, string token) =>
        Assert.Equal(token, MaskToken.Format(MaskToken.Of([.. Convert.FromHexString(hmac), 0xFF, 0xFF])));

    // ── JSON ──────────────────────────────────────────────────────────────────

    [Fact]
    public void AHiddenNameInJson_IsATokenThere_TheSameAsInAPropertyOfItsOwn()
    {
        var policy = Policy(Rule("Pin"));
        string shown = Shown(policy, $$"""{ "order": { "id": 5, "Pin": "{{Pin}}" }, "items": [ { "pin": 4321 }, { "sku": "A-1" } ] }""");

        Assert.Equal($$"""{"order":{"id":5,"Pin":"{{TokenOf(policy, Pin)}}"},"items":[{"pin":"{{TokenOf(policy, 4321)}}"},{"sku":"A-1"}]}""", shown);
        Assert.StartsWith("h:", TokenOf(policy, Pin));
    }

    [Fact]
    public void WhatARuleLeaves_IsWhatItLeavesOfAProperty()
    {
        string text = $$"""{"Pin":"{{Pin}}","n":1}""";
        Assert.Equal("""{"n":1}""", Shown(Policy(Rule("Pin", MaskAction.Remove)), text));

        string cut = Shown(Policy(Rule("Pin", MaskAction.KeepLast4)), text);
        Assert.Contains("7788", cut);
        Assert.DoesNotContain("S3CR3T", cut);
        Assert.Contains(Shown(Policy(Rule("Pin", MaskAction.KeepLast4)), Pin, "Pin"), cut);

        // Of a list each value, and an object whole: neither shows what is in it.
        string list = Shown(Policy(Rule("Pin", MaskAction.KeepLast4)), $$"""{"Pin":["{{Pin}}",{"a":"{{Pin}}"}]}""");
        Assert.DoesNotContain("S3CR3T", list);
        Assert.Contains("7788", list);
        Assert.Equal("""{"Pin":"(hidden)","n":1}""", Shown(Policy(Rule("Pin")), $$"""{"Pin":{"a":"{{Pin}}"},"n":1}"""));
        Assert.Equal("""{"Pin":null}""", Shown(Policy(Rule("Pin"), Rule("x")), """{"Pin":null}"""));
    }

    [Fact]
    public void WhatIsNotHidden_IsWrittenAsItWas()
    {
        var policy = Policy(Rule("Pin", MaskAction.Remove));
        // One document to a line, half a character, escapes, and numbers no type holds.
        Assert.Equal("{\"n\":1}\n{}\n[2]", Shown(policy, $$"""{"n":1}{{'\n'}}{"Pin":"{{Pin}}"}{{'\n'}}[2]"""));
        Assert.Equal("""{"a":"line\nbreak \ud83d","b":"\u0041\/","n":[1E3,12345678901234567890123,1.50]}""",
                     Shown(policy, $$"""{"a":"line\nbreak \ud83d","Pin":"{{Pin}}","b":"\u0041\/","n":[1E3,12345678901234567890123,1.50]}"""));
    }

    [Fact]
    public void ADocumentInADocument_IsLookedThroughSoFar_AndHiddenPastIt()
    {
        static string Nested(int times)
        {
            string text = $$"""{"Pin":"{{Pin}}","x":"last"}""";
            for (int i = 1; i < times; i++) text = JsonSerializer.Serialize(new { a = text });
            return text;
        }
        var policy = Policy(Rule("Pin"));
        string six = Shown(policy, Nested(6));
        Assert.DoesNotContain(Pin, six);
        Assert.Contains("last", six);
        var stats = new MaskStats();
        string seven = Shown(policy, Nested(7), stats: stats);
        Assert.DoesNotContain("last", seven);
        Assert.Contains("(hidden)", seven);
        Assert.Contains(MaskStats.TooDeep, stats.ByDetector.Keys);
    }

    /// <summary>
    /// The commonest text that is no document to a reader: a page, with tags that are never closed. Every name was once
    /// compared under every tag open so far, and a page of search results took seconds to look through.
    /// </summary>
    [Fact]
    public void Pages_CostAnAnswerLittle()
    {
        var policy = Policy(Rule("*Password*", MaskAction.Remove), Rule("*Secret*", MaskAction.Remove), Rule("Pin"));
        string page = "<!DOCTYPE html>\n<html><head><meta charset=utf-8><title>Error</title></head><body>" +
            string.Concat(Enumerable.Range(0, 60).Select(static i => $"<div class=\"row r{i}\"><input type=text name=f{i}><br><img src=\"/i/{i}.png\">Text &amp; more</div>")) + "</body></html>";
        var answer = new MaskStats();
        for (int i = 0; i < 300; i++) Assert.Equal(page, Shown(policy, page, stats: new MaskStats(answer)));
        Assert.True(answer.Search.Done < 60_000_000, $"{answer.Search.Done}");
        Assert.EndsWith("…(cut)", Shown(policy, page.Replace("name=f50", "name=f50 pin=5")));
    }

    [Fact]
    public void ARule_IsAboutAPath_AndPositionsAreNoPartOfIt()
    {
        var policy = Policy(Rule("Body.order.code"));
        Assert.DoesNotContain(Pin, Shown(policy, $$$"""{"order":{"code":"{{{Pin}}}"}}"""));
        Assert.DoesNotContain(Pin, Shown(policy, $$"""[{"order":[{"code":"{{Pin}}"}]}]"""));
        // Another place in the document, and the same in another property, are other paths.
        Assert.Equal($$"""{"code":"{{Pin}}"}""", Shown(policy, $$"""{"code":"{{Pin}}"}"""));
        Assert.Equal($$$"""{"order":{"code":"{{{Pin}}}"}}""", Shown(policy, $$$"""{"order":{"code":"{{{Pin}}}"}}""", "Answer"));
    }

    [Fact]
    public void ARuleForOneService_HidesNothingInAnother()
    {
        var policy = Policy(Rule("Pin", MaskAction.Hash, "pay-api"));
        string text = $$"""{"Pin":"{{Pin}}"}""";
        Assert.DoesNotContain(Pin, Shown(policy, text));
        Assert.Equal(text, Shown(policy, text, service: "other-api"));
        string broken = $$"""{ Pin = {{Pin}} }""";
        Assert.DoesNotContain(Pin, Shown(policy, broken));
        Assert.Equal(broken, Shown(policy, broken, service: "other-api"));
        Assert.DoesNotContain(Pin, policy.MaskValue(policy.PlaceOf("Body"), broken, new MaskStats()));
        Assert.Equal(broken, policy.MaskValue(policy.PlaceOf("Body", ["other-api"]), broken, new MaskStats()));
    }

    [Theory]
    [InlineData("""{"P\u0069n":"{pin}"}""")]                                  // an escape in the name
    [InlineData("""{"Pin":"x","Pin":"{pin}"}""")]                             // the name twice
    [InlineData("""{"a":"{\"Pin\":\"{pin}\"}"}""")]                           // a document in a document
    [InlineData("""{"a":"{\"b\":\"{\\\"Pin\\\":\\\"{pin}\\\"}\"}"}""")]      // and in that one another
    [InlineData("""{"a":"<r><Pin>{pin}</Pin></r>"}""")]                       // of the other kind
    [InlineData("""  [ 1, { "Pin" : "{pin}" } ]""")]
    [InlineData("""{"n":1}{"Pin":"{pin}"}""")]                                // one after another
    [InlineData("""{"a":1,/* c */"Pin":"{pin}",}""")]                         // what a lenient writer leaves
    [InlineData("\uFEFF{\"Pin\":\"{pin}\"}")]
    [InlineData("""<r><Pin>{pin}</Pin></r>""")]
    [InlineData("""<r Pin="{pin}"/>""")]
    [InlineData("""<s:r xmlns:s="urn:s"><s:Pin>{pin}</s:Pin></s:r>""")]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE r [<!ELEMENT r ANY>]><r><Pin><![CDATA[{pin}]]></Pin></r>""")]
    [InlineData("""<r><Pin><inner>{pin}</inner></Pin></r>""")]
    [InlineData("""<r>{"Pin":"{pin}"}</r>""")]
    [InlineData("""<r a='{"Pin":"{pin}"}'/>""")]
    [InlineData("""<Pin>{pin}</Pin>""")]
    [InlineData("""<r><!-- <Pin>{pin}</Pin> --><a>1</a></r>""")]                // put out of use, and still there
    [InlineData("""<!-- <Pin>{pin}</Pin> --><r><a>1</a></r><!-- end -->""")]
    [InlineData("""{"a":1 /* "Pin":"{pin}" */}""")]
    [InlineData("{\n  // \"Pin\": \"{pin}\",\n  \"a\": 1\n}")]
    [InlineData("""{"a": /* Pin = {pin} */ 1}""")]
    [InlineData("""{"Pin": /* {pin} */ "{pin}"}""")]
    [InlineData("""<r><Pin><!-- {pin} --></Pin></r>""")]
    [InlineData("""<r><a><![CDATA[{"x":"a]]]]><![CDATA[>b","Pin":"{pin}"}]]></a></r>""")]  // "]]>" in a CDATA section
    [InlineData("""<r><a>{"x":1,<!-- c -->"Pin":"{pin}"}</a></r>""")]
    [InlineData("""<?pay Pin="{pin}"?><r><a>1</a></r>""")]
    [InlineData("""<r><?Pin {pin}?><a>1</a></r>""")]
    [InlineData("""<!DOCTYPE r [<!ENTITY Pin "{pin}">]><r><a>1</a></r>""")]
    // No document at all, or none any more: the ways an object is printed, and what follows a break.
    [InlineData("""{ Id = 5, Pin = {pin} }""")]
    [InlineData("""{ Id = 5, Holder = Holder { Pin = {pin} } }""")]
    [InlineData("""{id=5, Pin={pin}}""")]
    [InlineData("""{'id': 5, 'Pin': '{pin}'}""")]
    [InlineData("""{id: 5, Pin: "{pin}"}""")]
    [InlineData("""{"id"=>5, "Pin"=>"{pin}"}""")]
    [InlineData("""[Pin] => {pin}""")]
    [InlineData("""[12:30:11 INF] Pin: {pin}, started""")]
    [InlineData("""{"n": tru, "P\u0069n": "{pin}"}""")]
    [InlineData("""{"n": tru, "Pin" : "{pin}"}""")]
    [InlineData("""{"n": tru, "note": "}}}", "Pin": "{pin}"}""")]
    [InlineData("""{"id":1,"inner":"{\u0022id\u0022:5,\u0022Pin\u0022:\u0022{pin}\u0022,\u0022no""")]
    [InlineData("""{"id":1,"inner":"{\"a\":\"{\\u0022Pin\\u0022:\\u0022{pin}\\u0022,\\u0022no""")]
    [InlineData("""{"id":1,"inner":"\u003Cr\u003E\u003CPin\u003E{pin}\u003C/Pin\u003E""")]
    [InlineData("""{"id":1,"inner":"a\nPin: {pin}""")]
    [InlineData("""{"id":1,"inner":"C:\\Pin: {pin}""")]
    [InlineData("""<r><a></b><c>&lt;Pin&gt;{pin}&lt;/Pin&gt;</c></r>""")]
    [InlineData("""<r><a></b><c>&amp;lt;s:Pin&amp;gt;{pin}</c></r>""")]
    [InlineData("""<r><a></b><c>&#x3C;&#80;in&#62;{pin}</c></r>""")]
    [InlineData("""<r><a></b><c note="a > b" Pin="{pin}"/></r>""")]
    [InlineData("""<r><a>{&quot;id&quot;:5,&quot;Pin&quot;:&quot;{pin}&quot;,&quot;note&quot;:&quot;aaa""")]
    [InlineData("""<r><a>1</a></r><r><Pin>{pin}</Pin></r>""")]
    [InlineData("""<r/>{"Pin":"{pin}"}""")]
    public void AHiddenValue_DoesNotLeave_WhateverTheSpelling(string text)
    {
        var policy = Policy(Rule("Pin"));
        string stored = text.Replace("{pin}", Pin);
        Assert.DoesNotContain(Pin, Shown(policy, stored));
        // In an object and in a list, which hold texts too.
        Assert.DoesNotContain(Pin, Shown(policy, new Dictionary<string, object?> { ["inner"] = stored }));
        Assert.DoesNotContain(Pin, Shown(policy, new object?[] { stored }));
    }

    [Fact]
    public void WithNothingToHideInIt_ATextIsSentAsItIsStored()
    {
        var policy = Policy(Rule("Pin"), Rule("Body.Kept", MaskAction.Keep));
        foreach (string text in (string[])
                 ["""{ "a" : 1.0,  "b" : [ ] }""", "<r>\n  <a/> <!-- c -->\n</r>", "[12:30:11 INF] order 5 started", "<none>", "[Pins] 5", "{ a = 5, Pins = 6 }", "{UserId} paid", "[", "\"", "{", "<", " ", ""])
            Assert.Equal(text, Shown(policy, text));
        // And with no rule that hides, no document is read.
        string plain = $$"""{ "Pin" : "{{Pin}}" }""";
        Assert.Equal(plain, Shown(Policy(Rule("Other", MaskAction.Keep)), plain));
    }

    /// <summary>A name in words, and one with punctuation in it, are found where they are quoted or stand alone.</summary>
    [Fact]
    public void ANameOfSeveralWords_IsFoundInABrokenDocument()
    {
        foreach (string name in (string[])["Card Number", "Card(No)", "Card/No"])
            foreach (string text in (string[])[$$"""{"n": tru, "{{name}}": "{{Pin}}"}""", $$"""{'n': 1, '{{name}}': '{{Pin}}'}"""])
                Assert.DoesNotContain(Pin, Shown(Policy(Rule(name)), text));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Card Number")), $$"""{ Id = 5, Card Number = {{Pin}} }"""));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Pin")), $$"""{ Id = 5, --Pin={{Pin}} }"""));
        // The rule a dotted name is hidden by, and one that needs the names before it.
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("card")), $$"""{ card.number = {{Pin}} }"""));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("*.card.no")), $$"""{ Order = { note = "}", Card = { }, x = 1, No = {{Pin}} } }"""));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Body*no")), $$"""{ Order = { No = {{Pin}} } }"""));
        Assert.Contains(Pin, Shown(Policy(Rule("*.card.no")), $$"""{ No = {{Pin}}, Card = 1 }"""));
        // An object with no sign before it, and a name after a backslash that could be a tab's.
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Holder")), $$"""{ id: 5 Holder { name: {{Pin}} } }"""));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("token")), $$"""{"n": tru, "at": "C:\\token: {{Pin}}"}"""));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("token")), $$"""{"n": tru, "at": "a\ttoken: {{Pin}}"}"""));
    }

    /// <summary>
    /// A rule on something inside an element that is kept is about that, as it is about a property of an object that is kept:
    /// what is sent as stored under a <c>keep</c> is a text.
    /// </summary>
    [Fact]
    public void AKeepOnAnElement_OpensNothingARuleHidesInIt()
    {
        var policy = Policy(Rule("Pin"), Rule("Holder", MaskAction.Keep), Rule("inner", MaskAction.Keep));
        string holder = $"<Holder><Pin>{Pin}</Pin><Name>n</Name></Holder>";
        Assert.DoesNotContain(Pin, Shown(policy, $"<Reply>{holder}</Reply>"));
        Assert.DoesNotContain(Pin, policy.MaskMarkup(policy.PlaceOf("Body.Reply"), "Holder", holder, new MaskStats()));
        Assert.DoesNotContain(Pin, Shown(policy, $$$"""{"Holder":{"Pin":"{{{Pin}}}"}}"""));

        // The text of the place itself goes as it is, in a search and in a cell alike.
        string inner = $$"""{"Pin":"{{Pin}}"}""";
        Assert.Equal(inner, policy.MaskValue(policy.PlaceOf("Body.inner"), inner, new MaskStats()));
        foreach (string text in (string[])[JsonSerializer.Serialize(new { inner }), $"<r><inner>{inner}</inner></r>", $"<r inner='{inner}'/>"])
            Assert.Contains(Pin, Shown(policy, text));
    }

    /// <summary>
    /// Whoever writes an event writes the document in it: one nested thousands deep, and one with thousands of names under a
    /// long one, took minutes to compare with the rules.
    /// </summary>
    [Fact]
    public void ADocumentMadeToKeepTheSearchBusy_IsHiddenPastABound()
    {
        var policy = Policy(Rule("*Password*", MaskAction.Remove), Rule("*Secret*", MaskAction.Remove), Rule("Authorization", MaskAction.Remove));
        static string Many(string text, int times) => string.Concat(Enumerable.Repeat(text, times));
        string names   = string.Concat(Enumerable.Range(0, 5_000).Select(static i => $"\"n{i}\":1,"));
        string longest = new('a', 30_000), chain = Many($"{{\"{new string('b', 90)}\":", 5);

        foreach (var (text, bounded) in ((string, bool)[])
                 [
                     (Many("{\"a\":", 9_000) + "1" + Many("}", 9_000), true),
                     (Many("[", 9_000) + "1" + Many("]", 9_000), true),
                     (Many("{\"a\":", 9_000), true),
                     ($"{{\"{longest}\":{{{names}\"z\":\"last\"}}}}", true),
                     ($"<r><{longest}>{Many("<n1/>", 5_000)}<z>last</z></{longest}></r>", true),
                     ("{x" + Many("{\"a\":", 127) + names, false),
                     ("{" + Many("\"a\" = ", 8_000), false),
                     ("{" + Many("a ", 30_000) + "=", false),
                     ("{\"" + new string('a', 60_000), false),
                 ])
        {
            var stats = new MaskStats();
            string shown = Shown(policy, text, stats: stats);
            Assert.Equal(bounded, stats.ByDetector.ContainsKey(MaskStats.TooDeep));
            if (bounded) Assert.DoesNotContain("last", shown); else Assert.Equal(text, shown);
        }

        // The bound is an answer's, all its events together.
        var answer = new MaskStats();
        string wide = $"{chain}{{{names}\"z\":\"last\"}}{Many("}", 5)}";
        int whole = 0;
        while (whole < 1_000 && Shown(policy, wide, stats: new MaskStats(answer)).Contains("last", StringComparison.Ordinal)) whole++;
        Assert.InRange(whole, 1, 100);
        Assert.Contains("last", Shown(policy, wide));

        // One that does not read, and comments, are part of it.
        string broken = $"{{x {names}\"z\":\"last\"";
        Assert.Contains("last", Shown(policy, broken));
        string stopped = Shown(policy, broken, stats: new MaskStats(answer));
        Assert.DoesNotContain("last", stopped);
        Assert.EndsWith("…(cut)", stopped);
        Assert.DoesNotContain("last", Shown(policy, "[1 /* z: last */]", stats: new MaskStats(answer)));
    }

    [Fact]
    public void AKeepOnTheProperty_SendsItAsStored_AndOneInsideDoesNotOpenWhatARuleHides()
    {
        string text = $$"""{ "Pin": "{{Pin}}" }""";
        Assert.Equal(text, Shown(Policy(Rule("Pin"), Rule("Body", MaskAction.Keep)), text));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Pin"), Rule("Body.Pin", MaskAction.Keep)), text));
        Assert.DoesNotContain(Pin, Shown(Policy(Rule("Body"), Rule("Body.Pin", MaskAction.Keep)), text));
    }

    [Fact]
    public void InStrictMode_ATextNoRuleKeeps_IsHiddenWhole()
    {
        string text = $$"""{"Pin":"{{Pin}}","n":1}""";
        Assert.Matches("^h:[0-9a-f]{12}$", Shown(Strict(Rule("Pin")), text));
        // Let through from above, it is looked through like any in Standard mode.
        string shown = Shown(Strict(Rule("Pin"), Rule("Body", MaskAction.Keep)), new Dictionary<string, object?> { ["raw"] = text });
        Assert.DoesNotContain(Pin, shown);
    }

    [Fact]
    public void WhatWasHiddenInADocument_IsCounted_ByTheRuleThatHidIt()
    {
        var rule  = Rule("Pin");
        var stats = new MaskStats();
        Shown(Policy(rule), $$"""{"Pin":"{{Pin}}","a":[{"Pin":"other"}]}""", stats: stats);
        Assert.Equal(2, stats.Total);
        Assert.Equal(2, stats.Count(MaskReason.Rule));
    }

    // ── Documents that are not whole ──────────────────────────────────────────

    public static TheoryData<string> Whole => new()
    {
        $$"""{"a":{"n":12.5,"t":true},"Pin":"{{Pin}}","b":[{"Pin":"{{Pin}}"}],"z":null}""",
        $$"""{"wrap":"{\"n\":1,\"Pin\":\"{{Pin}}\",\"m\":2}","k":1}""",
        $$"""{"wrap":"<r><Pin>{{Pin}}</Pin></r>","k":1}""",
        JsonSerializer.Serialize(new { id = 1, inner = JsonSerializer.Serialize(new { a = "ы", inner = JsonSerializer.Serialize(new { Pin }), Pin }) }),
        JsonSerializer.Serialize(new { id = 1, inner = $"<r><Pin>{Pin}</Pin></r>" }),
        new { Id = 5, Pin, Note = "n" }.ToString()!,
        $$"""<r><a n="1">text</a><Pin>{{Pin}}</Pin><b Pin="{{Pin}}">x</b></r>""",
        $$"""<s:r xmlns:s="urn:s"><s:b s:Pin="{{Pin}}"/><s:Pin>{{Pin}}</s:Pin></s:r>""",
        $$"""<r><a>{"n":1,"Pin":"{{Pin}}"}</a></r>""",
        $$"""<r><a><![CDATA[{"Pin":"{{Pin}}"}]]></a><Pin><![CDATA[{{Pin}}]]></Pin></r>""",
    };

    /// <summary>A service cuts a long body where its limit falls, which may be anywhere.</summary>
    [Theory]
    [MemberData(nameof(Whole))]
    public void ADocumentCutAnywhere_ShowsNothingOfAHiddenValue(string text)
    {
        foreach (var policy in (MaskingPolicy[])
                 [Policy(Rule("Pin")), Policy(Rule("*.Pin", MaskAction.Remove))])
            for (int length = 1; length <= text.Length; length++)
            {
                string shown = Shown(policy, text[..length]);
                Assert.False(shown.Contains("S3C", StringComparison.Ordinal), $"cut at {length}: {shown}");
            }
    }

    /// <summary>One character of it is another: a document that breaks off in its middle, with the rest still there.</summary>
    [Theory]
    [MemberData(nameof(Whole))]
    public void ADocumentBrokenAnywhereButInTheName_ShowsNothingOfAHiddenValue(string text)
    {
        var policy = Policy(Rule("Pin"));
        for (int at = 1; at < text.Length; at++)
            foreach (char wrong in "x'#")
            {
                string broken = string.Concat(text.AsSpan(0, at), wrong.ToString(), text.AsSpan(at + 1));
                // A name with another letter in it is another name, and a sign lost beside it leaves no name at all. A
                // text that does not begin as a document does is none.
                if (Near(text, at) || text[at] is '{' or '<' || text.AsSpan(at).StartsWith(@"\u003C")) continue;
                string shown = Shown(policy, broken);
                Assert.False(shown.Contains(Pin, StringComparison.Ordinal), $"'{wrong}' at {at}: {broken} → {shown}");
            }

        static bool Near(string text, int at)
        {
            for (int i = text.IndexOf("Pin", StringComparison.Ordinal); i >= 0; i = text.IndexOf("Pin", i + 1, StringComparison.Ordinal))
                if (at >= i - 7 && at <= i + 10) return true;
            return false;
        }
    }

    [Fact]
    public void ABrokenDocument_IsFollowedToTheObjectAHiddenNameStandsIn()
    {
        var policy = Policy(Rule("Body.order.code"));
        string shown = Shown(policy, $$$"""{"n": tru, "order": {"a": {"b": 1}, "code": "{{{Pin}}}"}}""");
        Assert.DoesNotContain(Pin, shown);
        Assert.StartsWith("""{"n": tru, "order": {"a": {"b": 1}, """, shown);
        Assert.EndsWith("…(cut)", shown);
        Assert.DoesNotContain(Pin, Shown(policy, $"<order><a>1</b><code>{Pin}</code></order>"));
        // Opened before the break, named right before it, and a name that was no hidden one where it stood first.
        foreach (string text in (string[])
                 [
                     $$$"""{"order": {"a": 1, "b": tru, "code": "{{{Pin}}}"}}""",
                     $$$"""{"order": Order { code = {{{Pin}}} }}""",
                     $$$"""{"order": 1 {"code": "{{{Pin}}}"}}""",
                     $$$"""{"n": tru, "code": 1, "order": {"code": "{{{Pin}}}"}}""",
                 ])
            Assert.DoesNotContain(Pin, Shown(policy, text));
        // Not the rule's place: the text stays, as in a document that reads.
        string elsewhere = $$$"""{"n": tru, "other": {"code": "{{{Pin}}}"}}""";
        Assert.Equal(elsewhere, Shown(policy, elsewhere));
    }

    /// <summary>A value of one field looked for in another tells which open copy a hidden one has.</summary>
    [Fact]
    public void TwoFieldsMeet_OnlyWhereTheRulesHideTheSameInTheirDocuments()
    {
        var policy = Policy(Rule("Body.order.Code"), Rule("Pin"), Rule("Reply.Code", MaskAction.Hash, "pay-api"));
        Assert.False(policy.FieldsMayMeet("Answer", policy, "Body"));
        Assert.False(policy.FieldsMayMeet("Body", policy, "Answer"));
        Assert.False(policy.FieldsMayMeet("Answer", policy, "Body.order"));
        Assert.False(policy.FieldsMayMeet("Answer", policy, "Reply"));
        Assert.True(policy.FieldsMayMeet("Answer", policy, "Reply", ["other-api"]));
        Assert.True(policy.FieldsMayMeet("Body", policy, "Body"));
        Assert.True(policy.FieldsMayMeet("Answer", policy, "Request"));
        Assert.True(policy.FieldsMayMeet("Pin", policy, "Pin"));
        Assert.False(policy.FieldsMayMeet("Answer", policy, "Pin"));
    }

    // ── Values of a table ─────────────────────────────────────────────────────

    [Fact]
    public void ACell_IsMaskedAsTheSameValueInASearchIs()
    {
        var policy = Policy(Rule("Pin"), Rule("Pan", MaskAction.KeepLast4));
        object?[] values =
        [
            "text", 5L, 5.5, -3L, true, 4111111111111111L, "4111111111111111", "mail someone@example.com now",
            $$"""{"Pin":"{{Pin}}"}""",
            new Dictionary<string, object?> { ["Pin"] = Pin, ["a"] = 1L, ["Pan"] = "123456789", ["inner"] = new object?[] { 1L, "x", null } },
            new object?[] { "a", 2L },
        ];
        foreach (object? value in values)
        {
            foreach (string path in (string[])["Body", "Pin", "Pan"])
            {
                if (path != "Body" && value is Dictionary<string, object?> or object?[]) continue;   // hidden whole: said, not a token of its bytes
                Assert.Equal(Shown(policy, value, path), policy.MaskValue(policy.PlaceOf(path), value, new MaskStats()));
            }
        }
        Assert.Null(policy.MaskValue(policy.PlaceOf("Body"), null, new MaskStats()));
        Assert.Equal("(hidden)", policy.MaskValue(policy.PlaceOf("Pin"), values[9], new MaskStats()));
    }

    [Fact]
    public void ARemovedField_IsNotNamedInACell()
    {
        var policy = Policy(Rule("Pin", MaskAction.Remove));
        var value  = new Dictionary<string, object?> { ["a"] = 1L, ["Pin"] = Pin };
        Assert.Equal("""{"a":1}""", policy.MaskValue(policy.PlaceOf("Body"), value, new MaskStats()));
        Assert.Equal("""{"a":1}""", policy.MaskValue(policy.PlaceOf("Body"), JsonSerializer.SerializeToElement(value), new MaskStats()));
        Assert.Equal("""{"a":1}""", Shown(policy, value));
    }

    /// <summary>There are two flags, and a token that could be searched for would say which of them it is.</summary>
    [Fact]
    public void TheTokenOfAFlag_IsNotRemembered()
    {
        var vault  = new TokenVault();
        var policy = new MaskingPolicy(McpMaskingMode.Standard, [Rule("Pin")], MaskDetectors.All, Secret, vault);
        bool Remembered(string shown)
        {
            string token = McpTesting.Token.Match(shown).Value;
            Assert.True(MaskToken.TryParse(token, out ulong bits), shown);
            return vault.TryResolve(bits, out _);
        }
        Assert.False(Remembered(Shown(policy, """{"Pin":true}""")));
        Assert.False(Remembered(policy.MaskValue(policy.PlaceOf("Pin"), false, new MaskStats())!));
        Assert.True(Remembered(Shown(policy, """{"Pin":"words"}""")));
    }

    [Fact]
    public void APieceOfAJsonDocument_IsMaskedUnderItsPath()
    {
        var policy = Policy(Rule("Body.order.code"), Rule("Pin"));
        using var document = JsonDocument.Parse($$"""{"code":"{{Pin}}","n":1.50,"big":12345678901234567890123,"list":[{"Pin":true}]}""");

        string shown = policy.MaskValue(policy.PlaceOf("Body.order"), document.RootElement, new MaskStats())!;
        Assert.DoesNotContain(Pin, shown);
        Assert.Contains("\"n\":1.50", shown);
        Assert.Contains("12345678901234567890123", shown);
        Assert.DoesNotContain("true", shown);
        // The same piece found elsewhere is not the rule's.
        Assert.Contains(Pin, policy.MaskValue(policy.PlaceOf("Body.other"), document.RootElement, new MaskStats()));
    }
}
