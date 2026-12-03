using System.Text.RegularExpressions;
using Jarvis.Api;
using Jarvis.Orchestrator.Forge;
using Microsoft.Extensions.Configuration;

namespace Jarvis.Tests;

// The availability generation never certifies an unknown history: every reload invalidates, read-observed changes
// invalidate, and each process has a fresh host instance. No production code writes Forge:Enabled at runtime.
public sealed class ForgeAvailabilityGenerationTests
{
    private static (IConfigurationRoot Root, ForgeSettings Settings) Build(bool enabled = true)
    {
        var root = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [ConfigKeys.ForgeEnabled] = enabled ? "true" : "false" }).Build();
        return (root, new ForgeSettings(root));
    }

    [Fact]
    public void An_unchanged_configuration_keeps_the_same_snapshot()
    {
        var (_, settings) = Build();
        var first = settings.Snapshot;
        Assert.True(first.Enabled); Assert.NotEqual(Guid.Empty, first.HostInstance);
        Assert.Equal(first, settings.Snapshot);
    }

    [Fact]
    public void A_disable_then_enable_coalesced_into_one_reload_still_changes_the_generation()
    {
        var (root, settings) = Build();
        var before = settings.Snapshot;
        root[ConfigKeys.ForgeEnabled] = "false"; root[ConfigKeys.ForgeEnabled] = "true";   // no read in between
        root.Reload();                                                                     // one coalesced reload
        var after = settings.Snapshot;
        Assert.True(after.Enabled);
        Assert.NotEqual(before.Generation, after.Generation);
    }

    [Fact]
    public void A_same_value_reload_also_changes_the_generation()
    {
        var (root, settings) = Build();
        var before = settings.Snapshot.Generation;
        root.Reload();
        Assert.NotEqual(before, settings.Snapshot.Generation);
    }

    [Fact]
    public void A_read_observed_change_changes_the_generation()
    {
        var (root, settings) = Build();
        var before = settings.Snapshot.Generation;
        root[ConfigKeys.ForgeEnabled] = "false";   // in-memory write without a reload
        var after = settings.Snapshot;
        Assert.False(after.Enabled); Assert.NotEqual(before, after.Generation);
    }

    [Fact]
    public void Each_process_has_a_fresh_host_instance_and_unknown_implementations_prove_nothing()
    {
        Assert.NotEqual(Build().Settings.HostInstance, Build().Settings.HostInstance);
        IForgeAvailability legacy = new LegacyAvailability();
        Assert.Equal(Guid.Empty, legacy.Snapshot.HostInstance);   // continuity checks must fail closed on an empty host
    }

    private sealed class LegacyAvailability : IForgeAvailability { public bool Enabled => true; }

    // Language practice (S3 design): off by default, never on while Forge is off, and watched like the Forge switch itself.
    [Fact]
    public void Language_practice_is_off_by_default_follows_Forge_and_changes_the_generation_when_it_changes()
    {
        var (root, settings) = Build();
        var first = settings.Snapshot;
        Assert.False(first.LanguagePracticeEnabled);
        Assert.Equal("Forge:LanguagePractice:Enabled", ConfigKeys.ForgeLanguagePracticeEnabled);
        root[ConfigKeys.ForgeLanguagePracticeEnabled] = "true";                 // an in-memory write without a reload
        var on = settings.Snapshot;
        Assert.True(on.LanguagePracticeEnabled); Assert.NotEqual(first.Generation, on.Generation);
        Assert.Equal(on, settings.Snapshot);                                        // unchanged: the same snapshot
        root[ConfigKeys.ForgeLanguagePracticeEnabled] = "false";
        var off = settings.Snapshot;
        Assert.False(off.LanguagePracticeEnabled); Assert.NotEqual(on.Generation, off.Generation);
        // Never on while Forge itself is off, whatever the key says.
        root[ConfigKeys.ForgeLanguagePracticeEnabled] = "true"; root[ConfigKeys.ForgeEnabled] = "false";
        var forgeOff = settings.Snapshot;
        Assert.Equal((false, false), (forgeOff.Enabled, forgeOff.LanguagePracticeEnabled));
        // A malformed value is off, and an implementation that says nothing about it reports off.
        root[ConfigKeys.ForgeEnabled] = "true";
        foreach (var malformed in new[] { "", " ", "yes", "1", "enabled" })
        {
            root[ConfigKeys.ForgeLanguagePracticeEnabled] = malformed;
            Assert.False(settings.Snapshot.LanguagePracticeEnabled);
        }
        root[ConfigKeys.ForgeLanguagePracticeEnabled] = "True";
        Assert.True(settings.Snapshot.LanguagePracticeEnabled);
        Assert.False(((IForgeAvailability)new LegacyAvailability()).Snapshot.LanguagePracticeEnabled);
    }

    [Fact]
    public void No_production_code_writes_Forge_availability_at_runtime()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src"))) directory = directory.Parent;
        Assert.NotNull(directory);
        const string keys = @"(ConfigKeys\.ForgeEnabled|""Forge:Enabled""|ConfigKeys\.ForgeLanguagePracticeEnabled|""Forge:LanguagePractice:Enabled"")";
        var writer = new Regex(@"\[\s*" + keys + @"\s*\]\s*=(?!=)|\.Set\(\s*" + keys, RegexOptions.CultureInvariant);
        // The pattern itself catches a write to either key.
        Assert.Matches(writer, "configuration[ConfigKeys.ForgeLanguagePracticeEnabled] = \"true\";");
        Assert.Matches(writer, "root[\"Forge:Enabled\"] = \"false\";");
        Assert.DoesNotMatch(writer, "if (configuration[ConfigKeys.ForgeLanguagePracticeEnabled] == \"true\")");
        var offenders = Directory.EnumerateFiles(Path.Combine(directory.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && writer.IsMatch(File.ReadAllText(f))).ToArray();
        Assert.Empty(offenders);
    }
}
