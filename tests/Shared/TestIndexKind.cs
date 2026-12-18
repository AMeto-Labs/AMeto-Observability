using System.Runtime.CompilerServices;
using Ameto.Indexing;
using Ameto.Storage;

namespace Ameto.Testing;

/// <summary>
/// Lets a test assembly be run, as it is, with every segment it writes indexed by PAGES
/// (<c>PageIndexBuilder</c>) where its fixtures ask for the index that names rows. Linked into the
/// test projects whose fixtures write segments: Ameto.Storage.Tests, Ameto.Query.Tests and
/// Ameto.Integration.Tests.
///
/// <para>Off unless <c>AMETO_TEST_INDEX</c> is <c>pages</c>. Set, the answer of every query in the
/// assembly has to stay what it was — that is the run's point: the tests that ask a question of a
/// store and compare the rows are hundreds of filters nobody wrote with this index in mind. The
/// tests that look INTO the row index (a posting list, a section's bytes, a group left to be
/// named) fail in such a run by construction and are no finding.</para>
/// </summary>
internal static class TestIndexKind
{
    // See TestPageSize for why a module initializer, and why the analyzer's objection does not apply.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("AMETO_TEST_INDEX"), "pages", StringComparison.OrdinalIgnoreCase))
            return;
        SegmentWriter.SinkFactoryOverride = static (_, _) => new PageIndexBuilder();
    }
}
