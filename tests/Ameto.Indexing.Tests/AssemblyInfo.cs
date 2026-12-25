using Xunit;

// Several tests here assert on POOL behaviour — that a disposed filter takes nothing out of
// ArrayPool<char>.Shared — and several swap the process-wide fold table or the host's culture
// for the length of a test. xUnit runs test classes in parallel by default: a test renting on
// another thread at the same moment empties the bucket the measured one was about to hit, and
// one that builds an index while another has the table swapped builds it with the wrong one.
// The whole assembly runs in a few seconds, so serialising it costs nothing and makes those
// tests mean what they say.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
