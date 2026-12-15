using System.Text.Json.Nodes;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.RunAdapters;

/// <summary>alas.py uses the "alas" scheduler profile and reads its device from Alas.Emulator.Serial.</summary>
public sealed class AlasRunAdapter : IScriptRunAdapter
{
    public ScriptAppAdapter AdapterKind => ScriptAppAdapter.Alas;

    public Task<PreparedScriptRun> PrepareAsync(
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
            return Task.FromResult(new PreparedScriptRun(manifest, argumentsOverride));

        var instance = target.EmulatorInstance ?? throw new InvalidOperationException(Localization.Loc.Get("Scripts_TargetNone"));
        var serial = instance.AdbAddress?.Trim();
        if (string.IsNullOrEmpty(serial) || serial == "未知" || serial.Equals("auto", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"无法获取 {instance.BrandName} #{instance.Index} 的 ADB 地址，请刷新模拟器列表。");

        var path = Path.Combine(installDirectory, "config", "alas.json");
        const string setup = "请先打开 ALAS 界面，完成 alas 实例的模拟器配置并关闭调度器。";
        if (!File.Exists(path)) throw new InvalidOperationException(setup);
        var patch = JsonKeyPatchSession.Apply(path, (root, set) =>
        {
            if (root["Alas"]?["Emulator"] is not JsonObject emulator)
                throw new InvalidOperationException(setup);
            if (!string.Equals(emulator["Serial"]?.GetValue<string>(), serial, StringComparison.OrdinalIgnoreCase))
                set(["Alas", "Emulator", "Serial"], JsonValue.Create(serial));
        });

        // Only restore the device, preserving task progress written by ALAS during this run.
        return Task.FromResult(new PreparedScriptRun(manifest, argumentsOverride, () => patch?.Dispose()));
    }
}
