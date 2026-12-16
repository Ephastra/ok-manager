using System.Drawing;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class GameWindowFitterTests
{
    private static readonly Rectangle Monitor = new(0, 0, 1920, 1080);
    private static readonly Rectangle WorkArea = new(0, 0, 1920, 1032); // 48 px taskbar

    [Fact]
    public void FullSizeClient_FrameOffScreen_BecomesBorderlessAtOrigin()
    {
        // 1920x1080 client + 8 px borders + 31 px caption, top-left at (-8, -31)
        var window = new Rectangle(-8, -31, 1936, 1119);
        var target = GameWindowFitter.ComputeFitTarget(window, new Size(1920, 1080), Monitor, WorkArea, hasFrame: true, isMaximized: false);
        Assert.Equal(new Rectangle(0, 0, 1920, 1080), target);
    }

    [Fact]
    public void ClientShrunkToWorkArea_IsRestoredToFullScreen()
    {
        // The game clamped its window to the work area, leaving a 1904x985 client.
        var window = new Rectangle(0, 0, 1920, 1032);
        var target = GameWindowFitter.ComputeFitTarget(window, new Size(1904, 985), Monitor, WorkArea, hasFrame: true, isMaximized: false);
        Assert.Equal(new Rectangle(0, 0, 1920, 1080), target);
    }

    [Fact]
    public void OnlyRefitAKnownGameThatShrankAfterOurFullscreenFit()
    {
        Rectangle? Fit(Rectangle window, Rectangle? previous, bool enabled = true) =>
            GameWindowFitter.EvaluateWindow("Endfield.exe", "", window, window.Size, Monitor, Monitor,
                false, false, [new GameWindowFitRule(new GameWindowSpec { Process = "Endfield.exe" }, enabled)],
                true, previous).Target;

        Assert.Equal(Monitor, Fit(WorkArea, Monitor));
        Assert.Null(Fit(WorkArea, null));
        Assert.Null(Fit(WorkArea, Monitor, false));
        Assert.Null(Fit(Monitor, Monitor));
        Assert.Null(Fit(new Rectangle(0, 0, 1920, 800), Monitor));
        Assert.Null(Fit(new Rectangle(0, 48, 1920, 1032), Monitor));
    }

    [Fact]
    public void MaximizedWindow_BecomesFullScreen()
    {
        var window = new Rectangle(-8, -8, 1936, 1048);
        var target = GameWindowFitter.ComputeFitTarget(window, new Size(1920, 1001), Monitor, WorkArea, hasFrame: true, isMaximized: true);
        Assert.Equal(Monitor, target);
    }

    [Fact]
    public void SmallerWindowThatFits_IsLeftAlone()
    {
        var window = new Rectangle(100, 50, 1616, 939); // 1600x900 client
        Assert.Null(GameWindowFitter.ComputeFitTarget(window, new Size(1600, 900), Monitor, WorkArea, hasFrame: true, isMaximized: false));
    }

    [Fact]
    public void SmallerWindowPartlyOffScreen_IsLeftAlone()
    {
        var window = new Rectangle(1000, 500, 1296, 759); // 1280x720 client, would fit if moved
        Assert.Null(GameWindowFitter.ComputeFitTarget(window, new Size(1280, 720), Monitor, WorkArea, hasFrame: true, isMaximized: false));
    }

    [Fact]
    public void BorderlessOrFullscreenWindow_IsLeftAlone()
    {
        Assert.Null(GameWindowFitter.ComputeFitTarget(Monitor, new Size(1920, 1080), Monitor, WorkArea, hasFrame: false, isMaximized: false));
    }

    [Fact]
    public void TinyWindow_IsLeftAlone()
    {
        var window = new Rectangle(-50, -50, 300, 200);
        Assert.Null(GameWindowFitter.ComputeFitTarget(window, new Size(284, 161), Monitor, WorkArea, hasFrame: true, isMaximized: false));
    }

    [Fact]
    public void NonPrimaryMonitorOrigin_IsRespected()
    {
        var monitor = new Rectangle(1920, 0, 2560, 1440);
        var work = new Rectangle(1920, 0, 2560, 1392);
        var window = new Rectangle(1912, -31, 2576, 1479);
        var target = GameWindowFitter.ComputeFitTarget(window, new Size(2560, 1440), monitor, work, hasFrame: true, isMaximized: false);
        Assert.Equal(monitor, target);
    }

    [Fact]
    public void FitToScreen_RoundTripsThroughManifestAndPipe()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<GameWindowSpec>(
            """{"process":"YuanShen.exe","fitToScreen":false}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.False(spec.FitToScreen);

        var line = new AgentMessage { Type = AgentMessageType.StartScript, GameFitToScreen = false }.SerializeLine();
        Assert.False(AgentMessage.DeserializeLine(line)!.GameFitToScreen);
        Assert.Null(AgentMessage.DeserializeLine(new AgentMessage().SerializeLine())!.GameFitToScreen);

        var syncLine = new AgentMessage
        {
            Type = AgentMessageType.SyncGameWindows,
            GameWindows = new List<GameWindowSpec>
            {
                new() { Process = "YuanShen.exe" },
                new() { Process = "Custom.exe", FitToScreen = false }
            }
        }.SerializeLine();
        var decoded = AgentMessage.DeserializeLine(syncLine)!;
        Assert.Equal(AgentMessageType.SyncGameWindows, decoded.Type);
        Assert.Equal(2, decoded.GameWindows!.Count);
        Assert.Equal("YuanShen.exe", decoded.GameWindows[0].Process);
        Assert.False(decoded.GameWindows[1].FitToScreen);
    }

    [Fact]
    public void StrictOversized_MatchesUnmaximizedFullClientWindow()
    {
        var window = new Rectangle(-8, -31, 1936, 1119);
        var target = GameWindowFitter.ComputeStrictOversizedTarget(window, new Size(1920, 1080), Monitor, hasFrame: true, isMaximized: false);
        Assert.Equal(Monitor, target);
    }

    [Fact]
    public void StrictOversized_IgnoresMaximizedOrWorkAreaApps()
    {
        var maximized = new Rectangle(-8, -8, 1936, 1048);
        Assert.Null(GameWindowFitter.ComputeStrictOversizedTarget(maximized, new Size(1920, 1001), Monitor, hasFrame: true, isMaximized: true));

        var workAreaClamped = new Rectangle(0, 0, 1920, 1032);
        Assert.Null(GameWindowFitter.ComputeStrictOversizedTarget(workAreaClamped, new Size(1904, 985), Monitor, hasFrame: true, isMaximized: false));
    }

    [Fact]
    public void EvaluateWindow_HandlesManualUnknownKnownAndOptOutGames()
    {
        var rules = new List<GameWindowFitRule>
        {
            new(new GameWindowSpec { Process = "YuanShen.exe" }, FitToScreen: true, ScriptId: "bettergi"),
            new(new GameWindowSpec { Process = "StarRail.exe" }, FitToScreen: true),
            new(new GameWindowSpec { Process = "NoTouch.exe" }, FitToScreen: false)
        };

        var fullWindow = new Rectangle(-8, -31, 1936, 1119);
        var clampedWindow = new Rectangle(0, 0, 1920, 1032);

        // Manually opened unknown 1080p windowed game -> caught by strict rule.
        var unknownGame = GameWindowFitter.EvaluateWindow(
            "SomeNewGame.exe", "Game", fullWindow, new Size(1920, 1080), Monitor, WorkArea,
            hasFrame: true, isMaximized: false, rules, fitUnknownOversizedWindows: true);
        Assert.Equal(Monitor, unknownGame.Target);
        Assert.Null(unknownGame.ScriptId);

        // Normal maximized desktop app -> untouched.
        var browser = GameWindowFitter.EvaluateWindow(
            "msedge.exe", "Edge", new Rectangle(-8, -8, 1936, 1048), new Size(1920, 1001), Monitor, WorkArea,
            hasFrame: true, isMaximized: true, rules, fitUnknownOversizedWindows: true);
        Assert.Null(browser.Target);

        // Manually opened known game clamped to work area -> caught by known rule.
        var manualKnown = GameWindowFitter.EvaluateWindow(
            "StarRail.exe", "Honkai: Star Rail", clampedWindow, new Size(1904, 985), Monitor, WorkArea,
            hasFrame: true, isMaximized: false, rules, fitUnknownOversizedWindows: true);
        Assert.Equal(Monitor, manualKnown.Target);
        Assert.Null(manualKnown.ScriptId);

        // Active script's game -> attributes log to that ScriptId.
        var activeScriptGame = GameWindowFitter.EvaluateWindow(
            "YuanShen.exe", "原神", fullWindow, new Size(1920, 1080), Monitor, WorkArea,
            hasFrame: true, isMaximized: false, rules, fitUnknownOversizedWindows: true);
        Assert.Equal(Monitor, activeScriptGame.Target);
        Assert.Equal("bettergi", activeScriptGame.ScriptId);

        // Opt-out overrides even strict oversized fitting.
        var optOut = GameWindowFitter.EvaluateWindow(
            "NoTouch.exe", "NoTouch", fullWindow, new Size(1920, 1080), Monitor, WorkArea,
            hasFrame: true, isMaximized: false, rules, fitUnknownOversizedWindows: true);
        Assert.Null(optOut.Target);
    }
}
