// AMeto log-load generator.
//
// Emits realistic structured CLEF events over the server's NATIVE wire format —
// a MessagePack array of CLEF maps POSTed to /api/events (the same binary path
// Serilog.Sinks.Ameto uses), no JSON anywhere. Prints a full statistics summary
// at the end of the run.
//
//   dotnet run --project tools/loggen -- --key <api-key> [--url http://localhost:5341]
//              [--rate 10000] [--duration 60] [--batch 1000] [--concurrency 4] [--seed 42]

using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using Ameto.Core;
using MessagePack;

// ── CLI ──────────────────────────────────────────────────────────────────────
string? Arg(string name)
{
    for (int i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("""
        loggen — AMeto log-load generator (native CLEF/MessagePack wire format)

        options:
          --key <key>          ingest API key with Logs permission (or env AMETO_API_KEY)  [required]
          --url <url>          server base URL                          default http://localhost:5341
          --rate <n>           offered events/second                    default 10000
          --duration <sec>     run length in seconds                    default 60
          --batch <n>          events per request                       default 1000
          --concurrency <n>    max in-flight requests                   default 4
          --seed <n>           RNG seed for reproducible runs           default random
        """);
    return 0;
}

string  baseUrl     = Arg("--url") ?? Environment.GetEnvironmentVariable("AMETO_URL") ?? "http://localhost:5341";
string? apiKey      = Arg("--key") ?? Environment.GetEnvironmentVariable("AMETO_API_KEY");
int     rate        = int.Parse(Arg("--rate")        ?? "10000");
double  durationSec = double.Parse(Arg("--duration") ?? "60");
int     batchSize   = int.Parse(Arg("--batch")       ?? "1000");
int     concurrency = int.Parse(Arg("--concurrency") ?? "4");
int     seed        = int.Parse(Arg("--seed")        ?? Environment.TickCount.ToString());

if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine("error: --key <api-key> (or AMETO_API_KEY) is required — create one under Settings → API Keys.");
    return 1;
}

var gen = new EventGenerator(new Random(seed));
// Trailing slash + relative request path below, so a --url carrying a BasePath ("http://host/ameto")
// keeps it. A leading "/" on the request would discard the base address's path entirely.
using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
http.DefaultRequestHeaders.Add("X-Seq-ApiKey", apiKey);

int totalBatches  = Math.Max(1, (int)(rate * durationSec) / batchSize);
var batchInterval = TimeSpan.FromSeconds((double)batchSize / rate);

Console.WriteLine($"loggen → {baseUrl}/api/events  (msgpack CLEF)");
Console.WriteLine($"offered {rate:N0} ev/s × {durationSec:0.#} s · batch {batchSize} · concurrency {concurrency} · seed {seed}");
Console.WriteLine();

// ── Run ──────────────────────────────────────────────────────────────────────
var stats     = new Stats(totalBatches);
var gate      = new SemaphoreSlim(concurrency);
var inFlight  = new List<Task>(totalBatches);
var sw        = Stopwatch.StartNew();
var buffer    = new ArrayBufferWriter<byte>(batchSize * 256);
long lastProgressSent = 0;
var  lastProgressAt   = TimeSpan.Zero;

for (int b = 0; b < totalBatches; b++)
{
    // Constant-arrival pacing: batch b is due at start + b * interval.
    var due = batchInterval * b;
    var ahead = due - sw.Elapsed;
    if (ahead > TimeSpan.FromMilliseconds(1))
        await Task.Delay(ahead);

    buffer.Clear();
    gen.WriteBatch(buffer, batchSize);
    byte[] payload = buffer.WrittenSpan.ToArray();   // sender owns its own copy

    await gate.WaitAsync();
    int batchIndex = b;
    inFlight.Add(Task.Run(() => SendAsync(payload, batchIndex)));

    // Progress line every ~5 s.
    if (sw.Elapsed - lastProgressAt >= TimeSpan.FromSeconds(5))
    {
        long sent = Interlocked.Read(ref gen.EventsWritten);
        double evPerSec = (sent - lastProgressSent) / (sw.Elapsed - lastProgressAt).TotalSeconds;
        Console.WriteLine($"  t+{sw.Elapsed.TotalSeconds,5:0.0}s  sent {sent:N0}  ({evPerSec:N0} ev/s)  ingested {Interlocked.Read(ref stats.Ingested):N0}  dropped {Interlocked.Read(ref stats.Dropped):N0}");
        lastProgressSent = sent;
        lastProgressAt   = sw.Elapsed;
    }
}

await Task.WhenAll(inFlight);
sw.Stop();

stats.Print(sw.Elapsed, rate, batchSize, concurrency, gen);
return stats.HttpErrors > 0 ? 2 : 0;

async Task SendAsync(byte[] payload, int batchIndex)
{
    var reqSw = Stopwatch.StartNew();
    try
    {
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-msgpack");
        using var res = await http.PostAsync("api/events", content);
        reqSw.Stop();
        stats.LatenciesMs[batchIndex] = reqSw.Elapsed.TotalMilliseconds;

        if (res.IsSuccessStatusCode)
        {
            // {"ingested":N,"dropped":M} — the server's own per-batch accounting.
            using var doc = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync());
            Interlocked.Add(ref stats.Ingested, doc.RootElement.GetProperty("ingested").GetInt64());
            Interlocked.Add(ref stats.Dropped,  doc.RootElement.GetProperty("dropped").GetInt64());
            Interlocked.Add(ref stats.BytesSent, payload.Length);
        }
        else
        {
            Interlocked.Increment(ref stats.HttpErrors);
            if (Interlocked.Increment(ref stats.HttpErrorsLogged) <= 3)
                Console.Error.WriteLine($"  HTTP {(int)res.StatusCode} {res.ReasonPhrase}");
        }
    }
    catch (Exception ex)
    {
        Interlocked.Increment(ref stats.HttpErrors);
        if (Interlocked.Increment(ref stats.HttpErrorsLogged) <= 3)
            Console.Error.WriteLine($"  send failed: {ex.Message}");
    }
    finally
    {
        gate.Release();
    }
}

// ── Statistics ───────────────────────────────────────────────────────────────
sealed class Stats(int totalBatches)
{
    public long Ingested, Dropped, BytesSent, HttpErrors, HttpErrorsLogged;
    public readonly double[] LatenciesMs = new double[totalBatches];

    public void Print(TimeSpan elapsed, int rate, int batchSize, int concurrency, EventGenerator gen)
    {
        var lat = LatenciesMs.Where(static v => v > 0).OrderBy(static v => v).ToArray();
        double P(double q) => lat.Length == 0 ? 0 : lat[Math.Min(lat.Length - 1, (int)(q * lat.Length))];

        long sent    = gen.EventsWritten;
        long acked   = Ingested + Dropped;
        double secs  = elapsed.TotalSeconds;
        string lvl(LogLevel l) => sent == 0 ? "0%" : $"{100.0 * gen.LevelCounts[(int)l] / sent:0.0}%";

        Console.WriteLine();
        Console.WriteLine("── loggen summary ─────────────────────────────────────────────");
        Console.WriteLine($"target       {rate:N0} ev/s · batch {batchSize} · concurrency {concurrency}");
        Console.WriteLine($"sent         {sent:N0} events in {LatenciesMs.Length:N0} batches · {BytesSent / 1048576.0:0.0} MB msgpack ({(sent > 0 ? (double)BytesSent / sent : 0):0} B/event)");
        Console.WriteLine($"duration     {secs:0.00} s  →  {(secs > 0 ? sent / secs : 0):N0} ev/s achieved");
        Console.WriteLine($"server       ingested {Ingested:N0} · dropped {Dropped:N0}" +
                          (acked > 0 ? $" ({100.0 * Dropped / acked:0.000} %)" : ""));
        Console.WriteLine($"http         {lat.Length:N0} ok · {HttpErrors:N0} failed");
        Console.WriteLine($"latency      p50 {P(0.50):0.0} ms · p90 {P(0.90):0.0} · p95 {P(0.95):0.0} · p99 {P(0.99):0.0} · max {(lat.Length > 0 ? lat[^1] : 0):0.0} ms");
        Console.WriteLine($"levels       V {lvl(LogLevel.Verbose)} · D {lvl(LogLevel.Debug)} · I {lvl(LogLevel.Information)} · W {lvl(LogLevel.Warning)} · E {lvl(LogLevel.Error)} · F {lvl(LogLevel.Fatal)}");
        Console.WriteLine($"extras       exceptions {gen.ExceptionsWritten:N0} · traced {gen.TracedWritten:N0} · services {EventGenerator.Services.Length}");
        Console.WriteLine("───────────────────────────────────────────────────────────────");
    }
}
