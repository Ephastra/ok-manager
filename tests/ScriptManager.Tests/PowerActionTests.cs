using System.Runtime.InteropServices;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Models;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class PowerActionTests
{
    [Theory]
    [InlineData(false, 5, "GetLastError=5 (0x00000005)")]
    [InlineData(true, -1073741823, "GetLastError=3221225473 (0xC0000001)")]
    [InlineData(false, 0, "GetLastError=0 (0x00000000)")]
    public void FailedSuspendPreservesLastErrorAndAllowsWakeTimers(bool hibernate, int code, string expected)
    {
        var result = SystemPowerService.TrySuspend(hibernate, (requested, force, disableWake) =>
        {
            Assert.Equal(hibernate, requested);
            Assert.False(force);
            Assert.False(disableWake);
            Marshal.SetLastPInvokeError(code);
            return false;
        });
        Assert.False(result.Success);
        Assert.StartsWith($"SetSuspendState=0, {expected}", result.ErrorMessage);
        if (code == 0) Assert.Equal($"SetSuspendState=0, {expected}", result.ErrorMessage);
        Assert.Equal((true, (string?)null), SystemPowerService.TrySuspend(hibernate, (_, _, _) => true));
    }

    [Fact]
    public void SuspendMessageDropsUnexpandedWindowsTemplatesOnly()
    {
        var raw = "SetSuspendState=0, GetLastError=317 (0x0000013D)";
        Assert.Equal(raw, SystemPowerService.FormatSuspendError(317, "系统无法在消息文件中为 %2 找到消息号为 0x%1 的消息文本。"));
        Assert.Equal(raw, SystemPowerService.FormatSuspendError(317, "  "));
        Assert.Equal(raw + " — Access denied", SystemPowerService.FormatSuspendError(317, "Access denied"));
    }

    [Theory]
    [InlineData(true, 0x80000003u)]
    [InlineData(false, 0x80000001u)]
    public void DisposalWaitsForClearOnTheOwningThreadEvenWhenImmediate(bool display, uint flags)
    {
        var calls = new List<(uint Flags, int Thread)>();
        using var hold = new KeepAwakeHold("fixture", display, state =>
        {
            calls.Add((state, Environment.CurrentManagedThreadId));
            return 1;
        });
        hold.Dispose();
        Assert.True(hold.IsReleased);
        hold.Dispose();
        Assert.Equal(2, calls.Count);
        Assert.Equal(flags, calls[0].Flags);
        Assert.Equal((0x80000000u, calls[0].Thread), calls[1]);
        Assert.NotEqual(Environment.CurrentManagedThreadId, calls[0].Thread);
    }

    [Fact]
    public async Task ScheduledCountdownCanBeCancelledAndFiresOnlyOnce()
    {
        var settings = new SchedulingSettings { PowerAction = PostQueuePowerAction.Sleep, PowerActionOnlyAfterAutoRun = true };
        Assert.False(settings.ShouldStartPowerCountdown(false, false, 1));
        Assert.False(settings.ShouldStartPowerCountdown(true, true, 1));
        Assert.False(settings.ShouldStartPowerCountdown(true, false, 0));
        Assert.True(settings.ShouldStartPowerCountdown(true, false, 1));
        var actions = new List<PostQueuePowerAction>();
        var countdown = new PowerCountdownViewModel
        {
            ExecuteHandler = action => { actions.Add(action); return Task.CompletedTask; }
        };
        countdown.Start(settings.PowerAction, 60);
        Assert.Equal(60, countdown.RemainingSeconds);
        Assert.True(countdown.CancelIfActive());
        await countdown.RunNowCommand.ExecuteAsync(null);
        Assert.Empty(actions);
        countdown.Start(settings.PowerAction, 60);
        await countdown.RunNowCommand.ExecuteAsync(null);
        await countdown.RunNowCommand.ExecuteAsync(null);
        Assert.False(countdown.IsActive);
        Assert.Equal(PostQueuePowerAction.Sleep, Assert.Single(actions));
    }
}
