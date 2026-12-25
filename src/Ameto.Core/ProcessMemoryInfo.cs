using System.Runtime.InteropServices;

namespace Ameto.Core;

/// <summary>
/// Working-set and private-bytes readings for THIS process, without a
/// <see cref="System.Diagnostics.Process"/> instance.
///
/// <para>Why: on Windows every <c>Process.WorkingSet64</c> / <c>PrivateMemorySize64</c> read
/// refreshes the instance through <c>NtQuerySystemInformation(SystemProcessInformation)</c>,
/// which snapshots <em>every</em> process on the machine into a buffer that grows with the
/// process table — hundreds of KB of garbage for two numbers about ourselves. The dashboard
/// polls <c>/api/diagnostics</c> every 10 s, so that cost is permanent while a tab is open.
/// <c>K32GetProcessMemoryInfo</c> answers the same two numbers for one process with a single
/// syscall into a stack struct.</para>
/// </summary>
public static class ProcessMemoryInfo
{
    /// <summary>Resident/working-set bytes. Never throws; 0 when unavailable.</summary>
    public static long WorkingSetBytes => Environment.WorkingSet;

    /// <summary>
    /// Private (non-shared) committed bytes — the figure that exposes an over-committed
    /// native arena on Windows, where the working set alone hides it. Falls back to the
    /// working set when the platform cannot answer. Never throws.
    /// </summary>
    public static long PrivateBytes
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return TryReadCounters(out var c) ? (long)c.PrivateUsage : Environment.WorkingSet;

            long data = ReadStatm(ParseStatmDataBytes);
            return data > 0 ? data : Environment.WorkingSet;
        }
    }

    /// <summary>
    /// Private bytes that are in physical memory now — what a memory limit is about. The working set
    /// counts the pages of memory-mapped segments too, which the operating system takes back whenever
    /// it wants them, and <see cref="PrivateBytes"/> counts what is committed and not resident.
    /// Never throws; falls back to the working set.
    ///
    /// <para>Exact on Linux. Windows answers it only from 10 22H2 on, so there it is the smaller of
    /// the two figures it is bounded by.</para>
    /// </summary>
    public static long ResidentPrivateBytes
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return TryReadCounters(out var c)
                    ? (long)Math.Min(c.WorkingSetSize, c.PrivateUsage)
                    : Environment.WorkingSet;

            long resident = ReadStatm(ParseStatmResidentPrivateBytes);
            return resident > 0 ? resident : Environment.WorkingSet;
        }
    }

    private static bool TryReadCounters(out PROCESS_MEMORY_COUNTERS_EX counters)
    {
        counters    = default;
        counters.cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>();
        // Pseudo-handle for the current process: no handle to open, none to close.
        return K32GetProcessMemoryInfo((nint)(-1), ref counters, counters.cb) != 0;
    }

    private delegate long StatmParser(ReadOnlySpan<byte> statm, int pageSize);

    /// <summary>
    /// Linux: <c>/proc/self/statm</c> read into a stack buffer so the 10 s poll allocates nothing,
    /// then parsed by <paramref name="parse"/>. 0 when it cannot be read.
    /// </summary>
    private static long ReadStatm(StatmParser parse)
    {
        try
        {
            using var h = File.OpenHandle("/proc/self/statm");
            Span<byte> buf = stackalloc byte[128];
            int n = RandomAccess.Read(h, buf, 0);
            return n <= 0 ? 0 : parse(buf[..n], Environment.SystemPageSize);
        }
        catch { return 0; }
    }

    /// <summary>
    /// Field 6 ("data") of a <c>/proc/self/statm</c> line — <c>size resident shared text lib data dt</c>,
    /// all in pages — converted to bytes: private data + stack, the closest analogue of Windows
    /// private bytes. 0 when the line is malformed, so the caller falls back to the working set.
    ///
    /// <para>A pure function over the bytes so it is tested on every platform: the only platform
    /// that reads the real file is Linux, and CI runs the backend suite on Windows, where a parser
    /// that always answered 0 — silently reporting the working set as private bytes on the
    /// container — would have passed every test.</para>
    /// </summary>
    internal static long ParseStatmDataBytes(ReadOnlySpan<byte> statm, int pageSize)
        => StatmPages(statm, 5) * pageSize;

    /// <summary>
    /// Fields 2 and 3 of the same line — <c>resident</c> less <c>shared</c>, which is every resident
    /// page of a file or of shared memory: the anonymous pages, what the kernel calls RssAnon. 0 when
    /// there is no resident field to read; without a shared one the whole of it, which errs high.
    /// </summary>
    internal static long ParseStatmResidentPrivateBytes(ReadOnlySpan<byte> statm, int pageSize)
        => Math.Max(0, StatmPages(statm, 1) - StatmPages(statm, 2)) * pageSize;

    /// <summary>One field of a <c>statm</c> line, counted from 0; 0 when it is missing or not a count.</summary>
    private static long StatmPages(ReadOnlySpan<byte> statm, int wanted)
    {
        ReadOnlySpan<byte> s = statm;
        for (int field = 0; ; field++)
        {
            int sp = s.IndexOf((byte)' ');
            ReadOnlySpan<byte> tok = sp < 0 ? s : s[..sp];
            if (field == wanted)
                return long.TryParse(tok, out long pages) && pages >= 0 ? pages : 0;
            if (sp < 0) return 0;
            s = s[(sp + 1)..];
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int K32GetProcessMemoryInfo(
        nint process, ref PROCESS_MEMORY_COUNTERS_EX counters, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint  cb;
        public uint  PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }
}
