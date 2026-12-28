namespace Ameto.Tracing.Storage.Segments;

/// <summary>What of a file says whether to merge it, and with which.</summary>
/// <param name="TermFrom">What its term is counted from (<see cref="SegmentFacts.TermFrom"/>).</param>
/// <param name="Outlines">How many traces it has the outlines of.</param>
/// <param name="LateCalls">How many calls are on its list.</param>
internal readonly record struct MergeFile(long Spans, long TermFrom, long Outlines = 0, long LateCalls = 0);

/// <summary>
/// Which files to make one of. Fewer files are fewer places to look for a trace in, and traces cut
/// between two of them come together; but each merge writes its spans again.
///
/// <para>FILES OF ONE DAY ONLY, by what their term is counted from. A file goes when its last span is
/// past its term, so one of several days would keep the first of them for as long as the last; of
/// one day, it keeps none for more than a day too long. It is the last span that counts and not
/// the first: one span with a clock years behind would keep its file out of every merge.</para>
///
/// <para>THE SMALLEST FIRST, AND THE LARGEST ONLY IF IT IS WORTH IT: what comes to the largest file of
/// a merge must be as much again as it is. So a span is written again only when its file at least
/// doubles, which over a day of flushes is a few times, however many there are. When the day is over
/// nothing more will come to its files, and they are brought together once more, for good: then an
/// eighth is enough.</para>
///
/// <para>AND NO MORE THAN A SMALL HOST HAS ROOM FOR. Of the spans a merge holds two pages, however many
/// there are; but some numbers of every trace the files have the outline of, and all the calls on their
/// lists. Files of ordinary spans are far from these bounds. One that has half of either by itself
/// stays as it is, and one that does not fit is passed over: they do not keep the others apart.</para>
///
/// <para>FOUR AT LEAST WHILE THE DAY GOES ON, OR TWO, WHERE FOUR WILL NEVER FIT: very large files, or
/// files with so many traces that go on from one to the next that their outlines fill a merge. Merging
/// is what makes one outline again of those a trace has, so there it is worth the most.</para>
/// </summary>
internal static class MergePlan
{
    public const long MostSpans = 1 << 20;
    public const int  MostFiles = 16;

    /// <summary>With the most of both a merge holds twenty-four megabytes.</summary>
    public const long MostOutlines = 1 << 17, MostLateCalls = 1 << 17;

    private const long DayNanos = 86_400_000_000_000, HourNanos = 3_600_000_000_000;

    /// <summary>The next files to merge, by their places among <paramref name="files"/>; none when all is well as it is.</summary>
    /// <param name="now">In nanoseconds since 1970, as the starts are.</param>
    public static List<int> Next(IReadOnlyList<MergeFile> files, long now)
    {
        var days = new SortedDictionary<long, List<int>>();
        for (int i = 0; i < files.Count; i++)
        {
            long day = Math.DivRem(files[i].TermFrom, DayNanos, out long rest) - (rest < 0 ? 1 : 0);
            if (!days.TryGetValue(day, out var its)) days.Add(day, its = []);
            its.Add(i);
        }

        // An hour after midnight the last flush of the day is in its file.
        long today = (now - HourNanos) / DayNanos;
        foreach (var (day, its) in days)
        {
            bool over = day < today;
            its.Sort((a, b) => files[a].Spans != files[b].Spans ? files[a].Spans.CompareTo(files[b].Spans) : a.CompareTo(b));
            var  chosen = new List<int>();
            long sum = 0, outlines = 0, calls = 0;
            foreach (int i in its)
            {
                var file = files[i];
                if (chosen.Count == MostFiles || sum + file.Spans > MostSpans) break;
                if (file.Outlines > MostOutlines / 2 || file.LateCalls > MostLateCalls / 2) continue;
                if (outlines + file.Outlines > MostOutlines || calls + file.LateCalls > MostLateCalls) continue;
                chosen.Add(i);
                sum      += file.Spans;
                outlines += file.Outlines;
                calls    += file.LateCalls;
            }

            // Would one more like them fit?
            int  n    = chosen.Count;
            bool full = sum * (n + 1) > MostSpans * n || outlines * (n + 1) > MostOutlines * n || calls * (n + 1) > MostLateCalls * n;
            for (; chosen.Count >= (over || full ? 2 : 4); chosen.RemoveAt(chosen.Count - 1))
            {
                long largest = files[chosen[^1]].Spans;
                sum -= largest;
                if (sum * (over ? 8 : 1) >= largest) return chosen;
            }
        }
        return [];
    }
}
