using System.Reflection;
using Ameto.Core;

namespace Ameto.Core.Tests;

/// <summary>
/// An option an operator cannot find is an option they do not have. README points at
/// <c>docs/CONFIGURATION.md</c> and nothing else, so a setting absent from that file is absent
/// full stop — and two of them were: <c>Ameto:Query</c> had no section at all, which is where the
/// search budgets live (and where, then, the settings of an index cache since removed did).
///
/// <para>This is a drift guard, not a style check. It asks only that every settable option of the
/// groups below appears BY NAME in the reference, and that the shipped
/// <c>config.yml</c> and the compose example carry the block an operator would copy from.
/// Computed properties (<c>EffectiveRegexCacheBytes</c>) are not settings and are skipped.</para>
/// </summary>
public sealed class ConfigurationDocsTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "docs", "CONFIGURATION.md")))
            d = d.Parent;

        Assert.NotNull(d);
        return d!.FullName;
    }

    private static string Read(params string[] relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), Path.Combine(relative)));

    [Fact]
    public void Every_settable_query_ingestion_updates_and_limits_option_is_documented()
    {
        string doc = Read("docs", "CONFIGURATION.md");
        var missing = new List<string>();

        foreach (var type in new[] { typeof(QueryOptions), typeof(IngestionOptions), typeof(UpdatesOptions), typeof(LimitsOptions) })
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanWrite) continue;                  // computed, not a setting
                if (!doc.Contains(p.Name, StringComparison.Ordinal)) missing.Add($"{type.Name}.{p.Name}");
            }

        Assert.True(missing.Count == 0,
            "docs/CONFIGURATION.md does not mention " + string.Join(", ", missing));
    }

    [Fact]
    public void The_query_section_exists_and_says_what_unset_derives()
    {
        string doc = Read("docs", "CONFIGURATION.md");

        Assert.Contains("## Query options (`Ameto:Query`)", doc, StringComparison.Ordinal);
        Assert.Contains("`RegexCacheBytes` | long | *unset*", doc, StringComparison.Ordinal);
    }

    /// <summary>
    /// A setting that is no longer read is the one an operator still has in a file. The reference
    /// says which they are and that leaving them costs nothing — and lists none of them as a
    /// setting any more, in the table or in the full example.
    /// </summary>
    [Fact]
    public void The_settings_of_the_removed_index_are_named_as_no_longer_read()
    {
        string doc = Read("docs", "CONFIGURATION.md");

        int note = doc.IndexOf("**Upgrading — two settings are no longer read.**", StringComparison.Ordinal);
        Assert.True(note >= 0, "docs/CONFIGURATION.md does not say which settings are no longer read");
        int end = doc.IndexOf('\n', note);
        string said = doc[note..(end < 0 ? doc.Length : end)];

        foreach (string key in new[] { "Query:IndexCacheBytes", "Query:IndexCacheIdleEvict" })
            Assert.Contains("`" + key + "`", said, StringComparison.Ordinal);
        Assert.Contains("ignored", said, StringComparison.Ordinal);

        foreach (string row in new[] { "| `IndexCacheBytes`", "| `IndexCacheIdleEvict`", "IndexCacheBytes:", "IndexCacheIdleEvict:" })
            Assert.DoesNotContain(row, doc, StringComparison.Ordinal);
    }

    /// <summary>Notifications have no links until it is set, and nothing on the screens says so: it has to be found here.</summary>
    [Fact]
    public void The_address_that_links_begin_with_is_in_the_reference_and_in_both_examples()
    {
        Assert.Contains("| `PublicUrl` | string |", Read("docs", "CONFIGURATION.md"), StringComparison.Ordinal);
        Assert.Contains("# PublicUrl: \"https://", Read("src", "Ameto.Server", "config.yml"), StringComparison.Ordinal);
        Assert.Contains("# Ameto__PublicUrl: \"https://", Read("install", "docker", "docker-compose.example.yml"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The limits are for an install as a service, and there <c>config.yml</c> is the one an installer
    /// wrote: a key missing from it is a setting its owner never hears of.
    /// </summary>
    [Fact]
    public void Every_config_an_install_starts_from_carries_the_limits_block()
    {
        foreach (string file in new[]
                 {
                     Read("src", "Ameto.Server", "config.yml"),
                     Read("install", "linux", "install.sh"),
                     Read("install", "windows", "install.ps1"),
                     Read("install", "windows", "ameto.iss"),
                 })
            foreach (string key in new[] { "  Limits:", "    CpuCores: 0", "    MemoryMB: 0" })
                Assert.Contains(key, file, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_config_and_the_compose_example_carry_the_query_block()
    {
        Assert.Contains("Query:", Read("src", "Ameto.Server", "config.yml"), StringComparison.Ordinal);

        string compose = Read("install", "docker", "docker-compose.example.yml");
        Assert.Contains("Ameto__Query__Timeout", compose, StringComparison.Ordinal);
        Assert.Contains("Ameto__Query__MaxConcurrent", compose, StringComparison.Ordinal);

        // Neither offers a setting the server no longer reads.
        foreach (string file in new[] { compose, Read("src", "Ameto.Server", "config.yml") })
        {
            Assert.DoesNotContain("IndexCache", file, StringComparison.Ordinal);
        }
    }
}
