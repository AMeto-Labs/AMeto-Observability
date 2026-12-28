using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>What an outline may lack of its trace, of the files there were when it was made.</summary>
internal enum OutlineLacks
{
    // PART OF THE FORMAT.

    /// <summary>Nothing.</summary>
    Nothing = 0,

    /// <summary>What was away just then: a file did not open, or did not hand over what was asked for. It is gone by until something is there again that was away (<see cref="OlderParts.Returned"/>).</summary>
    WhatWasAway = 1,

    /// <summary>Spans that came later and lie in one file with it now, with no outline to say so (<see cref="SpanSegmentMerge"/>). It is not gone by any more.</summary>
    WhatCameLater = 2,
}

/// <summary>
/// A trace in outline: what its row in the trace list says of it, made from as many of its spans as
/// have been met.
///
/// <para>The row is at the ROOT's start, and at the first span's while no root is known. A trace with
/// two roots has the earlier one, whichever is met first; of two that start at once the longer one,
/// and of two that last as long as well the one with the lower id.</para>
/// </summary>
internal sealed class TraceOutline
{
    public TraceId Id;
    public long    SpanCount;
    public bool    Failed;

    /// <summary>
    /// The file it was made for (<see cref="SegmentFacts.Generation"/>): it counts all there was of the trace in that file and
    /// those before it, from a day before its first span to a day after its last, but for what <see cref="Lacks"/> says. It keeps
    /// that in whatever file it comes to lie. Of two outlines of one time the later one stays. 0 of one no file has.
    /// </summary>
    public long         Generation;
    public OutlineLacks Lacks;

    /// <summary>When its first span and its last one started, and whose the first is.</summary>
    public long    FirstStart = long.MaxValue, LastStart = long.MinValue;
    public string  FirstService = string.Empty;

    /// <summary>When the last of its spans ended, of those that were added one by one (<see cref="TraceJoin.EndOf"/>).</summary>
    private long   _lastEnd = long.MinValue;

    public bool           Rooted;
    public SpanId         RootId;
    public long           RootStart, RootDuration;
    public SpanStatusCode RootStatus;
    public short          RootHttpStatus;
    public string         RootName = string.Empty, RootService = string.Empty;
    private string        _httpMethod = string.Empty, _httpPath = string.Empty;

    /// <summary>Where the root is whose attributes say its method and path, until somebody asks for them: most outlines of spans that are not in a file yet never make a row.</summary>
    private SpanRows? _unread;
    private int       _unreadAt;

    /// <summary>The services of its spans, each once, in the order they were met: the first <see cref="FewTexts.Most"/> of them.</summary>
    public FewTexts Services;

    /// <summary>When its spans started, from the first to the last.</summary>
    public TimeRange Starts => new() { From = FirstStart, To = LastStart };

    /// <summary>The time it is of, when no file has any of it.</summary>
    public TimeRange Time => new() { From = FirstStart, To = Math.Max(LastStart, _lastEnd) };

    /// <summary>Where the trace is in the list, and in the volume above it.</summary>
    public long RowStart => Rooted ? RootStart : FirstStart;

    /// <summary>Until when it is known to have gone on: a span of it that is not known may have started any time before.</summary>
    public long LastKnown => Rooted ? Math.Max(LastStart, TraceStorageEngine.EndOf(RootStart, RootDuration)) : LastStart;

    /// <summary>The status its row shows, and is filtered by.</summary>
    public SpanStatusCode Status => Failed ? SpanStatusCode.Error : RootStatus;

    public string HttpMethod { get { ReadHttp(); return _httpMethod; } set => _httpMethod = value; }

    public string HttpPath { get { ReadHttp(); return _httpPath; } set => _httpPath = value; }

    private void ReadHttp()
    {
        if (_unread is null) return;
        HttpSemconvKeys.Resolve(_unread.MapOf(in _unread[_unreadAt]), out _httpMethod, out _httpPath);
        _unread = null;
    }

    /// <summary>Whether a root that started and lasted so is to be the trace's.</summary>
    private bool IsRootFor(long start, long duration, ulong id) =>
        !Rooted || (start != RootStart ? start < RootStart : duration != RootDuration ? duration > RootDuration : id < RootId.RawValue);

    /// <summary>Adds a span that is in memory.</summary>
    public void Add(SpanRows spans, int at)
    {
        ref readonly var span = ref spans[at];
        string service = span.Resource.Service;
        Id = span.TraceId;
        SpanCount++;
        Failed |= span.Status == SpanStatusCode.Error;
        Services.Add(service);
        if (span.StartTimeUnixNano < FirstStart)
        {
            FirstStart   = span.StartTimeUnixNano;
            FirstService = service;
        }
        LastStart = Math.Max(LastStart, span.StartTimeUnixNano);
        _lastEnd  = Math.Max(_lastEnd, TraceJoin.EndOf(in span));

        if (!span.ParentSpanId.IsEmpty || !IsRootFor(span.StartTimeUnixNano, span.DurationNanos, span.SpanId.RawValue)) return;
        Rooted         = true;
        RootId         = span.SpanId;
        RootStart      = span.StartTimeUnixNano;
        RootDuration   = span.DurationNanos;
        RootStatus     = span.Status;
        RootHttpStatus = span.HttpStatusCode;
        RootName       = span.Name;
        RootService    = service;
        _unread        = spans;
        _unreadAt      = at;
    }

    /// <summary>Adds the rows a page has of the trace.</summary>
    public void Add(SpanPage page, int trace, SpanStringPools? pools) => Add(page, trace, page.FirstRows[trace], page.FirstRows[trace + 1], pools);

    /// <summary>Adds some of them, those from <paramref name="begin"/> to before <paramref name="end"/>.</summary>
    public void Add(SpanPage page, int trace, int begin, int end, SpanStringPools? pools)
    {
        Debug.Assert(_unread is null, "What pages have of a trace is put together first, and is then added to what is in memory.");
        Id         = page.TraceIds[trace];
        SpanCount += end - begin;

        var starts   = page.Starts;
        var statuses = page.Statuses;
        var parents  = page.Parents;
        var services = page.SlotsOf(SpanPage.ServiceText);
        int root     = -1;
        for (int row = begin; row < end; row++)
        {
            Failed |= statuses[row] == (int)SpanStatusCode.Error;
            if (row == begin || services[row] != services[row - 1]) Services.Add(page.ServiceAt(services[row], pools));
            if (starts[row] < FirstStart)
            {
                FirstStart   = starts[row];
                FirstService = page.ServiceAt(services[row], pools);
            }
            LastStart = Math.Max(LastStart, starts[row]);
            if (root < 0 && parents[row] == 0 && IsRootFor(starts[row], page.Durations[row], page.Ids[row])) root = row;        // of those of a page the first is the one
        }
        if (root < 0) return;
        var span       = page.ReadSpan(root, trace, pools);
        Rooted         = true;
        RootId         = span.SpanId;
        RootStart      = span.StartTimeUnixNano;
        RootDuration   = span.DurationNanos;
        RootStatus     = span.Status;
        RootHttpStatus = span.HttpStatusCode;
        RootName       = span.Name;
        RootService    = span.ServiceName;
        HttpSemconvKeys.Resolve(span, out _httpMethod, out _httpPath);      // at once: what a page gives may be shared by reads, and is not to change
    }

    public void Add(TraceOutline other)
    {
        Id         = other.Id;
        SpanCount += other.SpanCount;
        Failed    |= other.Failed;
        for (int i = 0; i < other.Services.Count; i++) Services.Add(other.Services[i]);
        if (other.FirstStart < FirstStart)
        {
            FirstStart   = other.FirstStart;
            FirstService = other.FirstService;
        }
        LastStart = Math.Max(LastStart, other.LastStart);

        if (!other.Rooted || !IsRootFor(other.RootStart, other.RootDuration, other.RootId.RawValue)) return;
        Rooted         = true;
        RootId         = other.RootId;
        RootStart      = other.RootStart;
        RootDuration   = other.RootDuration;
        RootStatus     = other.RootStatus;
        RootHttpStatus = other.RootHttpStatus;
        RootName       = other.RootName;
        RootService    = other.RootService;
        _httpMethod    = other._httpMethod;
        _httpPath      = other._httpPath;
        _unread        = other._unread;
        _unreadAt      = other._unreadAt;
    }

    /// <summary>Whether a span of the trace is of the service, its case ignored: the service filter of the list.</summary>
    public bool HasService(string service)
    {
        for (int i = 0; i < Services.Count; i++)
            if (Services[i].Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public TraceSummary ToSummary() => new()
    {
        TraceId        = Id,
        RootSpanId     = RootId,
        RootStartNano  = RowStart,
        DurationNanos  = RootDuration,
        SpanCount      = (uint)Math.Min(SpanCount, uint.MaxValue),
        HasRoot        = Rooted,
        HasError       = Failed,
        RootStatus     = RootStatus,
        HttpStatusCode = RootHttpStatus,
        Name           = RootName,
        ServiceName    = Rooted ? RootService : FirstService,
        HttpMethod     = HttpMethod,
        HttpPath       = HttpPath,
        Services       = Services.ToArray(),
    };
}

/// <summary>
/// A handful of texts, each once, in the order they were added. The first four lie in the value itself: few traces
/// are of more services, and a list for each trace a read looks at would take more than the rest of its outline.
///
/// <para>NO MORE THAN <see cref="Most"/>. They are written with every file that has a part of the trace, and a
/// sender that makes a service of what is an id would have all of them written again each time.</para>
/// </summary>
internal struct FewTexts
{
    public const int Most = 1024;

    private const int Few = 4, LookedThrough = 16;

    [InlineArray(Few)]
    private struct First { private string? _text; }

    private First _first;
    private int   _count;
    private Rest? _rest;

    public readonly int Count => _count;

    public readonly string this[int i] => i < Few ? _first[i]! : _rest!.Texts[i - Few];

    /// <summary>Adds a text that is not there yet, when there is room for it.</summary>
    public void Add(string text)
    {
        for (int i = 0; i < Math.Min(_count, Few); i++)
            if (string.Equals(_first[i], text, StringComparison.Ordinal)) return;
        if (_count < Few) _first[_count++] = text;
        else if (_count < Most && (_rest ??= new Rest()).TryAdd(text)) _count++;
    }

    private sealed class Rest
    {
        public readonly List<string> Texts = [];

        /// <summary>The same once more, when they are too many to be looked through each time.</summary>
        private HashSet<string>? _known;

        public bool TryAdd(string text)
        {
            if (Texts.Count == LookedThrough) _known ??= [.. Texts];
            if (_known is null ? Texts.Contains(text) : !_known.Add(text)) return false;
            Texts.Add(text);
            return true;
        }
    }

    public readonly string[] ToArray()
    {
        var texts = new string[_count];
        for (int i = 0; i < texts.Length; i++) texts[i] = this[i];
        return texts;
    }
}
