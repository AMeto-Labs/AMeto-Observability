using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Ameto.Server.Updates;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// The Linux self-update swaps the files of a release over the ones in use. Up to 1.1.0 it replaced them one
/// after another with nothing to go back to: a full disk left the new wwwroot beside the old server, and a
/// part of the new one as Ameto.Server.new.
/// </summary>
public sealed class InPlaceUpdateTests : IDisposable
{
    private const long Plenty = long.MaxValue;

    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-update-").FullName;

    public void Dispose() => TestDataDirectory.Delete(_dir);

    [Fact]
    public void A_release_takes_the_place_of_the_program_and_of_nothing_else()
    {
        Install();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(At("Ameto.Server"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        InPlaceUpdate.Apply(Release(), _dir, _ => Plenty);

        Assert.Equal(
        [
            "Ameto.Server = new server", "certs/site.pfx = mine", "config.yml = mine", "data/Ameto.db = mine", "libe_sqlite3.so = new library",
            "wwwroot/app.js = new script", "wwwroot/fonts/inter.woff2 = new font", "wwwroot/index.html = new page", "wwwroot/mine.css = mine",
        ], Files());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(At("Ameto.Server")));
    }

    [Fact]
    public void A_failure_between_two_files_leaves_the_version_that_runs_whole()
    {
        Install();
        // The server is the last file to take its place, and cannot: every other one has taken it by then.
        File.Delete(At("Ameto.Server"));
        Put("Ameto.Server/in-the-way", "mine");
        var before = Files();

        var refused = Assert.Throws<IOException>(() => InPlaceUpdate.Apply(Release(), _dir, _ => Plenty));

        Assert.Contains("Nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Files());
        Assert.False(Directory.Exists(At("wwwroot/fonts")));
    }

    [Fact]
    public void Without_room_nothing_is_touched_and_the_message_says_how_much_is_missing()
    {
        Install();
        var before = Files();
        long needed = Unpacked(Release()) + (8 << 20);

        var refused = Assert.Throws<IOException>(() => InPlaceUpdate.Apply(Release(), _dir, _ => needed - (3 << 20)));
        Assert.Contains(_dir, refused.Message, StringComparison.Ordinal);
        Assert.Contains("3 MB too few", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, Files());

        InPlaceUpdate.Apply(Release(), _dir, _ => needed);
        InPlaceUpdate.Apply(Release(), _dir, _ => -1);      // a file system that does not say
    }

    [Fact]
    public void An_archive_that_breaks_off_leaves_nothing_behind()
    {
        Install();
        var before = Files();
        var whole = Release().ToArray();

        Assert.Throws<IOException>(() => InPlaceUpdate.Apply(new MemoryStream(whole[..(whole.Length / 2)]), _dir, _ => Plenty));
        Assert.Throws<IOException>(() => InPlaceUpdate.Apply(Archive(("readme.txt", "no server in it")), _dir, _ => Plenty));

        Assert.Equal(before, Files());
    }

    [Fact]
    public void What_an_earlier_try_left_is_gone_whether_this_one_ends_well_or_not()
    {
        Install();
        var before = Files();
        Put("Ameto.Server.new", "a part");                   // as 1.1.0 left it
        Put("wwwroot/index.html.new", "a part");
        Put(".update/new/Ameto.Server", "a part");           // as a kill in the middle leaves it
        Put("config.yml.new", "mine");

        Assert.Throws<IOException>(() => InPlaceUpdate.Apply(Release(), _dir, _ => 0));

        Assert.Equal(before.Append("config.yml.new = mine").Order(StringComparer.Ordinal), Files());
    }

    /// <summary>
    /// The states a kill leaves: the server is the last file to be replaced, so until it is the old version is
    /// put back, and from then on the new one is whole.
    /// </summary>
    [Fact]
    public void An_update_that_was_cut_off_is_undone_at_the_next_start_and_a_whole_one_is_not()
    {
        Install();
        Assert.Equal("Ameto.Server", InPlaceUpdate.FilesInOrder(_dir)[^1]);
        var before = Files();
        Put(".update/new/Ameto.Server", "new server");
        Put(".update/added.txt", "wwwroot/app.js\nwwwroot/fonts/inter.woff2\nwwwroot/fonts\n");
        Put(".update/old/wwwroot/index.html", "old page");
        Put("wwwroot/index.html", "new page");
        Put("wwwroot/app.js", "new script");
        Directory.CreateDirectory(At("wwwroot/fonts"));

        Assert.True(InPlaceUpdate.Recover(_dir));
        Assert.Equal(before, Files());
        Assert.False(Directory.Exists(At("wwwroot/fonts")));
        Assert.False(InPlaceUpdate.Recover(_dir));

        // Cut off after the last file, while the old ones were still there.
        InPlaceUpdate.Apply(Release(), _dir, _ => Plenty);
        before = Files();
        Put(".update/added.txt", "wwwroot/app.js\n");
        Put(".update/old/Ameto.Server", "old server");
        Put(".update/old/wwwroot/index.html", "old page");

        Assert.False(InPlaceUpdate.Recover(_dir));
        Assert.Equal(before, Files());
    }

    private void Install()
    {
        Put("Ameto.Server", "old server");
        Put("libe_sqlite3.so", "old library");
        Put("wwwroot/index.html", "old page");
        Put("wwwroot/mine.css", "mine");
        Put("config.yml", "mine");
        Put("certs/site.pfx", "mine");
        Put("data/Ameto.db", "mine");
    }

    private static MemoryStream Release() => Archive(
        ("Ameto.Server", "new server"), ("config.yml", "of the release"), ("libe_sqlite3.so", "new library"),
        ("wwwroot/index.html", "new page"), ("wwwroot/app.js", "new script"), ("wwwroot/fonts/inter.woff2", "new font"));

    private static MemoryStream Archive(params (string Name, string Text)[] files)
    {
        var archive = new MemoryStream();
        using (var gz = new GZipStream(archive, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz))
        {
            foreach (var (name, text) in files)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./" + name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                    Mode       = (UnixFileMode)0b111_101_101,
                });
        }
        archive.Position = 0;
        return archive;
    }

    private static long Unpacked(MemoryStream archive)
    {
        using var gz = new GZipStream(new MemoryStream(archive.ToArray()), CompressionMode.Decompress);
        using var all = new MemoryStream();
        gz.CopyTo(all);
        return all.Length;
    }

    private string At(string name) => Path.Combine(_dir, name);

    private void Put(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
    }

    private string[] Files() =>
        [.. Directory.GetFiles(_dir, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(_dir, f).Replace('\\', '/')} = {File.ReadAllText(f)}")
            .Order(StringComparer.Ordinal)];
}
