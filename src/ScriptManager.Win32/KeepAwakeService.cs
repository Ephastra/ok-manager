using System.Runtime.InteropServices;

namespace ScriptManager.Win32;

/// <summary>
/// Keeps the PC (and display) from sleeping while held. Execution state is per thread, so each hold
/// owns a thread that sets the state and clears it on release; Windows combines the requests of all threads.
/// Nothing in the power plan is changed, and the request ends with the process.
/// </summary>
public sealed class KeepAwakeHold : IDisposable
{
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;

    private readonly ManualResetEventSlim _released = new();
    private readonly Thread _thread;

    public KeepAwakeHold(string owner, bool keepDisplayOn = true)
        : this(owner, keepDisplayOn, SetThreadExecutionState) { }

    internal KeepAwakeHold(string owner, bool keepDisplayOn, Func<uint, uint> setState)
    {
        Owner = owner;
        var flags = ES_CONTINUOUS | ES_SYSTEM_REQUIRED | (keepDisplayOn ? ES_DISPLAY_REQUIRED : 0);
        _thread = new Thread(() =>
        {
            setState(flags);
            try { _released.Wait(); }
            finally { setState(ES_CONTINUOUS); }
        })
        {
            IsBackground = true,
            Name = $"keep-awake:{owner}"
        };
        _thread.Start();
    }

    public string Owner { get; }

    public bool IsReleased => !_thread.IsAlive;

    public void Dispose()
    {
        // Signalling alone can race an immediate power action. Only the owning thread can clear its hold.
        lock (_released)
        {
            if (IsReleased) return;
            _released.Set();
            _thread.Join();
            _released.Dispose();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
