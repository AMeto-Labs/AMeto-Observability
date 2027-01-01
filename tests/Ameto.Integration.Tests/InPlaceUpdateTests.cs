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
    public void What_an_earlier_try_left_makes_room_for_this_one_and_is_gone_after_it()
    {
        Install();
        Put("Ameto.Server.new", "a part");                   // as 1.1.0 left it
        Put("wwwroot/index.html.new", "a part");
        Put(".update/new/Ameto.Server", "a part");           // as a kill in the middle leaves it

        // The two large ones are gone when the room is looked at.
        Assert.Throws<IOException>(() => InPlaceUpdate.Apply(Release(), _dir, _ =>
        {
            Assert.False(File.Exists(At("Ameto.Server.new")));
            Assert.False(Directory.Exists(At(".update")));
            return 0;
        }));
        InPlaceUpdate.Apply(Release(), _dir, _ => Plenty);

        Assert.DoesNotContain(Files(), f => f.Contains("a part", StringComparison.Ordinal));
    }

    /// <summary>A name that ends in .new is anybody's: a certificate or an environment file that waits to take its place.</summary>
    [Fact]
    public void A_new_file_of_the_owner_beside_the_old_one_stays_over_a_start_and_over_an_update()
    {
        Install();
        string[] theirs = ["ameto.env", "ameto.env.new", "site.pfx", "site.pfx.new", "config.yml.new", "certs/site.pfx.new", "wwwroot/mine.css.new", "Mine.new"];
        foreach (string name in theirs) Put(name, "mine");
        var before = Files();

        InPlaceUpdate.Recover(_dir);
        Assert.Equal(before, Files());

        InPlaceUpdate.Apply(Release(), _dir, _ => Plenty);
        Assert.Equal(theirs.Select(name => name + " = mine").Order(StringComparer.Ordinal), Files().Where(f => theirs.Contains(f.Split(' ')[0])));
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

    /// <summary>A kill while the directory of an undone update was being deleted: the old files are all back in their places.</summary>
    [Fact]
    public void An_undone_update_whose_directory_is_half_deleted_is_in_nobodys_way()
    {
        Install();
        var before = Files();
        Put(".update/new/Ameto.Server", "new server");
        Put(".update/added.txt", "wwwroot/app.js\nwwwroot/fonts/inter.woff2\nwwwroot/fonts\n");

        InPlaceUpdate.Recover(_dir);
        Assert.Equal(before, Files());

        Put(".update/new/Ameto.Server", "new server");
        Put(".update/added.txt", "wwwroot/app.js\n");
        InPlaceUpdate.Apply(Release(), _dir, _ => Plenty);
        Assert.Contains("Ameto.Server = new server", Files());
    }

    /// <summary>So that no kill leaves the list without the files: here it cannot be deleted, and they stay with it.</summary>
    [Fact]
    public void The_list_of_an_undone_update_is_deleted_before_the_files_it_speaks_of()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) return;   // root deletes it all the same
        Install();
        var before = Files();
        Put(".update/new/Ameto.Server", "new server");
        Put(".update/added.txt", "");
        Put(".update/old/wwwroot/index.html", "old page");
        Put("wwwroot/index.html", "new page");

        if (OperatingSystem.IsWindows())
        {
            using var held = File.Open(At(".update/added.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.ThrowsAny<Exception>(() => InPlaceUpdate.Recover(_dir));
        }
        else
        {
            File.SetUnixFileMode(At(".update"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { Assert.ThrowsAny<Exception>(() => InPlaceUpdate.Recover(_dir)); }
            finally { File.SetUnixFileMode(At(".update"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
        Assert.True(File.Exists(At(".update/new/Ameto.Server")));
        Assert.True(Directory.Exists(At(".update/old")));

        InPlaceUpdate.Recover(_dir);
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
