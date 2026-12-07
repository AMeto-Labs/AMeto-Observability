using System.Net;
using System.Text;
using System.Text.Json;
using Ameto.Alerts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// Exercises the multi-step HTTP-flow engine with a request-capturing mock handler:
/// variable substitution (alert / secret / captured), extraction (JSON / XML / regex),
/// step chaining, and stop-on-error.
/// </summary>
public sealed class HttpFlowExecutorTests
{
    private sealed record Call(string Method, string Url, string? Auth, string Body, string? Group);

    private sealed class MockHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) : HttpMessageHandler
    {
        public readonly List<Call> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null;
            var group = request.Headers.NonValidated.TryGetValues("X-Group", out var g) ? g.ToString() : null;
            Calls.Add(new Call(request.Method.Method, request.RequestUri!.AbsoluteUri, auth, body, group));
            var (status, resp) = responder(request);
            return new HttpResponseMessage(status) { Content = new StringContent(resp, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>
    /// What a client could put into a value a rule is split by — a path, a span attribute, a label: the
    /// syntax of every place a flow writes it to, and a try at adding a field of its own to a JSON body.
    /// </summary>
    private const string Hostile = "/p?a=1&b=2 \"q\" <x> 'y' \\ tab\there\r\nnext\", \"injected\": \"1";

    [Fact]
    public async Task An_alerts_value_is_written_as_text_of_the_place_it_goes_into()
    {
        var h = new MockHandler(_ => (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "url", Method = "GET", Url = "http://x.test/hook?group={{alert.group}}&n=1",
                Headers = [ new HttpHeader { Key = "X-Group", Value = "{{alert.group}}" } ] },
            new HttpFlowStep { Name = "json", Method = "POST", Url = "http://x.test/json", BodyType = "json",
                Body = "{\"group\":\"{{alert.group}}\",\"text\":\"{{alert.message}}\",\"n\":1}" },
            new HttpFlowStep { Name = "form", Method = "POST", Url = "http://x.test/form", BodyType = "form",
                Body = "group={{alert.group}}&n=1" },
            new HttpFlowStep { Name = "xml", Method = "POST", Url = "http://x.test/xml", BodyType = "xml",
                Body = "<a group=\"{{alert.group}}\"><g>{{alert.group}}</g></a>" },
            new HttpFlowStep { Name = "text", Method = "POST", Url = "http://x.test/text", BodyType = "text",
                Body = "group: {{alert.group}}" },
        ] };

        await Run(h, ch, new() { ["alert.group"] = Hostile, ["alert.message"] = "line 1\nline \"2\"" });

        Assert.Equal(5, h.Calls.Count);   // every step went out

        // URL: one parameter, the value as it was; the '&' and '=' in it add none.
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(h.Calls[0].Url).Query);
        Assert.Equal((Hostile, "1", 2), (query["group"], query["n"], query.Count));

        // Header: one line — every control character a space, the tab kept.
        Assert.Equal(Hostile.Replace('\r', ' ').Replace('\n', ' '), h.Calls[0].Group);

        // JSON body: parses, carries the values as they were, and only the fields the template wrote.
        using (var doc = JsonDocument.Parse(h.Calls[1].Body))
        {
            var root = doc.RootElement;
            Assert.Equal(Hostile, root.GetProperty("group").GetString());
            Assert.Equal("line 1\nline \"2\"", root.GetProperty("text").GetString());
            Assert.Equal(["group", "text", "n"], root.EnumerateObject().Select(p => p.Name));
        }

        // Form body: as the URL.
        var form = System.Web.HttpUtility.ParseQueryString(h.Calls[2].Body);
        Assert.Equal((Hostile, "1", 2), (form["group"], form["n"], form.Count));

        // XML body: parses, and reads back the same in an attribute and in an element.
        var xml = System.Xml.Linq.XDocument.Parse(h.Calls[3].Body);
        Assert.Equal(Hostile, xml.Root!.Attribute("group")!.Value);
        Assert.Equal(Hostile, xml.Root.Element("g")!.Value);

        // Text body: as it is — there is no syntax to keep it from.
        Assert.Equal("group: " + Hostile, h.Calls[4].Body);
    }

    [Fact]
    public async Task A_character_xml_does_not_allow_becomes_a_replacement_character()
    {
        var h = new MockHandler(_ => (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "xml", Method = "POST", Url = "http://x.test/xml", BodyType = "xml",
                Body = "<a>{{alert.group}}</a>" },
        ] };

        await Run(h, ch, new() { ["alert.group"] = "a\u0001b\ud800c😀" });

        Assert.Equal("a\uFFFDb\uFFFDc😀", System.Xml.Linq.XDocument.Parse(h.Calls[0].Body).Root!.Value);
    }

    [Fact]
    public async Task A_header_value_outside_ascii_goes_out_url_encoded_and_one_of_ascii_as_it_was()
    {
        // Over a real socket: "a header holds ASCII only" is the handler's rule, met as it writes the
        // request, so a mock handler never sees it — before, the step failed and the flow stopped.
        using var server = new OneRequestServer();
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "hook", Method = "GET", Url = $"http://127.0.0.1:{server.Port}/hook",
                Headers =
                [
                    new HttpHeader { Key = "X-Group", Value = "{{alert.group}}" },
                    new HttpHeader { Key = "X-Rule",  Value = "Rule: {{alert.name}}" },
                ] },
        ] };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        await HttpFlowExecutor.RunAsync(ch,
            new Dictionary<string, string> { ["alert.group"] = "касса · 5%\r\nX-Evil: 1", ["alert.name"] = "Pay 5% errors" },
            http, NullLogger.Instance, default);

        var headers = await server.Headers.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("касса · 5%  X-Evil: 1", Uri.UnescapeDataString(headers["X-Group"]));   // decodes back, one line
        Assert.DoesNotContain("X-Evil", headers.Keys);
        Assert.All(headers["X-Group"], c => Assert.True(c is > ' ' and < '\u007f', $"'{c}' in {headers["X-Group"]}"));
        Assert.Equal("Rule: Pay 5% errors", headers["X-Rule"]);   // ASCII only: as it was, '%' and all
    }

    /// <summary>
    /// Takes one HTTP/1.1 request over a loopback socket, keeps its headers as the bytes said them
    /// (Latin-1, so a byte past ASCII would show), and answers 200 <c>{}</c>.
    /// </summary>
    private sealed class OneRequestServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port { get; }
        public Task<Dictionary<string, string>> Headers { get; }

        public OneRequestServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Headers = ServeAsync();
        }

        private async Task<Dictionary<string, string>> ServeAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[64 * 1024];
            int len = 0, end;
            while ((end = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8)) < 0)
            {
                int n = await stream.ReadAsync(buf.AsMemory(len));
                if (n == 0) throw new IOException("The connection closed before the request's headers ended.");
                len += n;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in Encoding.Latin1.GetString(buf, 0, end).Split("\r\n").Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"u8.ToArray());
            return headers;
        }

        public void Dispose() => _listener.Stop();
    }

    [Fact]
    public async Task Secrets_and_captured_values_go_in_as_written()
    {
        var h = new MockHandler(req => req.RequestUri!.AbsolutePath == "/token"
            ? (HttpStatusCode.OK, "{\"next\":\"http://y.test/cb?a=1&b=2\"}")
            : (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel
        {
            Secrets = new() { ["base"] = "http://x.test/token?k=a&v=b" },
            Steps =
            [
                new HttpFlowStep { Name = "a", Method = "GET", Url = "{{secret.base}}",
                    Extracts = [ new HttpExtract { Var = "next", Source = "json", Expr = "$.next" } ] },
                new HttpFlowStep { Name = "b", Method = "GET", Url = "{{next}}" },
            ],
        };

        await Run(h, ch);

        Assert.Equal("http://x.test/token?k=a&v=b", h.Calls[0].Url);   // a whole URL from a secret
        Assert.Equal("http://y.test/cb?a=1&b=2", h.Calls[1].Url);      // and one captured from a response
    }

    private static Task Run(MockHandler h, HttpFlowChannel ch, Dictionary<string, string>? vars = null) =>
        HttpFlowExecutor.RunAsync(ch, vars ?? new(), new HttpClient(h), NullLogger.Instance, default);

    [Fact]
    public async Task Substitutes_Alert_Secret_Captured_AcrossSteps()
    {
        var h = new MockHandler(req => req.RequestUri!.Host == "auth.test"
            ? (HttpStatusCode.OK, "{\"access_token\":\"TOK123\"}")
            : (HttpStatusCode.OK, "{}"));

        var ch = new HttpFlowChannel
        {
            Secrets = new() { ["key"] = "sek" },
            Steps =
            [
                new HttpFlowStep
                {
                    Name = "auth", Method = "POST", Url = "http://auth.test/token",
                    BodyType = "json", Body = "{\"secret\":\"{{secret.key}}\"}",
                    Extracts = [ new HttpExtract { Var = "token", Source = "json", Expr = "$.access_token" } ],
                },
                new HttpFlowStep
                {
                    Name = "notify", Method = "GET", Url = "http://api.test/{{alert.name}}",
                    Headers = [ new HttpHeader { Key = "Authorization", Value = "Bearer {{token}}" } ],
                },
            ],
        };

        await Run(h, ch, new() { ["alert.name"] = "myrule" });

        Assert.Equal(2, h.Calls.Count);
        Assert.Contains("sek", h.Calls[0].Body);                 // {{secret.key}} → decrypted secret
        Assert.Equal("http://api.test/myrule", h.Calls[1].Url);  // {{alert.name}} → alert context
        Assert.Equal("Bearer TOK123", h.Calls[1].Auth);          // {{token}} → captured from step 1
    }

    [Fact]
    public async Task Extracts_Via_Xpath()
    {
        var h = new MockHandler(req => req.RequestUri!.Host == "a.test"
            ? (HttpStatusCode.OK, "<r><token>XT</token></r>")
            : (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "a", Method = "GET", Url = "http://a.test/",
                Extracts = [ new HttpExtract { Var = "t", Source = "xml", Expr = "/r/token" } ] },
            new HttpFlowStep { Name = "b", Method = "GET", Url = "http://b.test/{{t}}" },
        ] };
        await Run(h, ch);
        Assert.Equal("http://b.test/XT", h.Calls[1].Url);
    }

    [Fact]
    public async Task Extracts_Via_Regex()
    {
        var h = new MockHandler(req => req.RequestUri!.Host == "a.test"
            ? (HttpStatusCode.OK, "session id=ABC123; more")
            : (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "a", Method = "GET", Url = "http://a.test/",
                Extracts = [ new HttpExtract { Var = "t", Source = "regex", Expr = "id=(\\w+);" } ] },
            new HttpFlowStep { Name = "b", Method = "GET", Url = "http://b.test/{{t}}" },
        ] };
        await Run(h, ch);
        Assert.Equal("http://b.test/ABC123", h.Calls[1].Url);
    }

    [Fact]
    public async Task JsonPath_Handles_ArrayIndex_And_BracketKey()
    {
        var h = new MockHandler(req => req.RequestUri!.Host == "a.test"
            ? (HttpStatusCode.OK, "{\"items\":[{\"id\":\"first\"},{\"id\":\"second\"}]}")
            : (HttpStatusCode.OK, "{}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "a", Method = "GET", Url = "http://a.test/",
                Extracts = [ new HttpExtract { Var = "t", Source = "json", Expr = "$.items[1].id" } ] },
            new HttpFlowStep { Name = "b", Method = "GET", Url = "http://b.test/{{t}}" },
        ] };
        await Run(h, ch);
        Assert.Equal("http://b.test/second", h.Calls[1].Url);
    }

    [Fact]
    public async Task Stops_On_Non2xx()
    {
        var h = new MockHandler(_ => (HttpStatusCode.InternalServerError, "boom"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "a", Method = "GET", Url = "http://x.test/1" },
            new HttpFlowStep { Name = "b", Method = "GET", Url = "http://x.test/2" },
        ] };
        await Run(h, ch);
        Assert.Single(h.Calls);   // the second step is never sent
    }

    [Fact]
    public async Task Stops_When_Extraction_Fails()
    {
        var h = new MockHandler(_ => (HttpStatusCode.OK, "{\"x\":1}"));
        var ch = new HttpFlowChannel { Steps =
        [
            new HttpFlowStep { Name = "a", Method = "GET", Url = "http://x.test/1",
                Extracts = [ new HttpExtract { Var = "t", Source = "json", Expr = "$.missing" } ] },
            new HttpFlowStep { Name = "b", Method = "GET", Url = "http://x.test/2" },
        ] };
        await Run(h, ch);
        Assert.Single(h.Calls);
    }
}
