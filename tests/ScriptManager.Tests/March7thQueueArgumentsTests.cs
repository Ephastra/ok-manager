using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class March7thQueueArgumentsTests : IDisposable
{
    private readonly string _tempRoot;

    public March7thQueueArgumentsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "M7ATests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private void WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void SingleAccountDefault_LeavesQueueArgumentsUnchanged()
    {
        const string baseArgs = "main --non-interactive --after-finish Exit";
        WriteFile("config.yaml", "after_finish: Exit\n");

        Assert.Equal(baseArgs, March7thQueueArguments.Resolve(_tempRoot, baseArgs));
    }

    [Fact]
    public void MultiAccountRotation_AppendsAccountAll()
    {
        WriteFile(Path.Combine("accounts", "accounts.yaml"), """
            accounts:
              - uid: "100001"
                rotate: true
              - uid: "100002"
                rotate: true
            """);

        var resolved = March7thQueueArguments.Resolve(_tempRoot, "main --non-interactive --after-finish Exit");
        Assert.Equal("main --non-interactive --after-finish Exit --account all", resolved);
    }

    [Fact]
    public void SelectedTask_RespectsRotationSupportAndPostRunScripts()
    {
        WriteFile(Path.Combine("accounts", "accounts.yaml"), "rotate: true\n");
        WriteFile("config.yaml", "after_finish: RunScript\n");
        string Resolve(string task) => March7thQueueArguments.Resolve(_tempRoot,
            March7thQueueArguments.WithTask("main --non-interactive --after-finish Exit", task));

        Assert.Equal("daily --non-interactive --account all", Resolve("daily"));
        Assert.Equal("power --non-interactive --account all", Resolve("power"));
        Assert.Equal("game --non-interactive", Resolve("game"));
        Assert.Equal("app_update --non-interactive", Resolve("app_update"));
        Assert.Equal("divergenttemp --non-interactive", Resolve("divergenttemp"));
    }

    [Fact]
    public void CurrentUserdataSettingsTakePriorityOverLegacyRotationAndPostRunActions()
    {
        WriteFile(Path.Combine("accounts", "accounts.yaml"), "rotate: true\n");
        WriteFile("config.yaml", "after_finish: RunScript\n");
        var accounts = Path.Combine("userdata", "accounts", "accounts.yaml");
        WriteFile(accounts, "enabled: false\naccounts:\n  - uid: '123'\n    rotate: true\n");
        WriteFile(Path.Combine("userdata", "config.yaml"), "after_finish: Shutdown\n");
        const string args = "daily --non-interactive --after-finish Exit";
        Assert.Equal(args, March7thQueueArguments.Resolve(_tempRoot, args));

        WriteFile(accounts, "enabled: true\naccounts:\n  - uid: '123'\n    rotate: true\n");
        WriteFile(Path.Combine("userdata", "config.yaml"), "after_finish: RunScript\n");
        Assert.Equal("daily --non-interactive --account all", March7thQueueArguments.Resolve(_tempRoot, args));
    }

    [Fact]
    public void ExplicitAccountOverridesAutomaticRotationWithoutChangingOtherFlags()
    {
        WriteFile(Path.Combine("userdata", "accounts", "accounts.yaml"), "enabled: true\naccounts:\n  - uid: '123456'\n    rotate: true\n");
        const string args = "main --non-interactive --after-finish Exit";
        Assert.Equal(args + " --account all", March7thQueueArguments.Resolve(_tempRoot, args));
        Assert.Equal(args, March7thQueueArguments.Resolve(_tempRoot, args, "current"));
        Assert.Equal(args + " --account 123456", March7thQueueArguments.Resolve(_tempRoot, args, "123456"));
        WriteFile(Path.Combine("userdata", "config.yaml"), "after_finish: RunScript\n");
        Assert.Equal("main --non-interactive --account all", March7thQueueArguments.Resolve(_tempRoot, args, "all"));
        Assert.Throws<ArgumentException>(() => March7thQueueArguments.Resolve(_tempRoot, args, "123 --task other"));
        Assert.Throws<ArgumentException>(() => March7thQueueArguments.Resolve(_tempRoot, "game", "all"));
        Assert.Throws<ArgumentException>(() => March7thQueueArguments.Resolve(_tempRoot, "notify", "123456"));
    }

    [Fact]
    public void RunScriptAfterFinish_DoesNotOverrideWithExit()
    {
        WriteFile("config.yaml", "after_finish: RunScript\n");

        var resolved = March7thQueueArguments.Resolve(_tempRoot, "main --non-interactive --after-finish Exit");
        Assert.Equal("main --non-interactive", resolved);
    }
}
