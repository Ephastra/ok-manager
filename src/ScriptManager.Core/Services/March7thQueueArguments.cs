using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

/// <summary>
/// Adjusts March 7th Assistant's queue arguments for users who configured multi-account workflows (#62):
/// <list type="bullet">
/// <item>When <c>accounts.yaml</c> enables multi-account rotation (<c>rotate: true</c>), adds <c>--account all</c>
/// so every rotating account runs instead of only the current account.</item>
/// <item>When <c>config.yaml</c> sets <c>after_finish: RunScript</c> (classic multi-account script chain),
/// removes <c>--after-finish Exit</c> so the configured post-run script is not overridden.</item>
/// </list>
/// Single-account setups keep <c>--after-finish Exit</c> so a <c>Loop</c> or <c>Shutdown</c> setting in M7A
/// cannot hang or power off the PC in the middle of an OK-Manager queue.
/// </summary>
public static partial class March7thQueueArguments
{
    public const string ScriptId = "m7a";

    [GeneratedRegex(@"^\s*rotate\s*:\s*true\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RotateTrueRegex();

    [GeneratedRegex(@"^\s*after_finish\s*:\s*[""']?RunScript[""']?\s*(?:#.*)?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AfterFinishRunScriptRegex();

    [GeneratedRegex(@"(?:^|\s)--after-finish\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex AfterFinishFlagRegex();

    [GeneratedRegex(@"(?:^|\s)--account(?:\s|=)", RegexOptions.IgnoreCase)]
    private static partial Regex AccountFlagRegex();

    public static string Resolve(string installDir, string baseArguments)
    {
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(baseArguments))
            return baseArguments;

        var args = baseArguments.Trim();

        if (HasMultiAccountRotation(installDir) && !AccountFlagRegex().IsMatch(args))
            args = $"{args} --account all";

        if (UsesRunScriptAfterFinish(installDir))
            args = AfterFinishFlagRegex().Replace(args, string.Empty).Trim();

        return args;
    }

    public static bool HasMultiAccountRotation(string installDir)
    {
        foreach (var relative in new[] { Path.Combine("accounts", "accounts.yaml"), Path.Combine("data", "accounts", "accounts.yaml") })
        {
            var path = Path.Combine(installDir, relative);
            if (!File.Exists(path)) continue;
            try
            {
                if (RotateTrueRegex().IsMatch(File.ReadAllText(path)))
                    return true;
            }
            catch
            {
                // Unreadable config: fall back to base arguments.
            }
        }
        return false;
    }

    public static bool UsesRunScriptAfterFinish(string installDir)
    {
        foreach (var relative in new[] { "config.yaml", Path.Combine("data", "config.yaml") })
        {
            var path = Path.Combine(installDir, relative);
            if (!File.Exists(path)) continue;
            try
            {
                if (AfterFinishRunScriptRegex().IsMatch(File.ReadAllText(path)))
                    return true;
            }
            catch
            {
                // Unreadable config: fall back to base arguments.
            }
        }
        return false;
    }
}
