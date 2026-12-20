using System.Text.Json.Nodes;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.RunAdapters;

/// <summary>
/// Run adapter for BAAH (Blue Archive Auto Helper). <c>BAAH.exe</c> opens its web GUI without arguments
/// and runs the tasks of one config without the GUI when given its file name, e.g. <c>BAAH.exe ceshi.json</c>.
/// On queue runs this adapter passes the user's config from <c>BAAH_CONFIGS</c> (the most recently saved
/// one when there are several) and, for the run only, turns on BAAH's own "close BAAH when finished"
/// and off "close BAAH on error". BAAH otherwise waits for Enter at the end, which on the closed console
/// input fails, so a successful run exits with 0 and a failed one with an error code.
/// </summary>
public sealed class BaahRunAdapter(IEmulatorCliRunner? adbRunner = null) : IScriptRunAdapter
{
    private const string LogSource = "BAAH 适配";
    public const string ConfigFolder = "BAAH_CONFIGS";

    /// <summary>The sample config BAAH ships; never a user's own.</summary>
    public const string ExampleConfig = "example.json";

    public ScriptAppAdapter AdapterKind => ScriptAppAdapter.Baah;

    public async Task<PreparedScriptRun> PrepareAsync(
        ScriptManifest manifest,
        string installDirectory,
        ExecutionTarget target,
        string? argumentsOverride,
        bool isQueueRun,
        LogHubService? logs = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isQueueRun)
            return new PreparedScriptRun(manifest, argumentsOverride);

        var configName = FindUserConfig(installDirectory)
            ?? throw new InvalidOperationException($"{Loc.Get("Baah_NoConfig")} ({ConfigFolder})");
        var configPath = Path.Combine(installDirectory, ConfigFolder, configName);
        var instance = target.EmulatorInstance;
        var serial = instance?.AdbAddress?.Trim();
        var adbError = Loc.Format("Baah_AdbUnavailable", $"{instance?.BrandName} #{instance?.Index}");
        if (target.Kind == ExecutionTargetKind.Emulator &&
            (instance is not { Status: EmulatorInstanceStatus.Online, IsAdbAddressInferred: false } ||
             string.IsNullOrWhiteSpace(serial) || serial == "未知" || serial.Equals("auto", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(adbError);

        var session = JsonKeyPatchSession.Apply(configPath, (root, set) =>
        {
            if (instance is not null)
            {
                var server = root["SERVER_TYPE"]?.GetValue<string>();
                if (server?.StartsWith("PC_", StringComparison.OrdinalIgnoreCase) == true ||
                    server?.StartsWith("STEAM", StringComparison.OrdinalIgnoreCase) == true)
                    throw new InvalidOperationException(Loc.Get("Baah_PcConfig"));

                // ADB_SEIAL_NUMBER is the spelling BAAH reads. Keep the user's ADB binary
                // and game settings. Only the queue should start or stop this instance.
                set(["ADB_DIRECT_USE_SERIAL_NUMBER"], true);
                set(["ADB_SEIAL_NUMBER"], serial);
                set(["ADB_DISABLE_AUTO_DISCONNECT"], true);
                set(["TARGET_EMULATOR_PATH"], "");
                set(["MAX_RESTART_EMULATOR_TIMES"], 0);
                set(["CLOSE_EMULATOR_FINISH"], false);
                set(["CLOSE_EMULATOR_ERROR"], false);
            }
            set(["CLOSE_BAAH_FINISH"], true);
            set(["CLOSE_BAAH_ERROR"], false);
        }) ?? throw new InvalidOperationException(Loc.Get("Baah_NoConfig"));

        try
        {
            if (instance is not null)
                await WaitForAdbAsync(instance, installDirectory, serial!, adbError, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var baseArgs = argumentsOverride ?? manifest.Arguments;
            var args = $"\"{configName}\" {baseArgs}".Trim();
            logs?.LogInfo(manifest.Id, $"使用 BAAH 配置文件 {configName} 运行。", LogSource);
            return new PreparedScriptRun(manifest, args, session.Dispose);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    // Android can report Online before ADB accepts commands, including on a handoff from MAA.
    private async Task WaitForAdbAsync(EmulatorInstanceInfo instance, string installDirectory, string serial,
        string error, CancellationToken ct)
    {
        var adb = EmulatorManagerService.ResolveAdbPath(instance);
        if (!string.Equals(Path.GetFileName(adb), "adb.exe", StringComparison.OrdinalIgnoreCase))
            adb = Path.Combine(installDirectory, "tools", "adb", "adb.exe");
        var cli = adbRunner ?? new DefaultEmulatorCliRunner();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        Task<ProcessResult> Run(params string[] args) =>
            cli.RunAsync(adb!, args, Path.GetDirectoryName(adb)!, TimeSpan.FromSeconds(5), deadline.Token);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    if (serial.Contains(':')) await Run("connect", serial).ConfigureAwait(false);
                    var state = await Run("-s", serial, "get-state").ConfigureAwait(false);
                    if (state.ExitCode == 0 && state.StdOut.Trim() == "device") return;
                }
                catch (TimeoutException) { /* ADB may still be starting. */ }
                await Task.Delay(1000, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(error, ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(error);
        }
    }

    /// <summary>
    /// The file name of the user's config in <c>BAAH_CONFIGS</c>: the most recently written .json other
    /// than <c>example.json</c>, or null when there is none.
    /// </summary>
    public static string? FindUserConfig(string installDirectory)
    {
        var folder = Path.Combine(installDirectory, ConfigFolder);
        if (!Directory.Exists(folder))
            return null;

        return new DirectoryInfo(folder)
            .EnumerateFiles("*.json")
            .Where(f => !string.Equals(f.Name, ExampleConfig, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => f.Name)
            .FirstOrDefault();
    }
}
