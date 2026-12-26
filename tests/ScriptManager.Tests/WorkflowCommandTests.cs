using ScriptManager.Core.Workflows;
using ScriptManager.Win32;
using Xunit;

namespace ScriptManager.Tests;

public sealed class WorkflowCommandTests
{
    [Fact]
    public void DefaultSurvivesReloadAndRenameButIsNeverGuessed()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new WorkflowStore(dir);
            var plan = new WorkflowPlan { Name = "游戏日常", IsDefault = true };
            var second = new WorkflowPlan { Name = "Night 1" };
            store.Save([second, plan, plan.Duplicate()]);
            var plans = store.Load().ToList();
            plans[1].Name = "改名";
            Assert.Equal(plan.Id, WorkflowPlan.ResolveRequest(plans, null, out _)?.Id);
            Assert.Equal(second.Id, WorkflowPlan.ResolveRequest(plans, "night 1", out _)?.Id);
            Assert.Null(WorkflowPlan.ResolveRequest(plans, "不存在", out _));
            plans[0].Name = "改名";
            Assert.Null(WorkflowPlan.ResolveRequest(plans, "改名", out _));
            plans[0].IsDefault = true;
            Assert.Null(WorkflowPlan.ResolveRequest(plans, null, out _));
            plans.Clear();
            Assert.Null(WorkflowPlan.ResolveRequest(plans, null, out _));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvalidInputNeverFallsBackToDefault()
    {
        string[][] invalid = [["--run-plan"], ["--run-plan", " "], ["--run-plan", "x\ny"],
            ["--run-plan", "--run-queue"], ["--run-queue", "--run-queue"], ["--run-plan", "a", "b"],
            ["--run-plan", new string('a', 513)], ["--run-plan=bad"], ["--run-queue", "--run-plan", "a"]];
        foreach (var args in invalid) Assert.False(WorkflowCommand.TryParse(args, out _));
        Assert.False(WorkflowCommand.TryDecode("ACTIVATE_AND_RUN_PLAN:", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("晚间 日常:1")]
    public void ColdAndForwardedCommandsWaitForInitializationAndDispatchOnce(string? name)
    {
        string[] args = name == null ? ["--RUN-QUEUE"] : ["--run-plan", name];
        Assert.True(WorkflowCommand.TryParse(args, out var startup));
        Assert.True(WorkflowCommand.TryParse([], out var activate));
        Assert.Equal(SingleInstanceGuard.ActivateCommand, activate.ToPipe());
        var inbox = new WorkflowInbox();
        var received = new List<WorkflowCommand>();
        inbox.Receive(activate.ToPipe());
        Assert.Empty(received);
        inbox.Start(startup, received.Add, received.Add);
        inbox.Start(startup, received.Add, received.Add);
        inbox.Receive(startup.ToPipe());
        Assert.Equal(new WorkflowCommand(true, name), startup);
        Assert.Equal([startup, activate, startup], received);
    }

    [Fact]
    public void PipeAcknowledgesAcceptedCommandsOnlyAndSurvivesMalformedRequests()
    {
        string id = Guid.NewGuid().ToString("N");
        using var guard = SingleInstanceGuard.TryAcquire(mutexName: $@"Local\Workflow-{id}", pipeName: id);
        Assert.NotNull(guard);
        var inbox = new WorkflowInbox();
        guard.StartListening(inbox.Receive);
        bool Send(string command) => SingleInstanceGuard.NotifyExistingInstance(command, TimeSpan.FromSeconds(4), id);
        Assert.False(Send("ACTIVATE_AND_RUN_PLAN:"));
        Assert.True(Send(SingleInstanceGuard.ActivateAndRunQueueCommand));
        var named = new WorkflowCommand(true, new string('测', 500));
        Assert.True(Send(named.ToPipe()));
        var received = new List<WorkflowCommand>();
        inbox.Start(default, received.Add, received.Add);
        Assert.Equal([new WorkflowCommand(true, null), named], received);
    }
}
