using System.Globalization;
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

            long data = ParseStatmDataBytes(Read("/proc/self/statm", stackalloc byte[StatmBytes]), Environment.SystemPageSize);
            return data > 0 ? data : Environment.WorkingSet;
        }
    }

    /// <summary>
    /// Private bytes that are in physical memory now — what a memory limit is about. The working set
    /// counts the pages of memory-mapped segments too, which the operating system takes back whenever
    /// it wants them, and <see cref="PrivateBytes"/> counts what is committed and not resident.
    /// Never throws; falls back to the working set.
    ///
    /// <para>Linux: the anonymous pages AND those of shared memory, <c>RssAnon</c> + <c>RssShmem</c>.
    /// Code the JIT makes is shared memory there, because the runtime maps it twice, to write it and to
    /// run it. No file stands behind it, so the kernel can only swap it out, as it can the heap. Where
    /// the kernel does not tell the two (before 4.5, and some sandboxes) it is the resident pages less
    /// the shared ones, which leaves that code out.</para>
    ///
    /// <para>Windows answers it only from 10 22H2 on, so there it is the smaller of the two figures it
    /// is bounded by.</para>
    /// </summary>
    public static long ResidentPrivateBytes
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return TryReadCounters(out var c)
                    ? (long)Math.Min(c.WorkingSetSize, c.PrivateUsage)
                    : Environment.WorkingSet;

            long resident = ReadResidentPrivateBytes("/proc/self/status", "/proc/self/statm");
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

    private const int StatmBytes = 128;

    /// <summary>
    /// The file is ~1.1 KB and the lines wanted are in its first half. What can push them out is the
    /// list of the user's groups above them: about 300 fit.
    /// </summary>
    private const int StatusBytes = 4096;

    /// <summary>
    /// What <paramref name="status"/> says, and where it does not, what <paramref name="statm"/> does; 0
    /// when neither. The files are parameters for the tests, which have no <c>/proc</c> on Windows.
    /// </summary>
    internal static long ReadResidentPrivateBytes(string status, string statm)
    {
        long resident = ParseStatusResidentPrivateBytes(Read(status, stackalloc byte[StatusBytes]));
        return resident > 0
            ? resident
            : ParseStatmResidentPrivateBytes(Read(statm, stackalloc byte[StatmBytes]), Environment.SystemPageSize);
    }

    /// <summary>
    /// Linux: the start of a <c>/proc</c> file, read into the caller's stack buffer so that a poll
    /// makes no garbage but the file's handle. Empty when it cannot be read.
    /// </summary>
    private static ReadOnlySpan<byte> Read(string path, Span<byte> buffer)
    {
        try
        {
            using var h = File.OpenHandle(path);
            return buffer[..Math.Max(0, RandomAccess.Read(h, buffer, 0))];
        }
        catch { return default; }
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
    /// Fields 2 and 3 of the same line, for a kernel whose <c>status</c> does not say: <c>resident</c>
    /// less <c>shared</c>. That errs low, as <c>shared</c> is the pages of files and of shared memory
    /// together. 0 when there is no resident field to read; without a shared one the whole of it, which
    /// errs high.
    /// </summary>
    internal static long ParseStatmResidentPrivateBytes(ReadOnlySpan<byte> statm, int pageSize)
        => Math.Max(0, StatmPages(statm, 1) - StatmPages(statm, 2)) * pageSize;

    /// <summary>
    /// <c>RssAnon</c> + <c>RssShmem</c> of a <c>/proc/self/status</c>, in bytes: the resident pages that
    /// no file stands behind. 0 unless both lines are there.
    /// </summary>
    internal static long ParseStatusResidentPrivateBytes(ReadOnlySpan<byte> status)
    {
        long anon = StatusKilobytes(status, "RssAnon:"u8), shmem = StatusKilobytes(status, "RssShmem:"u8);
        return anon < 0 || shmem < 0 ? 0 : (anon + shmem) * 1024;
    }

    /// <summary>
    /// The figure of one line of a <c>status</c> file, <c>RssAnon:     136 kB</c>; -1 when the line is
    /// missing or says something else. A line without its end is missing: the buffer may have cut
    /// digits off it.
    /// </summary>
    private static long StatusKilobytes(ReadOnlySpan<byte> status, ReadOnlySpan<byte> name)
    {
        for (int end; (end = status.IndexOf((byte)'\n')) >= 0; status = status[(end + 1)..])
        {
            if (!status.StartsWith(name)) continue;

            ReadOnlySpan<byte> value = status[name.Length..end].Trim(" \t"u8);
            return value.EndsWith(" kB"u8) && long.TryParse(value[..^3], NumberStyles.None, CultureInfo.InvariantCulture, out long kb)
                ? kb
                : -1;
        }
        return -1;
    }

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
