using System.Text;
using Ameto.Core;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// The rule a retention pass keeps the terms of services by: what goes with its file, what goes by
/// its own time, when a file is written again, and that the row-by-row rule of a rewrite names
/// exactly the events the file-level rule counted on.
/// </summary>
public sealed class ServiceTermRulingTests
{
    private static readonly DateTimeOffset Now   = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan       Grace = TimeSpan.FromDays(1);
    private static readonly RetentionPolicy Policy = RetentionPolicy.Default;   // Debug 3 days, every other level 90

    private static ServiceTermRuling Ruling(params ServiceTermsRow[] rows) => new(new ServiceTerms(rows), Policy, Now, Grace);

    private static int SlotAgo(TimeSpan ago) => (int)SegmentCountsSummary.SlotOf((Now - ago).UtcTicks);

    private static long TicksOfSlot(int slot) =>
        SegmentCountsSummary.UnixEpochTicks + slot * (long)SegmentCountsSummary.SlotSeconds * SegmentCountsSummary.TicksPerSecond;

    /// <summary>A file of one level whose events lie from <paramref name="oldest"/> to <paramref name="newest"/> ago.</summary>
    private static SegmentInfo File(LogLevel level, TimeSpan oldest, TimeSpan newest) => new()
    {
        Id = new SegmentId(7), NodeId = new NodeId(1), FilePath = "x.seg",
        MinTimestampTicks = (Now - oldest).UtcTicks, MaxTimestampTicks = (Now - newest).UtcTicks,
        EventCount = 100, MinLevel = level, CompressedBytes = 1, UncompressedBytes = 1,
    };

    private static SegmentServiceRuns Runs(params ServiceRun[] runs) => new(runs);

    private static ServiceRun Run(string service, LogLevel level, TimeSpan oldest, TimeSpan newest, uint count = 10) =>
        new(service, level, SlotAgo(oldest), SlotAgo(newest), count);

    private static TimeSpan Days(double days) => TimeSpan.FromDays(days);

    // ── A file with no service of its own term ───────────────────────────────

    [Theory]
    [InlineData(89.9, "Keep")]
    [InlineData(90.1, "Remove")]
    public void A_file_of_services_with_no_term_of_their_own_goes_by_its_level(double newestDays, string verdict)
    {
        var ruling = Ruling(new ServiceTermsRow("payments-api", InformationDays: 365));
        var file   = File(LogLevel.Information, Days(newestDays + 2), Days(newestDays));

        Assert.Equal(verdict, ruling.Judge(file, Runs(Run("gateway", LogLevel.Information, Days(newestDays + 2), Days(newestDays)))).ToString());
        Assert.Equal(verdict, ruling.Judge(file, Runs()).ToString());   // a file that names no service at all
        Assert.Equal(verdict, ruling.Judge(file, new SegmentServiceRuns([], hasUnlisted: true)).ToString());   // as the store reads it
    }

    [Theory]
    [InlineData(false, "Rewrite")]   // the listed service's events are past its week; the others are the level's, and stay
    [InlineData(true, "Remove")]     // nobody else is in it
    public void What_the_terms_do_not_list_goes_by_the_level_whoever_it_is(bool alone, string verdict)
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var file   = File(LogLevel.Information, Days(12), Days(9));
        var runs   = new SegmentServiceRuns([Run("gateway", LogLevel.Information, Days(12), Days(9))], hasUnlisted: !alone);

        Assert.Equal(verdict, ruling.Judge(file, runs).ToString());
    }

    [Fact]
    public void A_file_past_its_levels_term_loses_what_the_terms_do_not_list()
    {
        var ruling = Ruling(new ServiceTermsRow("payments-api", InformationDays: 365));
        var file   = File(LogLevel.Information, Days(95), Days(91));
        var runs   = new SegmentServiceRuns([Run("payments-api", LogLevel.Information, Days(95), Days(91))], hasUnlisted: true);

        Assert.Equal(TermVerdict.Rewrite, ruling.Judge(file, runs));
    }

    [Fact]
    public void A_term_at_another_level_is_not_the_services_term_at_this_one()
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", DebugDays: 1));
        var file   = File(LogLevel.Information, Days(10), Days(8));

        Assert.Equal(TermVerdict.Keep, ruling.Judge(file, Runs(Run("gateway", LogLevel.Information, Days(10), Days(8)))));
    }

    // ── A shorter term of a service's own ────────────────────────────────────

    [Theory]
    [InlineData(6.0, 5.0, "Keep")]       // nothing of it is past its 7 days
    [InlineData(7.9, 5.0, "Keep")]       // some is past, by less than the grace: not yet worth a rewrite
    [InlineData(8.1, 5.0, "Rewrite")]    // some is past by the grace, some stays
    [InlineData(12.0, 7.1, "Rewrite")]   // all of it is past, the other service's events stay
    public void Events_past_a_services_own_term_are_due_once_they_are_past_it_by_the_grace(double oldest, double newest, string verdict)
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var file   = File(LogLevel.Information, Days(12), Days(5));

        var runs = Runs(Run("gateway", LogLevel.Information, Days(oldest), Days(newest)),
                        Run("payments-api", LogLevel.Information, Days(12), Days(5)));

        Assert.Equal(verdict, ruling.Judge(file, runs).ToString());
    }

    [Theory]
    [InlineData(7.1, "Remove")]    // every event in it is past its service's term: the file goes whole, grace or no grace
    [InlineData(6.9, "Rewrite")]   // the newest of one service stay; the other's are days past their three
    public void A_file_that_holds_only_services_of_a_shorter_term_goes_whole_when_all_of_it_is_past(double newest, string verdict)
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("kiosk", InformationDays: 3));
        var file   = File(LogLevel.Information, Days(7.5), Days(newest));

        var runs = Runs(Run("gateway", LogLevel.Information, Days(7.5), Days(newest)),
                        Run("kiosk", LogLevel.Information, Days(7.5), Days(7.2)));

        Assert.Equal(verdict, ruling.Judge(file, runs).ToString());
    }

    [Fact]
    public void The_quarter_hour_a_term_ends_in_is_not_past_it_and_the_one_the_grace_ends_in_is_not_due()
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var file   = File(LogLevel.Information, Days(12), Days(5));
        int ends = SlotAgo(Days(7)), graceEnds = SlotAgo(Days(8));

        SegmentServiceRuns Only(int first, int last, bool others = false) =>
            new([new ServiceRun("gateway", LogLevel.Information, first, last, 10)], others);

        // Its newest event in the quarter-hour the term ends in: something stays.
        Assert.Equal(TermVerdict.Rewrite, ruling.Judge(file, Only(graceEnds - 5, ends)));
        Assert.Equal(TermVerdict.Remove,  ruling.Judge(file, Only(graceEnds - 5, ends - 1)));

        // Its oldest event in the quarter-hour the grace ends in: not yet worth writing the file again.
        Assert.Equal(TermVerdict.Keep,    ruling.Judge(file, Only(graceEnds, ends, others: true)));
        Assert.Equal(TermVerdict.Rewrite, ruling.Judge(file, Only(graceEnds - 1, ends, others: true)));
    }

    // ── A longer term of a service's own ─────────────────────────────────────

    [Fact]
    public void A_file_past_its_levels_term_is_kept_for_a_service_of_a_longer_one_and_written_again_without_the_rest()
    {
        var ruling = Ruling(new ServiceTermsRow("payments-api", InformationDays: 365));
        var file   = File(LogLevel.Information, Days(95), Days(91));

        Assert.Equal(TermVerdict.Rewrite, ruling.Judge(file, Runs(
            Run("payments-api", LogLevel.Information, Days(95), Days(91)),
            Run("gateway", LogLevel.Information, Days(95), Days(91)))));

        // With nothing else in it there is nothing to write it again for.
        Assert.Equal(TermVerdict.Keep, ruling.Judge(file, Runs(Run("payments-api", LogLevel.Information, Days(95), Days(91)))));

        // And past the longer term too, it goes.
        var old = File(LogLevel.Information, Days(370), Days(366));
        Assert.Equal(TermVerdict.Remove, ruling.Judge(old, Runs(
            Run("payments-api", LogLevel.Information, Days(370), Days(366)),
            Run("gateway", LogLevel.Information, Days(370), Days(366)))));
    }

    // ── A file that cannot say what it holds ─────────────────────────────────

    [Theory]
    [InlineData(LogLevel.Information, 364.0, false)]   // payments-api may be in it, for 365 days
    [InlineData(LogLevel.Information, 366.0, true)]
    [InlineData(LogLevel.Debug, 2.9, false)]           // no service's Debug outlives the level's 3 days: gateway's 1 is shorter
    [InlineData(LogLevel.Debug, 3.1, true)]
    [InlineData(LogLevel.Error, 89.0, false)]
    [InlineData(LogLevel.Error, 91.0, true)]
    public void A_file_that_cannot_say_goes_only_past_the_longest_term_of_its_level(LogLevel level, double newestDays, bool goes)
    {
        var ruling = Ruling(new ServiceTermsRow("payments-api", InformationDays: 365), new ServiceTermsRow("gateway", DebugDays: 1));

        Assert.Equal(goes, ruling.ExpiredWhoeverItHolds(File(level, Days(newestDays + 1), Days(newestDays))));
    }

    // ── The rows a rewrite leaves out ────────────────────────────────────────

    private static bool Drops(MergeRowDrop drop, string? service, LogLevel level, long ticks) =>
        drop.Take(new SegmentEventRef(1, ticks, level, 0, 0, 0, "", service, default));

    [Fact]
    public void A_rewrite_drops_by_the_quarter_hour_the_summary_counts_by()
    {
        var ruling  = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var file    = File(LogLevel.Information, Days(12), Days(5));
        var drop    = ruling.DropFor(file);
        int horizon = SlotAgo(Days(7));   // the quarter-hour the term's end lies in: not wholly past it

        Assert.False(Drops(drop, "gateway", LogLevel.Information, TicksOfSlot(horizon)));
        Assert.False(Drops(drop, "gateway", LogLevel.Information, TicksOfSlot(horizon + 1) - 1));
        Assert.True(Drops(drop, "gateway", LogLevel.Information, TicksOfSlot(horizon) - 1));
        Assert.True(Drops(drop, "gateway", LogLevel.Information, TicksOfSlot(horizon - 1)));
        Assert.Equal(2, drop.Dropped);
    }

    [Fact]
    public void A_rewrite_leaves_services_with_no_term_of_their_own_as_their_file_is()
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("payments-api", InformationDays: 365));
        long old   = (Now - Days(200)).UtcTicks;

        // A file its level keeps: only what has its own term can go.
        var kept = ruling.DropFor(File(LogLevel.Information, Days(12), Days(5)));
        Assert.False(Drops(kept, "billing", LogLevel.Information, old));
        Assert.False(Drops(kept, null, LogLevel.Information, old));
        Assert.False(Drops(kept, "", LogLevel.Information, old));
        Assert.True(Drops(kept, "gateway", LogLevel.Information, old));
        Assert.False(Drops(kept, "billing", LogLevel.Information, old));   // the answer is the row's service's, not the last row's
        Assert.False(Drops(kept, "payments-api", LogLevel.Information, old));
        Assert.False(Drops(kept, "gateway", LogLevel.Warning, old));       // its term is Information's
        Assert.Equal(1, kept.Dropped);

        // A file past its level's term, kept for a longer one: everything of the level's term goes.
        var past = ruling.DropFor(File(LogLevel.Information, Days(95), Days(91)));
        Assert.True(Drops(past, "billing", LogLevel.Information, old));
        Assert.True(Drops(past, null, LogLevel.Information, old));
        Assert.False(Drops(past, "payments-api", LogLevel.Information, old));
        Assert.True(Drops(past, "gateway", LogLevel.Information, old));
        Assert.Equal(3, past.Dropped);
    }

    [Fact]
    public void A_name_that_is_the_same_text_in_another_string_is_the_same_service()
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var drop   = ruling.DropFor(File(LogLevel.Information, Days(12), Days(5)));
        long old   = (Now - Days(10)).UtcTicks;

        Assert.True(Drops(drop, new string("gateway".AsSpan()), LogLevel.Information, old));
        Assert.True(Drops(drop, new string("gateway".AsSpan()), LogLevel.Information, old));
        Assert.False(Drops(drop, "Gateway", LogLevel.Information, old));
    }

    [Fact]
    public void A_level_no_term_is_set_for_goes_with_its_file()
    {
        var ruling = Ruling(new ServiceTermsRow("gateway", InformationDays: 7));
        var drop   = ruling.DropFor(File(LogLevel.Information, Days(12), Days(5)));

        Assert.False(Drops(drop, "gateway", (LogLevel)9, (Now - Days(10)).UtcTicks));
    }

    /// <summary>
    /// The file-level rule and the row-level rule are one rule: for files of every shape, "written
    /// again" means the rewrite drops at least one row and keeps at least one, "goes whole" means
    /// it would drop every row, and "kept" by a file whose rows are all within the grace means no
    /// row is yet past its term by the grace.
    /// </summary>
    [Fact]
    public void What_a_file_is_judged_by_is_what_its_rewrite_drops_by()
    {
        var ruling = Ruling(
            new ServiceTermsRow("gateway", DebugDays: 1, InformationDays: 7),
            new ServiceTermsRow("payments-api", InformationDays: 365),
            new ServiceTermsRow("kiosk", InformationDays: 3));
        string?[] services = ["gateway", "payments-api", "kiosk", "billing", null];
        var rnd = new Random(20261224);

        int rewrites = 0, removes = 0, keeps = 0;
        for (int round = 0; round < 4_000; round++)
        {
            // One level a file, as the store has it; rows at random ages around every term's end.
            var level = rnd.Next(3) == 0 ? LogLevel.Debug : LogLevel.Information;
            int count = rnd.Next(1, 7);
            var rows  = new (string? Service, long Ticks)[count];
            double scale = rnd.Next(4) switch { 0 => 4, 1 => 12, 2 => 100, _ => 400 };
            for (int i = 0; i < count; i++)
                rows[i] = (services[rnd.Next(services.Length)], (Now - Days(rnd.NextDouble() * scale)).UtcTicks);

            var file = new SegmentInfo
            {
                Id = new SegmentId(7), NodeId = new NodeId(1), FilePath = "x.seg",
                MinTimestampTicks = rows.Min(r => r.Ticks), MaxTimestampTicks = rows.Max(r => r.Ticks),
                EventCount = (uint)count, MinLevel = level, CompressedBytes = 1, UncompressedBytes = 1,
            };
            // As the store reads a file: a run a listed service, one flag for everything else.
            bool Listed(string? service) => service is "gateway" or "payments-api" or "kiosk";
            var runs = new SegmentServiceRuns([.. rows
                .Where(r => Listed(r.Service))
                .GroupBy(r => r.Service!)
                .Select(g => new ServiceRun(g.Key, level,
                    (int)SegmentCountsSummary.SlotOf(g.Min(r => r.Ticks)), (int)SegmentCountsSummary.SlotOf(g.Max(r => r.Ticks)), (uint)g.Count()))],
                hasUnlisted: rows.Any(r => !Listed(r.Service)));

            var verdict = ruling.Judge(file, runs);
            var drop    = ruling.DropFor(file);
            foreach (var row in rows) Drops(drop, row.Service, level, row.Ticks);

            switch (verdict)
            {
                case TermVerdict.Rewrite:
                    rewrites++;
                    Assert.InRange(drop.Dropped, 1, count - 1);
                    break;
                case TermVerdict.Remove:
                    removes++;
                    Assert.Equal(count, drop.Dropped);
                    break;
                default:
                    keeps++;
                    Assert.True(drop.Dropped < count);
                    break;
            }
        }
        Assert.True(rewrites > 200 && removes > 200 && keeps > 200, $"{rewrites} / {removes} / {keeps}");
    }

    /// <summary>
    /// What a reader is not shown of a file is what the next rewrite of it leaves out: the veil and
    /// the drop are one rule over the same quarter-hours, at any moment of the clock — the veil's
    /// horizons are counted from the start of the clock's quarter-hour, the drop's from the clock.
    /// </summary>
    [Fact]
    public void A_reader_is_not_shown_exactly_what_a_rewrite_drops()
    {
        var terms = new ServiceTerms([
            new ServiceTermsRow("gateway", DebugDays: 1, InformationDays: 7),
            new ServiceTermsRow("payments-api", InformationDays: 365),
            new ServiceTermsRow("kiosk", InformationDays: 3),
            new ServiceTermsRow("listed-with-no-days")]);
        string?[] services = ["gateway", "payments-api", "kiosk", "listed-with-no-days", "billing", "Gateway", null];
        var rnd = new Random(20261225);

        int hidden = 0, shown = 0;
        for (int round = 0; round < 3_000; round++)
        {
            var now      = Now + TimeSpan.FromSeconds(rnd.Next(0, 86_400));
            var ruling   = new ServiceTermRuling(terms, Policy, now, Grace);
            var horizons = new ServiceTermHorizons(terms, SegmentCountsSummary.SlotOf(now.UtcTicks));
            var level    = rnd.Next(3) == 0 ? LogLevel.Debug : LogLevel.Information;
            double scale = rnd.Next(4) switch { 0 => 4, 1 => 12, 2 => 100, _ => 400 };
            int count    = rnd.Next(1, 7);
            var rows     = new (string? Service, long Ticks)[count];
            for (int i = 0; i < count; i++)
                rows[i] = (services[rnd.Next(services.Length)], (now - Days(rnd.NextDouble() * scale)).UtcTicks);
            var file = new SegmentInfo
            {
                Id = new SegmentId(7), NodeId = new NodeId(1), FilePath = "x.seg",
                MinTimestampTicks = rows.Min(r => r.Ticks), MaxTimestampTicks = rows.Max(r => r.Ticks),
                EventCount = (uint)count, MinLevel = level, CompressedBytes = 1, UncompressedBytes = 1,
            };

            var drop = ruling.DropFor(file);
            var veil = new ServiceTermVeil(horizons, file.IsExpired(Policy, now));
            foreach (var row in rows)
            {
                bool dropped = Drops(drop, row.Service, level, row.Ticks);

                // As a row's header gives it, as a segment names its service, and as an event.
                Assert.Equal(dropped, veil.Hides(row.Ticks, level, horizons.Of(row.Service)));
                Assert.Equal(dropped, veil.Hides(row.Ticks, level,
                    veil.OwnOf(row.Service is null ? default : System.Text.Encoding.UTF8.GetBytes(row.Service))));
                Assert.Equal(dropped, veil.Hides(new LogEvent
                {
                    Id = new Ameto.Core.EventId(0, 1), Timestamp = new DateTimeOffset(row.Ticks, TimeSpan.Zero), Level = level,
                    MessageTemplate = "", ServiceName = row.Service,
                }));
                if (dropped) hidden++;
                else shown++;
            }
        }
        Assert.True(hidden > 1_500 && shown > 1_500, $"{hidden} / {shown}");
    }

    [Fact]
    public void A_file_has_a_row_to_hide_when_a_run_of_it_starts_before_its_term_or_it_is_past_its_levels()
    {
        var terms    = new ServiceTerms([new ServiceTermsRow("gateway", InformationDays: 7), new ServiceTermsRow("kiosk")]);
        var horizons = new ServiceTermHorizons(terms, SegmentCountsSummary.SlotOf(Now.UtcTicks));
        int horizon  = SlotAgo(Days(7));
        Assert.Equal(horizon, horizons.Latest);

        static SegmentServiceRuns Runs(bool unlisted, params ServiceRun[] runs) => new([.. runs], hasUnlisted: unlisted);
        var before = new ServiceRun("gateway", LogLevel.Information, horizon - 1, horizon + 5, 3);
        var from   = new ServiceRun("gateway", LogLevel.Information, horizon, horizon + 5, 3);
        var other  = new ServiceRun("gateway", LogLevel.Warning, horizon - 90, horizon - 80, 3);   // a level it has no term for
        var noDays = new ServiceRun("kiosk", LogLevel.Information, horizon - 90, horizon - 80, 3);

        Assert.True(horizons.HidesAnyOf(Runs(false, before), byLevel: false));
        Assert.False(horizons.HidesAnyOf(Runs(false, from), byLevel: false));
        Assert.False(horizons.HidesAnyOf(Runs(true, from, other, noDays), byLevel: false));
        // Past its level's term, what has no term of its own is hidden: an unlisted service's rows, a listed one's of another level.
        Assert.True(horizons.HidesAnyOf(Runs(true, from), byLevel: true));
        Assert.True(horizons.HidesAnyOf(Runs(false, from, other), byLevel: true));
        Assert.True(horizons.HidesAnyOf(Runs(false, from, noDays), byLevel: true));
        Assert.False(horizons.HidesAnyOf(Runs(false, from), byLevel: true));
    }

    // ── What a file's summary says of it ─────────────────────────────────────

    [Fact]
    public void A_summarys_cells_are_one_run_a_listed_service_and_level()
    {
        var cells = new[]
        {
            new SegmentCountsSummary.Cell(1000, 0, (byte)LogLevel.Information, 5),
            new SegmentCountsSummary.Cell(1000, 1, (byte)LogLevel.Information, 2),
            new SegmentCountsSummary.Cell(1003, 0, (byte)LogLevel.Information, 7),
            new SegmentCountsSummary.Cell(1004, 1, (byte)LogLevel.Error, 1),
            new SegmentCountsSummary.Cell(998, 0, (byte)LogLevel.Information, 3),   // cells need not come in time's order
        };
        var summary = new SegmentCountsSummary([Encoding.UTF8.GetBytes("gateway"), Encoding.UTF8.GetBytes("платежи")], cells, 18);
        var terms   = new ServiceTerms([new ServiceTermsRow("платежи", ErrorDays: 365), new ServiceTermsRow("gateway")]);

        var read = SegmentServiceRuns.From(summary, terms);

        Assert.Equal(
        [
            new ServiceRun("gateway", LogLevel.Information, 998, 1003, 15),
            new ServiceRun("платежи", LogLevel.Information, 1000, 1000, 2),
            new ServiceRun("платежи", LogLevel.Error, 1004, 1004, 1),
        ], read.Runs);
        Assert.False(read.HasUnlisted);

        // The table's own string a name, whatever the number of files read.
        Assert.Same(terms.Rows[1].Service, read.Runs[0].Service);
        Assert.Same(terms.Rows[0].Service, read.Runs[1].Service);
        Assert.Same(terms.Rows[0].Service, read.Runs[2].Service);
    }

    [Fact]
    public void What_a_table_does_not_list_is_one_flag_however_much_of_it_a_file_holds()
    {
        var cells = new[]
        {
            new SegmentCountsSummary.Cell(1000, 0, (byte)LogLevel.Information, 5),
            new SegmentCountsSummary.Cell(1000, 1, (byte)LogLevel.Information, 2),
            new SegmentCountsSummary.Cell(1001, 2, (byte)LogLevel.Information, 4),   // no service at all
            new SegmentCountsSummary.Cell(1002, 3, (byte)LogLevel.Information, 1),   // a name's first bytes are not the name
            new SegmentCountsSummary.Cell(1003, 9, (byte)LogLevel.Information, 1),   // an index the file's table does not have
        };
        byte[][] names = [Encoding.UTF8.GetBytes("gateway"), Encoding.UTF8.GetBytes("billing"), [], Encoding.UTF8.GetBytes("gate")];
        var summary = new SegmentCountsSummary(names, cells, 13);

        var listed = SegmentServiceRuns.From(summary, new ServiceTerms([new ServiceTermsRow("gateway", InformationDays: 7)]));
        Assert.Equal([new ServiceRun("gateway", LogLevel.Information, 1000, 1000, 5)], listed.Runs);
        Assert.True(listed.HasUnlisted);

        var alone = SegmentServiceRuns.From(new SegmentCountsSummary(names, cells[..1], 5), new ServiceTerms([new ServiceTermsRow("gateway")]));
        Assert.False(alone.HasUnlisted);

        var none = SegmentServiceRuns.From(summary, ServiceTerms.None);
        Assert.Empty(none.Runs);
        Assert.True(none.HasUnlisted);
    }

    [Theory]
    [InlineData("gateway", true)]
    [InlineData("Gateway", false)]
    [InlineData("gatewa", false)]
    [InlineData("gateway ", false)]
    [InlineData("платежи", true)]
    [InlineData("", false)]
    public void A_name_in_a_files_bytes_is_the_listed_service_of_the_same_text(string name, bool listed)
    {
        var terms = new ServiceTerms([new ServiceTermsRow("gateway"), new ServiceTermsRow("платежи")]);

        Assert.Equal(listed ? name : null, terms.ListedName(Encoding.UTF8.GetBytes(name)));
        Assert.Null(ServiceTerms.None.ListedName(Encoding.UTF8.GetBytes(name)));
    }

    [Fact]
    public void Bytes_that_are_no_text_or_too_many_are_no_listed_service()
    {
        var terms = new ServiceTerms([new ServiceTermsRow("gateway"), new ServiceTermsRow(new string('a', ServiceTerms.MaxServiceBytes))]);

        Assert.Null(terms.ListedName([0x67, 0x61, 0xFF, 0x74]));
        Assert.NotNull(terms.ListedName(Encoding.UTF8.GetBytes(new string('a', ServiceTerms.MaxServiceBytes))));
        Assert.Null(terms.ListedName(Encoding.UTF8.GetBytes(new string('a', ServiceTerms.MaxServiceBytes + 1))));
    }

    [Fact]
    public void A_summary_in_a_coarser_resolution_is_taken_as_covering_the_whole_of_each_cell()
    {
        var cells   = new[] { new SegmentCountsSummary.Cell(250, 0, (byte)LogLevel.Information, 5), new SegmentCountsSummary.Cell(252, 0, (byte)LogLevel.Information, 1) };
        var summary = new SegmentCountsSummary([Encoding.UTF8.GetBytes("gateway")], cells, 6, SegmentCountsSummary.HourSeconds);

        var run = Assert.Single(SegmentServiceRuns.From(summary, new ServiceTerms([new ServiceTermsRow("gateway")])).Runs);

        Assert.Equal(new ServiceRun("gateway", LogLevel.Information, 1000, 1011, 6), run);   // hours 250 and 252, in quarter-hours
    }
}
