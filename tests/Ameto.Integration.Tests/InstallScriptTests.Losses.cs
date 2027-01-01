using System.Diagnostics;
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

    /// <summary>Through a shell, nice or NSSM: what its settings are cannot be told, but it is there.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_service_that_starts_the_server_through_another_program_keeps_it_and_its_data(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        MakeWrapped(script, "wrapped", Program);
        string all = Snapshot(data);

        // Another install that is here with its own service goes, and leaves it both.
        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(File.Exists(Service));
        Assert.Contains("'wrapped'", run.Output, StringComparison.Ordinal);
        Assert.Equal(all, Snapshot(data));
        Assert.True(File.Exists(Path.Combine(Program, Binary(script))), "the program is gone");

        // And where it is the one, no name that is given changes anything.
        string before = Snapshot(_root);
        foreach (var (uninstall, name, where, its) in new[]
        {
            (true, null, "", null), (false, null, "", null), (true, "wrapped", "", null), (false, "wrapped", "", null),
            (false, "second", "", null), (false, "second", Path.Combine(_root, "second"), data),
        })
        {
            run = await Run(script, uninstall: uninstall, answer: "yes", service: name, where: where, data: its);

            Assert.True(run.Exit == 1, run.Output);
            Assert.Contains("wrapped", run.Output, StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(_root));
        }
    }

    /// <summary>In another directory, and with settings of its own that are seen nowhere: it may be the data that the yes is about.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_yes_deletes_nothing_while_another_service_starts_its_server_through_another_program(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script), before = Snapshot(data), theirs = MakeSecondInstall(script, "elsewhere");
        File.Delete(ServiceFile("second"));
        MakeWrapped(script, "wrapped", theirs);

        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains("'wrapped'", run.Output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(data));
    }

    /// <summary>By hand, or by a script that no unit tells of.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task A_server_that_no_service_started_is_not_installed_over_and_keeps_its_data(string script)
    {
        if (OperatingSystem.IsWindows() && script == Shell) return;      // its /proc is of the bash of Git
        MakeBundle(script);
        MakeEarlierInstall(script);
        File.Delete(Service);
        string binary = Path.Combine(Program, Binary(script));
        Process? server = null;
        if (script == Shell)
        {
            File.Copy("/bin/bash", binary, overwrite: true);
            server = Process.Start(binary, ["-c", "sleep 60; :"]);
        }
        string before = Snapshot(_root);
        try
        {
            foreach (bool uninstall in new[] { true, false })
            {
                var run = await Run(script, uninstall: uninstall, answer: "yes", running: binary);

                Assert.True(run.Exit == 1, run.Output);
                Assert.Contains($"process {server?.Id ?? 4321}", run.Output, StringComparison.Ordinal);
                Assert.Equal(before, Snapshot(_root));
            }
        }
        finally { server?.Kill(entireProcessTree: true); }
    }

    /// <summary>The name is a new one, and the usual directory is taken, by whomever.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task One_more_install_takes_no_directory_that_has_a_program(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        File.Delete(Service);
        string before = Snapshot(_root);

        var run = await Run(script, service: "second", where: "");

        Assert.True(run.Exit == 1, run.Output);
        Assert.Equal(before, Snapshot(_root));
    }

    [Fact]
    public async Task On_Linux_an_uninstall_leaves_the_program_that_another_service_runs()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        string theirs = Path.Combine(_root, "theirs");
        MakeData(theirs);
        File.WriteAllText(ServiceFile("second"), File.ReadAllText(Service) + $"[Service]\nEnvironment=Ameto__DataDirectory={ForScript(Shell, theirs)}\n");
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
        if (place != "drop-in") Assert.Contains(place is "file" or "variable" ? "EnvironmentFile=" : ForScript(script, data), ServiceText(), StringComparison.Ordinal);
        if (script == Shell) Assert.Contains($"ReadWritePaths=\"{ForScript(script, data)}\"", ServiceText(), StringComparison.Ordinal);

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
        foreach (string place in new[] { "environment", "drop-in", "file", "argument", "variable" }) all.Add(Shell, place);
        if (OperatingSystem.IsWindows())
            foreach (string place in new[] { "environment", "argument" }) all.Add(PowerShell, place);
        return all;
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task The_port_that_the_service_itself_names_is_kept_by_an_uninstall(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        File.AppendAllText(Service, script == Shell ? "[Service]\nEnvironment=Ameto__HttpPort=6100\n" : "\nAmeto__HttpPort=6100\n");

        var run = await Run(script, uninstall: true, answer: "no");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(6100, ReadConfig().HttpPort);

        run = await Run(script);
        Assert.Contains(":6100", run.Output, StringComparison.Ordinal);
    }

    /// <summary>As of a disk that is not there just now: config.yml is the one thing that still names it.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task An_uninstall_says_that_nothing_is_in_the_directory_and_keeps_what_names_it(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        string data = Path.Combine(_root, "disk", "data");
        NameDirectoryInService(script, "environment", data);

        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains($"nothing is in {ForScript(script, data)}", run.Output, StringComparison.Ordinal);
        Assert.Equal(Path.GetFullPath(data), ServerDataDirectory(script), ignoreCase: true);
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
            + "[Service]\nRestartSec=17s\nMemoryMax=777M\nEnvironment=\"Ameto__QueryTimeoutSeconds=77\"\n";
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

    [Fact]
    public async Task On_Linux_an_upgrade_of_a_unit_that_nobody_changed_names_no_lost_line()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);

        var run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        Assert.DoesNotContain("Not taken over", run.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Service + ".old"));
        string unit = ServiceText();

        run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(unit, ServiceText());
    }

    /// <summary>Lines that systemd adds up: a disk that a part of the data is linked to, and a right that a port needs.</summary>
    [Fact]
    public async Task On_Linux_the_directories_and_the_rights_that_the_owner_gave_the_service_stay()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        const string theirs = "AmbientCapabilities=CAP_NET_BIND_SERVICE", right = theirs + " CAP_SYS_NICE";
        File.WriteAllText(Service, File.ReadAllText(Service).Replace("# " + theirs, right).Replace("ReadWritePaths=", "ReadWritePaths=/disk/traces \\\n    \"-/a b\" "));

        // With a low port the script has a line of that name too.
        foreach (int port in new[] { 6001, 443, 443 })
        {
            var run = await Run(Shell, port: port);

            Assert.True(run.Exit == 0, run.Output);
            Assert.DoesNotContain("Not taken over", run.Output, StringComparison.Ordinal);
            string[] lines = File.ReadAllLines(Service);
            Assert.Single(lines, right);
            Assert.Single(lines, l => l.StartsWith("ReadWritePaths=\"-/disk/traces\" \"-/a b\"", StringComparison.Ordinal));
        }
    }

    /// <summary>The line that the script writes for a low port goes with that port, be it of the page or of OTLP over gRPC.</summary>
    [Fact]
    public async Task On_Linux_the_right_to_a_low_port_is_there_while_there_is_such_a_port()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        const string right = "AmbientCapabilities=CAP_NET_BIND_SERVICE";

        foreach (var (http, grpc, there) in new[] { (443, 0, true), (6001, 317, true), (6001, 4317, false) })
        {
            File.WriteAllLines(Config, File.ReadAllLines(Config).Select(l => l.StartsWith("  OtlpGrpcPort:", StringComparison.Ordinal) ? $"  OtlpGrpcPort: {grpc}" : l));
            var run = await Run(Shell, port: http);

            Assert.True(run.Exit == 0, run.Output);
            Assert.Equal(there ? 1 : 0, File.ReadAllLines(Service).Count(l => l == right));
        }
    }

    /// <summary>A file that the owner linked from elsewhere is not this script's.</summary>
    [Fact]
    public async Task On_Linux_the_rights_of_a_config_outside_the_program_directory_stay()
    {
        if (OperatingSystem.IsWindows()) return;      // a link takes rights of its own there
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        string theirs = Path.Combine(_root, "theirs.yml");
        File.Move(Config, theirs);
        File.SetUnixFileMode(theirs, (UnixFileMode)0b110_100_100);
        File.CreateSymbolicLink(Config, theirs);

        var run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains("config.yml is a link to", run.Output, StringComparison.Ordinal);
        Assert.Equal((UnixFileMode)0b110_100_100, File.GetUnixFileMode(theirs));
        Assert.DoesNotContain(File.ReadAllLines(Rights), a => Names(a, theirs));
    }

    /// <summary>Under a root whose new files are closed to others, and where a run of an earlier script under such a one has been.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task On_Linux_the_service_gets_to_its_data_whatever_the_umask_of_root_is(bool closedBefore)
    {
        if (OperatingSystem.IsWindows()) return;
        MakeBundle(Shell);
        if (closedBefore) Directory.CreateDirectory(Path.Combine(_root, "system", "ameto"), (UnixFileMode)0b111_000_000);
        string runner = Path.Combine(_root, "run-" + Shell);
        File.WriteAllText(runner, "umask 077\n" + File.ReadAllText(runner));

        var run = await Run(Shell);

        Assert.True(run.Exit == 0, run.Output);
        foreach (string dir in new[] { Path.Combine(_root, "system", "ameto"), Program })
            Assert.True(File.GetUnixFileMode(dir).HasFlag(UnixFileMode.OtherExecute), $"{dir} is {File.GetUnixFileMode(dir)}");
        Assert.True(Directory.Exists(Path.Combine(_root, "system", "ameto", "data")));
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
        Assert.Contains($"install.sh --data {ForScript(Shell, unused)}", run.Output, StringComparison.Ordinal);

        run = await Run(Shell, data: unused);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(before, Snapshot(unused));
        Assert.Equal(Path.GetFullPath(unused), ServerDataDirectory(Shell), ignoreCase: true);
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task A_change_of_config_touches_no_file_beside_it(string script)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        foreach (string name in new[] { "config.yml.new", "config.yml.old", "config.yml.bak" }) File.WriteAllText(Path.Combine(Program, name), "the owner's");

        var run = await Run(script, port: 6001);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(6001, ReadConfig().HttpPort);
        Assert.Equal(4, Directory.GetFiles(Program, "config.yml*").Length);
        Assert.Equal("the owner's", File.ReadAllText(Path.Combine(Program, "config.yml.new")));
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

    /// <summary>A file that cannot be replaced, before or after others were, and an end that somebody else gave it.</summary>
    [Theory, MemberData(nameof(ScriptsAndFailures))]
    public async Task An_upgrade_that_ends_after_the_stop_leaves_the_server_running_as_it_was(string script, string fails)
    {
        MakeBundle(script);
        MakeEarlierInstall(script);
        if (script == PowerShell) File.WriteAllLines(Service, [ServiceText().Replace("\"", "")]);      // the script writes it with them
        string before = Snapshot(Program) + ServiceText();

        var run = await Run(script, port: 6001, fails: fails);

        string[] calls = File.ReadAllLines(Calls);
        Assert.Contains(calls, c => c.StartsWith("stop", StringComparison.Ordinal));
        if (fails == "PIPE" && run.Exit == 0)
        {
            // Who started it has that signal ignored: then it goes to its end.
            Assert.Equal("new", File.ReadAllText(Path.Combine(Program, Binary(script))));
            Assert.Equal(6001, ReadConfig().HttpPort);
            Assert.Contains("start ameto", calls);
            return;
        }
        Assert.True(run.Exit != 0, run.Output);
        Assert.StartsWith("start", calls[^1], StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(Program) + ServiceText());

        // One that did not run is not started.
        File.Delete(Calls);
        if (fails != "Ctrl-C") await Run(script, port: 6001, fails: fails, stopped: true);
        Assert.DoesNotContain(File.Exists(Calls) ? File.ReadAllLines(Calls) : [], c => c.StartsWith("start", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(Program) + ServiceText());
    }

    public static TheoryData<string, string> ScriptsAndFailures()
    {
        var all = new TheoryData<string, string>();
        foreach (string fails in new[] { "move", "half", "config", "last", "INT", "TERM", "HUP", "PIPE" }) all.Add(Shell, fails);
        if (OperatingSystem.IsWindows())
            foreach (string fails in new[] { "move", "half", "config", "last", "Ctrl-C" }) all.Add(PowerShell, fails);
        return all;
    }

    [Fact]
    public async Task On_Linux_a_signal_after_the_upgrade_does_not_undo_it()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);

        var run = await Run(Shell, fails: "late");

        Assert.Equal("new", File.ReadAllText(Path.Combine(Program, Binary(Shell))));
        Assert.Contains("Ameto is installed", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("as they were", run.Output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Program, ".install*"));
    }

    /// <summary>Until the service has stopped nothing is removed, and then it goes to its end.</summary>
    [Theory, InlineData("INT"), InlineData("HUP"), InlineData("PIPE")]
    public async Task On_Linux_an_uninstall_that_is_interrupted_removes_nothing_or_ends(string signal)
    {
        MakeBundle(Shell);
        string data = MakeEarlierInstall(Shell), before = Snapshot(Program) + ServiceText();

        await Run(Shell, uninstall: true, answer: "yes", fails: signal);

        if (signal == "PIPE")
        {
            Assert.False(File.Exists(Service));
            Assert.False(Directory.Exists(data));
            Assert.False(Directory.Exists(Program));
            return;
        }
        Assert.Equal(before, Snapshot(Program) + ServiceText());
        Assert.StartsWith("start", File.ReadAllLines(Calls)[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_Linux_a_second_run_waits_for_nobody_and_changes_nothing()
    {
        if (OperatingSystem.IsWindows()) return;      // the bash of Git has no flock
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);
        string before = Snapshot(_root);
        using var first = Process.Start(new ProcessStartInfo("flock", [Path.GetDirectoryName(Service)!, "sh", "-c", "echo held; sleep 60"]) { RedirectStandardOutput = true })!;
        try
        {
            Assert.Equal("held", await first.StandardOutput.ReadLineAsync());
            var run = await Run(Shell);

            Assert.True(run.Exit == 1, run.Output);
            Assert.Contains("runs already", run.Output, StringComparison.Ordinal);
            Assert.Equal(before, Snapshot(_root));
        }
        finally { first.Kill(entireProcessTree: true); }
    }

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

    /// <summary>A service that starts the server of a directory through a shell, and on Windows through NSSM.</summary>
    private void MakeWrapped(string script, string name, string program)
    {
        string binary = ForScript(script, Path.Combine(program, Binary(script)));
        File.WriteAllText(ServiceFile(name), script == Shell
            ? $"[Service]\nUser=ameto\nWorkingDirectory={ForScript(script, program)}\nExecStart=/bin/sh -c 'ulimit -n 65536; exec {binary}'\n"
            : @"C:\tools\nssm.exe");
        if (script == PowerShell) File.WriteAllText(Path.ChangeExtension(ServiceFile(name), ".parameters"), binary);
    }

    private void NameDirectoryInService(string script, string place, string data)
    {
        string path = ForScript(script, data), setting = $"Ameto__DataDirectory={path}", text = ServiceText();
        switch (script, place)
        {
            case (Shell, "environment"):
                File.WriteAllText(Service, text + $"[Service]\nEnvironment=\"{setting}\" \"OTHER=it's\"\n");
                break;
            case (Shell, "drop-in"):
                Directory.CreateDirectory(Service + ".d");
                File.WriteAllText(Path.Combine(Service + ".d", "data.conf"), $"[Service]\nEnvironment=\"OTHER=a b\" {setting}\n");
                break;
            case (Shell, "file"):
                string file = Path.Combine(_root, "service.env");
                File.WriteAllText(file, $"OTHER=it's\n Ameto__DataDirectory = \"{path}\" \n");
                File.WriteAllText(Service, text + $"[Service]\nEnvironmentFile=-{ForScript(script, file)}\n");
                break;
            case (Shell, "variable"):
                string options = Path.Combine(_root, "options.env");
                File.WriteAllText(options, $"OPTIONS=\"--Ameto:InstanceName=x --Ameto:DataDirectory={path}\"\n");
                File.WriteAllText(Service, text.Replace("Ameto.Server\n", $"Ameto.Server $OPTIONS\nEnvironmentFile=-{ForScript(script, options)}\n"));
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
