using System.Text.Json;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Workflows;

namespace ScriptManager.Tests;

public class LegacyWorkflowImportTests
{
    private static AppState Read(string json) => JsonSerializer.Deserialize<AppState>(json, ManifestService.JsonOptions)!;

    [Fact]
    public void V61QueueAndTimesShareOneCommandTargetWithoutPowerActions()
    {
        var state = Read("""
            {"AddedProjectIds":["b","a","unused"],"Scripts":{
             "a":{"QueueTask":"instance:鱼塘开机","PreferredSessionMode":"childSession","QueueTimeoutMinutes":0},
             "b":{"QueueTask":"","RunTask":"ignored","March7thAccount":"current","PreferredSessionMode":"mainDesktop"},
             "unused":{"RunTask":"foo"}},"Scheduling":{"PowerAction":"shutdown","ExitAppOnQueueSuccess":true,
             "LastFiredSlot":"2026-12-21T05:00","Times":[{"Time":"05:00","Days":["monday"]},{"Time":"21:00"}]}}
            """);
        var plan = Assert.Single(LegacyWorkflowImport.Convert(state));
        Assert.Same(plan, WorkflowPlan.ResolveRequest([plan], null, out _));
        Assert.Equal(2, plan.Triggers.Count);
        Assert.All(plan.Triggers, t => Assert.True(t.Enabled && t.Kind == WorkflowTriggerKind.Daily));
        Assert.Equal(DayOfWeek.Monday, Assert.Single(plan.Triggers[0].Days));
        Assert.Equal("2026-12-21T05:00", plan.Triggers[0].LastFiredSlot);
        Assert.Equal(2, plan.Blocks.Count);
        var b = Assert.Single(plan.Blocks[0].Children);
        var a = Assert.Single(plan.Blocks[1].Children);
        Assert.Equal(("b", "", "current", "desktop", 60), (b.ScriptId,b.TaskId,b.AccountId,b.Location,b.TimeoutMinutes));
        Assert.Equal(("a", "instance:鱼塘开机", "childSession", 0), (a.ScriptId,a.TaskId,a.Location,a.TimeoutMinutes));
        Assert.Equal(2, state.Scheduling.Times.Count);
        Assert.Equal(PostQueuePowerAction.Shutdown, state.Scheduling.PowerAction);
    }

    [Fact]
    public void V62SequencePreservesParallelStepsAndCardDefaults()
    {
        var state = Read("""
            {"QueueAutoRunMode":"scheduled","Scripts":{"a":{"RunTask":"instance:日常"},
            "b":{"SelectedEmulatorInstanceKeys":["emu1","emu2"],"DesktopTargetEnabled":false}},
            "Scheduling":{"Groups":[{"Name":"日常","Mode":"sequence","SkipCompleted":false,
            "Steps":[{"Projects":{"a":null,"b":"one"}},{"Projects":{"a":""}}],
            "Times":[{"Time":"05:00"},{"Time":"20:00","Enabled":false}]}]}}
            """);
        var plan = Assert.Single(LegacyWorkflowImport.Convert(state));
        Assert.False(plan.SkipCompleted);
        Assert.True(plan.Triggers[0].Enabled);
        Assert.False(plan.Triggers[1].Enabled);
        var tasks = plan.Blocks[0].Children;
        Assert.True(tasks[0].FollowCardTask);
        Assert.Equal("instance:日常", tasks[0].TaskId);
        Assert.Equal(new[] {"auto", "emulator:emu1", "emulator:emu2"}, tasks.Select(t => t.Location));
        Assert.False(Assert.Single(plan.Blocks[1].Children).FollowCardTask);
    }

    [Fact]
    public void V63TimelineCombinesOnlyMatchingMinutesAndWeekdays()
    {
        var state = Read("""
            {"QueueAutoRunMode":"scheduled","Scheduling":{"Groups":[{"Name":"定时","Mode":"timeline","Times":[
            {"Time":"07:00","Tasks":{"Projects":{"a":"first"}}},
            {"Time":"07:00","Days":["monday"],"Tasks":{"Projects":{"a":"first","b":"second"}}},
            {"Time":"09:00","Tasks":{"Projects":{"c":null}}}]}]}}
            """);
        var plans = LegacyWorkflowImport.Convert(state);
        Assert.Equal(3, plans.Count);
        var monday = plans.Single(p => p.Triggers[0].Time == "07:00" && p.Triggers[0].Days.Contains(DayOfWeek.Monday));
        Assert.Equal(new[] {"a", "b"}, Assert.Single(monday.Blocks).Children.Select(t => t.ScriptId));
        Assert.All(plans.Except([monday]), p => Assert.Single(p.Blocks[0].Children));
    }

    [Fact]
    public void StartupDelayDoesNotDelayManualQueue()
    {
        var plan = Assert.Single(LegacyWorkflowImport.Convert(Read("""
            {"QueueAutoRunMode":"after1HourOnStart","Scripts":{"a":{"QueueTask":""}}}
            """)));
        Assert.Equal(60, Assert.Single(plan.Triggers).StartDelayMinutes);
        Assert.Equal(WorkflowBlockKind.Parallel, Assert.Single(plan.Blocks).Kind);
    }
}
