using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Ameto.Perf;

/// <summary>
/// The spans of a small shop of .NET services, as their OpenTelemetry SDK hands them over through a
/// collector: one OTLP/protobuf request every few seconds of the corpus's own clock, the spans of
/// each instance under its resource, in the order they ENDED — so the root of a trace comes last and
/// a trace may lie across two requests, and across two flushes.
///
/// <para>What makes a span weigh what it weighs is copied from the instrumentations: the resource's
/// attributes on every span, names and routes out of short lists, SQL texts repeated word for word,
/// and beside them the values that never repeat — ids of orders and messages, paths with a number in
/// them, client addresses and ports. Times are in steps of 100 ns, as .NET's clock gives them.</para>
///
/// <para>A shop alone has a few dozen attribute keys. Asked for many services, three traces in five belong to
/// twenty more of them, whose SQL carries its parameters as attributes: some four hundred keys, each on a
/// few spans in a hundred — the other shape a store of columns has to take.</para>
///
/// <para>A seeded run gives the same bytes on any day but for the day itself.</para>
/// </summary>
internal sealed class SpanCorpus
{
    /// <summary>What a run asks about, picked while the corpus is made: ids and values that are in it.</summary>
    public sealed record Samples(
        string NewestTrace, string MiddleTrace, string OldestTrace, string LongestTrace, int LongestTraceSpans,
        long MiddleOrder, string MiddleMessage, int Traces, int Spans, long FirstStart, long LastStart);

    private sealed record Service(string Name, string Version, int Instances);

    private sealed class Instance(string service, byte[] resource)
    {
        public readonly string Service  = service;
        public readonly byte[] Resource = resource;
        public readonly List<Span> Due  = [];
    }

    private sealed class Span
    {
        public ulong TraceHi, TraceLo, Id, Parent;
        public long  Start, End;
        public string Name = "";
        public int   Kind, Status;
        public Instance Owner = null!;
        public byte[] Attributes = [];
    }

    private const int Internal = 1, Server = 2, Client = 3, Producer = 4, Consumer = 5;
    private const int Unset = 0, Error = 2;
    private const long Ms = 1_000_000L;

    private static readonly Service[] Services =
    [
        new("gateway", "5.2.1", 3), new("catalog", "2.14.3", 2), new("search", "1.9.0", 1), new("orders", "3.7.2", 2),
        new("payments", "4.0.5", 2), new("identity", "2.3.8", 2), new("notifications", "1.4.1", 1), new("billing-worker", "1.11.0", 1),
    ];

    private static readonly string[] Agents =
    [
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Safari/537.36",
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1",
        "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Mobile Safari/537.36",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.5 Safari/605.1.15",
        "Mozilla/5.0 (X11; Linux x86_64; rv:141.0) Gecko/20100101 Firefox/141.0",
        "okhttp/4.12.0", "ShopApp/7.3.0 (iOS 18.5; iPhone16,1)", "ShopApp/7.3.0 (Android 15; Pixel 9)",
    ];

    private static readonly string[] Currencies = ["USD", "EUR", "KZT"];
    private static readonly string[] Words      = ["lamp", "desk", "chair", "blue sofa", "table", "shelf", "rug", "mirror", "oak bed", "curtain"];

    private readonly Random _random;
    private readonly Dictionary<string, Instance[]> _instances = [];
    private readonly List<Instance> _all = [];
    private readonly Module[] _modules = [];
    private readonly PriorityQueue<Span, (long End, long Order)> _open = new();
    private readonly ProtoBuffer _attributes = new();
    private long _orders = 410_000, _order;
    private ulong _traceHi, _traceLo;
    private int _spansOfTrace;
    private string? _message;

    private SpanCorpus(int seed, bool manyServices)
    {
        _random = new Random(seed);
        if (manyServices) _modules = Module.All();
        foreach (var s in (IEnumerable<Service>)[.. Services, .. _modules.Select(static m => m.Service).Distinct().Select(static name => new Service(name, "1.0.0", 1))])
        {
            var of = new Instance[s.Instances];
            for (int i = 0; i < of.Length; i++)
            {
                var r = new ProtoBuffer();
                void Attr(string key, string value) => r.Attribute(1, key, value);
                Attr("service.name", s.Name);
                Attr("service.version", s.Version);
                Attr("service.instance.id", NewGuid());
                Attr("deployment.environment", "production");
                Attr("host.name", "node-0" + (1 + _all.Count % 4).ToString(CultureInfo.InvariantCulture));
                Attr("telemetry.sdk.name", "opentelemetry");
                Attr("telemetry.sdk.language", "dotnet");
                Attr("telemetry.sdk.version", "1.12.0");
                of[i] = new Instance(s.Name, r.Written.ToArray());
                _all.Add(of[i]);
            }
            _instances[s.Name] = of;
        }
    }

    /// <summary>
    /// Writes requests of about <paramref name="spans"/> spans to <paramref name="path"/> as
    /// [spans][length][when it was sent, in unix nanoseconds][bytes]…, spread over the time before <paramref name="newest"/>.
    /// </summary>
    public static Samples Write(string path, int spans, int seed, DateTimeOffset newest, TimeSpan over, TimeSpan exportEvery, bool manyServices = false)
    {
        var g = new SpanCorpus(seed, manyServices);
        using var file = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20));
        return g.Run(file, spans, newest.ToUnixTimeMilliseconds() * Ms, over.Ticks * 100, exportEvery.Ticks * 100);
    }

    private Samples Run(BinaryWriter file, int spans, long newest, long over, long exportEvery)
    {
        // The mix below makes about eight spans a trace; the gaps between traces are drawn so that
        // the corpus fills the time it is given, and the last trace is dropped rather than the end moved.
        double gap  = over / (spans / (_modules.Length > 0 ? MeanSpansOfMany : MeanSpansPerTrace));
        long   from = newest - over, now = from, tick = from + exportEvery;
        int    written = 0, traces = 0, longest = 0;
        long   first = long.MaxValue, last = long.MinValue, middleOrder = 0;
        string newestTrace = "", middleTrace = "", oldestTrace = "", longestTrace = "", middleMessage = "";
        var    body = new ProtoBuffer();

        while (now < newest && written + _open.Count < spans)
        {
            now += Hundreds((long)(-Math.Log(1 - _random.NextDouble()) * gap));
            while (tick <= now) { written += Export(file, body, tick); tick += exportEvery; }
            if (now >= newest) break;

            _traceHi = NextId();
            _traceLo = NextId();
            _order   = 0;
            _message = null;
            _spansOfTrace = 0;
            Trace(now);
            traces++;
            string id = _traceHi.ToString("x16", CultureInfo.InvariantCulture) + _traceLo.ToString("x16", CultureInfo.InvariantCulture);
            if (oldestTrace.Length == 0 && _spansOfTrace >= 5) oldestTrace = id;
            if (_spansOfTrace >= 5) newestTrace = id;
            if (now >= from + over / 2 && middleOrder == 0 && _order != 0 && _message is not null)
                (middleTrace, middleOrder, middleMessage) = (id, _order, _message);
            if (_spansOfTrace > longest) (longest, longestTrace) = (_spansOfTrace, id);
            first = Math.Min(first, now);
            last  = Math.Max(last, now);
        }
        while (_open.Count > 0) { written += Export(file, body, tick); tick += exportEvery; }
        return new Samples(newestTrace, middleTrace, oldestTrace, longestTrace, longest, middleOrder, middleMessage, traces, written, first, last);
    }

    private const double MeanSpansPerTrace = 8.3, MeanSpansOfMany = 7.8;

    // ── The traces ───────────────────────────────────────────────────────────

    private void Trace(long at)
    {
        if (_modules.Length > 0 && _random.Next(5) < 3)
        {
            Ask(0, at, _modules[(int)(_modules.Length * Math.Pow(_random.NextDouble(), 1.5))]);
            return;
        }
        int pick = _random.Next(1000);
        if      (pick < 380) Browse(at);
        else if (pick < 540) Search(at);
        else if (pick < 640) SignIn(at);
        else if (pick < 760) Order(at);
        else if (pick < 900) Health(at);
        else if (pick < 997) History(at);
        else                 Reconcile(at);
    }

    private void Browse(long at)
    {
        long item = 1 + (long)(20_000 * Math.Pow(_random.NextDouble(), 3));
        bool lost = _random.Next(100) == 0;
        Request("gateway", 0, at, "GET", "/api/catalog/items/{id}", $"/api/catalog/items/{item}", lost ? 404 : 200, (gate, id, t) =>
            Call(gate, id, t, "GET", "catalog", $"/items/{item}", lost ? 404 : 200, (from, call, u) =>
                Request("catalog", call, u, "GET", "/items/{id}", $"/items/{item}", lost ? 404 : 200, (here, server, v) =>
                {
                    v = Redis(here, server, v, "GET", $"GET catalog:item:{item}");
                    if (_random.Next(100) >= 35) return v;
                    v = Sql(here, server, v, "catalog_db", Statements.ItemById, lost ? 0 : 1);
                    return lost ? v : Redis(here, server, v, "SETEX", $"SETEX catalog:item:{item} 600");
                })));
    }

    private void Search(long at)
    {
        string word = Words[_random.Next(Words.Length)];
        Request("gateway", 0, at, "GET", "/api/search", "/api/search", 200, (gate, id, t) =>
            Call(gate, id, t, "GET", "search", "/search?q=" + word.Replace(' ', '+'), 200, (from, call, u) =>
                Request("search", call, u, "GET", "/search", "/search", 200, (here, server, v) =>
                {
                    v = Outbound(here, server, v, "POST", "search-index.internal", 9200, "/items/_search", 200, 14);
                    return Work(here, server, v, "SearchRanker.Rank", 3, a => { a.Attribute(9, "search.hits", _random.Next(400)); a.Attribute(9, "search.text", word); });
                })));
    }

    private void SignIn(long at)
    {
        int  user = 1 + _random.Next(40_000);
        bool no   = _random.Next(20) == 0;
        Request("gateway", 0, at, "POST", "/api/session", "/api/session", no ? 401 : 200, (gate, id, t) =>
            Call(gate, id, t, "POST", "identity", "/connect/token", no ? 400 : 200, (from, call, u) =>
                Request("identity", call, u, "POST", "/connect/token", "/connect/token", no ? 400 : 200, (here, server, v) =>
                {
                    v = Sql(here, server, v, "identity_db", Statements.UserByName, 1);
                    v = Work(here, server, v, "PasswordHasher.Verify", 38, a => a.Attribute(9, "user.id", user));
                    return no ? v : Sql(here, server, v, "identity_db", Statements.SaveToken, 1);
                })));
    }

    private void Order(long at)
    {
        long   order    = _order = ++_orders;
        int    customer = 1 + _random.Next(40_000), lines = 1 + _random.Next(5);
        double total    = Math.Round(_random.NextDouble() * 900 + 9, 2);
        string currency = Currencies[_random.Next(Currencies.Length)];
        bool   declined = _random.Next(25) == 0;
        string message  = NewGuid(), conversation = NewGuid();
        Instance maker = null!;
        ulong publish = 0;
        long  sent    = 0;
        Request("gateway", 0, at, "POST", "/api/orders", "/api/orders", declined ? 502 : 201, (gate, id, t) =>
            Call(gate, id, t, "POST", "orders", "/orders", declined ? 502 : 201, (from, call, u) =>
                Request("orders", call, u, "POST", "/orders", "/orders", declined ? 502 : 201, (here, server, v) =>
                {
                    maker = here;
                    ulong create = NextId();
                    long  begun = v;
                    v += Took(1);
                    v = Sql(here, create, v, "orders_db", Statements.CustomerById, 1);
                    v = Sql(here, create, v, "orders_db", Statements.InsertOrder, 1);
                    for (int i = 0; i < lines; i++) v = Sql(here, create, v, "orders_db", Statements.InsertLine, 1);
                    v = Call(here, create, v, "POST", "payments", "/payments", declined ? 502 : 200, (payer, pay, w) =>
                        Request("payments", pay, w, "POST", "/payments", "/payments", declined ? 502 : 200, (bank, server2, x) =>
                        {
                            x = Sql(bank, server2, x, "payments_db", Statements.InsertPayment, 1);
                            x = Outbound(bank, server2, x, "POST", "acquirer.example.com", 443, "/v2/authorize", declined ? 504 : 200, declined ? 5000 : 240);
                            return Sql(bank, server2, x, "payments_db", Statements.SettlePayment, 1);
                        }));
                    v = Sql(here, create, v, "orders_db", Statements.OrderState, 1);
                    Close(here, create, server, begun, v += Took(1), "OrderService.Create", Internal, declined ? Error : Unset, a =>
                    {
                        a.Attribute(9, "order.id", order);
                        a.Attribute(9, "customer.id", customer);
                        a.Attribute(9, "order.total", total);
                        a.Attribute(9, "order.currency", currency);
                        a.Attribute(9, "order.lines", lines);
                        if (declined) a.Attribute(9, "error.type", "Shop.Payments.PaymentDeclinedException");
                    });
                    if (declined) return v;
                    publish = NextId();
                    sent    = v;
                    Close(here, publish, server, v, v += Took(2), "orders.created publish", Producer, Unset, a =>
                        Message(a, "publish", message, conversation));
                    return v;
                })));
        if (declined) return;
        _message = message;
        foreach (string reader in (ReadOnlySpan<string>)["notifications", "billing-worker"])
        {
            var   here = One(reader);
            ulong id   = NextId();
            long  t    = sent + Took(6), begun = t;
            t = Sql(here, id, t, reader == "notifications" ? "notify_db" : "billing_db",
                    reader == "notifications" ? Statements.CustomerContact : Statements.InsertInvoice, 1);
            t = reader == "notifications"
                ? Outbound(here, id, t, "POST", "mail.example.com", 443, "/v3/mail/send", 202, 120)
                : Sql(here, id, t, "billing_db", Statements.LedgerEntry, 2);
            Close(here, id, publish, begun, t + Took(1), "orders.created process", Consumer, Unset, a => Message(a, "process", message, conversation));
        }
    }

    private void History(long at)
    {
        int customer = 1 + _random.Next(40_000), orders = 2 + _random.Next(14);
        Request("gateway", 0, at, "GET", "/api/customers/{id}/orders", $"/api/customers/{customer}/orders", 200, (gate, id, t) =>
            Call(gate, id, t, "GET", "orders", $"/orders?customer={customer}&page=1", 200, (from, call, u) =>
                Request("orders", call, u, "GET", "/orders", "/orders", 200, (here, server, v) =>
                {
                    v = Sql(here, server, v, "orders_db", Statements.OrdersOfCustomer, orders);
                    for (int i = 0; i < orders; i++) v = Sql(here, server, v, "orders_db", Statements.LinesOfOrder, 1 + _random.Next(6));
                    return v;
                })));
    }

    private void Health(long at)
    {
        string service = Services[_random.Next(Services.Length)].Name;
        Request(service, 0, at, "GET", "/health", "/health", 200, (here, server, v) =>
            _random.Next(4) == 0 ? Sql(here, server, v, "orders_db", Statements.Ping, 1) : v + Took(0.3));
    }

    private void Reconcile(long at)
    {
        var   here = One("billing-worker");
        ulong id   = NextId();
        int   rows = 100 + _random.Next(500);
        long  t    = Sql(here, id, at + Took(1), "billing_db", Statements.OpenInvoices, rows);
        for (int i = 0; i < rows; i++)
            t = i % 10 == 9 ? Outbound(here, id, t, "GET", "acquirer.example.com", 443, $"/v2/settlements/{_random.NextInt64(1L << 40)}", 200, 60)
                            : Sql(here, id, t, "billing_db", Statements.MatchPayment, 1);
        Close(here, id, 0, at, t + Took(2), "ReconcileInvoices", Internal, Unset, a =>
        {
            a.Attribute(9, "job.name", "reconcile-invoices");
            a.Attribute(9, "job.rows", rows);
        });
    }

    /// <summary>One request to one of the many: a few statements of its own, and in one case of three a call to another of them.</summary>
    private long Ask(ulong parent, long at, Module module) =>
        Request(module.Service, parent, at, module.Method, module.Route, module.Route, 200, (here, server, t) =>
        {
            for (int i = 1 + (int)(12 * Math.Pow(_random.NextDouble(), 2)); i > 0; i--)
            {
                var statement = module.Statements[_random.Next(module.Statements.Length)];
                t = Sql(here, server, t, module.Table + "_db", (statement.Text, 1.6), _random.Next(30), statement.Parameters);
            }
            if (parent != 0 || _random.Next(3) != 0) return t;
            var other = _modules[_random.Next(_modules.Length)];
            return Call(here, server, t, other.Method, other.Service, other.Route, 200, (_, call, u) => Ask(call, u, other));
        });

    /// <summary>One endpoint of one of twenty services that differ in nothing but their words.</summary>
    private sealed record Module(string Service, string Table, string Method, string Route, (string Text, string[] Parameters)[] Statements)
    {
        private static readonly string[] Tables =
        [
            "accounts", "addresses", "approvals", "assets", "audits", "batches", "calendars", "contracts", "deliveries", "discounts",
            "documents", "exports", "limits", "partners", "plans", "prices", "reports", "returns", "schedules", "tariffs",
        ];

        private static readonly string[] Columns =
        [
            "id", "code", "state", "owner_id", "parent_id", "from_date", "to_date", "kind", "amount", "currency",
            "comment", "created_at", "updated_at", "version", "page", "size", "region", "source", "external_id", "name",
        ];

        public static Module[] All()
        {
            var all = new List<Module>();
            for (int t = 0; t < Tables.Length; t++)
            {
                string table = Tables[t];
                int    next  = t;
                string[] Take(int n) => [.. Enumerable.Range(0, n).Select(_ => Columns[next++ % Columns.Length]).Distinct()];
                (string, string[]) Statement(string text, int n)
                {
                    string[] columns = Take(n);
                    return (string.Format(CultureInfo.InvariantCulture, text, table, string.Join(" AND ", columns.Select(c => $"[{c}] = @{table}_{c}")),
                                          string.Join(", ", columns), string.Join(", ", columns.Select(c => $"@{table}_{c}"))),
                            [.. columns.Select(c => $"{table}_{c}")]);
                }
                void Add(string method, string route, params (string, string[])[] statements) => all.Add(new(table, table, method, route, statements));
                Add("GET",    "/" + table,                Statement("SELECT * FROM [{0}] WHERE {1} ORDER BY [id]", 5), Statement("SELECT COUNT(*) FROM [{0}] WHERE {1}", 3));
                Add("GET",    "/" + table + "/{id}",      Statement("SELECT TOP(1) * FROM [{0}] WHERE {1}", 1), Statement("SELECT * FROM [{0}_lines] WHERE {1}", 2));
                Add("POST",   "/" + table,                Statement("INSERT INTO [{0}] ({2}) VALUES ({3})", 8), Statement("SELECT 1 FROM [{0}] WHERE {1}", 2));
                Add("PUT",    "/" + table + "/{id}",      Statement("UPDATE [{0}] SET [state] = 1 WHERE {1}", 6), Statement("SELECT TOP(1) * FROM [{0}] WHERE {1}", 1));
                Add("DELETE", "/" + table + "/{id}",      Statement("DELETE FROM [{0}] WHERE {1}", 2));
                Add("POST",   "/" + table + "/search",    Statement("SELECT * FROM [{0}_view] WHERE {1}", 7), Statement("exec dbo.usp_Find_{0} {3}", 4));
                Add("POST",   "/" + table + "/recount",   Statement("UPDATE [{0}_totals] SET [version] += 1 WHERE {1}", 3));
            }
            return [.. all];
        }
    }

    /// <summary>What a parameter of that name holds: a number, a code out of a few, a date, an id that never repeats.</summary>
    private void Parameter(ProtoBuffer a, string name)
    {
        string key = "db.query.parameter." + name, column = name[(name.IndexOf('_') + 1)..];
        switch (column)
        {
            case "id" or "owner_id" or "parent_id": a.Attribute(9, key, _random.Next(200_000).ToString(CultureInfo.InvariantCulture)); break;
            case "external_id":                     a.Attribute(9, key, NewGuid()); break;
            case "amount":                          a.Attribute(9, key, (_random.Next(1_000_000) / 100.0).ToString(CultureInfo.InvariantCulture)); break;
            case "version" or "page" or "size":     a.Attribute(9, key, _random.Next(50).ToString(CultureInfo.InvariantCulture)); break;
            case "currency":                        a.Attribute(9, key, Currencies[_random.Next(Currencies.Length)]); break;
            case "name" or "comment":               a.Attribute(9, key, Words[_random.Next(Words.Length)] + " " + Words[_random.Next(Words.Length)]); break;
            case "from_date" or "to_date" or "created_at" or "updated_at":
                a.Attribute(9, key, new DateTime(2026, 1, 1).AddMinutes(_random.Next(500_000)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)); break;
            default:                                a.Attribute(9, key, column + "-" + _random.Next(12).ToString(CultureInfo.InvariantCulture)); break;
        }
    }

    // ── What a trace is put together of ──────────────────────────────────────

    private delegate long Inside(Instance here, ulong span, long at);

    /// <summary>A request as the server sees it: <c>Microsoft.AspNetCore</c>.</summary>
    private long Request(string service, ulong parent, long at, string method, string route, string path, int status, Inside inside)
    {
        var   here = One(service);
        ulong id   = NextId();
        long  end  = inside(here, id, at + Took(0.4)) + Took(0.6);
        string? agent  = parent == 0 && service == "gateway" ? Agents[(int)(Agents.Length * Math.Pow(_random.NextDouble(), 2))] : null;
        string? client = agent is null ? null : $"10.{20 + _random.Next(4)}.{_random.Next(64)}.{1 + _random.Next(250)}";
        Close(here, id, parent, at, end, method + " " + route, Server, status >= 500 ? Error : Unset, a =>
        {
            a.Attribute(9, "server.address", service == "gateway" ? "shop.example.com" : service + ".internal");
            a.Attribute(9, "server.port", service == "gateway" ? 443 : 8080);
            a.Attribute(9, "http.request.method", method);
            a.Attribute(9, "url.scheme", service == "gateway" ? "https" : "http");
            a.Attribute(9, "url.path", path);
            a.Attribute(9, "network.protocol.version", service == "gateway" ? "2" : "1.1");
            if (agent is not null)
            {
                a.Attribute(9, "user_agent.original", agent);
                a.Attribute(9, "client.address", client!);
            }
            a.Attribute(9, "http.route", route);
            a.Attribute(9, "http.response.status_code", status);
            if (status >= 500) a.Attribute(9, "error.type", status.ToString(CultureInfo.InvariantCulture));
        });
        return end;
    }

    /// <summary>A call to another service of the shop, and that service's request inside it.</summary>
    private long Call(Instance here, ulong parent, long at, string method, string to, string path, int status, Inside inside)
    {
        ulong id  = NextId();
        long  end = inside(here, id, at + Took(0.5)) + Took(0.4);
        HttpClient(here, id, parent, at, end, method, to + ".internal", 8080, "http://" + to + ".internal:8080" + path, "1.1", status);
        return end;
    }

    /// <summary>A call that leaves the shop.</summary>
    private long Outbound(Instance here, ulong parent, long at, string method, string host, int port, string path, int status, double typical)
    {
        long end = at + Took(typical);
        HttpClient(here, NextId(), parent, at, end, method, host, port, (port == 443 ? "https://" : "http://") + host + (port == 443 ? "" : ":" + port.ToString(CultureInfo.InvariantCulture)) + path, "2", status);
        return end + Took(0.1);
    }

    private void HttpClient(Instance here, ulong id, ulong parent, long at, long end, string method, string host, int port, string url, string version, int status) =>
        Close(here, id, parent, at, end, method, Client, status >= 400 ? Error : Unset, a =>
        {
            a.Attribute(9, "http.request.method", method);
            a.Attribute(9, "server.address", host);
            a.Attribute(9, "server.port", port);
            a.Attribute(9, "url.full", url);
            a.Attribute(9, "network.protocol.version", version);
            a.Attribute(9, "http.response.status_code", status);
            if (status >= 400) a.Attribute(9, "error.type", status.ToString(CultureInfo.InvariantCulture));
        });

    private long Sql(Instance here, ulong parent, long at, string database, (string Text, double Typical) statement, int rows, string[]? parameters = null)
    {
        long end = at + Took(statement.Typical);
        bool failed = _random.Next(2_000) == 0;
        Close(here, NextId(), parent, at, end, database, Client, failed ? Error : Unset, a =>
        {
            a.Attribute(9, "db.system", "mssql");
            a.Attribute(9, "db.name", database);
            a.Attribute(9, "peer.service", "sql-01.internal");
            a.Attribute(9, "db.statement", statement.Text);
            a.Attribute(9, "db.rows", rows);
            foreach (string name in parameters ?? []) Parameter(a, name);
            if (failed) a.Attribute(9, "error.type", "Microsoft.Data.SqlClient.SqlException");
        });
        return end + Took(0.1);
    }

    private long Redis(Instance here, ulong parent, long at, string name, string statement)
    {
        long end = at + Took(0.5);
        Close(here, NextId(), parent, at, end, name, Client, Unset, a =>
        {
            a.Attribute(9, "db.system", "redis");
            a.Attribute(9, "db.redis.flags", "None");
            a.Attribute(9, "db.statement", statement);
            a.Attribute(9, "net.peer.name", "cache-01.internal");
            a.Attribute(9, "net.peer.port", 6379);
            a.Attribute(9, "db.redis.database_index", 0);
        });
        return end + Took(0.05);
    }

    private long Work(Instance here, ulong parent, long at, string name, double typical, Action<ProtoBuffer> attributes)
    {
        long end = at + Took(typical);
        Close(here, NextId(), parent, at, end, name, Internal, Unset, attributes);
        return end + Took(0.05);
    }

    private void Message(ProtoBuffer a, string operation, string message, string conversation)
    {
        a.Attribute(9, "messaging.system", "rabbitmq");
        a.Attribute(9, "messaging.operation", operation);
        a.Attribute(9, "messaging.destination.name", "orders.created");
        a.Attribute(9, "messaging.message.id", message);
        a.Attribute(9, "messaging.message.conversation_id", conversation);
        a.Attribute(9, "messaging.message.body.size", 700 + _random.Next(900));
    }

    private void Close(Instance here, ulong id, ulong parent, long start, long end, string name, int kind, int status, Action<ProtoBuffer> attributes)
    {
        _attributes.Clear();
        attributes(_attributes);
        var span = new Span
        {
            TraceHi = _traceHi, TraceLo = _traceLo, Id = id, Parent = parent, Start = start, End = end,
            Name = name, Kind = kind, Status = status, Owner = here, Attributes = _attributes.Written.ToArray(),
        };
        _open.Enqueue(span, (end, _begun++));
        _spansOfTrace++;
    }

    private long _begun;

    // ── Requests ─────────────────────────────────────────────────────────────

    /// <summary>One request with every span ended by <paramref name="until"/>; none, when none has.</summary>
    private int Export(BinaryWriter file, ProtoBuffer body, long until)
    {
        int n = 0;
        while (_open.TryPeek(out var next, out var at) && at.End <= until)
        {
            _open.Dequeue();
            next.Owner.Due.Add(next);
            n++;
        }
        if (n == 0) return 0;

        body.Clear();
        foreach (var here in _all)
        {
            if (here.Due.Count == 0) continue;
            int block = body.Open(1);                                  // resource_spans
            int resource = body.Open(1);                               //   resource: its attributes, field 1 each
            body.Raw(here.Resource);
            body.Close(resource);
            int scope = body.Open(2);                                  //   scope_spans
            foreach (var s in here.Due) Encode(body, s);
            body.Close(scope);
            body.Close(block);
            here.Due.Clear();
        }
        file.Write(n);
        file.Write(body.Written.Length);
        file.Write(until);
        file.Write(body.Written);
        return n;
    }

    private static void Encode(ProtoBuffer w, Span s)
    {
        Span<byte> id = stackalloc byte[16];
        int span = w.Open(2);
        BinaryPrimitives.WriteUInt64BigEndian(id, s.TraceHi);
        BinaryPrimitives.WriteUInt64BigEndian(id[8..], s.TraceLo);
        w.Bytes(1, id);
        BinaryPrimitives.WriteUInt64BigEndian(id, s.Id);
        w.Bytes(2, id[..8]);
        if (s.Parent != 0)
        {
            BinaryPrimitives.WriteUInt64BigEndian(id, s.Parent);
            w.Bytes(4, id[..8]);
        }
        w.Text(5, s.Name);
        w.Number(6, (ulong)s.Kind);
        w.Fixed64(7, (ulong)s.Start);
        w.Fixed64(8, (ulong)s.End);
        w.Raw(s.Attributes);
        if (s.Status != Unset)
        {
            int status = w.Open(15);
            w.Number(3, (ulong)s.Status);
            w.Close(status);
        }
        w.Close(span);
    }

    // ── Chance ───────────────────────────────────────────────────────────────

    private Instance One(string service)
    {
        var of = _instances[service];
        return of[_random.Next(of.Length)];
    }

    private ulong NextId()
    {
        ulong id;
        do id = (ulong)_random.NextInt64() << 1 ^ (ulong)_random.NextInt64(); while (id == 0);
        return id;
    }

    private string NewGuid()
    {
        Span<byte> b = stackalloc byte[16];
        _random.NextBytes(b);
        b[7] = (byte)(b[7] & 0x0F | 0x40);
        b[8] = (byte)(b[8] & 0x3F | 0x80);
        return new Guid(b).ToString();
    }

    private static long Hundreds(long nanos) => nanos / 100 * 100;

    /// <summary>How long something that takes <paramref name="typicalMs"/> took this time: log-normal, one in a hundred ten times as long.</summary>
    private long Took(double typicalMs)
    {
        double normal = Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble());
        double ms     = typicalMs * Math.Exp(0.45 * normal);
        if (_random.Next(100) == 0) ms *= 10;
        return Math.Max(100, Hundreds((long)(ms * Ms)));
    }

    private static class Statements
    {
        public static readonly (string, double) ItemById         = ("SELECT TOP(1) [i].[Id], [i].[Name], [i].[Description], [i].[Price], [i].[Currency], [i].[Stock], [i].[UpdatedAt], [c].[Id], [c].[Name] FROM [Items] AS [i] INNER JOIN [Categories] AS [c] ON [i].[CategoryId] = [c].[Id] WHERE [i].[Id] = @__id_0", 2.2);
        public static readonly (string, double) UserByName       = ("SELECT TOP(1) [u].[Id], [u].[AccessFailedCount], [u].[ConcurrencyStamp], [u].[Email], [u].[EmailConfirmed], [u].[LockoutEnabled], [u].[LockoutEnd], [u].[NormalizedEmail], [u].[NormalizedUserName], [u].[PasswordHash], [u].[SecurityStamp], [u].[UserName] FROM [AspNetUsers] AS [u] WHERE [u].[NormalizedUserName] = @__normalizedUserName_0", 1.8);
        public static readonly (string, double) SaveToken        = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; INSERT INTO [RefreshTokens] ([Id], [ClientId], [CreatedAt], [ExpiresAt], [Subject], [Token]) VALUES (@p0, @p1, @p2, @p3, @p4, @p5);", 2.6);
        public static readonly (string, double) CustomerById     = ("SELECT TOP(1) [c].[Id], [c].[Name], [c].[Email], [c].[Phone], [c].[Discount], [c].[IsBlocked] FROM [Customers] AS [c] WHERE [c].[Id] = @__customerId_0", 1.4);
        public static readonly (string, double) InsertOrder      = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; INSERT INTO [Orders] ([CreatedAt], [Currency], [CustomerId], [Status], [Total]) OUTPUT INSERTED.[Id] VALUES (@p0, @p1, @p2, @p3, @p4);", 3.1);
        public static readonly (string, double) InsertLine       = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; INSERT INTO [OrderLines] ([ItemId], [OrderId], [Price], [Quantity]) OUTPUT INSERTED.[Id] VALUES (@p0, @p1, @p2, @p3);", 1.7);
        public static readonly (string, double) OrderState       = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; UPDATE [Orders] SET [Status] = @p0, [UpdatedAt] = @p1 OUTPUT 1 WHERE [Id] = @p2 AND [RowVersion] = @p3;", 2.4);
        public static readonly (string, double) OrdersOfCustomer = ("SELECT [o].[Id], [o].[CreatedAt], [o].[Currency], [o].[Status], [o].[Total] FROM [Orders] AS [o] WHERE [o].[CustomerId] = @__customerId_0 ORDER BY [o].[CreatedAt] DESC OFFSET @__p_1 ROWS FETCH NEXT @__p_2 ROWS ONLY", 5.5);
        public static readonly (string, double) LinesOfOrder     = ("SELECT [l].[Id], [l].[ItemId], [l].[OrderId], [l].[Price], [l].[Quantity], [i].[Name] FROM [OrderLines] AS [l] LEFT JOIN [Items] AS [i] ON [l].[ItemId] = [i].[Id] WHERE [l].[OrderId] = @__orderId_0", 1.2);
        public static readonly (string, double) InsertPayment    = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; INSERT INTO [Payments] ([Amount], [CreatedAt], [Currency], [OrderId], [Provider], [Status]) OUTPUT INSERTED.[Id] VALUES (@p0, @p1, @p2, @p3, @p4, @p5);", 2.9);
        public static readonly (string, double) SettlePayment    = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; UPDATE [Payments] SET [ProviderReference] = @p0, [Status] = @p1 OUTPUT 1 WHERE [Id] = @p2;", 2.1);
        public static readonly (string, double) CustomerContact  = ("SELECT TOP(1) [c].[Email], [c].[Language], [c].[Name] FROM [Contacts] AS [c] WHERE [c].[CustomerId] = @__customerId_0", 1.3);
        public static readonly (string, double) InsertInvoice    = ("SET IMPLICIT_TRANSACTIONS OFF; SET NOCOUNT ON; INSERT INTO [Invoices] ([Amount], [Currency], [DueAt], [IssuedAt], [OrderId], [State]) OUTPUT INSERTED.[Id] VALUES (@p0, @p1, @p2, @p3, @p4, @p5);", 3.3);
        public static readonly (string, double) LedgerEntry      = ("exec dbo.usp_AddLedgerEntry @InvoiceId, @Amount, @Currency, @At", 4.2);
        public static readonly (string, double) OpenInvoices     = ("SELECT [i].[Id], [i].[Amount], [i].[Currency], [i].[OrderId] FROM [Invoices] AS [i] WHERE [i].[State] = N'Open' AND [i].[IssuedAt] < @__until_0 ORDER BY [i].[Id]", 48);
        public static readonly (string, double) MatchPayment     = ("SELECT TOP(1) [p].[Id], [p].[Amount], [p].[Status] FROM [Payments] AS [p] WHERE [p].[OrderId] = @__orderId_0 ORDER BY [p].[Id] DESC", 1.1);
        public static readonly (string, double) Ping             = ("SELECT 1", 0.6);
    }

    // ── Protobuf ─────────────────────────────────────────────────────────────

    /// <summary>A growing protobuf message. A nested one is opened with room for the longest length and closed over it.</summary>
    internal sealed class ProtoBuffer
    {
        private byte[] _bytes = new byte[4096];
        private int _at;

        public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, _at);
        public void Clear() => _at = 0;

        private Span<byte> Take(int n)
        {
            if (_at + n > _bytes.Length) Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _at + n));
            var s = _bytes.AsSpan(_at, n);
            _at += n;
            return s;
        }

        public void Raw(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Take(bytes.Length));

        private void Varint(ulong v)
        {
            while (v >= 0x80) { Take(1)[0] = (byte)(v | 0x80); v >>= 7; }
            Take(1)[0] = (byte)v;
        }

        /// <summary>Opens a message in <paramref name="field"/>: its length is written, in five bytes always, by <see cref="Close"/>.</summary>
        public int Open(int field)
        {
            Varint((ulong)field << 3 | 2);
            Take(5);
            return _at;
        }

        public void Close(int from)
        {
            uint n = (uint)(_at - from);
            for (int i = 0; i < 5; i++, n >>= 7) _bytes[from - 5 + i] = (byte)(n & 0x7F | (i < 4 ? 0x80u : 0));
        }

        public void Bytes(int field, ReadOnlySpan<byte> v)
        {
            Varint((ulong)field << 3 | 2);
            Varint((ulong)v.Length);
            Raw(v);
        }

        public void Text(int field, string v)
        {
            Varint((ulong)field << 3 | 2);
            Utf8(v);
        }

        private void Utf8(string v)
        {
            int n = Encoding.UTF8.GetByteCount(v);
            Varint((ulong)n);
            Encoding.UTF8.GetBytes(v, Take(n));
        }

        public void Number(int field, ulong v)
        {
            Varint((ulong)field << 3);
            Varint(v);
        }

        public void Fixed64(int field, ulong v)
        {
            Varint((ulong)field << 3 | 1);
            BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v);
        }

        public void Attribute(int field, string key, string value)
        {
            int kv = Open(field);
            Text(1, key);
            int any = Open(2);
            Text(1, value);
            Close(any);
            Close(kv);
        }

        public void Attribute(int field, string key, long value)
        {
            int kv = Open(field);
            Text(1, key);
            int any = Open(2);
            Number(3, (ulong)value);
            Close(any);
            Close(kv);
        }

        public void Attribute(int field, string key, double value)
        {
            int kv = Open(field);
            Text(1, key);
            int any = Open(2);
            Fixed64(4, BitConverter.DoubleToUInt64Bits(value));
            Close(any);
            Close(kv);
        }
    }
}
