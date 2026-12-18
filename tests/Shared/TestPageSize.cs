using System.Runtime.CompilerServices;
using Ameto.Storage;

namespace Ameto.Testing;

/// <summary>
/// Keeps the segments a test assembly writes cut into blocks of 64 KB of staged rows, as they
/// were before a block became a page. Linked into the test projects whose fixtures write
/// segments, by hand or through an engine: Ameto.Storage.Tests, Ameto.Query.Tests and
/// Ameto.Integration.Tests.
///
/// <para>WHY. The suite's fixtures were sized against that block: "enough events for many
/// blocks" is a few thousand rows all over it, and what those tests are after happens at a
/// block's edge — a window that ends inside a block, a candidate in the last row of one, a group
/// sealed between two, a merge cursor moving from one to the next. A production page holds half a
/// megabyte of staged rows, a thousand events or more, so the same fixtures would fill one or two
/// pages and those tests would pass having crossed no edge at all. The cut is the rule every
/// writer applies (<c>SegmentWriter.PageBytesCut</c>), only earlier, and it is the rule the
/// blocks before v8 were cut by, so a fixture has the blocks it always had.</para>
///
/// <para>WHAT STILL WRITES PAGES OF THE PRODUCTION SIZE: Ameto.Perf, which does not link this
/// file — its tests, probes and corpus commands write with the defaults — and
/// <c>ColumnarPageTests</c>, which build pages directly. To run one of the three assemblies at
/// another size set <c>AMETO_TEST_PAGE_BYTES</c>: bytes of staged rows a page is cut at, or 0 for
/// the production defaults.</para>
/// </summary>
internal static class TestPageSize
{
    /// <summary>The block of the formats before v8: 64 KB of staged rows.</summary>
    internal const int StagedBytes = 64 * 1024;

    // Runs when the test assembly is loaded, before any test builds a writer or an engine. The
    // analyzer's objection to module initializers is about libraries others load; this is a test
    // assembly, and an assembly-wide default is the thing wanted.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        int bytes = StagedBytes;
        if (int.TryParse(Environment.GetEnvironmentVariable("AMETO_TEST_PAGE_BYTES"), out int asked) && asked >= 0)
            bytes = asked;
        if (bytes > 0) SegmentWriter.DefaultPageBytesCut = bytes;
    }
}
