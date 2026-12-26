using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Workflows;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class LegacyCommandExecutionTests
{
    // v0.1.61 stored queue membership on each project and the schedule in a flat Times list.
    // Keep this as original-format JSON, not a round-trip through the current AppState writer.
    private const string LegacyState = """
        {
          "AddedProjectIds": ["maaend", "outside", "maapetit"],
          "Scripts": {
            "maapetit": { "ScriptId": "maapetit", "QueueTask": "instance:鱼塘开机", "PreferredSessionMode": "childSession" },
            "outside": { "ScriptId": "outside", "QueueTask": null, "RunTask": "main" },
            "maaend": { "ScriptId": "maaend", "QueueTask": "instance:全套日常", "PreferredSessionMode": "mainDesktop" }
          },
          "QueueAutoRunMode": "never",
          "Scheduling": {
            "ParallelExecution": false,
            "Times": [{ "Enabled": true, "Time": "08:15", "Days": ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"] }]
          }
        }
        """;

    [Fact]
    public void NeverOverwriteExistingPlansOrResurrectDeletedQueue()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            File.WriteAllText(paths.StateFilePath, LegacyState);
            var state = new StateStoreService(paths).Load();
            var store = new WorkflowStore(Path.Combine(root.FullName, "workflows"));
            store.Save([new() { Name = "我的计划", IsDefault = true }]);
            Assert.Equal("我的计划", Assert.Single(store.LoadOrImport(state, paths.StateFilePath)).Name);
            store.Save([]);
            Assert.Empty(store.LoadOrImport(state, paths.StateFilePath));
            Assert.Equal(LegacyState, File.ReadAllText(paths.StateFilePath));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ImportedSlotsRespectWeekdayHistoryDelayAndExplicitRequests()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkflowStore(root.FullName);
            var scheduler = new WorkflowScheduler(store);
            var monday = new DateTime(2026, 12, 28, 8, 15, 0);
            var plan = new WorkflowPlan { Triggers = [new() { Kind = WorkflowTriggerKind.Daily, Days = [DayOfWeek.Monday], Time = "08:15", LastFiredSlot = ScheduledRunPlanner.FormatSlot(monday) }] };
            Assert.Empty(scheduler.TakeDue([plan], monday, default));
            Assert.Empty(scheduler.TakeDue([plan], monday.AddDays(1), default));
            Assert.Same(plan, Assert.Single(scheduler.TakeDue([plan], monday.AddDays(7), default)));
            var delayed = new WorkflowPlan { Triggers = [new() { Kind = WorkflowTriggerKind.FirstStartOfDay, StartDelayMinutes = 15 }] };
            var command = new WorkflowPlan { Triggers = [delayed.Triggers[0].Duplicate()] };
            var done = new WorkflowPlan { LastLegacyRunDay = "2026-12-28", Triggers = [delayed.Triggers[0].Duplicate()] };
            WorkflowPlan[] batch = [delayed, command, done];
            scheduler = new WorkflowScheduler(store);
            Assert.Same(command, Assert.Single(scheduler.TakeDue(batch, monday, default, [command])));
            scheduler.Complete(command.Id, true, monday);
            Assert.Empty(scheduler.TakeDue(batch, monday.AddMinutes(14), default));
            Assert.Same(delayed, Assert.Single(scheduler.TakeDue(batch, monday.AddMinutes(15), default)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task V0161_RunQueueExecutesSavedProjectsOnce(bool existingInstance, bool atScheduledMinute)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            File.WriteAllText(paths.StateFilePath, LegacyState);
            var state = new StateStoreService(paths).Load();
            Assert.Equal(QueueAutoRunMode.Scheduled, state.QueueStartMode);
            Assert.Equal("08:15", Assert.Single(state.Scheduling.Times).Time);
            var folder = Path.Combine(root.FullName, "workflows");
            var initial = new WorkflowStore(folder).LoadOrImport(state, paths.StateFilePath);
            Assert.Equal(LegacyState, File.ReadAllText(Path.Combine(folder, "state.before-workflows.json")));
            var store = new WorkflowStore(folder);
            var plans = store.LoadOrImport(state, paths.StateFilePath);
            Assert.Equal(initial.Select(x => x.Id), plans.Select(x => x.Id));
            var defaultPlan = Assert.Single(plans, p => p.IsDefault);
            var scheduler = new WorkflowScheduler(store);
            var now = new DateTime(2026, 12, 28, 8, atScheduledMinute ? 15 : 10, 0);
            var requested = new List<WorkflowPlan>();
            void Dispatch(WorkflowCommand command)
            {
                Assert.True(command.Run);
                Assert.Null(command.Name);
                var resolved = WorkflowPlan.ResolveRequest(plans, command.Name, out var error);
                Assert.True(resolved != null, error);
                requested.Add(resolved!);
            }

            Assert.True(WorkflowCommand.TryParse(["--run-queue"], out var run));
            var inbox = new WorkflowInbox();
            if (existingInstance)
            {
                inbox.Start(default, Dispatch, Dispatch);
                Assert.Empty(scheduler.TakeDue(plans, now.AddMinutes(-1), TimeSpan.Zero));
                inbox.Receive(run.ToPipe());
            }
            else inbox.Start(run, Dispatch, Dispatch);
            Assert.Same(defaultPlan, Assert.Single(requested));

            var calls = new List<(string Script, string Task)>();
            var engine = new WorkflowEngine((step, _) =>
            {
                Assert.Equal(WorkflowBlockKind.Project, step.Kind);
                calls.Add((step.ScriptId, step.TaskId));
                return Task.FromResult(WorkflowResult.Ok());
            });
            async Task ExecuteOnce(IEnumerable<WorkflowPlan> due, DateTime time)
            {
                var plan = Assert.Single(due);
                var result = await engine.RunAsync(plan, plans);
                Assert.True(result.Success, result.Message);
                scheduler.Complete(plan.Id, result.Success, time);
                Assert.Equal(new[] { ("maaend", "instance:全套日常"), ("maapetit", "instance:鱼塘开机") }, calls);
                calls.Clear();
            }

            await ExecuteOnce(scheduler.TakeDue(plans, now, TimeSpan.Zero, requested), now);
            Assert.Empty(scheduler.TakeDue(plans, now.AddSeconds(10), TimeSpan.Zero));
            scheduler = new WorkflowScheduler(new WorkflowStore(folder));
            Assert.Empty(scheduler.TakeDue(plans, now.AddSeconds(35), TimeSpan.Zero));

            // A command alone must not mask a missing trigger: the next slot runs without any command.
            var slot = atScheduledMinute ? now.AddDays(1) : now.AddMinutes(5);
            await ExecuteOnce(scheduler.TakeDue(plans, slot, TimeSpan.Zero), slot);
            Assert.Empty(scheduler.TakeDue(plans, slot.AddSeconds(10), TimeSpan.Zero));
            Assert.Equal(LegacyState, File.ReadAllText(paths.StateFilePath));
        }
        finally { root.Delete(true); }
    }
}
