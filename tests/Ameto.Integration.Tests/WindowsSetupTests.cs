using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Ameto.Server;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// What <c>setup.exe</c> is made from: <c>install/windows/prepare-setup.ps1</c>, run as it is over a small folder, and what
/// it, <c>ameto.iss</c> and the server have to agree on. An upgrade puts the new server into the one of two folders that is
/// not in use, and then a launcher that names it in the place of the old one. A launcher with a wrong path, or a list that
/// misses a file, shows on somebody's machine and nowhere before.
///
/// <para>Setup itself needs Inno Setup and an administrator, and is tried by hand in Windows Sandbox.</para>
/// </summary>
public sealed class WindowsSetupTests : IDisposable
{
    private const string Placeholder = "Ameto.Server.dll\0";

    private readonly string _root = Directory.CreateTempSubdirectory("ameto-setup-").FullName;

    public void Dispose() => TestDataDirectory.Delete(_root);

    [Theory, InlineData("program-a"), InlineData("program-b")]
    public async Task A_launcher_differs_from_the_published_program_by_the_path_of_the_server_alone(string folder)
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] program = MakePublished();

        var run = await Prepare();

        Assert.True(run.Exit == 0, run.Output);
        byte[] expected = (byte[])program.Clone();
        Encoding.Latin1.GetBytes(folder + @"\" + Placeholder).CopyTo(expected, PathAt);
        Assert.Equal(expected, File.ReadAllBytes(Path.Combine(_root, $"launcher-{folder}.exe")));
        Assert.Equal(program, File.ReadAllBytes(Path.Combine(_root, "Ameto.Server.exe")));
    }

    /// <summary>An upgrade removes what is in the list: a file that is not stays behind, and config.yml must not be in it.</summary>
    [Fact]
    public async Task The_list_has_every_file_that_setup_lays_out_and_nothing_of_the_owner()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakePublished();

        var first  = await Prepare();
        var second = await Prepare();   // over its own output, as after a build that was repeated

        Assert.True(first.Exit == 0 && second.Exit == 0, first.Output + second.Output);
        Assert.Equal(["Ameto.Server.dll", @"wwwroot\index.html", @"wwwroot\media\Ünter.woff2"],
            File.ReadAllLines(Path.Combine(_root, "program.txt")));
    }

    /// <summary>A server published as one file has the assemblies inside, and no path to change.</summary>
    [Theory, InlineData(0), InlineData(2)]
    public async Task A_program_that_does_not_name_its_server_once_is_refused(int times)
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_root, "Ameto.Server.exe"),
            "MZ" + string.Concat(Enumerable.Repeat(Placeholder + new string('\0', 64), times)), Encoding.Latin1);

        var run = await Prepare();

        Assert.NotEqual(0, run.Exit);
        Assert.Empty(Directory.GetFiles(_root, "launcher-*"));
    }

    [Fact]
    public void Setup_and_the_script_before_it_name_the_same_two_folders()
    {
        string setup = File.ReadAllText(InRepository("install", "windows", "ameto.iss"));
        string script = File.ReadAllText(InRepository("install", "windows", "prepare-setup.ps1"));

        string[] folders = [.. Regex.Matches(setup, "#define Folder[AB]\\s+\"([^\"]+)\"").Select(m => m.Groups[1].Value)];

        Assert.Equal(["program-a", "program-b"], folders);
        Assert.Contains("foreach ($name in 'program-a', 'program-b')", script, StringComparison.Ordinal);
        // The user's config.yml is above the two folders. One in them would go before it.
        Assert.Contains(@"Excludes: ""\config.yml,", setup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_config_beside_the_server_goes_first_and_then_the_one_beside_the_program()
    {
        string server = Directory.CreateDirectory(Path.Combine(_root, "program-a")).FullName;
        string program = Path.Combine(_root, "Ameto.Server.exe");
        string beside = Path.Combine(server, "config.yml"), above = Path.Combine(_root, "config.yml");

        Assert.Equal(beside, ConfigFile.Locate(server, program));   // with neither, the error names the usual place

        File.WriteAllText(above, "");
        Assert.Equal(above, ConfigFile.Locate(server, program));
        Assert.Equal(beside, ConfigFile.Locate(server, null));

        File.WriteAllText(beside, "");
        Assert.Equal(beside, ConfigFile.Locate(server, program));
    }

    /// <summary>In the Docker image the program is dotnet, which has no config.yml, or one that is not ours to miss.</summary>
    [Fact]
    public void The_config_of_an_install_in_one_folder_is_found_as_before()
    {
        File.WriteAllText(Path.Combine(_root, "config.yml"), "");

        Assert.Equal(Path.Combine(_root, "config.yml"), ConfigFile.Locate(_root, Path.Combine(_root, "Ameto.Server.exe")));
        Assert.Equal(Path.Combine(_root, "config.yml"), ConfigFile.Locate(_root, Path.Combine(_root, "elsewhere", "dotnet.exe")));
    }

    // ── A published server, small ────────────────────────────────────────────

    private const int PathAt = 200;

    /// <returns>The bytes of its Ameto.Server.exe: a field of 1024 with the path, as the one of .NET has it.</returns>
    private byte[] MakePublished()
    {
        byte[] program = new byte[4096];
        Array.Fill(program, (byte)0x90);
        Array.Clear(program, PathAt, 1024);
        Encoding.Latin1.GetBytes(Placeholder).CopyTo(program, PathAt);
        File.WriteAllBytes(Path.Combine(_root, "Ameto.Server.exe"), program);

        Directory.CreateDirectory(Path.Combine(_root, "wwwroot", "media"));
        foreach (string file in new[] { "Ameto.Server.dll", "config.yml", @"wwwroot\index.html", @"wwwroot\media\Ünter.woff2" })
            File.WriteAllText(Path.Combine(_root, file), file);
        return program;
    }

    private async Task<(int Exit, string Output)> Prepare()
    {
        var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", InRepository("install", "windows", "prepare-setup.ps1"), "-Folder", _root })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error  = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        return (process.ExitCode, await output + await error);
    }

    private static string InRepository(params string[] path)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "install", "windows"))) d = d.Parent;
        Assert.NotNull(d);
        return Path.Combine([d!.FullName, .. path]);
    }
}
