using Ameto.Testing;
using Microsoft.Extensions.Configuration;

namespace Ameto.Integration.Tests;

/// <summary>
/// How <c>config.yml</c> is read, through the same three sources in the same order as
/// <c>Program.cs</c>. The YAML provider is compiled against YamlDotNet 13 and runs on the newer one
/// <c>Ameto.Server.csproj</c> pins, so a version that reads a file differently, or has lost a member
/// the provider calls, shows here.
/// </summary>
public sealed class ConfigFileTests : IDisposable
{
    /// <summary>How long a changed file may take to be read again; it only bounds a failure.</summary>
    private static readonly TimeSpan ReloadPatience = TimeSpan.FromSeconds(30);

    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-config-").FullName;

    private string ConfigPath => Path.Combine(_dir, "config.yml");

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private IConfigurationRoot Build(params string[] args) => new ConfigurationBuilder()
        .AddYamlFile(ConfigPath, optional: false, reloadOnChange: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args)
        .Build();

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Every_shape_a_config_file_uses_is_read(string newLine)
    {
        File.WriteAllText(ConfigPath, """
            # a comment before anything else
            Shapes:
              Number: 67108864   # 64 MB
              Path: C:\ProgramData\Ameto
              Url: http://ameto:5341/x#not-a-comment
              Quoted: "00:05:00"
              Escaped: "tab\there # not a comment"
              Single: 'it''s C:\raw'
              Empty: ""
              Null: null
              # a comment between two keys
              Section:
                Inner:
                  Deep: true
              Flow: ["127.0.0.1", "::1", plain]
              None: []
              Block:
                - one
                - Name: two
              Literal: |
                first
                  second

                third
              Folded: >-
                one
                line
              Last: end
            """.ReplaceLineEndings(newLine));

        var root = Build();
        using var _ = root as IDisposable;
        var shapes = root.GetSection("Shapes");

        Assert.Equal("67108864", shapes["Number"]);
        Assert.Equal(@"C:\ProgramData\Ameto", shapes["Path"]);
        Assert.Equal("http://ameto:5341/x#not-a-comment", shapes["Url"]);
        Assert.Equal("00:05:00", shapes["Quoted"]);
        Assert.Equal("tab\there # not a comment", shapes["Escaped"]);
        Assert.Equal(@"it's C:\raw", shapes["Single"]);
        Assert.Equal("", shapes["Empty"]);
        Assert.Null(shapes["Null"]);
        Assert.Equal("true", shapes["Section:Inner:Deep"]);
        Assert.Equal(["127.0.0.1", "::1", "plain"], shapes.GetSection("Flow").Get<string[]>()!);
        Assert.Empty(shapes.GetSection("None").GetChildren());
        Assert.Equal("one", shapes["Block:0"]);
        Assert.Equal("two", shapes["Block:1:Name"]);
        Assert.Equal("first\n  second\n\nthird\n", shapes["Literal"]);
        Assert.Equal("one line", shapes["Folded"]);
        Assert.Equal("end", shapes["Last"]);
    }

    [Fact]
    public void A_changed_file_is_read_again_and_never_wins_over_the_environment_or_the_command_line()
    {
        // A section of its own: a variable under Ameto__ would reach the hosts other tests start.
        const string variable = "ConfigFileTests__Env";
        File.WriteAllText(ConfigPath, "ConfigFileTests:\n  File: 1\n  Env: 1\n  Args: 1\n");
        Environment.SetEnvironmentVariable(variable, "from-env");
        try
        {
            var root = Build("--ConfigFileTests:Args=from-args");
            using var _ = root as IDisposable;
            var section = root.GetSection("ConfigFileTests");
            Assert.Equal(("1", "from-env", "from-args"), (section["File"], section["Env"], section["Args"]));

            File.WriteAllText(ConfigPath, "ConfigFileTests:\n  File: 2\n  Env: 2\n  Args: 2\n");

            Assert.True(SpinWait.SpinUntil(() => section["File"] == "2", ReloadPatience), "The changed file was not read again.");
            Assert.Equal(("from-env", "from-args"), (section["Env"], section["Args"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }
}
