using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class InteractiveDesktopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedReadinessRequiresFiveNewSamples(bool shellInterrupted)
    {
        int samples = 0, inputs = 0;
        bool Shell() => ++samples != 4 || !shellInterrupted;
        bool Input() => ++inputs != 4 || shellInterrupted;
        Assert.True(await InteractiveDesktop.WaitAsync(TimeSpan.FromSeconds(5), default, Shell, Input, 1));
        Assert.Equal(9, samples);
        Assert.Equal(shellInterrupted ? 8 : 9, inputs);
    }

    [Fact]
    public async Task SingleSampleIsNotEnoughEvenIfReady()
    {
        Assert.False(await InteractiveDesktop.WaitAsync(TimeSpan.Zero, default, () => true, () => true));
    }

    [Fact]
    public async Task CancellationWhileLockedStopsPolling()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InteractiveDesktop.WaitAsync(TimeSpan.FromSeconds(30), stop.Token, () => true, () =>
            {
                stop.Cancel();
                return false;
            }));
    }
}
