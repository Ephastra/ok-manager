using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

/// <summary>
/// Adjusts March 7th Assistant's queue arguments for users who configured multi-account workflows (#62):
/// <list type="bullet">
/// <item>When <c>accounts.yaml</c> enables multi-account rotation (<c>rotate: true</c>), adds <c>--account all</c>
/// for tasks that support rotation.</item>
/// <item>When <c>config.yaml</c> sets <c>after_finish: RunScript</c> (classic multi-account script chain),
/// removes <c>--after-finish Exit</c> so the configured post-run script is not overridden.</item>
/// </list>
/// Single-account setups keep <c>--after-finish Exit</c> so a <c>Loop</c> or <c>Shutdown</c> setting in M7A
/// cannot hang or power off the PC in the middle of an OK-Manager queue.
/// </summary>
public static partial class March7thQueueArguments
{
    public const string ScriptId = "m7a";
    public const string Current = "current";
    public const string All = "all";

    public static bool IsUid(string? id) => id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit);

    public static bool SupportsAccount(string task, string account) => account switch
    {
        Current => true,
        All => CanRotate(task),
        _ => IsUid(account) && task is not ("app_update" or "notify" or "adb_check" or "game_update" or
            "game_pre_download" or "universe_update" or "fight_update" or "mobileui_update" or "universe_gui" or "fight_gui")
    };

    [GeneratedRegex(@"^\s*rotate\s*:\s*true\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RotateTrueRegex();

    [GeneratedRegex(@"^enabled\s*:\s*false\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RotationDisabledRegex();

    [GeneratedRegex(@"^\s*after_finish\s*:\s*[""']?RunScript[""']?\s*(?:#.*)?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AfterFinishRunScriptRegex();

    [GeneratedRegex(@"(?:^|\s)--after-finish\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex AfterFinishFlagRegex();

    [GeneratedRegex(@"(?:^|\s)--account(?:\s|=)", RegexOptions.IgnoreCase)]
    private static partial Regex AccountFlagRegex();

    public static string WithTask(string baseArguments, string taskId)
    {
        if (!March7thTaskService.IsTaskId(taskId))
            throw new ArgumentException("Invalid March 7th task ID.", nameof(taskId));

        // Replace only the positional task, preserving the manifest's unattended run flags.
        var args = baseArguments.Trim();
        if (args.StartsWith('-')) return $"{taskId} {args}";
        var flags = args.IndexOfAny([' ', '\t']);
        return flags < 0 ? taskId : taskId + args[flags..];
    }

    // March7thAssistant module/accounts/runtime.py ROTATABLE. Other tasks reject --account all.
    private static bool CanRotate(string taskId) => taskId is
        "main" or "routine" or "daily" or "power" or "currencywars" or "divergent" or "fight" or
        "universe" or "forgottenhall" or "purefiction" or "apocalyptic" or "redemption" or
        "character_export" or "screen_test";

    public static string Resolve(string installDir, string baseArguments, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(baseArguments))
            return baseArguments;

        var args = baseArguments.Trim();

        var task = args.Split([' ', '\t'], 2)[0];
        if (account is not null && !SupportsAccount(task, account))
            throw new ArgumentException("Invalid account or unsupported March 7th task.", nameof(account));
        if (!AccountFlagRegex().IsMatch(args))
        {
            if (account is null && CanRotate(task) && HasMultiAccountRotation(installDir))
                account = All;
            if (account is not (null or Current))
                args = $"{args} --account {account}";
        }

        if (UsesRunScriptAfterFinish(installDir))
            args = AfterFinishFlagRegex().Replace(args, string.Empty).Trim();

        return args;
    }

    public static bool HasMultiAccountRotation(string installDir) =>
        ReadConfig(installDir, Path.Combine("accounts", "accounts.yaml")) is { } accounts &&
        !RotationDisabledRegex().IsMatch(accounts) && RotateTrueRegex().IsMatch(accounts);

    public static bool UsesRunScriptAfterFinish(string installDir) =>
        ReadConfig(installDir, "config.yaml") is { } config && AfterFinishRunScriptRegex().IsMatch(config);

    private static string? ReadConfig(string installDir, string relative)
    {
        // The desktop app now stores its settings in userdata. Prefer it over pre-migration files.
        foreach (var root in new[] { "userdata", "", "data" })
        {
            var path = Path.Combine(installDir, root, relative);
            if (!File.Exists(path)) continue;
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }
}
