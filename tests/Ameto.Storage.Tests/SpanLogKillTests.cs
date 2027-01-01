using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// A SERVER KILLED AT ANY MOMENT HAS EVERY SPAN IT HAD TAKEN IN WHEN IT STARTS AGAIN, AND EACH OF THEM ONCE. A kill is what the files
/// are at that moment: they are copied, and a server started over the copy.
/// </summary>
public sealed class SpanLogKillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-spankill-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_root);

    private const long Noon = 1_790_000_000_000_000_000L;

    /// <summary>One life after another over the same spans, and what each of them must have.</summary>
    private sealed class Lives(Random rng, string root, int size) : IDisposable
    {
        /// <summary>
        /// Held while a file changes, and while the files are copied: a flush runs beside the writes, and a copy is of one moment. What
        /// the class keeps is under it too.
        /// </summary>
        private readonly object _world = new();

        /// <summary>Told "taken in". What the log has besides is a frame whose caller was not told yet.</summary>
        private readonly List<ulong> _taken = [];
        private ulong[]              _offered = [];
        private ulong                _last;
        private int                  _copies;
        private bool                 _isOver;

        public TraceStorageEngine Engine { get; private set; } = null!;
        public string Directory { get; private set; } = "";
        public int Kills { get; private set; }

        public void Start(string directory)
        {
            Directory = directory;
            Engine = new TraceStorageEngine(directory, NullLogger<TraceStorageEngine>.Instance, new TracesOptions { HotTierMaxBytes = size });
            Engine.LoadColdSegments();
            var log = Engine.LogForTest;
            log.AppendedForTest           = () => Maybe("a frame is in the log, its spans not in memory");
            Engine._beforeSegmentWrite    = () => Maybe("the log is cut, there is no segment");
            var name                      = Engine.StoreForTest.NameFile;
            Engine.StoreForTest.NameFile  = (file, path) =>
            {
                lock (_world)
                {
                    Maybe("the segment is written, and the mark; it has no name");
                    bool isSafe = name(file, path);
                    Maybe("the segment has its name");
                    return isSafe;
                }
            };
            Engine.StoreForTest.DeleteFile = path =>
            {
                lock (_world)
                {
                    File.Delete(path);
                    Maybe("a merged file is gone");
                }
            };
            log.DeleteFile = path =>
            {
                lock (_world)
                {
                    Maybe("the log is being let go of");
                    if (!_isOver && rng.Next(4) == 0)
                    {
                        Merge();                                 // the worker on the files has its round meanwhile
                        Maybe("files were merged while the log let go of one");
                    }
                    if (!_isOver && rng.Next(5) == 0) throw new IOException($"{path} is used by another process.");
                    File.Delete(path);
                    Maybe("a file of the log is gone");
                }
            };
        }

        /// <summary>Takes spans in, some of which the disk refuses once in a while: those are offered again.</summary>
        public void Write(bool isDiskFull)
        {
            SpanIngestItem[] spans;
            int frames = 0, refused;
            lock (_world)
            {
                spans    = [.. Enumerable.Range(0, rng.Next(4) == 0 ? rng.Next(500, 1_200) : rng.Next(1, 40)).Select(_ => Span(++_last))];
                refused  = isDiskFull ? rng.Next(1, 3) : 0;
                _offered = [.. spans.Select(static s => s.SpanId.RawValue)];
            }
            Engine.LogForTest.WriteFrame = (file, bytes, at) =>
            {
                lock (_world)
                {
                    bool isRefused = ++frames == refused;
                    RandomAccess.Write(file, isRefused ? bytes[..rng.Next(bytes.Length)] : bytes, at);
                    if (isRefused) throw new IOException("There is not enough space on the disk.");
                }
            };
            for (int from = 0; from < spans.Length; )
            {
                int taken = 0;
                var batch = new ItemSpanBatch(spans.AsSpan(from));
                try { Engine.WriteRaw(ref batch, ref taken); }
                catch (IOException) { }
                finally { batch.Dispose(); }
                lock (_world)
                {
                    _taken.AddRange(_offered[..taken]);
                    _offered = _offered[taken..];
                }
                from += taken;
            }
        }

        public void Merge()
        {
            Engine.StoreForTest.Merge(new BackgroundRewriteGate(), CancellationToken.None);
        }

        private SpanIngestItem Span(ulong id) => new()
        {
            TraceId           = new TraceId(7, id / 5 + 1),
            SpanId            = new SpanId(id),
            ParentSpanId      = id % 5 == 0 ? default : new SpanId(id - 1),
            StartTimeUnixNano = Noon + (long)id * 1_000_000L,
            DurationNanos     = 1_000,
            Name              = "GET /api/thing/" + id % 7,
            ServiceName       = id % 3 == 0 ? "gateway" : "billing",
            Kind              = SpanKind.Server,
            AttributesBytes   = [0x81, 0xA1, (byte)'k', 0xCF, .. BitConverter.GetBytes(id * 0x9E3779B97F4A7C15UL)],
        };

        /// <summary>Killed here, sometimes: the files as they are, and a server started over them.</summary>
        public void Maybe(string when, bool always = false)
        {
            lock (_world)
            {
                if (_isOver || (!always && rng.Next(8) != 0)) return;
                string copy = Path.Combine(root, "copy" + _copies++);
                SpanLogFiles.Copy(Directory, copy);
                try { Check(copy, when); }
                catch (Exception ex) { Fault ??= ex; throw; }    // thrown into the flush it would be that flush's fault
                TestDataDirectory.Delete(copy);
                Kills++;
            }
        }

        /// <summary>What a check has found that ran within a flush.</summary>
        public Exception? Fault { get; private set; }

        private void Check(string directory, string when)
        {
            using var engine = new TraceStorageEngine(directory, NullLogger<TraceStorageEngine>.Instance);
            engine.LoadColdSegments();
            Assert.False(engine.StoreForTest.IsShort);
            var found = All(engine);
            var asked = new HashSet<ulong>(_taken);
            var twice = found.GroupBy(static id => id).Where(static g => g.Count() > 1).Select(static g => g.Key).ToArray();
            Assert.True(twice.Length == 0, $"kill {Kills}, {when}: {twice.Length} of {found.Count} spans are there twice, the first is {twice.FirstOrDefault()}");
            ulong[] missing = [.. asked.Except(found)];
            Assert.True(missing.Length == 0, $"kill {Kills}, {when}: {missing.Length} of {asked.Count} spans are gone, the first is {missing.FirstOrDefault()}");
            ulong[] more = [.. found.Except(asked)];
            Assert.True(more.All(_offered.Contains), $"kill {Kills}, {when}: there are spans nobody has sent");
        }

        /// <summary>Every span of the files and of the memory, as often as it is there. No read is asked: a read shows a span once.</summary>
        private static List<ulong> All(TraceStorageEngine engine)
        {
            var ids = engine.UnflushedSpansForTest.Select(static s => s.SpanId.RawValue).ToList();
            foreach (var file in engine.ColdSegmentsForTest) ids.AddRange(SpanSegmentTests.SpansOf(file).Select(static s => s.SpanId.RawValue));
            return ids;
        }

        /// <summary>The kill itself: this server is no more, and one over a copy of its files goes on.</summary>
        public void KillAndGoOn()
        {
            string next = Path.Combine(root, "life" + _copies++);
            SpanLogFiles.Copy(Directory, next);
            Abandon();
            Start(next);
        }

        /// <summary>Ends as a server does that is told to: with a flush.</summary>
        public void StopAndGoOn()
        {
            Engine.Dispose();
            Start(Directory);
            Assert.Empty(Engine.HotSpansForTest);
        }

        private void Abandon()
        {
            _isOver = true;
            Engine.Dispose();
            _isOver = false;
            TestDataDirectory.Delete(Directory);
        }

        public void Dispose() => Abandon();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Any_life_and_a_kill_at_any_step_of_it(int seed) => Live(seed, steps: 50);

    /// <summary>One such life. A kill is one in eight of the moments at which a file has changed.</summary>
    internal int Live(int seed, int steps)
    {
        var rng = new Random(seed);
        using var lives = new Lives(rng, _root, size: rng.Next(20, 400) * 1_000);
        lives.Start(Path.Combine(_root, "first" + seed));
        for (int step = 0; step < steps; step++)
        {
            switch (rng.Next(13))
            {
                case < 7:
                    lives.Write(isDiskFull: rng.Next(6) == 0);
                    break;
                case 7:
                    lives.Engine.FlushHotTier();
                    break;
                case 8:
                    // A segment that cannot be written: its spans stay where they are, and are the first of the next flush.
                    var before = lives.Engine._beforeSegmentWrite;
                    lives.Engine._beforeSegmentWrite = () => { before!(); throw new IOException("There is not enough space on the disk."); };
                    lives.Engine.FlushHotTier();
                    lives.Engine._beforeSegmentWrite = before;
                    break;
                case 9:
                    lives.KillAndGoOn();
                    break;
                case 10:
                    lives.StopAndGoOn();
                    break;
                case 11:
                    lives.Merge();
                    break;
                default:
                    lives.Maybe("between two steps", always: true);
                    break;
            }
            lives.Engine.WaitForFlushForTest();
            Assert.True(lives.Fault is null, $"seed {seed}, step {step}: {lives.Fault}");
        }
        lives.Maybe("at the end", always: true);
        return lives.Kills;
    }
}
