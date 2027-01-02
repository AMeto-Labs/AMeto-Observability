using System.Buffers;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// The pool of large arrays is one for the process (<see cref="LargeArrayPool{T}"/>): as many arrays of a size
/// as were in use at once, whichever threads used them, and none for long that nobody needs.
/// </summary>
public sealed partial class LargeArrayPoolTests
{
    private static readonly PoolTrimPolicy.Load Calm  = new(LoadBytes: 10, HighThresholdBytes: 100, ScaleBytes: 100, IsOurs: true);
    private static readonly PoolTrimPolicy.Load Short = Calm with { LoadBytes = 100 };

    private readonly ManualTimeProvider     _clock = new();
    private readonly LargeArrayPool<byte>   _pool;

    public LargeArrayPoolTests() => _pool = new LargeArrayPool<byte>(ArrayPool<byte>.Create(), _clock);

    /// <summary>What the shared pool does not do: there each of these threads would have had an array of its own.</summary>
    [Fact]
    public void Threads_that_take_turns_use_one_array()
    {
        byte[]? first = null;
        for (int i = 0; i < 6; i++)
            OnAThreadOfItsOwn(() =>
            {
                byte[] array = _pool.Rent(200_000);
                first ??= array;
                Assert.Same(first, array);
                _pool.Return(array);
            });
        Assert.Equal(256 * 1024, _pool.PooledBytes);
    }

    [Theory]
    [InlineData(16 * 1024 + 1, 32 * 1024)]
    [InlineData(32 * 1024, 32 * 1024)]
    [InlineData(32 * 1024 + 1, 64 * 1024)]
    [InlineData(1_000_000, 1024 * 1024)]
    public void An_array_is_rounded_up_to_a_power_of_two_and_kept(int asked, int given)
    {
        byte[] array = _pool.Rent(asked);
        Assert.Equal(given, array.Length);
        _pool.Return(array);
        Assert.Equal(given, _pool.PooledBytes);
        Assert.Same(array, _pool.Rent(given));
        Assert.Equal(0, _pool.PooledBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16 * 1024)]
    public void A_small_one_is_the_other_pools(int asked)
    {
        byte[] array = _pool.Rent(asked);
        Assert.InRange(array.Length, asked, 16 * 1024);
        _pool.Return(array);
        Assert.Equal(0, _pool.PooledBytes);
    }

    /// <summary>The bound is in bytes, whatever the element.</summary>
    [Fact]
    public void What_is_large_is_told_by_the_bytes()
    {
        var pool = new LargeArrayPool<(long, long, long)>(ArrayPool<(long, long, long)>.Create(), _clock);
        var array = pool.Rent(1_500);
        Assert.Equal(2_048, array.Length);
        pool.Return(array);
        Assert.Equal(2_048 * 24, pool.PooledBytes);
    }

    [Fact]
    public void An_array_of_references_comes_back_without_them_when_asked()
    {
        var pool  = new LargeArrayPool<string>(ArrayPool<string>.Create(), _clock);
        var array = pool.Rent(10_000);
        array[77] = "kept alive";
        pool.Return(array, clearArray: true);
        Assert.Same(array, pool.Rent(10_000));
        Assert.Null(array[77]);
    }

    /// <summary>Three were needed at once, then one at a time: the two that lay there the whole while go, the one in use stays.</summary>
    [Fact]
    public void What_was_not_needed_since_the_last_look_is_let_go()
    {
        byte[][] three = [_pool.Rent(100_000), _pool.Rent(100_000), _pool.Rent(100_000)];
        foreach (byte[] array in three) _pool.Return(array);
        _clock.Advance(LargeArrayPool<byte>.IdleAfter);
        _pool.Trim(Calm);                                   // all three were in use since the pool began
        Assert.Equal(3 * 128 * 1024, _pool.PooledBytes);

        _pool.Return(_pool.Rent(100_000));
        _clock.Advance(LargeArrayPool<byte>.IdleAfter / 2);
        _pool.Trim(Calm);                                   // too soon to tell
        Assert.Equal(3 * 128 * 1024, _pool.PooledBytes);

        _clock.Advance(LargeArrayPool<byte>.IdleAfter / 2);
        _pool.Trim(Calm);
        Assert.Equal(128 * 1024, _pool.PooledBytes);
        Assert.Same(three[2], _pool.Rent(100_000));         // the one given back last, which is the one still in the processor's cache
        _pool.Return(three[2]);

        _clock.Advance(LargeArrayPool<byte>.IdleAfter);
        _pool.Trim(Calm);
        Assert.Equal(128 * 1024, _pool.PooledBytes);
        _clock.Advance(LargeArrayPool<byte>.IdleAfter);
        _pool.Trim(Calm);                                   // and nobody came for it since
        Assert.Equal(0, _pool.PooledBytes);
    }

    [Fact]
    public void Everything_is_let_go_when_memory_is_short()
    {
        _pool.Return(_pool.Rent(100_000));
        _pool.Trim(Calm);
        Assert.Equal(128 * 1024, _pool.PooledBytes);
        _pool.Trim(Short);
        Assert.Equal(0, _pool.PooledBytes);
    }

    /// <summary>On a machine others use as well, 128 KB is nothing to let go for; with what the other pools hold it is.</summary>
    [Fact]
    public void The_pools_of_all_types_are_weighed_together()
    {
        var shared = new PoolTrimPolicy.Load(LoadBytes: 950L << 20, HighThresholdBytes: 900L << 20, ScaleBytes: 1L << 50, IsOurs: false);
        _pool.Return(_pool.Rent(100_000));
        _pool.Trim(shared);                                 // a hundredth of this machine is more than any test holds
        Assert.Equal(128 * 1024, _pool.PooledBytes);

        shared = shared with { ScaleBytes = 1L << 30 };     // 10.7 MB would matter here
        var other = new LargeArrayPool<long>(ArrayPool<long>.Create(), _clock);
        other.Return(other.Rent(2 << 20));
        _pool.Trim(shared);
        Assert.Equal(0, _pool.PooledBytes);
        other.Trim(Short);
    }

    [Fact]
    public void There_is_an_end_to_how_many_are_kept()
    {
        const int most = LargeArrayPool<byte>.MostOfASize;
        var arrays = Enumerable.Range(0, most + 5).Select(_ => _pool.Rent(40_000)).ToArray();
        foreach (byte[] array in arrays) _pool.Return(array);
        Assert.Equal(most * 64L * 1024, _pool.PooledBytes);
    }

    /// <summary>No array is ever two renters' at once.</summary>
    [Fact]
    public void An_array_in_use_is_nobody_elses()
    {
        Parallel.For(0, 8, worker =>
        {
            for (int i = 0; i < 4_000; i++)
            {
                byte[] array = _pool.Rent(33_000 << (i % 3));
                byte mark = (byte)(worker + 1);
                array[0] = array[^1] = mark;
                Thread.SpinWait(20);
                Assert.Equal((mark, mark), (array[0], array[^1]));
                _pool.Return(array);
                if (i % 500 == 0) _pool.Trim(i % 1_000 == 0 ? Short : Calm);
            }
        });
    }

    /// <summary>
    /// The server rents from here and nowhere else. A buffer taken from the runtime's shared pool lies there
    /// afterwards, and the next to need one of that size takes a second one from here: a merge held 1.5 MB for
    /// that alone, and a flush that read its index back 2 MB.
    /// </summary>
    [Fact]
    public void Nobody_in_the_server_rents_from_another_pool()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(root.FullName, "src", "Ameto.Core"))) root = root.Parent!;

        int here = 0;
        var elsewhere = new List<string>();
        foreach (string dir in Directory.EnumerateDirectories(Path.Combine(root.FullName, "src"), "Ameto.*"))
        foreach (string file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            string name = Path.GetRelativePath(dir, file);
            if (name.StartsWith("obj") || name.StartsWith("bin") || name == "LargeArrayPool.cs") continue;
            foreach (string line in File.ReadLines(file))
            {
                if (line.TrimStart().StartsWith("//")) continue;
                if (line.Contains("LargeArrayPool<")) here++;
                if (SharedPool().IsMatch(line)) elsewhere.Add($"{name}: {line.Trim()}");
            }
        }

        Assert.True(here > 100, $"only {here} lines rent from the pool: the scan does not see the server's code");
        Assert.Empty(elsewhere);
    }

    [GeneratedRegex(@"(?<!\w)ArrayPool<.+?>\.Shared")]
    private static partial Regex SharedPool();

    private static void OnAThreadOfItsOwn(Action act)
    {
        Exception? failed = null;
        var thread = new Thread(() => { try { act(); } catch (Exception ex) { failed = ex; } });
        thread.Start();
        thread.Join();
        if (failed is not null) throw new InvalidOperationException("On the thread: " + failed.Message, failed);
    }
}
