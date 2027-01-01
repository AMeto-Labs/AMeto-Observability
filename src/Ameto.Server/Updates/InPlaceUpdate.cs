using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;

namespace Ameto.Server.Updates;

/// <summary>
/// Puts the files of a release in the place of the program, while the server runs out of it: the
/// Linux half of Settings → Updates.
///
/// <para>The archive is unpacked into a directory of its own inside the install folder, so what it
/// needs is there before a file of the running version is touched, and a file takes its place by a
/// rename, which needs no room and which a program in use allows. Every file that is replaced is kept until
/// the last one is in: when something fails between two of them, they are all put back. So the folder holds the
/// one version or the other, and never the pages of one beside the server of the other. A server that was
/// killed in the middle puts them back at its next start (<see cref="Recover"/>).</para>
///
/// <para>config.yml is the user's, and no file of the archive replaces it. A file keeps the rights it
/// had.</para>
/// </summary>
internal static class InPlaceUpdate
{
    /// <summary>The server itself, and the last file to be replaced: once it is in, the update is whole.</summary>
    private const string Program = "Ameto.Server";

    private const string UserConfig = "config.yml";

    /// <summary>In the install folder, for the time of an update. An uninstall knows it by name too (install.sh).</summary>
    internal const string WorkDirectory = ".update";

    /// <summary>Over the size of the files: whole blocks, and the directories.</summary>
    private const long Margin = 8L << 20;

    /// <summary>Replaces the program in <paramref name="target"/> by the one in the archive, whole or not at all.</summary>
    /// <param name="archive">The .tar.gz of a release, verified, at its start.</param>
    /// <param name="target">The install folder.</param>
    /// <param name="freeBytes">What is free beside a path; negative when unknown. <see cref="FreeBytes"/> unless a test says.</param>
    /// <exception cref="IOException">It could not be done, and the program is the one that was there.</exception>
    public static void Apply(Stream archive, string target, Func<string, long>? freeBytes = null)
    {
        var work = new Work(target);
        Recover(target);
        RequireRoom(target, UnpackedBytes(archive) + Margin, freeBytes ?? FreeBytes);
        try
        {
            Directory.CreateDirectory(work.New);
            Directory.CreateDirectory(work.Old);
            using (var gz = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true))
                TarFile.ExtractToDirectory(gz, work.New, overwriteFiles: true);
            if (!File.Exists(Path.Combine(work.New, Program)))
                throw new InvalidDataException($"The archive does not contain {Program}.");

            foreach (string name in FilesInOrder(work.New)) DeletePart(target, name);
            Swap(work, target);
        }
        catch (Exception ex)
        {
            if (Undo(work, target) is { Count: > 0 } lost)
                throw new IOException($"{ex.Message} These files of the version that runs could not be put back: {string.Join(", ", lost)}. They are in {work.Old}.", ex);
            try { Clear(work); }
            catch (Exception) { /* the next start undoes it once more, with nothing left to put back */ }
            throw new IOException($"{ex.Message} Nothing was changed: the server goes on with the version it has.", ex);
        }
        Clear(work);
    }

    /// <summary>
    /// Clears what an earlier update left: of one that was cut off by a kill it puts the old files back, and of a
    /// failed one of the releases up to 1.1.0 it removes the part of the server, which is the large one.
    /// </summary>
    /// <returns>Whether files were put back.</returns>
    public static bool Recover(string target)
    {
        var  work = new Work(target);
        bool cut  = File.Exists(work.Added) && File.Exists(Path.Combine(work.New, Program));
        if (cut && Undo(work, target) is { Count: > 0 } lost)
            throw new IOException($"An update was cut off, and these files could not be put back: {string.Join(", ", lost)}. They are in {work.Old}.");
        Clear(work);
        DeletePart(target, Program);
        return cut;
    }

    /// <summary>
    /// A failed update of the releases up to 1.1.0 left a part of a file as "&lt;name&gt;.new" beside it. Only for a
    /// name that a release has: any other file with such an ending is the user's.
    /// </summary>
    private static void DeletePart(string target, string name)
    {
        string part = Path.Combine(target, name) + ".new";
        if (File.Exists(part)) File.Delete(part);
    }

    /// <summary>Throws, naming the folder and what is missing, where <paramref name="needed"/> bytes do not fit.</summary>
    internal static void RequireRoom(string directory, long needed, Func<string, long> freeBytes)
    {
        long free = freeBytes(directory);
        if (free < 0 || free >= needed) return;
        throw new IOException(
            $"Not enough room in {directory}: the update needs {Megabytes(needed)} MB there and {free >> 20} MB are free, "
          + $"{Megabytes(needed - free)} MB too few. Nothing was changed.");

        static long Megabytes(long bytes) => (bytes + (1 << 20) - 1) >> 20;
    }

    /// <summary>The bytes this process may still write beside a path, or -1 when they cannot be read.</summary>
    internal static long FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace; }
        catch (Exception) { return -1; }
    }

    /// <summary>The size of the archive unpacked, as gzip writes it into its last four bytes.</summary>
    private static long UnpackedBytes(Stream archive)
    {
        if (archive.Length < 4) return 0;
        Span<byte> size = stackalloc byte[4];
        archive.Seek(-4, SeekOrigin.End);
        archive.ReadExactly(size);
        archive.Position = 0;
        return BinaryPrimitives.ReadUInt32LittleEndian(size);
    }

    private static void Swap(Work work, string target)
    {
        string[] directories = [.. Directory.GetDirectories(work.New, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetRelativePath(work.New, d)).Order(StringComparer.Ordinal)];
        string[] files = FilesInOrder(work.New);

        // First what was not there: from here on a file that is not in Old and not in this list was not touched.
        File.WriteAllLines(work.Added,
            [.. files.Where(f => !File.Exists(Path.Combine(target, f))), .. directories.Reverse().Where(d => !Directory.Exists(Path.Combine(target, d)))]);

        foreach (string name in directories)
        {
            Directory.CreateDirectory(Path.Combine(work.Old, name));
            Directory.CreateDirectory(Path.Combine(target, name));
        }
        foreach (string name in files)
        {
            string fresh = Path.Combine(work.New, name), file = Path.Combine(target, name);
            if (!File.Exists(file))
            {
                File.Move(fresh, file);
                continue;
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fresh, File.GetUnixFileMode(file));
            // The old file gets a second name, and the new one takes the first: at no moment is there none.
            File.Replace(fresh, file, Path.Combine(work.Old, name));
        }
    }

    /// <summary>The files that take their places, the server the last: <see cref="Recover"/> tells by it how far an update got.</summary>
    internal static string[] FilesInOrder(string release) =>
        [.. Directory.GetFiles(release, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(release, f)).Where(f => f != UserConfig).OrderBy(f => f == Program)];

    /// <summary>Puts every replaced file back and removes the added ones. Returns the files that could not be put back.</summary>
    private static List<string> Undo(Work work, string target)
    {
        var lost = new List<string>();
        if (!File.Exists(work.Added)) return lost;   // no file was touched yet

        // No directory of old files: they were all put back, and a kill cut off the clearing after it.
        foreach (string old in Directory.Exists(work.Old) ? Directory.GetFiles(work.Old, "*", SearchOption.AllDirectories) : [])
        {
            string name = Path.GetRelativePath(work.Old, old);
            try { File.Move(old, Path.Combine(target, name), overwrite: true); }
            catch (Exception) { lost.Add(name); }
        }
        foreach (string name in File.ReadAllLines(work.Added))
        {
            if (File.Exists(Path.Combine(work.New, name))) continue;   // not moved yet: what has its name is not ours
            string path = Path.Combine(target, name);
            try { if (Directory.Exists(path)) Directory.Delete(path); else File.Delete(path); }
            catch (Exception) { /* a file too many, which the old version does not read */ }
        }
        return lost;
    }

    /// <summary>
    /// Removes the directory of an update that is whole or undone, its list first: without the list the rest says
    /// nothing and is only to be deleted, and with it alone an update would seem cut off.
    /// </summary>
    private static void Clear(Work work)
    {
        if (File.Exists(work.Added)) File.Delete(work.Added);
        try { if (Directory.Exists(work.Root)) Directory.Delete(work.Root, recursive: true); }
        catch (Exception) { /* the next start or update removes it */ }
    }

    /// <summary>The directory of an update, inside the install folder: on the same file system, so that a rename is enough.</summary>
    private readonly record struct Work(string Target)
    {
        public string Root  => Path.Combine(Target, WorkDirectory);
        public string New   => Path.Combine(Root, "new");
        public string Old   => Path.Combine(Root, "old");

        /// <summary>The files and directories that the old version does not have. There from the first change to the last.</summary>
        public string Added => Path.Combine(Root, "added.txt");
    }
}
