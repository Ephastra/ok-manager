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
