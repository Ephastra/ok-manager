using System.Collections.Concurrent;
using System.Diagnostics;
using ScriptManager.Core.Services;
using ScriptManager.Win32;
using Xunit;

namespace ScriptManager.Tests;

public class ProcessExitHelpersTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task WaitForProcessExitOnlyAsync_ReturnsPromptlyWhenChildHoldsRedirectedStreams(int expectedExitCode)
    {
        using var job = new JobObject();
        var stdout = new ConcurrentQueue<string>();

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("cmd.exe", $"/C echo PARENT_LINE & start \"\" /B ping -n 15 127.0.0.1 & exit /B {expectedExitCode}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) stdout.Enqueue(e.Data);
        };
        process.ErrorDataReceived += (_, _) => { };

        Assert.True(process.Start());
        job.AssignProcess(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await process.WaitForProcessExitOnlyAsync(cts.Token);
        var exitElapsed = sw.Elapsed;

        Assert.True(process.HasExited);
        Assert.Equal(expectedExitCode, process.ExitCode);
        Assert.True(exitElapsed < TimeSpan.FromSeconds(4), $"Expected prompt exit wait, took {exitElapsed}");

        var drained = await process.DrainOutputAndCancelAsync(TimeSpan.FromMilliseconds(250));
        Assert.False(drained);
        Assert.Contains(stdout, line => line.Contains("PARENT_LINE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DrainOutputAndCancelAsync_ReturnsTrueWhenNoChildHoldsStreams()
    {
        var stdout = new ConcurrentQueue<string>();

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("cmd.exe", "/C echo CLEAN_EXIT")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) stdout.Enqueue(e.Data);
        };
        process.ErrorDataReceived += (_, _) => { };

        Assert.True(process.Start());
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForProcessExitOnlyAsync(cts.Token);

        var drained = await process.DrainOutputAndCancelAsync(TimeSpan.FromSeconds(2));
        Assert.True(drained);
        Assert.Equal(0, process.ExitCode);
        Assert.Contains(stdout, line => line.Contains("CLEAN_EXIT", StringComparison.Ordinal));
    }
}
