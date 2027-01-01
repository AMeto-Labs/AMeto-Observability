using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Ameto.Core;
using Ameto.Testing;
using Microsoft.Extensions.Configuration;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>install/linux/install.sh</c> and <c>install/windows/install.ps1</c>, run as they are over a bundle
/// and an install made of small files in a temporary directory, with the shipped <c>config.yml</c>, which
/// is then read as the server reads it. The service is played by a file: nothing here needs root, an
/// administrator or systemd, and nothing outside the temporary directory is written.
///
/// <para>What is held here was lost once: an uninstall deleted the data before it asked, and a port and a
/// data directory given to the script were printed and not used.</para>
///
/// <para>On Windows both scripts run, the first in the bash of Git, which GitHub's runners have and a
/// clone of this repository needs; elsewhere <c>install.sh</c> alone.</para>
/// </summary>
public sealed class InstallScriptTests : IDisposable
{
    private const string Shell = "install.sh", PowerShell = "install.ps1";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-install-" + Guid.NewGuid().ToString("N"));

    private string Bundle  => Path.Combine(_root, "bundle");
    private string Program => Path.Combine(_root, "program");
    private string Config  => Path.Combine(Program, "config.yml");
    private string Service => Path.Combine(_root, "units", "ameto.service");   // there while the service is registered
    private string Calls   => Path.Combine(_root, "calls.txt");                // what was asked of the service
    private string Rights  => Path.Combine(_root, "rights.txt");               // what install.sh asked of chmod

    public static TheoryData<string> Scripts => OperatingSystem.IsWindows() ? new() { Shell, PowerShell } : new() { Shell };

    public static TheoryData<string, string?> AnswersThatAreNotYes()
    {
        var all = new TheoryData<string, string?>();
        foreach (string script in OperatingSystem.IsWindows() ? new[] { Shell, PowerShell } : new[] { Shell })
            foreach (string? answer in new[] { null, "no", "y" })
                all.Add(script, answer);
        return all;
    }

    public void Dispose() => TestDataDirectory.Delete(_root);

    [Theory, MemberData(nameof(Scripts))]
    public async Task A_new_install_uses_the_port_and_the_data_directory_it_was_given(string script)
    {
        MakeBundle(script);
        string data = Path.Combine(_root, "logs #1");   // in YAML the rest of an unquoted one is a comment

        var run = await Run(script, port: 6001, data: data);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(6001, ReadConfig().HttpPort);
        Assert.True(SameDirectory(data, ServerDataDirectory(script)), $"the server would use {ServerDataDirectory(script)}");
        Assert.Contains(":6001", run.Output, StringComparison.Ordinal);
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The installs that the scripts of 1.1.0 and earlier made: a relative directory in config.yml.</summary>
    [Theory, MemberData(nameof(Scripts))]
    public async Task An_upgrade_goes_on_with_the_data_where_it_is(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string dataBefore = Snapshot(data);
        byte[] configBefore = File.ReadAllBytes(Config);

        var run = await Run(script);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal("new", File.ReadAllText(Path.Combine(Program, Binary(script))));
        Assert.Equal(dataBefore, Snapshot(data));
        Assert.Equal(configBefore, File.ReadAllBytes(Config));
        Assert.Equal(Path.GetFullPath(data), ServerDataDirectory(script));
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);

        // The port of an install can be changed, and nothing else changes with it.
        run = await Run(script, port: 6002);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(6002, ReadConfig().HttpPort);
        Assert.Equal(Path.GetFullPath(data), ServerDataDirectory(script));
        Assert.Equal(dataBefore, Snapshot(data));
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task An_install_with_data_is_not_pointed_at_another_directory(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string before = Snapshot(_root);

        var run = await Run(script, data: Path.Combine(_root, "elsewhere"));

        Assert.True(run.Exit == 1, run.Output);
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, Snapshot(_root));
        Assert.False(File.Exists(Calls), "the service was touched");
    }

    /// <summary>No terminal to answer in (null), and each answer that is not a whole yes.</summary>
    [Theory, MemberData(nameof(AnswersThatAreNotYes))]
    public async Task Without_a_yes_an_uninstall_keeps_the_data_and_an_install_after_it_goes_on_with_it(string script, string? answer)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string before = Snapshot(data);

        var run = await Run(script, uninstall: true, answer: answer);

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(File.Exists(Service), "the service is still registered");
        Assert.Equal(before, Snapshot(data));
        Assert.Contains(ForScript(script, data), run.Output, StringComparison.OrdinalIgnoreCase);

        run = await Run(script);

        Assert.True(run.Exit == 0, run.Output);
        Assert.True(File.Exists(Service), "the service is not registered");
        Assert.Equal(Path.GetFullPath(data), ServerDataDirectory(script));
        Assert.Equal(before, Snapshot(data));
    }

    [Theory, MemberData(nameof(Scripts))]
    public async Task A_yes_deletes_the_directory_the_server_used_and_no_other(string script)
    {
        MakeBundle(script);
        string data = MakeEarlierInstall(script);
        string other = Path.Combine(_root, "other");
        MakeData(other);
        string before = Snapshot(other);

        var run = await Run(script, uninstall: true, answer: "yes");

        Assert.True(run.Exit == 0, run.Output);
        Assert.False(Directory.Exists(data), run.Output);
        Assert.Equal(before, Snapshot(other));
    }

    /// <summary>
    /// For the user and the group of the service alone, on a new install and on an upgrade. Where the
    /// system has such rights they are looked at; on Windows, what the script asks for.
    /// </summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task On_Linux_the_data_and_the_config_are_closed_to_other_users(bool upgrade)
    {
        MakeBundle(Shell);
        string data = upgrade ? MakeEarlierInstall(Shell) : Path.Combine(_root, "data");

        var run = await Run(Shell, data: upgrade ? null : data);

        Assert.True(run.Exit == 0, run.Output);
        string[] asked = File.ReadAllLines(Rights);
        Assert.Contains(asked, a => a.StartsWith("-R o-rwx ", StringComparison.Ordinal) && Names(a, data));
        Assert.Contains(asked, a => a.StartsWith("g+r,o-rwx ", StringComparison.Ordinal) && Names(a, Config));
        Assert.Contains("UMask=0027", File.ReadAllLines(Service));   // what the server writes from then on

        if (OperatingSystem.IsWindows()) return;
        Assert.All([data, Config, .. Directory.EnumerateFileSystemEntries(data, "*", SearchOption.AllDirectories)],
                   path => Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(path) & Others));
    }

    [Fact]
    public async Task On_Linux_a_data_directory_that_holds_more_than_Ameto_keeps_its_rights()
    {
        MakeBundle(Shell);
        string data = MakeEarlierInstall(Shell);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(data, (UnixFileMode)0b111_101_101);

        var run = await Run(Shell, shared: data);

        Assert.True(run.Exit == 0, run.Output);
        Assert.DoesNotContain(File.ReadAllLines(Rights), a => Names(a, data));
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(data));
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Path.Combine(data, "Ameto.db")) & Others);   // the service's own in it
    }

    /// <summary>As of a config.yml that is a link to a file on a read-only mount.</summary>
    [Fact]
    public async Task On_Linux_a_config_whose_rights_cannot_be_set_does_not_leave_the_service_stopped()
    {
        MakeBundle(Shell);
        MakeEarlierInstall(Shell);

        var run = await Run(Shell, lockedConfig: true);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Contains("could not be set", run.Output, StringComparison.Ordinal);
        Assert.Contains("start ameto", File.ReadAllLines(Calls));
    }

    private const UnixFileMode Others = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>By the end of the path: the bash of Git may write its beginning as <c>/tmp</c>.</summary>
    private bool Names(string call, string path) =>
        call.EndsWith($"/{Path.GetFileName(_root)}/{Path.GetRelativePath(_root, path).Replace('\\', '/')}", StringComparison.Ordinal);

    // ── What the scripts work on ─────────────────────────────────────────────

    private static string Binary(string script) => script == Shell ? "Ameto.Server" : "Ameto.Server.exe";

    /// <summary>The working directory of the service, which a relative data directory counts from.</summary>
    private string WorkingDirectory(string script) => script == Shell ? Program : Path.Combine(_root, "system");

    /// <summary>A release as it is unpacked: the script beside the binary and the config.yml it ships with.</summary>
    private void MakeBundle(string script)
    {
        Directory.CreateDirectory(Bundle);
        Directory.CreateDirectory(Path.GetDirectoryName(Service)!);
        Directory.CreateDirectory(Path.Combine(_root, "system"));
        File.WriteAllText(Path.Combine(Bundle, Binary(script)), "new");
        File.Copy(InRepository("src", "Ameto.Server", "config.yml"), Path.Combine(Bundle, "config.yml"));

        string text = File.ReadAllText(InRepository("install", script == Shell ? "linux" : "windows", script));
        if (script == Shell)
        {
            text = text.Replace("\r", "");   // git may have checked it out with the line ends of Windows
        }
        else
        {
            // What no stand-in below can take the place of.
            text = Replaced(text, "#Requires -RunAsAdministrator", "");
            text = Replaced(text, "[Environment]::SystemDirectory", "$env:TEST_SYSTEM");
            text = Replaced(text, "[Console]::IsInputRedirected", "($env:TEST_TERMINAL -ne '1')");
        }
        File.WriteAllText(Path.Combine(Bundle, script), text);
        File.WriteAllText(Path.Combine(_root, "run-" + script), script == Shell ? ShellStandIns : PowerShellStandIns);

        static string Replaced(string text, string what, string with)
        {
            Assert.Contains(what, text, StringComparison.Ordinal);
            return text.Replace(what, with, StringComparison.Ordinal);
        }
    }

    /// <summary>An install by a script of 1.1.0 or earlier. Returns where its data is.</summary>
    private string MakeEarlierInstall(string script)
    {
        Directory.CreateDirectory(Program);
        string binary = Path.Combine(Program, Binary(script));
        File.WriteAllText(binary, "old");
        File.WriteAllText(Config, File.ReadAllText(Path.Combine(Bundle, "config.yml")) + "# a line of the owner's\n");
        File.WriteAllText(Service, script == Shell
            ? $"[Service]\nUser=ameto\nWorkingDirectory={ForScript(script, Program)}\nExecStart={ForScript(script, binary)}\n"
            : $"\"{binary}\"");

        string data = ServerDataDirectory(script);
        Assert.Equal(Path.Combine(WorkingDirectory(script), "data"), data);   // else these tests are of another case
        MakeData(data);
        return data;
    }

    private static void MakeData(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "Ameto.db"), "accounts of " + dir);
        File.WriteAllText(Path.Combine(dir, "logs", "1.seg"), "events of " + dir);
    }

    /// <summary>config.yml as the server reads it: see the beginning of Program.cs.</summary>
    private ServerOptions ReadConfig() =>
        new ConfigurationBuilder().AddYamlFile(Config, optional: false, reloadOnChange: false).Build()
            .GetSection("Ameto").Get<ServerOptions>()!;

    private string ServerDataDirectory(string script)
    {
        string dir = ReadConfig().DataDirectory;
        // The bash of Git writes C:\logs as /c/logs.
        if (OperatingSystem.IsWindows() && script == Shell && dir.StartsWith('/')) dir = $"{dir[1]}:{dir[2..]}";
        return Path.GetFullPath(dir, WorkingDirectory(script));
    }

    /// <summary>By a file, not by the names: TEMP may be written in the short form (<c>RUNNER~1</c>).</summary>
    private static bool SameDirectory(string one, string other)
    {
        string probe = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(one, probe), "");
        return File.Exists(Path.Combine(other, probe));
    }

    private static string Snapshot(string dir) =>
        string.Join('\n', Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(e => Path.GetRelativePath(dir, e) + " " + (File.Exists(e) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(e))) : "")));

    private static string InRepository(params string[] path)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "install", "linux"))) d = d.Parent;
        Assert.NotNull(d);
        return Path.Combine([d!.FullName, .. path]);
    }

    // ── Running them ─────────────────────────────────────────────────────────

    private static string ForScript(string script, string path) =>
        OperatingSystem.IsWindows() && script == Shell ? $"/{char.ToLowerInvariant(path[0])}{path[2..].Replace('\\', '/')}" : path;

    private async Task<(int Exit, string Output)> Run(
        string script, int? port = null, string? data = null, bool uninstall = false, string? answer = null, string? shared = null,
        bool lockedConfig = false)
    {
        bool shell = script == Shell;
        var start = new ProcessStartInfo(shell ? Bash() : "pwsh")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _root,
        };
        string runner = Path.Combine(_root, "run-" + script);
        foreach (string arg in shell ? new[] { ForScript(script, runner) } : new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner })
            start.ArgumentList.Add(arg);

        Option("--install-dir", "-InstallDir", ForScript(script, Program));
        if (!shell) Option("", "-ServiceName", "AmetoInstallScriptTests");   // not one that may be on this machine
        if (port is not null) Option("--port", "-HttpPort", port.Value.ToString());
        if (data is not null) Option("--data", "-DataDirectory", ForScript(script, data));
        if (uninstall) start.ArgumentList.Add(shell ? "--uninstall" : "-Uninstall");

        start.Environment["TEST_SCRIPT"]   = ForScript(script, Path.Combine(Bundle, script));
        start.Environment["TEST_SERVICE"]  = ForScript(script, Service);
        start.Environment["TEST_CALLS"]    = ForScript(script, Calls);
        start.Environment["TEST_RIGHTS"]   = ForScript(script, Rights);
        start.Environment["TEST_SHARED"]   = shared is null ? "" : ForScript(script, shared);
        start.Environment["TEST_LOCKED"]   = lockedConfig ? "1" : "0";
        start.Environment["TEST_SYSTEM"]   = WorkingDirectory(script);
        start.Environment["TEST_TERMINAL"] = answer is null ? "0" : "1";
        start.Environment["TEST_ANSWER"]   = answer ?? "yes";   // without a terminal nobody may take it

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync((answer ?? "yes") + "\n");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"{script} did not end. It said: {await output}{await errors}");
        }
        return (process.ExitCode, await output + await errors);

        void Option(string inShell, string inPowerShell, string value)
        {
            start.ArgumentList.Add(shell ? inShell : inPowerShell);
            start.ArgumentList.Add(value);
        }
    }

    /// <summary>On Windows the bash of Git by its path: the one in PATH may be that of WSL.</summary>
    private static string Bash()
    {
        if (!OperatingSystem.IsWindows()) return "bash";
        using var git = Process.Start(new ProcessStartInfo("git", "--exec-path") { RedirectStandardOutput = true })!;
        string core = git.StandardOutput.ReadToEnd().Trim();   // …/Git/mingw64/libexec/git-core
        string bash = Path.GetFullPath(Path.Combine(core, "..", "..", "..", "bin", "bash.exe"));
        Assert.True(File.Exists(bash), $"no bash of Git at {bash}");
        return bash;
    }

    /// <summary>In place of root, the users of the host and systemd, whose answers come from the unit file.</summary>
    private const string ShellStandIns = """
        source "$TEST_SCRIPT"
        UNIT_DIR="$(dirname "$TEST_SERVICE")"
        require_root() { :; }
        has_terminal() { [[ "$TEST_TERMINAL" == 1 ]]; }
        chmod() { echo "$*" >> "$TEST_RIGHTS"; command chmod "$@"; }
        if [[ -n "$TEST_SHARED" ]]; then
            SERVICE_USER="$(command id -un)"   # the files are of who runs the tests
            shared_directory() { [[ "$1" -ef "$TEST_SHARED" ]]; }
        fi
        sleep() { :; }; id() { :; }; useradd() { :; }; userdel() { :; }
        chown() { [[ "$1" != :* || "$TEST_LOCKED" != 1 ]]; }   # :group is asked for config.yml alone
        journalctl() { echo "Listening on: http://localhost"; }
        systemctl() {
            if [[ "$1" != show ]]; then echo "$*" >> "$TEST_CALLS"; return 0; fi
            [[ -f "$TEST_SERVICE" ]] || return 0
            case "$4" in
                FragmentPath)     echo "$TEST_SERVICE" ;;
                WorkingDirectory) sed -n 's/^WorkingDirectory=//p' "$TEST_SERVICE" ;;
                ExecStart)        sed -nE 's/^ExecStart="?([^"]*)"?$/{ path=\1 ; argv[]=\1 ; ignore_errors=no }/p' "$TEST_SERVICE" ;;
            esac
        }
        main "$@"

        """;

    /// <summary>In place of an administrator and the service manager: the service is a file with its command line.</summary>
    private const string PowerShellStandIns = """
        function global:Get-Service {
            if (Test-Path -LiteralPath $env:TEST_SERVICE) {
                [pscustomobject]@{ Status = 'Running' } | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {} -PassThru
            }
        }
        function global:Get-CimInstance { [pscustomobject]@{ ProcessId = 0; PathName = Get-Content -LiteralPath $env:TEST_SERVICE } }
        function global:Invoke-CimMethod { [pscustomobject]@{ ReturnValue = 0 } }
        function global:New-Service { param($Name, $BinaryPathName, $DisplayName, $Description, $StartupType) Set-Content -LiteralPath $env:TEST_SERVICE $BinaryPathName }
        function global:sc.exe { Remove-Item -LiteralPath $env:TEST_SERVICE }
        function global:Set-Service   { Add-Content -LiteralPath $env:TEST_CALLS "set" }
        function global:Start-Service { Add-Content -LiteralPath $env:TEST_CALLS "start" }
        function global:Stop-Service  { Add-Content -LiteralPath $env:TEST_CALLS "stop" }
        function global:Start-Sleep { }
        function global:Get-Acl { [pscustomobject]@{} | Add-Member -MemberType ScriptMethod -Name SetAccessRule -Value {} -PassThru }
        function global:Set-Acl { }
        function global:Read-Host { param($Prompt) Write-Host $Prompt; if ($Prompt -like '*Update existing*') { 'y' } else { $env:TEST_ANSWER } }
        $global:LASTEXITCODE = 0
        & $env:TEST_SCRIPT @args
        exit $LASTEXITCODE

        """;
}
