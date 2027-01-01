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
/// one version or the other, and never the page of one beside the server of the other.</para>
///
/// <para>config.yml is the user's, and no file of the archive replaces it. A file keeps the rights it
/// had.</para>
/// </summary>
internal static class InPlaceUpdate
{
    /// <summary>The server itself, and the last file to be replaced.</summary>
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
        string work     = Path.Combine(target, WorkDirectory);
        string release  = Path.Combine(work, "new");
        string replaced = Path.Combine(work, "old");

        RemoveLeftovers(target);
        RequireRoom(target, UnpackedBytes(archive) + Margin, freeBytes ?? FreeBytes);

        bool whole = true;
        try
        {
            Directory.CreateDirectory(release);
            Directory.CreateDirectory(replaced);
            using (var gz = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true))
                TarFile.ExtractToDirectory(gz, release, overwriteFiles: true);

            if (!File.Exists(Path.Combine(release, Program)))
                throw new InvalidDataException($"The archive does not contain {Program}.");

            Swap(release, target, replaced, out whole);
        }
        catch (Exception ex) when (whole)
        {
            throw new IOException($"{ex.Message} Nothing was changed: the server goes on with the version it has.", ex);
        }
        finally
        {
            // What could not be put back is only in there.
            if (whole) TryDelete(work);
        }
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

    /// <summary>
    /// What an earlier try left: its work directory, when the server was killed in the middle, and from the
    /// releases up to 1.1.0 a part of a file as "&lt;name&gt;.new" beside the file.
    /// </summary>
    private static void RemoveLeftovers(string target)
    {
        TryDelete(Path.Combine(target, WorkDirectory));
        RemoveParts(target, SearchOption.TopDirectoryOnly);
        string pages = Path.Combine(target, "wwwroot");
        if (Directory.Exists(pages)) RemoveParts(pages, SearchOption.AllDirectories);

        static void RemoveParts(string directory, SearchOption depth)
        {
            foreach (string part in Directory.GetFiles(directory, "*.new", depth))
            {
                string file = part[..^4];
                if (Path.GetFileName(file) != UserConfig && File.Exists(file)) File.Delete(part);
            }
        }
    }

    /// <param name="whole">False only when it failed and a file could not be put back either.</param>
    private static void Swap(string release, string target, string replaced, out bool whole)
    {
        whole = true;
        var directories = new List<string>();                   // that were not there
        var files       = new List<(string Name, bool Added)>();
        try
        {
            foreach (string path in Directory.GetDirectories(release, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string name = Path.GetRelativePath(release, path);
                Directory.CreateDirectory(Path.Combine(replaced, name));
                string directory = Path.Combine(target, name);
                if (Directory.Exists(directory)) continue;
                Directory.CreateDirectory(directory);
                directories.Add(directory);
            }

            foreach (string path in Directory.GetFiles(release, "*", SearchOption.AllDirectories)
                                             .OrderBy(f => Path.GetRelativePath(release, f) == Program))
            {
                string name = Path.GetRelativePath(release, path);
                if (name == UserConfig) continue;

                string file = Path.Combine(target, name);
                bool added  = !File.Exists(file);
                files.Add((name, added));
                if (added)
                {
                    File.Move(path, file);
                    continue;
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File.GetUnixFileMode(file));
                // The old file gets a second name, and the new one takes the first: at no moment is there none.
                File.Replace(path, file, Path.Combine(replaced, name));
            }
        }
        catch (Exception failure)
        {
            var lost = new List<string>();
            foreach (var (name, added) in Enumerable.Reverse(files))
            {
                string file = Path.Combine(target, name), old = Path.Combine(replaced, name);
                try
                {
                    if (!added) { if (File.Exists(old)) File.Move(old, file, overwrite: true); }
                    else if (!File.Exists(Path.Combine(release, name))) File.Delete(file);
                }
                catch (Exception) { lost.Add(name); }
            }
            foreach (string directory in Enumerable.Reverse(directories)) TryDelete(directory);

            if (lost.Count == 0) throw;
            whole = false;
            throw new IOException(
                $"{failure.Message} These files of the version that runs could not be put back: {string.Join(", ", lost)}. They are in {replaced}.", failure);
        }
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception) { /* the next update removes it, or says why it cannot */ }
    }
}
