using static ScriptManager.Win32.ChildSessionProcessLauncher;

namespace ScriptManager.Tests;

public sealed class ChildAgentLaunchTests
{
    [Fact]
    public async Task MissingDesktopIsReportedBeforeThePipeTimeout()
    {
        var failure = SessionLaunchResult.Fail("no anchor") with { MissingDesktop = true };
        var pipe = new TaskCompletionSource<bool>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentLaunchTask.ObserveAsync(pipe.Task, () => (3, failure.HelperExitCode), default)
                .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("explorer.exe/sihost.exe", error.Message);
    }

    [Fact]
    public async Task SubmittedTaskCanFailBeforeHelperStarts()
    {
        var reads = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentLaunchTask.ObserveAsync(new TaskCompletionSource<bool>().Task,
                () => ++reads == 1 ? (3, 0x41303) : (3, unchecked((int)0x80070005)), default)
                .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("0x80070005", error.Message);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 1)]
    [InlineData(3, 0x41325)]
    [InlineData(3, 0x41301)]
    [InlineData(3, 0)]
    public async Task PendingOrSuccessfulLaunchStillRequiresAnAgent(int state, int result)
    {
        var pipe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = AgentLaunchTask.ObserveAsync(pipe.Task, () => (state, result), default);
        Assert.False(wait.IsCompleted);
        pipe.SetResult(true);
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task UnavailableSchedulerPreservesPipeTimeoutAndCancellation()
    {
        var pipe = new TaskCompletionSource<bool>();
        var wait = AgentLaunchTask.ObserveAsync(pipe.Task, () => throw new UnauthorizedAccessException(), default);
        pipe.SetResult(false);
        Assert.False(await wait);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AgentLaunchTask.ObserveAsync(Task.FromCanceled<bool>(cancel.Token), () => (3, 1), cancel.Token));
    }
}
