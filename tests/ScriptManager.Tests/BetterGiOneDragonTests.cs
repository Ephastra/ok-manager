using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using Xunit;

namespace ScriptManager.Tests;

public sealed class BetterGiOneDragonTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ok-manager-bgi-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void SupportsProfiles_MatchesStartOneDragonManifestsOnly()
    {
        Assert.True(BetterGiOneDragonService.SupportsProfiles(new ScriptManifest { QueueArguments = "startOneDragon" }));
        Assert.True(BetterGiOneDragonService.SupportsProfiles(new ScriptManifest { QueueArguments = "STARTONEDRAGON --extra" }));
        Assert.False(BetterGiOneDragonService.SupportsProfiles(new ScriptManifest { QueueArguments = "--autostart --quit-after-run" }));
        Assert.False(BetterGiOneDragonService.SupportsProfiles(new ScriptManifest { QueueArguments = null }));
    }

    [Fact]
    public void LoadProfileNames_ReadsNameFieldAndFallsBackToFilename()
    {
        var dir = Path.Combine(_tempRoot, "User", "OneDragon");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.json"), """{"Name":"默认配置"}""");
        File.WriteAllText(Path.Combine(dir, "b.json"), """{"Name":"Account B"}""");
        File.WriteAllText(Path.Combine(dir, "fallback_only.json"), """{}""");

        var names = BetterGiOneDragonService.LoadProfileNames(_tempRoot);

        Assert.Equal(["默认配置", "Account B", "fallback_only"], names);
    }

    [Fact]
    public void LoadProfileNames_ReturnsEmptyWhenDirectoryMissing()
    {
        Assert.Empty(BetterGiOneDragonService.LoadProfileNames(Path.Combine(_tempRoot, "missing")));
    }

    [Fact]
    public void AppendProfileArgument_QuotesProfileName()
    {
        Assert.Equal("startOneDragon \"默认配置\"", BetterGiOneDragonService.AppendProfileArgument("startOneDragon", "默认配置"));
        Assert.Equal("startOneDragon \"Account B\"", BetterGiOneDragonService.AppendProfileArgument("startOneDragon", "Account B"));
        Assert.Equal("startOneDragon \"config1\"", BetterGiOneDragonService.AppendProfileArgument(null, "config1"));
    }
}
