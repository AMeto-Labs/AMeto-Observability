using Xunit;

// Several classes here assert an EXACT count off a process-wide static of SegmentReader:
// SegmentOpenCountTests and LazyPrefilterTests off Opens and Closes, PageNarrowedAnswersTests
// off BlocksDecoded. xUnit parallelises test classes by default, so any other class in this
// assembly reading a segment inside such a measurement window lands in the reading and the
// assertion fails on someone else's work.
//
// They are equalities, not thresholds, so there is no slack to absorb that: one stray read from
// a neighbouring class is a failure. Serialising is the only fix that keeps the assertions
// exact, and an exact count is the point — a page the index ruled out and the scan read anyway
// returns the same rows, so nothing but the count shows it.
//
// The same hazard and the same fix as tests/Ameto.Perf/AssemblyInfo.cs and
// tests/Ameto.Storage.Tests/AssemblyInfo.cs. This suite is dominated by parser and evaluator
// tests that finish in milliseconds, so serialising it costs nothing worth counting.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
