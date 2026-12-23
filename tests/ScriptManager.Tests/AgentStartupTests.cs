using ScriptManager.Core.Services;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class AgentStartupTests
{
    [Fact]
    public async Task LockedDesktop_FailsOnceWithoutLaunching_AndAllowsImmediateRetry()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var marker = Path.Combine(directory.FullName, "started.txt");
            var request = new AgentMessage
            {
                Type = AgentMessageType.StartScript, ScriptId = "maapetit",
                Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = "/d /c echo started>>started.txt", WorkingDirectory = directory.FullName
            };
            var first = new List<AgentMessage>();
            var retry = new List<AgentMessage>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            async Task Receive(AgentMessage message)
            {
                first.Add(message);
                if (message.Type != AgentMessageType.ScriptExited) return;
                Assert.False(File.Exists(marker));
                // Retry from inside delivery, before the original start task returns.
                await Agent.Program.StartScriptAsync(request, timeout.Token,
                    ct => InteractiveDesktop.WaitAsync(TimeSpan.FromSeconds(5), ct, () => true, () => true, 1),
                    response => { retry.Add(response); return Task.CompletedTask; });
            }

            await Agent.Program.StartScriptAsync(request, timeout.Token,
                ct => InteractiveDesktop.WaitAsync(TimeSpan.Zero, ct, () => true, () => false), Receive);

            var failed = Assert.Single(first, m => m.Type != AgentMessageType.Log);
            Assert.Equal(AgentMessageType.ScriptExited, failed.Type);
            Assert.Equal(-1, failed.ExitCode);
            Assert.False(failed.WasCancelled);
            Assert.Contains("桌面未就绪", failed.Message);
            Assert.Collection(retry.Where(m => m.Type != AgentMessageType.Log),
                started => Assert.Equal(AgentMessageType.ScriptStarted, started.Type),
                exited =>
                {
                    Assert.Equal(AgentMessageType.ScriptExited, exited.Type);
                    Assert.Equal(0, exited.ExitCode);
                });
            Assert.Single(File.ReadAllLines(marker));
        }
        finally { directory.Delete(true); }
    }
}
