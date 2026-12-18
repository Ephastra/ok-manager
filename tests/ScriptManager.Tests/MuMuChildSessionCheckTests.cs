using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class MuMuChildSessionCheckTests
{
    [Theory]
    [InlineData("MuMuNxDevice")]
    [InlineData("MuMuPlayer")]
    [InlineData("MuMuPlayerGlobal")]
    [InlineData("MuMuVMM")]
    [InlineData("MuMuVMMHeadless")]
    [InlineData("NemuPlayer")]
    [InlineData("NemuHeadless")]
    public void DetectsRunningInstanceProcess(string running)
    {
        Assert.True(MuMuChildSessionCheck.IsMuMuInstanceRunning(name => name == running ? 1 : 0));
    }

    [Theory]
    [InlineData(@"\MuMuPlayerStart", true)]
    [InlineData(@"\NetEase\mumu_remote", true)]
    [InlineData(@"\NemuAutoStart", true)]
    [InlineData(@"\OneDrive Standalone Update Task", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RecognizesMuMuLogonTasks(string? taskPath, bool expected)
    {
        Assert.Equal(expected, MuMuChildSessionCheck.IsMuMuLogonTask(taskPath));
    }

    [Theory]
    [InlineData("GameViewer", true, false)]
    [InlineData("GameViewerService", false, true)]
    [InlineData("MuMuRemoteService", false, false)]
    public void DetectsUuClientSeparatelyFromResidentServices(string running, bool client, bool service)
    {
        Assert.Equal((client, service), MuMuChildSessionCheck.GetUuRemoteState(name => name == running ? 1 : 0));
        Assert.Equal((true, false), MuMuChildSessionCheck.GetUuRemoteState(name =>
            name == "GameViewer" ? 1 : throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, true)]
    public async Task FreshLogonWithMuMuRequiresConsentOnlyForActiveUuClient(
        bool client, bool automatic, bool consent, bool expected)
    {
        var prompted = false;
        int Count(string name) => name == "MuMuNxDevice" || name == "GameViewerService" || (client && name == "GameViewer") ? 1 : 0;
        var allowed = await MuMuChildSessionCheck.AllowUuLogonAsync(false, automatic, () =>
        {
            prompted = true;
            return Task.FromResult(consent);
        }, (c, s) => Assert.Equal((client, true), (c, s)), Count);

        Assert.Equal(expected, allowed);
        Assert.Equal(client && !automatic, prompted);
        Assert.Equal(!client, await MuMuChildSessionCheck.AllowUuLogonAsync(false, false, null, (_, _) => { }, Count));
    }

    [Fact]
    public async Task UuDoesNotBlockReusedSessionOrLogonWithoutMuMu()
    {
        Assert.True(await MuMuChildSessionCheck.AllowUuLogonAsync(true, true, null,
            (_, _) => Assert.Fail(), _ => throw new Exception("No scan needed")));
        Assert.True(await MuMuChildSessionCheck.AllowUuLogonAsync(false, true, null,
            (_, _) => Assert.Fail(), name => name == "GameViewer" ? 1 : 0));
    }

    [Fact]
    public void ManagerAloneIsNotAnInstance()
    {
        // MuMuNxMain (the multi-instance manager) survives a Child Session logon; only instances are closed.
        Assert.False(MuMuChildSessionCheck.IsMuMuInstanceRunning(name => name == "MuMuNxMain" ? 1 : 0));
    }

    [Fact]
    public void ProcessListErrorsCountAsNotRunning()
    {
        Assert.False(MuMuChildSessionCheck.IsMuMuInstanceRunning(_ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)] // the remote service is paused for the logon (#14)
    public void WarnsOnlyBeforeANewLogonWithMuMuRunningThatCannotBeProtected(
        bool childSessionActive, bool mumuRunning, bool canPause, bool expected)
    {
        var checkedMuMu = false;
        var result = MuMuChildSessionCheck.ShouldWarn(childSessionActive, () => { checkedMuMu = true; return mumuRunning; },
            () => canPause);

        Assert.Equal(expected, result);
        // An active Child Session skips the process scan entirely.
        Assert.Equal(!childSessionActive, checkedMuMu);
    }
}
