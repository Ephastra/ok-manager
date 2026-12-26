using ScriptManager.Core.Workflows;

namespace ScriptManager.Tests;

public sealed class WorkflowStoreSchedulerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private static readonly DateTime Now = new(2026, 12, 22, 8, 0, 15);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void FailedSerializationPreservesPreviousPlanAndCleansTempFile()
    {
        var store = new WorkflowStore(_dir);
        Assert.Empty(store.Load());
        var plan = new WorkflowPlan { Name = "日常", OncePerDay = true };
        store.Save([plan]);
        plan.Name = "更新";
        store.Save([plan]);
        var block = new WorkflowBlock();
        block.Children.Add(block);
        plan.Blocks.Add(block);
        Assert.Throws<System.Text.Json.JsonException>(() => store.Save([plan]));
        var saved = Assert.Single(store.Load());
        Assert.Equal("更新", saved.Name);
        Assert.Empty(saved.Blocks);
        Assert.True(saved.Duplicate().OncePerDay);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void EveryLaunchRunsOncePerProcessAndLegacyLoginIsInactive()
    {
        var launch = new WorkflowPlan { Triggers = [new() { Kind = WorkflowTriggerKind.AppStart }] };
        WorkflowPlan[] plans = [launch,
            new() { Triggers = [new() { Kind = WorkflowTriggerKind.WindowsLogin }] },
            new() { Enabled = false, Triggers = [new() { Kind = WorkflowTriggerKind.AppStart }] },
            new() { Triggers = [new() { Kind = WorkflowTriggerKind.AppStart, Enabled = false }] }];
        for (var i = 0; i < 2; i++)
        {
            var scheduler = new WorkflowScheduler(new(_dir));
            Assert.Same(launch, Assert.Single(scheduler.TakeDue(plans, Now, default)));
            scheduler.Complete(launch.Id, true, Now);
            Assert.Empty(scheduler.TakeDue(plans, Now, default));
        }
    }

    [Fact]
    public void FirstLaunchIsConsumedBeforeCompletionAndOnlyRearmsAtConfiguredReset()
    {
        var plan = new WorkflowPlan { Triggers = [new() { Kind = WorkflowTriggerKind.FirstStartOfDay }] };
        WorkflowScheduler Start() => new(new(_dir), resetHour: 8);
        var before = Now.Date.AddHours(8).AddMinutes(-1);
        var first = Start();
        Assert.Single(first.TakeDue([plan], before, default));
        Assert.Empty(Start().TakeDue([plan], before, default));
        first.Complete(plan.Id, false, before);
        Assert.Empty(Start().TakeDue([plan], before, default));
        Assert.Empty(first.TakeDue([plan], Now, default));
        Assert.Single(Start().TakeDue([plan], Now, default));
        Assert.Empty(Start().TakeDue([plan], Now.AddHours(17), default));
    }
    [Fact]
    public void DailyMinuteAndSuccessfulDaySurviveRestartButFailureAllowsNextTrigger()
    {
        var plan = new WorkflowPlan { OncePerDay = true, Triggers = [
            new() { Kind = WorkflowTriggerKind.Daily, Time = "08:00" },
            new() { Kind = WorkflowTriggerKind.Daily, Time = "09:00" },
            new() { Kind = WorkflowTriggerKind.Daily, Time = "10:00" }] };
        var first = new WorkflowScheduler(new(_dir));
        Assert.Single(first.TakeDue([plan], Now, default));
        first.Complete(plan.Id, false, Now);
        var second = new WorkflowScheduler(new(_dir));
        Assert.Empty(second.TakeDue([plan], Now.AddSeconds(15), default));
        Assert.Single(second.TakeDue([plan], Now.AddHours(1), default));
        second.Complete(plan.Id, true, Now.AddHours(1));
        var third = new WorkflowScheduler(new(_dir));
        // Poll without a matching trigger: the history must not clear itself.
        Assert.Empty(third.TakeDue([plan], Now.AddMinutes(95), default));
        Assert.Empty(third.TakeDue([plan], Now.AddHours(2), default));
        Assert.Single(third.TakeDue([plan], Now.AddDays(1), default));
    }

    [Fact]
    public void IdleSuccessSurvivesMidnightButRearmsAtResetAcrossRestart()
    {
        var plan = new WorkflowPlan { OncePerDay = true, Triggers = [new() { Kind = WorkflowTriggerKind.Idle, IdleMinutes = 15 }] };
        var night = new DateTime(2026, 12, 27, 1, 0, 0);
        var idle = TimeSpan.FromMinutes(20);
        var scheduler = new WorkflowScheduler(new(_dir), 4);
        Assert.Single(scheduler.TakeDue([plan], night, idle));
        scheduler.Complete(plan.Id, true, night);
        scheduler = new(new(_dir), 4);
        Assert.Empty(scheduler.TakeDue([plan], night.AddHours(2), idle));
        Assert.Empty(scheduler.TakeDue([plan], night.AddHours(2.5), default));
        Assert.Single(scheduler.TakeDue([plan], night.AddHours(4), idle));
        scheduler.Complete(plan.Id, true, night.AddHours(4));
        Assert.Empty(new WorkflowScheduler(new(_dir), 4).TakeDue([plan], night.AddDays(1), idle));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(65)]
    public async Task ReleaseDefersScheduledMinuteWithoutConsumingIt(int seconds)
    {
        var now = new DateTime(2026, 12, 27, 7, 59, 55);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<string>();
        var workspace = new ScriptManager.App.ViewModels.WorkflowWorkspace(_dir, null!, 4, () => false, messages.Add,
            (_, _) => Task.FromResult(WorkflowResult.Ok()), new() { Scheduling = new() { KeepAwakeWhileRunning = false } })
            { LocalNow = () => now, ReleaseSession = () => gate.Task };
        var plan = new WorkflowPlan { Name = "scheduled", Triggers = [new() { Kind = WorkflowTriggerKind.Daily, Time = "08:00" }] };
        workspace.Plans.Add(plan);
        var run = workspace.RunAsync(new() { Name = "previous" });
        Assert.False(run.IsCompleted);
        now = now.AddSeconds(6);
        workspace.Poll(); workspace.Poll();
        Assert.False(File.Exists(Path.Combine(_dir, "workflows", "schedule.json")));
        now = now.AddSeconds(seconds);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(messages, m => m == "scheduled：自动执行");
        workspace.Poll();
        Assert.Single(messages, m => m == "scheduled：自动执行");
    }

    [Fact]
    public void IdleRearmsOnlyAfterActivityAndNeverOverlaps()
    {
        var plan = new WorkflowPlan { Triggers = [new() { Kind = WorkflowTriggerKind.Idle, IdleMinutes = 5 }] };
        var scheduler = new WorkflowScheduler(new(_dir));
        List<WorkflowPlan> Poll(int minutes) => scheduler.TakeDue([plan], Now, TimeSpan.FromMinutes(minutes));
        Assert.Single(Poll(5));
        Assert.Empty(Poll(0));
        Assert.Empty(Poll(5));
        scheduler.Complete(plan.Id, true, Now);
        Assert.Empty(Poll(6));
        Assert.Empty(Poll(1));
        Assert.Single(Poll(5));
    }
}
