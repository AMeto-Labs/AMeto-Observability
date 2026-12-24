using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// The conditions the client writes for a node of a document (<c>document-tree.ts</c>, the texts are those of its spec) find
/// the event the node was shown in, and the words it puts in brackets are those the lexer keeps for itself.
/// </summary>
public sealed class DocumentTreeConditionTests
{
    private const string TwoNamespaces =
        "<R xmlns:a=\"urn:a\" xmlns:b=\"urn:b\" type=\"1\" a:type=\"2\"><Code>7</Code><a:Code>8</a:Code><b:Code>9</b:Code><b:Other>5</b:Other></R>";
    private const string Json =
        "{\"length\":5,\"dateTime\":\"x\",\"items\":[{\"replace\":1}],\"big\":1e21,\"small\":-1.5e-7,\"order\":{\"values\":2}}";

    [Theory]
    [InlineData("<Note>\n <b>x</b> hello <i>y</i></Note>", "fromXml(P, '/Note/text()[1]') = ' hello '")]
    [InlineData("<R><A>  </A></R>",                        "fromXml(P, '/R/A') = ''")]
    [InlineData("<R><A> <![CDATA[ x]]></A></R>",           "fromXml(P, '/R/A') = ' x'")]
    [InlineData("<R xml:space=\"preserve\"><A>  </A></R>", "fromXml(P, '/R/A') = '  '")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/Code') = '7'")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/*[local-name()=\"Code\" and namespace-uri()=\"urn:a\"]') = '8'")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/*[local-name()=\"Code\" and namespace-uri()=\"urn:b\"]') = '9'")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/*[local-name()=\"Other\"]') = '5'")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/@type') = '1'")]
    [InlineData(TwoNamespaces, "fromXml(P, '/R/@*[local-name()=\"type\" and namespace-uri()=\"urn:a\"]') = '2'")]
    [InlineData(Json, "fromJson(P)['length'] = 5")]
    [InlineData(Json, "fromJson(P)['dateTime'] = 'x'")]
    [InlineData(Json, "fromJson(P).items[0]['replace'] = 1")]
    [InlineData(Json, "fromJson(P).order.values = 2")]
    [InlineData(Json, "fromJson(P).big = 1000000000000000000000.0")]
    [InlineData(Json, "fromJson(P).small = -0.00000015")]
    public void A_node_s_condition_finds_its_event(string document, string condition)
    {
        var ev = new LogEvent
        {
            Id = new EventId(0u, 1), Timestamp = DateTimeOffset.UnixEpoch, Level = LogLevel.Information, MessageTemplate = "evt",
            Properties = new Dictionary<string, object?> { ["P"] = document },
        };
        Assert.True(CompiledFilter.Compile(condition).Matches(ev), condition);
    }

    [Fact]
    public void The_words_in_brackets_are_the_lexer_s_own()
    {
        TokenKind[] notWords =
        [
            TokenKind.String, TokenKind.Number, TokenKind.Ident, TokenKind.Eq, TokenKind.Ne, TokenKind.Lt, TokenKind.Le, TokenKind.Gt, TokenKind.Ge,
            TokenKind.LParen, TokenKind.RParen, TokenKind.LBracket, TokenKind.RBracket, TokenKind.Comma, TokenKind.Dot, TokenKind.AnyElement, TokenKind.Eof,
        ];
        string path = Path.Combine("client", "src", "app", "shared", "utils", "filter-words.json");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);

        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, path)));
        var kinds = file.RootElement.GetProperty("words").EnumerateArray().Select(w => new Lexer(w.GetString()!).Tokenise()[0].Kind).ToList();
        Assert.Equal(Enum.GetValues<TokenKind>().Except(notWords).Order(), kinds.Order());
    }
}
