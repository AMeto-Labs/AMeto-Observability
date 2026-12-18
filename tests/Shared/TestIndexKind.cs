using System.Runtime.CompilerServices;
using Ameto.Indexing;
using Ameto.Storage;

namespace Ameto.Testing;

/// <summary>
/// Which index the segments of a test assembly get where a fixture asks for the index that names
/// rows (<c>SegmentIndexBuilder</c>): the index of page granularity (<c>PageIndexBuilder</c>), the
/// one a server writes unless told otherwise. Linked into the test projects whose fixtures write
/// segments: Ameto.Storage.Tests, Ameto.Query.Tests and Ameto.Integration.Tests.
///
/// <para>The fixtures were written when the row index was the only one, and wire it by hand. The
/// answer of every query they ask has to be what it was under either index — the tests that ask
/// a question of a store and compare the rows are hundreds of filters nobody wrote with the page
/// index in mind — so the fixtures stay as they are and the index under them is changed here.
/// Only the row index is put aside: a sink of a test's own (one that counts, one that throws, one
/// that indexes nothing, a page index with options of the test's choosing) is the test's premise
/// and is left alone.</para>
///
/// <para>A test that looks INTO the row index — a posting list, a section's bytes, a group left
/// to be named — says so with <see cref="RowIndex"/> and keeps it. <c>AMETO_TEST_INDEX=rows</c>
/// runs a whole assembly on the row index, as every run was before the page index became the
/// default.</para>
/// </summary>
internal static class TestIndexKind
{
    private static int _rowIndexWanted;

    // See TestPageSize for why a module initializer, and why the analyzer's objection does not apply.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("AMETO_TEST_INDEX"), "rows", StringComparison.OrdinalIgnoreCase))
            return;

        SegmentWriter.SinkFactoryOverride = static asked => (events, terms) =>
        {
            ISegmentIndexSink sink = asked(events, terms);
            if (sink is not SegmentIndexBuilder || Volatile.Read(ref _rowIndexWanted) > 0) return sink;

            sink.Dispose();
            return new PageIndexBuilder();
        };
    }

    /// <summary>
    /// For a test of the row index itself: until what it returns is disposed, a fixture that asks
    /// for the row index gets it. Taken before the store is written — in the first line of a test
    /// that writes its own, in a field of a class whose every test reads one written before the
    /// test starts — and disposed when the test ends. The test assemblies run one test at a time
    /// (<c>DisableTestParallelization</c>), which is what makes a process-wide word a test's own.
    /// </summary>
    internal static IDisposable RowIndex() => new Wanted();

    private sealed class Wanted : IDisposable
    {
        private int _disposed;

        public Wanted() => Interlocked.Increment(ref _rowIndexWanted);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref _rowIndexWanted);
        }
    }
}
