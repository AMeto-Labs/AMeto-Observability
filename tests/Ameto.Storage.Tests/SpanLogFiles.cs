using System.Runtime.InteropServices;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// What a server that is killed NOW leaves of its span log, and what its next start finds in it. The files are copied: those of a
/// running engine are its own.
/// </summary>
internal static class SpanLogFiles
{
    /// <summary>The spans a start over a copy of the directory's log takes back, in the order it does.</summary>
    public static List<SpanIngestItem> Read(string directory, ILogger? logger = null)
    {
        string copy = Path.Combine(Path.GetTempPath(), "ameto-spanlog-" + Guid.NewGuid().ToString("N"));
        Copy(directory, copy);
        try     { return ReadHere(copy, logger); }
        finally { TestDataDirectory.Delete(copy); }
    }

    /// <summary>As <see cref="Read"/>, in the directory itself: as a start does it, with what a start deletes.</summary>
    public static List<SpanIngestItem> ReadHere(string directory, ILogger? logger = null)
    {
        using var log = SpanLog.Open(directory, logger ?? NullLogger.Instance);
        return ReadAll(log);
    }

    public static List<SpanIngestItem> ReadAll(SpanLog log)
    {
        var spans = new List<SpanIngestItem>();
        int count = log.Replay((in span, name, service, attributes, more) => spans.Add(ItemOf(in span, name, service, attributes, more)));
        Assert.Equal(spans.Count, count);
        return spans;
    }

    /// <summary>All files of a directory, as they are at this moment.</summary>
    public static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string path in Directory.GetFiles(from))
        {
            FileStream file;
            try { file = OpenShared(path); }
            catch (FileNotFoundException) { continue; }          // one a flush beside it has just thrown away
            using (file)
            using (var copy = File.Create(Path.Combine(to, Path.GetFileName(path)))) file.CopyTo(copy);
        }
    }

    /// <summary>
    /// A file as a copy command reads it, whoever has it open. Elsewhere than on Windows .NET asks for a lock with every file it
    /// opens, whatever it is ready to share, and is refused the mark of a log that is open: that one is locked against all others.
    /// </summary>
    public static FileStream OpenShared(string path)
    {
        if (OperatingSystem.IsWindows()) return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int file = Open(path, flags: 0);
        if (file >= 0) return new FileStream(new SafeFileHandle(file, ownsHandle: true), FileAccess.Read);
        int error = Marshal.GetLastPInvokeError();
        throw error == 2 ? new FileNotFoundException(null, path) : new IOException($"{path} cannot be opened: error {error}");

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    }

    public static byte[] Bytes(string path)
    {
        using var file = OpenShared(path);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    public static SpanIngestItem ItemOf(in SpanHeader span, ReadOnlySpan<byte> name, ReadOnlySpan<byte> service, ReadOnlySpan<byte> attributes, ReadOnlySpan<byte> more) => new()
    {
        TraceId           = span.TraceId,
        SpanId            = span.SpanId,
        ParentSpanId      = span.ParentSpanId,
        StartTimeUnixNano = span.StartTimeUnixNano,
        DurationNanos     = span.DurationNanos,
        Name              = System.Text.Encoding.UTF8.GetString(name),
        ServiceName       = System.Text.Encoding.UTF8.GetString(service),
        Kind              = span.Kind,
        Status            = span.Status,
        HttpStatusCode    = span.HttpStatusCode,
        AttributesBytes   = attributes.ToArray(),
        ResourceBytes     = span.ResourceByteLength,
        MoreBytes         = more.ToArray(),
    };

    /// <summary>All a span says, in one line: two spans are the same when theirs are. Not how long its resource is: an earlier log does not know it.</summary>
    public static string Text(SpanIngestItem s) =>
        $"{s.TraceId} {s.SpanId.RawValue:x16} {s.ParentSpanId.RawValue:x16} {s.StartTimeUnixNano} {s.DurationNanos} {(int)s.Kind} {(int)s.Status} {s.HttpStatusCode} "
        + $"'{s.Name}' '{s.ServiceName}' {Convert.ToHexString(s.AttributesBytes ?? [])} {Convert.ToHexString(s.MoreBytes)}";

    public static void AssertSame(IReadOnlyList<SpanIngestItem> expected, IReadOnlyList<SpanIngestItem> found, string? what = null)
    {
        int same = 0;
        while (same < expected.Count && same < found.Count && Text(expected[same]) == Text(found[same])) same++;
        if (same == expected.Count && same == found.Count) return;
        Assert.Fail($"{what}: {found.Count} spans for {expected.Count}; the first {same} are the same, then\n"
                  + $"expected {(same < expected.Count ? Text(expected[same]) : "none")}\nfound    {(same < found.Count ? Text(found[same]) : "none")}");
    }

    /// <summary>
    /// Spans as they never come from one sender, for a log that must give back whatever it is given: every way in which one has
    /// something in common with the one before, bytes that are no map, numbers at both ends of their range.
    /// </summary>
    /// <param name="more">Whether some have more than attributes, which a log of version 4 and before has no place for.</param>
    public static SpanIngestItem[] Random(Random rng, int count, bool more = true)
    {
        var spans = new SpanIngestItem[count];
        byte[] resource = Pairs(rng, rng.Next(0, 12));
        for (int i = 0; i < count; i++)
        {
            var before = i > 0 ? spans[i - 1] : null;
            if (rng.Next(20) == 0) resource = Pairs(rng, rng.Next(0, 12));
            spans[i] = new SpanIngestItem
            {
                TraceId           = before is not null && rng.Next(3) > 0 ? before.TraceId : rng.Next(12) == 0 ? default : new TraceId((ulong)rng.NextInt64(), (ulong)rng.NextInt64()),
                SpanId            = rng.Next(12) == 0 ? default : new SpanId((ulong)rng.NextInt64()),
                ParentSpanId      = rng.Next(4) switch
                {
                    0 when before is not null => before.SpanId,
                    1 when before is not null => before.ParentSpanId,
                    2                         => default,
                    _                         => new SpanId((ulong)rng.NextInt64()),
                },
                StartTimeUnixNano = Time(rng, before?.StartTimeUnixNano ?? 1_790_000_000_000_000_000L),
                DurationNanos     = Time(rng, 0),
                Name              = Text(rng),
                ServiceName       = before is not null && rng.Next(4) > 0 ? before.ServiceName : Text(rng),
                Kind              = (SpanKind)rng.Next(256),
                Status            = (SpanStatusCode)rng.Next(256),
                HttpStatusCode    = rng.Next(3) switch { 0 => (short)0, 1 => (short)rng.Next(100, 600), _ => (short)rng.Next(short.MinValue, short.MaxValue + 1) },
                AttributesBytes   = rng.Next(8) switch
                {
                    0 => [],
                    1 => Bytes(rng, rng.Next(1, 40)),
                    2 when before is { AttributesBytes.Length: > 0 } => before.AttributesBytes,
                    3 when before is { AttributesBytes.Length: > 1 } => before.AttributesBytes[..rng.Next(1, before.AttributesBytes.Length)],
                    _ => Map(rng, resource, Pairs(rng, rng.Next(0, 5))),
                },
                ResourceBytes     = rng.Next(6) switch { 0 => 0, 1 => rng.Next(ushort.MaxValue + 1), _ => resource.Length },
                MoreBytes         = more && rng.Next(4) == 0 ? SpanMoreSample.BytesOf(rng) : [],
            };
        }
        return spans;
    }

    private static long Time(Random rng, long near) => rng.Next(10) switch
    {
        0 => long.MinValue,
        1 => long.MaxValue,
        2 => 0,
        3 => -rng.NextInt64(1_000_000_000),
        _ => unchecked(near + rng.NextInt64(-5_000_000_000, 5_000_000_000)),
    };

    private static string Text(Random rng) => rng.Next(6) switch
    {
        0 => "",
        1 => "платёж → провайдер 🚀",
        2 => new string('x', rng.Next(1, 3_000)),
        _ => "GET /api/thing/" + rng.Next(50),
    };

    private static byte[] Bytes(Random rng, int count)
    {
        var bytes = new byte[count];
        rng.NextBytes(bytes);
        return bytes;
    }

    private static byte[] Pairs(Random rng, int count)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < count; i++)
        {
            bytes.AddRange([0xA2, (byte)'k', (byte)('a' + rng.Next(26))]);
            byte[] text = Bytes(rng, rng.Next(0, 32));
            bytes.Add((byte)(0xA0 | text.Length));
            bytes.AddRange(text);
        }
        return [.. bytes];
    }

    /// <summary>The pairs under any of the heads a map can have.</summary>
    private static byte[] Map(Random rng, byte[] resource, byte[] own) => rng.Next(3) switch
    {
        0 => [(byte)(0x80 | rng.Next(16)), .. resource, .. own],
        1 => [0xDE, 0, (byte)rng.Next(256), .. resource, .. own],
        _ => [0xDF, 0, 0, 0, (byte)rng.Next(256), .. resource, .. own],
    };
}

/// <summary>What the span log has said.</summary>
internal sealed class SpanLogLines : ILogger
{
    private readonly List<(LogLevel Level, string Text)> _lines = [];
    private readonly List<Exception> _faults = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lines)
        {
            _lines.Add((level, formatter(state, exception)));
            if (exception is not null) _faults.Add(exception);
        }
    }

    public string[] Of(LogLevel level)    { lock (_lines) return [.. _lines.Where(l => l.Level == level).Select(static l => l.Text)]; }
    public string[] Above(LogLevel level) { lock (_lines) return [.. _lines.Where(l => l.Level >= level).Select(static l => l.Text)]; }

    /// <summary>What the lines were said of, those that were of a fault.</summary>
    public Exception[] Faults             { get { lock (_lines) return [.. _faults]; } }

    public void Clear()                   { lock (_lines) { _lines.Clear(); _faults.Clear(); } }
}
