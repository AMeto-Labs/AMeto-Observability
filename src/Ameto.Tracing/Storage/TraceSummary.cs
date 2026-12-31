namespace Ameto.Tracing.Storage;

/// <summary>One row of the trace list: a whole trace, its root's own fields and what its spans add up to.</summary>
public sealed class TraceSummary
{
    public TraceId        TraceId        { get; init; }
    public SpanId         RootSpanId     { get; init; }
    /// <summary>The root's start; the earliest span's when the trace has no root.</summary>
    public long           RootStartNano  { get; init; }
    public long           DurationNanos  { get; init; }
    public uint           SpanCount      { get; init; }
    public bool           HasRoot        { get; init; }
    /// <summary>Whether any span of the trace failed.</summary>
    public bool           HasError       { get; init; }
    public SpanStatusCode RootStatus     { get; init; }
    public short          HttpStatusCode { get; init; }
    public string         Name           { get; init; } = string.Empty;
    public string         ServiceName    { get; init; } = string.Empty;
    public string         HttpMethod     { get; init; } = string.Empty;
    public string         HttpPath       { get; init; } = string.Empty;
    /// <summary>The names of the services the trace has spans of.</summary>
    public string[]       Services       { get; init; } = [];
}
