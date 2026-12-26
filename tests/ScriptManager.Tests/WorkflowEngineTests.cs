using System.Text.Json;
using ScriptManager.Core.Workflows;

namespace ScriptManager.Tests;

public sealed class WorkflowEngineTests
{
    private static WorkflowBlock Project(string script, string location = "childSession") =>
        new() { ScriptId = script, Location = location };
    private static WorkflowBlock Call(WorkflowPlan plan) =>
        new() { Kind = WorkflowBlockKind.CallPlan, TargetPlanId = plan.Id };
    private static WorkflowBlock Parallel(params WorkflowBlock[] blocks) =>
        new() { Kind = WorkflowBlockKind.Parallel, Children = [.. blocks] };
    private static WorkflowPlan Plan(params WorkflowBlock[] blocks) => new() { Blocks = [.. blocks] };
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public void TaskDragMovesTheExactInstanceAndKeepsEmptyGroupsAndTerminalOrder()
    {
        var task = Project("maaend", "desktop");
        task.AccountId = "second";
        var source = Parallel(task);
        var other = Project("maaend");
        var target = Parallel(other);
        var plan = Plan(source, target, new() { Kind = WorkflowBlockKind.Exit });
        Assert.True(plan.MoveTask(source, task, target, 1));
        Assert.Empty(source.Children);
        Assert.Same(task, target.Children[1]);
        Assert.True(plan.MoveTask(target, task, target, 0));
        Assert.False(plan.MoveTask(target, task, null, 3));
        Assert.False(plan.MoveTask(source, task, null, 1));
        Assert.True(plan.MoveTask(target, task, null, 1));
        Assert.Same(other, Assert.Single(target.Children));
        Assert.Same(task, Assert.Single(plan.Blocks[1].Children));
        Assert.Equal("second", task.AccountId);
        Assert.Equal(WorkflowBlockKind.Exit, plan.Blocks.Last().Kind);
    }

    [Fact]
    public void IndependentActionsStayBetweenGroupsAfterReload()
    {
        var wait = new WorkflowBlock { Kind = WorkflowBlockKind.WaitUntil, WaitTime = new(22, 15) };
        var plan = Plan(Project("a"), wait, new() { Kind = WorkflowBlockKind.Delay }, Project("b"));
        plan.EnsureGroups();
        var restored = JsonSerializer.Deserialize<WorkflowPlan>(JsonSerializer.Serialize(plan))!;
        restored.EnsureGroups();
        Assert.Equal(WorkflowBlockKind.WaitUntil, restored.Blocks[1].Kind);
        Assert.Equal(wait.WaitTime, restored.Blocks[1].WaitTime);
        Assert.Equal(WorkflowBlockKind.Delay, restored.Blocks[2].Kind);
    }

    [Fact]
    public void GroupsKeepDuplicateInstancesAndEmptyRowsAfterReload()
    {
        var a = Project("maaend");
        var b = Project("maaend", "desktop");
        b.WithPrevious = true;
        var plan = Plan(a, b, Project("maaend"), Parallel());
        plan.EnsureGroups();
        var saved = JsonSerializer.Deserialize<WorkflowPlan>(JsonSerializer.Serialize(plan))!;
        saved.EnsureGroups();
        Assert.Equal(3, saved.Blocks.Count);
        Assert.Equal(a.Id, saved.Blocks[0].Children[0].Id);
        Assert.Equal(b.Id, saved.Blocks[0].Children[1].Id);
        saved.Blocks[0].Children.Clear();
        Assert.Single(saved.Blocks[1].Children);
        Assert.Empty(saved.Blocks[2].Children);
    }

    [Fact]
    public async Task FlatParallelStepsJoinBeforeNextSerialStep()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var engine = new WorkflowEngine(async (b, token) =>
        {
            if (Interlocked.Increment(ref count) == 2) started.SetResult();
            await gate.Task.WaitAsync(token);
            return WorkflowResult.Ok();
        });
        var next = Project("b", "desktop");
        next.WithPrevious = true;
        var plan = Plan(Project("a"), next, Project("c", "emulator:0"));
        using var timeout = new CancellationTokenSource(Limit);
        var run = engine.RunAsync(plan, [], cancellationToken: timeout.Token);
        await started.Task.WaitAsync(Limit);
        Assert.Equal(2, count);
        gate.SetResult();
        Assert.True((await run).Success);
        Assert.Equal(3, count);
        Assert.Equal(3, plan.Blocks.Count);
    }

    [Fact]
    public void JsonKeepsReferencesAndDuplicateRegeneratesOnlyOwnedIds()
    {
        var child = Plan();
        var plan = Plan(Parallel(Call(child), new WorkflowBlock
        {
            ScriptId = "game", TaskId = "fish", AccountId = "alt", Location = "mainSession", Retries = 2
        }));
        plan.Triggers.Add(new() { Kind = WorkflowTriggerKind.Daily, Time = "09:05" });
        var restored = JsonSerializer.Deserialize<WorkflowPlan>(JsonSerializer.Serialize(plan))!;
        Assert.Equal(plan.Id, restored.Id);
        Assert.Equal(plan.Blocks[0].Children[1].Id, restored.Blocks[0].Children[1].Id);
        var copy = restored.Duplicate();
        Assert.False(copy.Enabled);
        Assert.NotEqual(restored.Id, copy.Id);
        Assert.NotEqual(restored.Triggers[0].Id, copy.Triggers[0].Id);
        Assert.Equal("09:05", copy.Triggers[0].Time);
        Assert.NotEqual(restored.Blocks[0].Id, copy.Blocks[0].Id);
        var nested = copy.Blocks[0].Children;
        Assert.NotEqual(restored.Blocks[0].Children[0].Id, nested[0].Id);
        Assert.Equal(child.Id, nested[0].TargetPlanId);
        Assert.Equal(("game", "fish", "alt", "mainSession", 2),
            (nested[1].ScriptId, nested[1].TaskId, nested[1].AccountId, nested[1].Location, nested[1].Retries));
        nested.Clear();
        Assert.Equal(2, restored.Blocks[0].Children.Count);
    }

    [Fact]
    public async Task MissingTargetsAndNestedCyclesAreRejectedBeforeSideEffects()
    {
        var a = Plan(Project("first"));
        var b = Plan(Parallel(Call(a)));
        a.Blocks.Add(Call(b));
        int calls = 0;
        var engine = new WorkflowEngine((_, _) => { calls++; return Task.FromResult(WorkflowResult.Ok()); });
        Assert.NotNull(WorkflowEngine.Validate(a, []));
        Assert.False((await engine.RunAsync(a, [a, b])).Success);
        Assert.Equal(0, calls);
        b.Blocks.Clear();
        a.Blocks.Add(Call(b));
        Assert.Null(WorkflowEngine.Validate(a, [a, b])); // Repeat calls are not cycles.
        a.Blocks.Add(a.Blocks[0]);
        Assert.NotNull(WorkflowEngine.Validate(a, [a, b]));
    }

    [Fact]
    public async Task SequenceUsesFrozenRootAndChildEvenWhenEditorChangesDuringExecution()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        var child = Plan(Project("second"));
        var disabled = Project("skip");
        disabled.Enabled = false;
        var plan = Plan(Project("first"), disabled, Call(child), new() { Kind = WorkflowBlockKind.Exit });
        var engine = new WorkflowEngine(async (block, token) =>
        {
            seen.Add(block.Kind == WorkflowBlockKind.Project ? block.ScriptId : block.Kind.ToString());
            if (block.ScriptId == "first") await gate.Task.WaitAsync(token);
            return WorkflowResult.Ok();
        });
        var run = engine.RunAsync(plan, [child]);
        Assert.Equal(new[] { "first" }, seen);
        child.Blocks[0].ScriptId = "changed";
        plan.Blocks.Clear();
        gate.SetResult();
        Assert.True((await run.WaitAsync(Limit)).Success);
        Assert.Equal(new[] { "first", "second", "Exit" }, seen);
    }

    [Fact]
    public async Task ParallelStartsIndependentBranchesAndWaitsForAllBeforeContinuing()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        var engine = new WorkflowEngine(async (block, token) =>
        {
            seen.Add(block.ScriptId);
            if (block.ScriptId == "left") await gate.Task.WaitAsync(token);
            return WorkflowResult.Ok();
        });
        var run = engine.RunAsync(Plan(Parallel(Project("left"), Project("right", "mainSession")), Project("last")), []);
        Assert.Equal(new[] { "left", "right" }, seen);
        gate.SetResult();
        Assert.True((await run.WaitAsync(Limit)).Success);
        Assert.Equal("last", seen[^1]);
    }

    [Theory]
    [InlineData("first", "childSession")]
    [InlineData("second", "childSession")]
    [InlineData("FIRST", "mainSession")]
    public async Task ConcurrentPlansSerializeSharedResourcesAndCancelledWaiterReleasesLocks(string script, string location)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var engine = new WorkflowEngine(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await gate.Task.WaitAsync(token);
            return WorkflowResult.Ok();
        });
        var first = engine.RunAsync(Plan(Project("first")), []);
        var other = Plan(Project(script, location));
        using var stop = new CancellationTokenSource();
        var waiter = engine.RunAsync(other, [], cancellationToken: stop.Token);
        Assert.Equal(1, calls);
        stop.Cancel();
        Assert.Equal(WorkflowStatus.Cancelled, (await waiter.WaitAsync(Limit)).Status);
        var next = engine.RunAsync(other, []);
        Assert.Equal(1, calls);
        gate.SetResult();
        var results = await Task.WhenAll(first, next).WaitAsync(Limit);
        Assert.All(results, result => Assert.True(result.Success));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RetryReportsAttemptNumbersAndDoesNotReuseMutatedActionData()
    {
        int calls = 0;
        var engine = new WorkflowEngine((block, _) =>
        {
            if (++calls == 1)
            {
                block.ScriptId = "changed";
                throw new InvalidOperationException("temporary");
            }
            return Task.FromResult(block.ScriptId == "game" ? WorkflowResult.Ok() : WorkflowResult.Fail("changed"));
        });
        var project = Project("game");
        project.Retries = 1;
        var progress = new Recorder();
        Assert.True((await engine.RunAsync(Plan(project), [], progress)).Success);
        Assert.Equal(2, calls);
        Assert.Contains(progress.Events, e => e.Status == WorkflowStatus.Retrying && e.Attempt == 1);
        Assert.Equal(WorkflowStatus.Succeeded, progress.Events[^1].Status);
        Assert.Equal(2, progress.Events[^1].Attempt);
    }

    [Fact]
    public async Task ContinueOnErrorRunsRemainderWithoutMarkingPlanSuccessful()
    {
        var failed = Project("failure");
        int calls = 0;
        var engine = new WorkflowEngine((b, _) =>
        {
            calls++;
            return Task.FromResult(b.ScriptId == "failure" ? WorkflowResult.Fail("failed") : WorkflowResult.Ok());
        });
        var plan = Plan(failed, Project("later"));
        Assert.False((await engine.RunAsync(plan, [])).Success);
        Assert.Equal(2, calls);
        failed.ContinueOnError = false;
        Assert.False((await engine.RunAsync(plan, [])).Success);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task CancellationInterruptsDelayWithoutRunningLaterActions()
    {
        int actions = 0;
        var engine = new WorkflowEngine((_, _) => { actions++; return Task.FromResult(WorkflowResult.Ok()); });
        using var stop = new CancellationTokenSource();
        var run = engine.RunAsync(Plan(new() { Kind = WorkflowBlockKind.Delay, DelaySeconds = 3600 }, Project("later")),
            [], cancellationToken: stop.Token);
        stop.Cancel();
        Assert.Equal(WorkflowStatus.Cancelled, (await run.WaitAsync(Limit)).Status);
        Assert.Equal(0, actions);
    }

    [Fact]
    public async Task TimeoutCancelsActionButDoesNotReleaseDesktopUntilCleanupCompletes()
    {
        var clock = new ManualClock();
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var engine = new WorkflowEngine(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { await cleanup.Task; }
            }
            return WorkflowResult.Ok();
        }, clock);
        var project = Project("slow");
        project.TimeoutMinutes = 2;
        var run = engine.RunAsync(Plan(project), []);
        Assert.Equal(TimeSpan.FromMinutes(2), clock.Due);
        clock.Fire();
        var next = engine.RunAsync(Plan(Project("other")), []);
        Assert.Equal(1, calls);
        cleanup.SetResult();
        Assert.Equal(WorkflowStatus.TimedOut, (await run.WaitAsync(Limit)).Status);
        Assert.True((await next.WaitAsync(Limit)).Success);
    }

    private sealed class Recorder : IProgress<WorkflowProgress>
    {
        public List<WorkflowProgress> Events { get; } = [];
        public void Report(WorkflowProgress value) => Events.Add(value);
    }

    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Due { get; private set; }
        private Action? _fire;
        public void Fire() => _fire!();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime;
            _fire = () => callback(state);
            return new TimerHandle();
        }
        private sealed class TimerHandle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
