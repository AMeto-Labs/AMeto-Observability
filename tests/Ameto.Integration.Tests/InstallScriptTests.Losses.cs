using System.Text;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// What an install, an upgrade or an uninstall must not cost anybody: another server on the same machine, the
/// data behind a config.yml written in a way of its own, the owner's files and lines, a server that ran.
/// </summary>
public sealed partial class InstallScriptTests
{
    // ── Another server on the machine ────────────────────────────────────────

    /// <summary>A name with a typo in it, at whose question somebody answers yes.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task An_uninstall_under_a_name_that_no_service_has_changes_nothing(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string before = Snapshot(_root);

        foreach (string where in new[] { "", Program })
        {
            var run = await Run(script, uninstall: true, answer: "yes", service: "typo", where: where);

            Assert.True(run.Exit == 1, run.Output);
            Assert.Contains(_name, run.Output, StringComparison.Ordinal);   // the one that runs here
            Assert.Equal(before, Snapshot(_root));                          // and no service was touched: calls.txt
        }

        // Nor the usual install, whose service somebody has removed.
        File.Delete(Service);
        before = Snapshot(_root);
        var left = await Run(script, uninstall: true, answer: "yes", service: "typo", where: "");

        Assert.True(left.Exit == 1, left.Output);
        Assert.Equal(before, Snapshot(_root));
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task One_more_install_takes_neither_the_directory_nor_the_data_of_the_first(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string before = Snapshot(_root), second = Path.Combine(_root, "second");

        foreach (var (where, its, why) in new[] { ("", null, "belongs to"), (Program, null, "belongs to"), (second, data, "has the data of") })
        {
            var run = await Run(script, service: "second", where: where, data: its);

            Assert.True(run.Exit == 1, run.Output);
            Assert.Contains($"{why} the service '{_name}'", run.Output, StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(_root));
        }

        var apart = await Run(script, service: "second", where: second, data: Path.Combine(_root, "its data"), port: 6001);

        Assert.True(apart.Exit == 0, apart.Output);
        Assert.True(File.Exists(ServiceFile("second")), apart.Output);
        Assert.Equal("old", File.ReadAllText(Path.Combine(Program, Binary(script))));
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task A_yes_leaves_the_data_that_another_service_uses_too(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script), before = Snapshot(data);
        string second = MakeSecondInstall(script, ForScript(script, data));

        var run = await Run(script, uninstall: true, answer: "yes", service: "second", where: second);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains($"service '{_name}' has its data there", run.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(ServiceFile("second")));
        Assert.Equal(before, Snapshot(data));
        Assert.True(File.Exists(Path.Combine(Program, Binary(script))), "the program of the first is gone");
    }

    /// <summary>It may be the data that the yes is about.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_yes_deletes_nothing_while_it_is_not_known_where_another_service_has_its_data(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script), before = Snapshot(data);
        MakeSecondInstall(script, "*somewhere");

        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(before, Snapshot(data));
    }

    [Fact]
    public async Task On_Linux_an_uninstall_leaves_the_program_that_another_service_runs()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        string theirs = Path.Combine(_root, "theirs");
        MakeData(theirs);
        File.WriteAllText(ServiceFile("second"), File.ReadAllText(Service) + $"Environment=Ameto__DataDirectory={ForScript(Shell, theirs)}\n");
        string program = Snapshot(Program), data = Snapshot(theirs);

        var run = await Run(Shell, uninstall: true, answer: "no");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(File.Exists(Service));
        Assert.Equal(program, Snapshot(Program));
        Assert.Equal(data, Snapshot(theirs));
    }

    // ── Directories that hold more than Ameto ────────────────────────────────

    /// <summary>The program in its own data directory, a directory above the program, and one that is the system's.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_yes_deletes_no_directory_that_holds_more_than_the_data(string script)
    {
        foreach (string where in new[] { "program", ".", "system" })
        {
            if (Directory.Exists(_root)) TestDataDirectory.Delete(_root);
            MakeBundle(script);
            MakeEarlierInstall(script);
            string data = Path.GetFullPath(where, _root);
            SetDataDirectory(script, data);
            File.WriteAllText(Path.Combine(data, "Ameto.db"), "accounts");
            File.WriteAllText(Path.Combine(data, "not of Ameto.txt"), "");

            var run = await Run(script, uninstall: true, answer: "yes", shared: where == "system" ? data : null);

            Assert.True(run.Exit == 0, run.Output);
            Assert.Contains("holds more than that", run.Output, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(data, "Ameto.db")), $"the data in {where} is gone");
            Assert.True(File.Exists(Path.Combine(data, "not of Ameto.txt")), $"what else is in {where} is gone");
        }
    }

    // ── What the service itself says ─────────────────────────────────────────

    /// <summary>The environment of the service goes before config.yml, and its arguments before both, as in the server.</summary>
    [Theory, MemberData(nameof(ScriptsAndPlaces))]
    public async Task The_directory_that_the_service_itself_names_is_the_one_in_use(string script, string place)
    {
        MakeBundle(script);
        string unused = MakeEarlierInstall(script), unusedBefore = Snapshot(unused);
        string data = Path.Combine(_root, "named");
        MakeData(data);
        string before = Snapshot(data);
        NameDirectoryInService(script, place, data);

        var run = await Run(script);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains("Data:    ", run.Output, StringComparison.Ordinal);
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);
        if (place != "drop-in") Assert.Contains(place == "file" ? "EnvironmentFile=" : ForScript(script, data), ServiceText(), StringComparison.Ordinal);

        // What named it goes with the service, and config.yml says it from then on.
        run = await Run(script, uninstall: true, answer: "no");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(before, Snapshot(data));
        Assert.True(SameDirectory(data, ServerDataDirectory(script)), $"config.yml names {ServerDataDirectory(script)}");

        foreach (string file in Directory.GetFiles(_root, "*.env")) File.Delete(file);
        run = await Run(script);
        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);

        run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(Directory.Exists(data), run.Output);
        Assert.Equal(unusedBefore, Snapshot(unused));
    }

    public static TheoryData<string, string> ScriptsAndPlaces()
    {
        var all = new TheoryData<string, string>();
        foreach (string place in new[] { "environment", "drop-in", "file", "argument" }) all.Add(Shell, place);
        if (OperatingSystem.IsWindows())
            foreach (string place in new[] { "environment", "argument" }) all.Add(PowerShell, place);
        return all;
    }

    /// <summary>An uninstall leaves the drop-ins, and systemctl shows nothing of them while there is no unit.</summary>
    [Fact]
    public async Task On_Linux_a_drop_in_that_is_left_still_names_the_data()
    {
        MakeBundle(Shell);
        string unused = MakeEarlierInstall(Shell), before = Snapshot(unused);
        string data = Path.Combine(_root, "named");
        MakeData(data);
        NameDirectoryInService(Shell, "drop-in", data);
        File.Delete(Service);

        var run = await Run(Shell, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(Directory.Exists(data), run.Output);
        Assert.Equal(before, Snapshot(unused));
    }

    /// <summary>Who the files go to is who the service runs as, also where a drop-in says it.</summary>
    [Fact]
    public async Task On_Linux_the_files_are_given_to_the_user_the_service_has()
    {
        MakeBundle(Shell);
        string data = MakeEarlierInstall(Shell);
        Directory.CreateDirectory(Service + ".d");
        File.WriteAllText(Path.Combine(Service + ".d", "user.conf"), "[Service]\nUser=logs\nGroup=readers\n");

        var run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        string[] asked = [.. File.ReadAllLines(Rights).Where(a => a.StartsWith("own ", StringComparison.Ordinal))];
        Assert.Contains(asked, a => a.StartsWith("own logs:readers ", StringComparison.Ordinal) && Names(a, data));
        Assert.Contains(asked, a => a.StartsWith("own :readers ", StringComparison.Ordinal) && Names(a, Config));
        Assert.DoesNotContain(asked, a => a.Contains("ameto:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_Linux_the_owners_lines_of_the_unit_are_taken_over_and_the_others_are_named()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        string old = File.ReadAllText(Service).Replace("Ameto.Server\n", "Ameto.Server --Ameto:InstanceName=night \\\n    --Ameto:HttpPort=6100\n")
            + "RestartSec=17s\nMemoryMax=777M\nEnvironment=\"Ameto__QueryTimeoutSeconds=77\"\n";
        File.WriteAllText(Service, old);

        var run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        string unit = ServiceText();
        foreach (string line in new[] { "MemoryMax=777M", "Environment=\"Ameto__QueryTimeoutSeconds=77\"", "--Ameto:InstanceName=night", "--Ameto:HttpPort=6100", "UMask=0027" })
            Assert.Contains(line, unit, StringComparison.Ordinal);
        Assert.Contains(":6100", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("17s", unit, StringComparison.Ordinal);
        Assert.Contains("RestartSec=17s", run.Output, StringComparison.Ordinal);
        Assert.Equal(old, File.ReadAllText(Service + ".old"));
    }

    // ── A config.yml written in a way of its own ─────────────────────────────

    /// <summary>The mark that editors on Windows put at the start, and the encoding that an old Notepad calls Unicode.</summary>
    [Theory, MemberData(nameof(ScriptsAndEncodings))]
    public async Task A_config_with_a_mark_at_its_start_is_read_and_keeps_it(string script, string encoding)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string data = Path.Combine(_root, "its own");
        MakeData(data);
        string text = $"Ameto:\n  HttpPort: 6001\n  DataDirectory: '{ForScript(script, data).Replace('\\', '/')}'\n  InstanceName: Қала\n";
        File.WriteAllText(Config, text, Encoding.GetEncoding(encoding));
        byte[] before = File.ReadAllBytes(Config);

        var run = await Run(script);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains(":6001", run.Output, StringComparison.Ordinal);
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(Config));

        run = await Run(script, port: 6002);

        Assert.True(run.Exit == 0, run.Output);
        File.WriteAllText(Path.Combine(_root, "expected.yml"), text.Replace("6001", "6002"), Encoding.GetEncoding(encoding));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "expected.yml")), File.ReadAllBytes(Config));
        Assert.Equal(6002, ReadConfig().HttpPort);
    }

    public static TheoryData<string, string> ScriptsAndEncodings() =>
        OperatingSystem.IsWindows() ? new() { { Shell, "utf-8" }, { PowerShell, "utf-8" }, { PowerShell, "utf-16" } } : new() { { Shell, "utf-8" } };

    /// <summary>Forms of YAML that the script does not read, and the server does, all but one. Passed over, they start an empty server.</summary>
    [Theory, MemberData(nameof(ScriptsAndForms))]
    public async Task A_config_that_the_script_cannot_read_is_refused_before_anything_is_changed(string script, string text)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        File.WriteAllText(Config, text);
        string before = Snapshot(_root);

        var run = await Run(script);

        Assert.True(run.Exit == 1, run.Output);
        Assert.Contains("cannot be read", run.Output, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", run.Output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(_root));
    }

    public static TheoryData<string, string> ScriptsAndForms()
    {
        var all = new TheoryData<string, string>();
        foreach (string script in OperatingSystem.IsWindows() ? new[] { Shell, PowerShell } : new[] { Shell })
            foreach (string text in new[]
            {
                "Ameto: { HttpPort: 6001, DataDirectory: /srv/logs }\n",
                "\uFEFFAmeto: { HttpPort: 6001 }\n",
                "  Ameto:\n    HttpPort: 6001\n",
                "Ameto:HttpPort: 6001\n",
                "Ameto:\n  { HttpPort: 6001 }\n",
                "x: &d /srv/logs\nAmeto:\n  DataDirectory: *d\n",
                "x: &d\n  DataDirectory: /srv/logs\nAmeto:\n  <<: *d\n",
                "{ Ameto: { HttpPort: 6001 } }\n",
                "Ameto:\n  HttpPort: 6001\nAmeto:\n  DataDirectory: /srv/logs\n",
                "Ameto:\n  DataDirectory: |\n    /srv/logs\n",
                "Ameto:\n  DataDirectory:\n",
            })
                all.Add(script, text);
        return all;
    }

    [Fact]
    public async Task On_Linux_a_config_that_is_not_in_UTF8_is_refused()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        File.WriteAllText(Config, "Ameto:\n  HttpPort: 6001\n", Encoding.Unicode);
        string before = Snapshot(_root);

        var run = await Run(Shell);

        Assert.True(run.Exit == 1, run.Output);
        Assert.Contains("UTF-8", run.Output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(_root));
    }

    /// <summary>It is the one thing that names the data.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task An_uninstall_keeps_a_config_it_cannot_read_and_deletes_no_data(string script)
    {
        MakeBundle(script);
        TestDataDirectory.Delete(MakeEarlierInstall(script));
        string data = Path.Combine(_root, "its own");
        MakeData(data);
        string before = Snapshot(data), text = $"Ameto: {{ DataDirectory: '{ForScript(script, data).Replace('\\', '/')}' }}\n";
        File.WriteAllText(Config, text);

        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(text, File.ReadAllText(Config));
        Assert.Equal(before, Snapshot(data));
    }

    // ── What is the owner's in the program directory ─────────────────────────

    [Theory, InlineData("no"), InlineData("yes")]
    public async Task On_Linux_an_uninstall_removes_the_program_and_keeps_what_is_not_of_the_release(string answer)
    {
        MakeBundle(Shell);
        string data = MakeEarlierInstall(Shell);
        Put("certs/site.pfx"); Put("NOTES.txt"); Put("old segments/1.seg");                     // the owner's
        Put("wwwroot/index.html"); Put(".update/new/Ameto.Server"); Put("Ameto.Server.new");    // of a release

        var run = await Run(Shell, uninstall: true, answer: answer);

        Assert.True(run.Exit == 0, run.Output);
        foreach (string path in new[] { "certs/site.pfx", "NOTES.txt", "old segments/1.seg" })
        {
            Assert.True(File.Exists(Path.Combine(Program, path)), $"{path} is gone");
            Assert.Contains(path.Split('/')[0], run.Output, StringComparison.Ordinal);
        }
        foreach (string path in new[] { "Ameto.Server", "Ameto.Server.new", "wwwroot", ".update" })
            Assert.False(Path.Exists(Path.Combine(Program, path)), $"{path} is there");
        Assert.Equal(answer == "no", Directory.Exists(data));
        Assert.Equal(answer == "no", File.Exists(Config));

        void Put(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Program, path))!);
            File.WriteAllText(Path.Combine(Program, path), "");
        }
    }

    /// <summary>As of a server that was pointed at another directory and left its first one.</summary>
    [Fact]
    public async Task On_Linux_data_that_the_server_did_not_use_stays_and_is_named()
    {
        MakeBundle(Shell);
        string unused = MakeEarlierInstall(Shell), before = Snapshot(unused);
        string data = Path.Combine(_root, "used");
        MakeData(data);
        SetDataDirectory(Shell, data);

        var run = await Run(Shell, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(Directory.Exists(data));
        Assert.Equal(before, Snapshot(unused));
        Assert.Contains(ForScript(Shell, unused), run.Output, StringComparison.Ordinal);
    }

    /// <summary>A server that was tried out from the unpacked release left its data there.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task Data_in_the_release_is_not_copied_over_that_of_the_install(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string inProgram = Path.Combine(Program, "data");   // on Linux the one in use, on Windows one beside it
        if (script == PowerShell) MakeData(inProgram);
        string before = Snapshot(data) + Snapshot(inProgram);
        MakeData(Path.Combine(Bundle, "data"));
        Directory.CreateDirectory(Path.Combine(Bundle, "wwwroot"));
        File.WriteAllText(Path.Combine(Bundle, "wwwroot", "index.html"), "new");

        var run = await Run(script);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(before, Snapshot(data) + Snapshot(inProgram));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Program, "wwwroot", "index.html")));
        Assert.Contains("Not copied", run.Output, StringComparison.Ordinal);
    }

    /// <summary>The printed command would write over files of the same name, Ameto.db of another server among them.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_move_of_the_data_is_not_proposed_into_a_directory_with_files(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string move = script == Shell ? "sudo mv -T " : "robocopy ", other = Path.Combine(_root, "other");

        var run = await Run(script, data: other);
        Assert.Contains(run.Output.Split('\n'), line => line.TrimStart().StartsWith(move, StringComparison.Ordinal));   // a line to copy
        MakeData(other);
        run = await Run(script, data: other);

        Assert.True(run.Exit == 1, run.Output);
        Assert.DoesNotContain(move, run.Output, StringComparison.Ordinal);
    }

    // ── An upgrade that ends half way ────────────────────────────────────────

    [Theory, MemberData(nameof(Scripts))]
    public async Task An_upgrade_with_no_room_for_the_files_leaves_the_server_running_as_it_was(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string before = Snapshot(Program) + ServiceText();

        var run = await Run(script, fails: "copy");

        Assert.True(run.Exit != 0, run.Output);
        Assert.Equal(before, Snapshot(Program) + ServiceText());
        Assert.False(File.Exists(Calls), "the service was touched");
    }

    [Theory, MemberData(nameof(ScriptsAndFailures))]
    public async Task An_upgrade_that_fails_after_the_stop_starts_the_server_again(string script, string fails)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string unit = ServiceText(), config = File.ReadAllText(Config);

        var run = await Run(script, port: 6001, fails: fails);

        Assert.True(run.Exit != 0, run.Output);
        string[] calls = File.ReadAllLines(Calls);
        Assert.Contains(calls, c => c.StartsWith("stop", StringComparison.Ordinal));
        Assert.StartsWith("start", calls[^1], StringComparison.Ordinal);
        Assert.Equal(unit, ServiceText());
        Assert.Equal(config, File.ReadAllText(Config));
        Assert.Empty(Directory.GetFileSystemEntries(Program, ".install*"));
        Assert.Single(Directory.GetFileSystemEntries(Program, "config.yml*"));
    }

    public static TheoryData<string, string> ScriptsAndFailures() => OperatingSystem.IsWindows()
        ? new() { { Shell, "move" }, { Shell, "config" }, { PowerShell, "move" }, { PowerShell, "config" } }
        : new() { { Shell, "move" }, { Shell, "config" } };

    // ── What these tests work on ─────────────────────────────────────────────

    private string ServiceText() => File.ReadAllText(Service);

    private void SetDataDirectory(string script, string data) =>
        File.WriteAllLines(Config, File.ReadAllLines(Config).Select(line =>
            line.StartsWith("  DataDirectory:", StringComparison.Ordinal) ? $"  DataDirectory: '{ForScript(script, data).Replace('\\', '/')}'" : line));

    /// <summary>Another Ameto service, in a directory of its own. Returns that.</summary>
    private string MakeSecondInstall(string script, string dataDirectory)
    {
        string program = Path.Combine(_root, "second"), binary = Path.Combine(program, Binary(script));
        Directory.CreateDirectory(program);
        File.WriteAllText(binary, "old");
        File.WriteAllText(Path.Combine(program, "config.yml"), $"Ameto:\n  HttpPort: 6001\n  DataDirectory: {dataDirectory}\n");
        File.WriteAllText(ServiceFile("second"), script == Shell
            ? $"[Service]\nUser=ameto\nWorkingDirectory={ForScript(script, program)}\nExecStart={ForScript(script, binary)}\n"
            : $"\"{binary}\"\n");
        return program;
    }

    private void NameDirectoryInService(string script, string place, string data)
    {
        string path = ForScript(script, data), setting = $"Ameto__DataDirectory={path}", text = ServiceText();
        switch (script, place)
        {
            case (Shell, "environment"):
                File.WriteAllText(Service, text + $"Environment=\"{setting}\" \"OTHER=it's\"\n");
                break;
            case (Shell, "drop-in"):
                Directory.CreateDirectory(Service + ".d");
                File.WriteAllText(Path.Combine(Service + ".d", "data.conf"), $"[Service]\nEnvironment=\"OTHER=a b\" {setting}\n");
                break;
            case (Shell, "file"):
                string file = Path.Combine(_root, "service.env");
                File.WriteAllText(file, $"OTHER=it's\n Ameto__DataDirectory = \"{path}\" \n");
                File.WriteAllText(Service, text + $"EnvironmentFile=-{ForScript(script, file)}\n");
                break;
            case (Shell, "argument"):
                File.WriteAllText(Service, text.Replace("Ameto.Server\n", $"Ameto.Server --Ameto:InstanceName=x --Ameto:DataDirectory={path}\n"));
                break;
            case (PowerShell, "environment"):
                File.WriteAllText(Service, text + $"\nOTHER=x\n{setting}\n");
                break;
            case (PowerShell, "argument"):
                File.WriteAllText(Service, text + $" --Ameto:InstanceName=x \"--Ameto:DataDirectory={path}\"");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(place));
        }
    }
}
