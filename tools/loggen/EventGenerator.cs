using System.Buffers;
using Ameto.Core;
using MessagePack;

// ── Event generation ─────────────────────────────────────────────────────────

/// <summary>
/// Writes weighted, realistic CLEF events straight into a MessagePack buffer:
/// message templates with matching properties, per-level distribution, trace
/// correlation on a share of events, structured exceptions on errors, and an
/// occasional nested-map property.
/// </summary>
internal sealed class EventGenerator(Random rng)
{
    public static readonly string[] Services =
        ["Wallet.API", "Processing.API", "Etisalat.API", "dealer.Gateway", "Notification.Worker"];

    static readonly string[] Methods   = ["GET", "POST", "PUT", "DELETE"];
    static readonly string[] Paths     = ["/api/pay", "/api/topup", "/api/status", "/dealer/api/wallet", "/api/orders", "/api/balance"];
    static readonly string[] Queues    = ["payments", "notifications", "reconciliation"];
    static readonly string[] Providers = ["Visa", "Mastercard", "UnionPay"];
    static readonly string[] Auth      = ["local", "google", "microsoft"];

    static readonly ExceptionInfo GatewayTimeout = new()
    {
        Type    = "System.TimeoutException",
        Message = "The payment gateway did not respond within 30000 ms.",
        StackTrace = "   at Wallet.Gateway.PaymentClient.SendAsync(PaymentRequest request)\n   at Wallet.Api.PaymentsController.Process(PaymentDto dto)",
        Inner   = new ExceptionInfo
        {
            Type    = "System.Net.Sockets.SocketException",
            Message = "Connection timed out (10060)",
        },
    };

    static readonly ExceptionInfo InvalidState = new()
    {
        Type    = "System.InvalidOperationException",
        Message = "Sequence contains no matching element.",
        StackTrace = "   at System.Linq.ThrowHelper.ThrowNoMatchException()\n   at Processing.Api.Orders.OrderService.Complete(Int64 orderId)",
    };

    // Scenario weights out of 100 — they define the level mix printed in the summary:
    // 0..4 Info (58 %), 5..6 Debug (22 %), 7 Verbose (4 %), 8..9 Warning (10 %),
    // 10..11 Error (5 %), 12 Fatal (1 %).
    static readonly int[] Weights = [22, 12, 8, 8, 8, 14, 8, 4, 7, 3, 4, 1, 1];
    readonly int[] _cumulative = BuildCumulative();

    static int[] BuildCumulative()
    {
        var c = new int[100];
        int scenario = 0, used = 0;
        for (int i = 0; i < 100; i++)
        {
            while (scenario < Weights.Length - 1 && used >= Weights[scenario]) { scenario++; used = 0; }
            c[i] = scenario; used++;
        }
        return c;
    }

    public long ExceptionsWritten;
    public long TracedWritten;
    public long EventsWritten;
    public readonly long[] LevelCounts = new long[6];

    /// <summary>The time stamped on an event; a fixed clock makes a seeded run reproducible byte for byte.</summary>
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.UtcNow;

    public void WriteBatch(IBufferWriter<byte> output, int count)
    {
        var w = new MessagePackWriter(output);
        w.WriteArrayHeader(count);
        for (int i = 0; i < count; i++)
            WriteEvent(ref w);
        w.Flush();
    }

    void WriteEvent(ref MessagePackWriter w)
    {
        int scenario = _cumulative[rng.Next(100)];
        string service = Services[rng.Next(Services.Length)];

        // (level, template, userProps, exception?, traced?) per scenario.
        (LogLevel level, string template, int props, ExceptionInfo? exc, bool traced) = scenario switch
        {
            0  => (LogLevel.Information, "HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms", 6, null, rng.Next(2) == 0),
            1  => (LogLevel.Information, "Payment {PaymentId} of {Amount} {Currency} processed via {Provider}", 5, null, rng.Next(3) == 0),
            2  => (LogLevel.Information, "User {UserId} signed in from {ClientIp} via {AuthProvider}", 3, null, false),
            3  => (LogLevel.Information, "Order {OrderId} created for customer {CustomerId}: {Order}", 3, null, rng.Next(3) == 0),
            4  => (LogLevel.Information, "Wallet {WalletId} balance updated to {Balance} {Currency}", 3, null, false),
            5  => (LogLevel.Debug,       "Executed DbCommand ({Elapsed} ms) [{CommandType}] rows={Rows}", 3, null, rng.Next(3) == 0),
            6  => (LogLevel.Debug,       "Consumed message {MessageId} from {Queue} in {Elapsed} ms", 3, null, false),
            7  => (LogLevel.Verbose,     "Cache miss for key {CacheKey}", 1, null, false),
            8  => (LogLevel.Warning,     "Retry {Attempt} for request {RequestId} to {Endpoint} after {DelayMs} ms", 4, null, false),
            9  => (LogLevel.Warning,     "Slow query ({Elapsed} ms) exceeded threshold {Threshold} ms [{CommandType}]", 3, null, false),
            10 => (LogLevel.Error,       "Failed to process payment {PaymentId}: gateway timeout after {Timeout} ms", 2, GatewayTimeout, true),
            11 => (LogLevel.Error,       "Unhandled exception handling {Path} (request {RequestId})", 2, InvalidState, true),
            _  => (LogLevel.Fatal,       "Unrecoverable error in {Component}; the worker will restart", 1, GatewayTimeout, false),
        };

        int mapCount = 4 + props + (traced ? 2 : 0) + (exc is not null ? 1 : 0); // @t @mt @l service.name + rest

        w.WriteMapHeader(mapCount);
        w.Write("@t");  w.Write(Clock().ToString("O"));
        w.Write("@mt"); w.Write(template);
        w.Write("@l");  w.Write(level.ToSeqString());
        w.Write("service.name"); w.Write(service);

        if (traced)
        {
            w.Write("@tr"); w.Write($"{(ulong)rng.NextInt64():x16}{(ulong)rng.NextInt64():x16}");
            w.Write("@sp"); w.Write($"{(ulong)rng.NextInt64():x16}");
            Interlocked.Increment(ref TracedWritten);
        }
        if (exc is not null)
        {
            w.Write("@x"); exc.Write(ref w);
            Interlocked.Increment(ref ExceptionsWritten);
        }

        switch (scenario)
        {
            case 0:
                w.Write("Method");     w.Write(Methods[rng.Next(Methods.Length)]);
                w.Write("Path");       w.Write(Paths[rng.Next(Paths.Length)]);
                w.Write("StatusCode"); w.Write(rng.Next(50) == 0 ? 500 : 200);
                w.Write("Elapsed");    w.Write(Math.Round(rng.NextDouble() * 240 + 1.5, 2));
                w.Write("ClientIp");   w.Write($"10.220.{rng.Next(16)}.{rng.Next(250)}");
                w.Write("RequestId");  w.Write($"req-{rng.NextInt64():x12}");
                break;
            case 1:
                w.Write("PaymentId"); w.Write($"pay_{rng.NextInt64():x12}");
                w.Write("Amount");    w.Write(Math.Round(rng.NextDouble() * 4900 + 100, 2));
                w.Write("Currency");  w.Write("AED");
                w.Write("Provider");  w.Write(Providers[rng.Next(Providers.Length)]);
                w.Write("WalletId");  w.Write(rng.Next(1_000_000, 9_999_999));
                break;
            case 2:
                w.Write("UserId");       w.Write(rng.Next(1000, 99999));
                w.Write("ClientIp");     w.Write($"10.220.{rng.Next(16)}.{rng.Next(250)}");
                w.Write("AuthProvider"); w.Write(Auth[rng.Next(Auth.Length)]);
                break;
            case 3:
                w.Write("OrderId");    w.Write(rng.Next(100_000, 999_999));
                w.Write("CustomerId"); w.Write(rng.Next(1000, 99999));
                w.Write("Order");                              // nested map property
                w.WriteMapHeader(3);
                w.Write("Id");        w.Write(rng.Next(100_000, 999_999));
                w.Write("ItemCount"); w.Write(rng.Next(1, 9));
                w.Write("Total");     w.Write(Math.Round(rng.NextDouble() * 900 + 20, 2));
                break;
            case 4:
                w.Write("WalletId"); w.Write(rng.Next(1_000_000, 9_999_999));
                w.Write("Balance");  w.Write(Math.Round(rng.NextDouble() * 90000, 2));
                w.Write("Currency"); w.Write("AED");
                break;
            case 5:
                w.Write("Elapsed");     w.Write(Math.Round(rng.NextDouble() * 45 + 0.3, 2));
                w.Write("CommandType"); w.Write(rng.Next(2) == 0 ? "SELECT" : "UPDATE");
                w.Write("Rows");        w.Write(rng.Next(0, 500));
                break;
            case 6:
                w.Write("MessageId"); w.Write($"msg-{rng.NextInt64():x12}");
                w.Write("Queue");     w.Write(Queues[rng.Next(Queues.Length)]);
                w.Write("Elapsed");   w.Write(Math.Round(rng.NextDouble() * 80 + 0.5, 2));
                break;
            case 7:
                w.Write("CacheKey"); w.Write($"wallet:{rng.Next(1_000_000, 9_999_999)}:balance");
                break;
            case 8:
                w.Write("Attempt");   w.Write(rng.Next(1, 5));
                w.Write("RequestId"); w.Write($"req-{rng.NextInt64():x12}");
                w.Write("Endpoint");  w.Write(Paths[rng.Next(Paths.Length)]);
                w.Write("DelayMs");   w.Write(250 * (1 << rng.Next(4)));
                break;
            case 9:
                w.Write("Elapsed");     w.Write(Math.Round(rng.NextDouble() * 4000 + 1000, 1));
                w.Write("Threshold");   w.Write(1000);
                w.Write("CommandType"); w.Write("SELECT");
                break;
            case 10:
                w.Write("PaymentId"); w.Write($"pay_{rng.NextInt64():x12}");
                w.Write("Timeout");   w.Write(30000);
                break;
            case 11:
                w.Write("Path");      w.Write(Paths[rng.Next(Paths.Length)]);
                w.Write("RequestId"); w.Write($"req-{rng.NextInt64():x12}");
                break;
            case 12:
                w.Write("Component"); w.Write("PaymentDispatcher");
                break;
        }

        Interlocked.Increment(ref EventsWritten);
        Interlocked.Increment(ref LevelCounts[(int)level]);
    }
}

