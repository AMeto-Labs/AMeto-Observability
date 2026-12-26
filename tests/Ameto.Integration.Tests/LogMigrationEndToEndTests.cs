using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Server;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// The log files of an older segment format, from the start that finds them to a search that
/// finds their events — in the server as it is wired: the catalog scan sets them aside, the hosted
/// service writes them again with the index layer the server gives the engine, and what they held
/// is answered by the search, by a filter on a property, and counted in <c>/api/diagnostics</c>.
///
/// <para>What a pass does with one file, and with every file that is not as this one, is
/// <c>OldFormatMigrationTests</c>' in the storage tests; here is only that the pieces meet.</para>
/// </summary>
public sealed class LogMigrationEndToEndTests : IClassFixture<LogMigrationEndToEndTests.Factory>
{
    private const int    FiveEvents = 300, SevenEvents = 500;
    private const string Five = "mig.old.five", Seven = "mig.old.seven";

    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-20);

    /// <summary>A host whose data directory holds two files a release before left, and whose migration does not wait half a minute.</summary>
    public sealed class Factory : AmetoWebAppFactory
    {
        public string SegmentsDirectory { get; private set; } = "";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            // Written before the host starts: its catalog scan is what meets them.
            SegmentsDirectory = Path.Combine(Path.GetDirectoryName(WebRootPath)!, "segments");
            OldFormatSegmentFile.Write(SegmentsDirectory, 5, NodeId.Local.Value, 11, Rows(Five, 0, FiveEvents));
            OldFormatSegmentFile.Write(SegmentsDirectory, 7, NodeId.Local.Value, 12, Rows(Seven, FiveEvents, SevenEvents));

            builder.ConfigureTestServices(WithoutItsRests);
        }
    }

    /// <summary>The service as it ships, less the rests it takes for a busy host's sake.</summary>
    internal static void WithoutItsRests(IServiceCollection services)
    {
        var shipped = services.Single(static s => s.ImplementationType == typeof(LogMigrationBackgroundService));
        services.Remove(shipped);
        services.AddHostedService(static sp => new LogMigrationBackgroundService(
            sp.GetRequiredService<StorageEngine>(), sp.GetRequiredService<StorageLimitStore>(),
            sp.GetRequiredService<ILogger<LogMigrationBackgroundService>>())
        {
            FirstPassDelay = TimeSpan.FromMilliseconds(100),
            LeastRest      = TimeSpan.FromMilliseconds(50),
            MostRest       = TimeSpan.FromMilliseconds(50),
            PutOff         = TimeSpan.FromMilliseconds(200),
        });
    }

    private readonly Factory _factory;
    public LogMigrationEndToEndTests(Factory factory) => _factory = factory;

    internal static List<OldRow> Rows(string service, int first, int count)
    {
        var rows = new List<OldRow>(count);
        for (int i = first; i < first + count; i++)
            rows.Add(new OldRow(
                Id:         8_100_000UL + (ulong)i,
                Ticks:      At.UtcTicks + i * TimeSpan.TicksPerMillisecond,
                Level:      i % 10 == 0 ? LogLevel.Error : LogLevel.Information,
                Template:   "Order {n} was kept by {word}",
                Service:    service,
                Properties: Props(i)));
        return rows;
    }

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("n"); w.Write((long)i);
        w.Write("word"); w.Write("mig-" + i.ToString("D5", CultureInfo.InvariantCulture));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    internal static async Task<int> SearchAsync(HttpClient client, string filter)
    {
        string from = Uri.EscapeDataString(At.AddMinutes(-5).ToString("O")), to = Uri.EscapeDataString(At.AddMinutes(10).ToString("O"));
        var list = await TestHelpers.CaptureSseAsync(client, $"/api/events?from={from}&to={to}&count=1000&filter={Uri.EscapeDataString(filter)}");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        return list.Rows.Count;
    }

    internal static async Task<JsonElement> DiagnosticsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Files_of_an_older_format_are_written_again_by_the_server_and_their_events_are_found()
    {
        var client = _factory.CreateClient();

        // The start set both aside; the service writes them again, the newest first, one a pass.
        JsonElement diagnostics = default;
        for (int i = 0; i < 600; i++)
        {
            diagnostics = await DiagnosticsAsync(client);
            if (diagnostics.GetProperty("logsMigratedFiles").GetInt64() == 2
                && diagnostics.GetProperty("logsMigrationWaitingFiles").GetInt64() == 0
                && diagnostics.GetProperty("logsMigrationState").GetString() == "idle") break;
            await Task.Delay(100);
        }

        Assert.Equal(2, diagnostics.GetProperty("logsMigratedFiles").GetInt64());
        Assert.Equal(FiveEvents + SevenEvents, diagnostics.GetProperty("logsMigratedEvents").GetInt64());
        Assert.Equal(0, diagnostics.GetProperty("logsMigrationLeftOutEvents").GetInt64());
        Assert.Equal(0, diagnostics.GetProperty("logsMigrationLeftFiles").GetInt64());
        Assert.Equal(0, diagnostics.GetProperty("logsMigrationWaitingFiles").GetInt64());
        Assert.Equal("idle", diagnostics.GetProperty("logsMigrationState").GetString());
        Assert.Equal("", diagnostics.GetProperty("logsMigrationWaitsFor").GetString());

        // On disk: each file under the name it had, in this build's format, and the old one kept beside it.
        var names = Directory.GetFiles(_factory.SegmentsDirectory).Select(Path.GetFileName).ToList();
        Assert.DoesNotContain(names, static n => n!.EndsWith(".seg.old", StringComparison.Ordinal));
        Assert.Equal(2, names.Count(static n => n!.EndsWith(".seg.migrated", StringComparison.Ordinal)));
        foreach (string? copy in names.Where(static n => n!.EndsWith(".seg.migrated", StringComparison.Ordinal)))
            Assert.Contains(copy![..^".migrated".Length], names);

        // And the copies are counted for what they take. The figure is of a walk of the data directory
        // that an answer repeats once in most of a minute; a walk of another directory in between
        // makes the next answer walk this one again.
        DiagnosticsEndpointMapper.DirCache.Get(_factory.WebRootPath);
        long copies = Directory.GetFiles(_factory.SegmentsDirectory, "*.seg.migrated").Sum(static f => new FileInfo(f).Length);
        Assert.True(copies > 0);
        Assert.Equal(copies, (await DiagnosticsAsync(client)).GetProperty("logsMigratedCopyBytes").GetInt64());

        var storage = _factory.Services.GetRequiredService<StorageEngine>();
        var served  = storage.ListSegments().Where(static s => s.Id.Value is 11 or 12).ToList();
        Assert.Equal(2, served.Count);
        Assert.Equal(FiveEvents + SevenEvents, served.Sum(static s => (long)s.EventCount));

        // Each new file with the page index of its pages: built as it is written, by the layer the server gives the engine.
        foreach (var seg in served)
        {
            using var reader = SegmentReader.Open(seg.FilePath);
            Assert.True(reader.Groups.Length > 0, $"{Path.GetFileName(seg.FilePath)} has no index group");
            for (int g = 0; g < reader.Groups.Length; g++)
                Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(g), reader.Groups[g].BlockCount, out _),
                            $"{Path.GetFileName(seg.FilePath)}: group {g} has no page index of its {reader.Groups[g].BlockCount} pages");
        }

        // And in the answers: by service, by level, and by a property — which only the index built for the new file finds.
        Assert.Equal(FiveEvents, await SearchAsync(client, $"@service = '{Five}'"));
        Assert.Equal(SevenEvents, await SearchAsync(client, $"@service = '{Seven}'"));
        Assert.Equal(30, await SearchAsync(client, $"@service = '{Five}' and @l = 'Error'"));
        Assert.Equal(1, await SearchAsync(client, "word = 'mig-00042'"));    // in the v5 file
        Assert.Equal(1, await SearchAsync(client, "word = 'mig-00642'"));    // in the v7 file
        Assert.Equal(1, await SearchAsync(client, "n = 305"));
        Assert.Equal(0, await SearchAsync(client, "word = 'mig-00800'"));    // one past the last
    }
}

/// <summary>
/// The same start with <c>Ameto:LogMigration:Enabled</c> off: the file is set aside and stays as
/// it is, its events are not served, and <c>/api/diagnostics</c> says that it waits and why
/// nothing is done about it.
/// </summary>
public sealed class LogMigrationTurnedOffTests : IClassFixture<LogMigrationTurnedOffTests.Factory>
{
    private const int    Events  = 40;
    private const string Service = "mig.old.off";

    /// <summary>A host whose data directory holds one file a release before left, and which is told not to write it again.</summary>
    public sealed class Factory : AmetoWebAppFactory
    {
        public string SegmentsDirectory { get; private set; } = "";

        protected override LogMigrationOptions ConfiguredLogMigration => new() { Enabled = false };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            SegmentsDirectory = Path.Combine(Path.GetDirectoryName(WebRootPath)!, "segments");
            OldFormatSegmentFile.Write(SegmentsDirectory, 7, NodeId.Local.Value, 21, LogMigrationEndToEndTests.Rows(Service, 0, Events));
            builder.ConfigureTestServices(LogMigrationEndToEndTests.WithoutItsRests);   // the passes still run, and soon
        }
    }

    private readonly Factory _factory;
    public LogMigrationTurnedOffTests(Factory factory) => _factory = factory;

    [Fact]
    public async Task Turned_off_the_file_stays_as_it_is_and_diagnostics_say_that_it_waits()
    {
        var client = _factory.CreateClient();

        JsonElement diagnostics = default;
        for (int i = 0; i < 600; i++)
        {
            diagnostics = await LogMigrationEndToEndTests.DiagnosticsAsync(client);
            if (diagnostics.GetProperty("logsMigrationWaitingFiles").GetInt64() == 1) break;
            await Task.Delay(100);
        }
        await Task.Delay(500);   // several passes' worth, at the rests this host gives the service
        diagnostics = await LogMigrationEndToEndTests.DiagnosticsAsync(client);

        Assert.Equal("off", diagnostics.GetProperty("logsMigrationState").GetString());
        Assert.Equal("", diagnostics.GetProperty("logsMigrationWaitsFor").GetString());
        Assert.Equal(1, diagnostics.GetProperty("logsMigrationWaitingFiles").GetInt64());
        Assert.True(diagnostics.GetProperty("logsMigrationWaitingBytes").GetInt64() > 0);
        Assert.Equal(0, diagnostics.GetProperty("logsMigrationLeftFiles").GetInt64());
        Assert.Equal(0, diagnostics.GetProperty("logsMigratedFiles").GetInt64());

        var names = Directory.GetFiles(_factory.SegmentsDirectory).Select(Path.GetFileName).ToList();
        Assert.Single(names, static n => n!.EndsWith(".seg.old", StringComparison.Ordinal));
        Assert.DoesNotContain(names, static n => n!.EndsWith(".seg", StringComparison.Ordinal) || n.EndsWith(".seg.migrated", StringComparison.Ordinal));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<StorageEngine>().ListSegments(), static s => s.Id.Value == 21);
        Assert.Equal(0, await LogMigrationEndToEndTests.SearchAsync(client, $"@service = '{Service}'"));
    }
}
