namespace ScriptManager.Win32;

/// <summary>Tracks the agent's published frames. The preview checks its own presentation time independently.</summary>
public sealed class DirectViewWatchdog(bool allowRestart = true)
{
    private const int StallSeconds = 5;
    private long _published;
    private int _quietSeconds;
    private int _mouseMoves;
    private int _healthySeconds;

    /// <summary>Called once per second by the capture worker, including before the first successful write.</summary>
    public bool ShouldRestart(long published, bool cursorMoved)
    {
        if (published != _published)
        {
            _published = published;
            _quietSeconds = _mouseMoves = 0;
            // A still desktop may produce just one frame on startup. Don't restart it every five seconds.
            if (!allowRestart && ++_healthySeconds >= 10) allowRestart = true;
            return false;
        }

        _healthySeconds = 0;
        _quietSeconds++;
        if (cursorMoved) _mouseMoves++;
        if (!allowRestart || (_mouseMoves < 2 && _quietSeconds < StallSeconds)) return false;
        allowRestart = false;
        return true;
    }

    /// <summary>Only a recent, successful presentation may cover the Remote Desktop picture.</summary>
    public static bool ShouldShow(long lastPresentedMs, long nowMs)
        => lastPresentedMs >= 0 && nowMs - lastPresentedMs < StallSeconds * 1000;
}
