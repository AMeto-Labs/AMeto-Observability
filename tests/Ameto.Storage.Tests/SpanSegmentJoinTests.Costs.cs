using System.Globalization;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>What is read of the files for a trace that goes on.</summary>
public sealed partial class SpanSegmentJoinTests
{
    /// <summary>
    /// None of the pages of a trace that has an outline to go by: wherever its new span is, and whichever files were merged with those that have it.
    /// There is a flush every six hours for sixty hours, and its new span comes after them.
    /// </summary>
    /// <param name="its">The hours of the flushes that had a span of the trace. The others had one of another.</param>
    /// <param name="merged">Those of the two whose files are merged.</param>
    /// <param name="rows">How many a page is to have: with one a merge takes each page as it lies, with many it makes one of two.</param>
    /// <param name="at">When the new span started.</param>
    [Theory]
    [InlineData("0 6 12", "", 1, 30)]            // the first of its files is not near that, and was written before the outline
    [InlineData("0 6 12", "12 30", 1, 30)]       // the file that has the outline was written after it was made
    [InlineData("0 6 12", "12 54", 1, -30)]      // and in the last day, and has nothing near that
    [InlineData("0 6 12", "12 48", 1, 30)]       // it has something near that, but on another page
    [InlineData("24 30 36", "0 24", 100, 12)]    // on that page there is something of just a day before the first of its spans
    [InlineData("0 6 12", "12 36", 100, 24)]     // or just a day after the last
    [InlineData("0 12 24 30", "", 1, 0)]         // the last of its files has nothing near that but the outline itself
    public void A_trace_with_an_outline_costs_no_page(string its, string merged, int rows, int at)
    {
        var life  = new Life();
        var size  = new PageSize(rows, 4096);
        int[] own = Hours(its);
        for (int h = 0; h <= 60; h += 6) Flush(life, [Span(own.Contains(h) ? Job : new TraceId(8, (ulong)h), (ulong)h + 1, 99, "worker", Noon + h * Hour)], size);
        if (merged.Length > 0) Merge(life, size, [.. Hours(merged).Select(h => life.Files[h / 6])]);

        int pages = 0;
        foreach (var file in life.Files) file.ReadingForTest = offset => { if (file.Pages.Any(page => page.Offset == offset)) pages++; };
        AssertFinds(life, [[Span(Job, 100, 99, "worker", Noon + at * Hour)]], forCalls: false, its);
        Assert.Equal(0, pages);

        static int[] Hours(string of) => [.. of.Split(' ').Select(static hour => int.Parse(hour, CultureInfo.InvariantCulture))];
    }

    /// <summary>A trace with an outline that lacks something is made up of its rows, and files of other days are not asked for those, though the trace was there too.</summary>
    [Fact]
    public void Files_of_other_days_are_not_asked_for_all_the_rows_of_a_trace()
    {
        var life   = new Life();
        var others = OthersThatAreAskedFor();
        for (int h = 0; h <= 240; h += 12)
            Flush(life, [Span(others[h / 12], (ulong)h + 1, 99, "worker", Noon + h * Hour), .. h is 0 or 12 or 192 or 204 or 216 ? [Span(Job, (ulong)h + 1, 99, "worker", Noon + h * Hour)] : Array.Empty<SpanRecord>()],
                  fault: h == 216 ? static () => new IOException("not now") : null);
        var asked = new SortedSet<int>();
        for (int f = 0; f < life.Files.Count; f++)
        {
            int hour = f * 12;
            life.Files[f].ReadingForTest = _ => asked.Add(hour);
        }
        var its = Look(life, [Span(Job, 300, 99, "worker", Noon + 228 * Hour)], forCalls: false, reads: true).Older[0];
        Assert.Equal((3u, Noon + 192 * Hour), (its.SpanCount, its.FirstStart));
        Assert.Equal([168, 180, 192, 204, 216, 228, 240], asked);
    }

    /// <summary>
    /// What was found of a trace is remembered, with the time it is of. As the trace goes on the files are asked about what is new of that alone, and once: they have hardly ever anything
    /// there. Unless they could not be read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_files_are_asked_once_about_what_is_new_of_a_trace(bool isThereMore)
    {
        var life   = new Life();
        var others = OthersThatAreAskedFor();
        ulong id   = 0;
        Flush(life, [One(others[0], -20)]);
        Flush(life, [One(Job, 0)]);
        Flush(life, [One(Job, 10), One(others[1], 11)]);
        Flush(life, [One(others[2], 36)]);
        Flush(life, [One(others[3], 40), .. isThereMore ? [One(Job, 40)] : Array.Empty<SpanRecord>()]);  // which knows nothing of the others: they are more than a day away
        Flush(life, [One(others[4], 80)]);
        int  asked = 0;
        bool fails = false;
        foreach (var file in life.Files) file.ReadingForTest = _ =>
        {
            asked++;
            if (fails) throw new IOException("not now");
        };

        Assert.Equal((3u, true), Its(9));
        Assert.Equal((4u, false), Its(9, 1));             // of the time of what was found
        Assert.Equal((4u, false), Its(9, 11));            // an hour more, and no file has anything a day after that
        if (isThereMore)
        {
            fails = true;
            Assert.Equal((4u, true), Its(9, 20));
            fails = false;
        }
        Assert.Equal((isThereMore ? 5u : 4u, true), Its(9, 20));
        Assert.Equal((isThereMore ? 5u : 4u, false), Its(9, 20));

        SpanRecord One(TraceId trace, int hour) => Span(trace, ++id, 99, "worker", Noon + hour * Hour);

        // How many spans the trace has with some that are in no file, and whether the files were asked.
        (long, bool) Its(params int[] hours)
        {
            var read = SpanReadSession.Rent();
            try
            {
                asked = 0;
                var unflushed = new UnflushedSpans();
                unflushed.Add(hours.Select(hour => One(Job, hour)).InMemory());
                unflushed.Join(life.Older, Listed(life.Files), read, null, static (_, _) => { });
                return (unflushed.Traces[Job].SpanCount, asked > 0);
            }
            finally { SpanReadSession.Return(read); }
        }
    }

    /// <summary>A file is asked for a trace by its number, which has to be among those it has: with one of these it is always asked for the job.</summary>
    private static TraceId[] OthersThatAreAskedFor() =>
        [.. Enumerable.Range(1, 1000).Select(static t => new TraceId(8, (ulong)t)).Where(static id => TraceDirectory.HashOf(id) < TraceDirectory.HashOf(Job)).Take(30)];
}
