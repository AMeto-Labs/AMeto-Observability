using System.Text;
using Ameto.Ingestion;
using Ameto.Otel;

namespace Ameto.Integration.Tests;

/// <summary>
/// A value in an OTLP/JSON log body is stored as the same value in a trace body is (<see cref="OtlpTraceJsonValueTests"/>):
/// one value, the one the body has. <c>"NaN"</c> in a <c>doubleValue</c>, a number in quotes there and <c>"abc"</c> in an
/// <c>intValue</c> used to be 0, and <c>"1.5"</c> in an <c>intValue</c> 1.
/// </summary>
public sealed class OtlpLogJsonValueTests
{
    private sealed class Sink : IOtlpLogSink
    {
        public readonly List<byte[]> Maps = [];

        public int MaxEventPayloadBytes => 1 << 20;
        public int MaxServiceNameBytes  => int.MaxValue;

        public void ChargeScratch(long bytes) { }

        public bool TryIngestRaw(long tsTicks, byte level, ReadOnlySpan<byte> templateUtf8, ReadOnlySpan<byte> msgpackProps,
                                 ulong traceHi, ulong traceLo, ulong spanId, ReadOnlySpan<byte> serviceUtf8)
        {
            Maps.Add(msgpackProps.ToArray());
            return true;
        }

        public bool TryIngestOversized(long tsTicks, byte level, ReadOnlySpan<byte> templateUtf8, long payloadBytes,
                                       ulong traceHi, ulong traceLo, ulong spanId, ReadOnlySpan<byte> serviceUtf8, int serviceIdx)
            => throw new InvalidOperationException("no body here is past the limit");

        public void NotifyBatchEnqueued() { }
    }

    private static List<string> Maps(string body)
    {
        var sink = new Sink();
        OtlpLogStreamParser.Parse(Encoding.UTF8.GetBytes(body), sink);
        return sink.Maps.ConvertAll(static m => OtlpTraceJsonValueTests.Text(m));
    }

    [Theory]
    [MemberData(nameof(OtlpTraceJsonValueTests.Values), MemberType = typeof(OtlpTraceJsonValueTests))]
    public void A_value_is_the_one_a_trace_would_store(string value, string stored)
    {
        foreach (bool valueFirst in new[] { false, true })
        {
            string pair = valueFirst ? "{\"value\":" + value + ",\"key\":\"it\"}" : "{\"key\":\"it\",\"value\":" + value + "}";
            string list = OtlpTraceJsonValueTests.Attr("before", "b") + "," + pair + "," + OtlpTraceJsonValueTests.Attr("after", "a");
            string body = "{\"resourceLogs\":[{\"resource\":{\"attributes\":[" + list + "]},\"scopeLogs\":[{\"logRecords\":[" +
                          "{\"body\":{\"stringValue\":\"t\"},\"attributes\":[" + list + "]},{\"body\":{\"stringValue\":\"u\"}}]}]}]}";

            string pairs = "'before':'b','it':" + stored + ",'after':'a'";
            Assert.Equal(["{" + pairs + "," + pairs + "}", "{" + pairs + "}"], Maps(body));
        }
    }

    /// <summary>Bodies from a seed, as for traces: each gives the maps it holds.</summary>
    [Fact]
    public void A_log_body_of_any_shape_gives_the_maps_it_holds()
    {
        for (int seed = 0; seed < 1_500; seed++)
        {
            var (body, expected) = new OtlpTraceJsonValueTests.Generator(new Random(seed)).LogRequest();
            var got = Maps(body);
            Assert.True(expected.SequenceEqual(got), $"seed {seed}:\n  expected {string.Join("\n           ", expected)}\n  got      {string.Join("\n           ", got)}\n  {body}");
        }
    }
}
