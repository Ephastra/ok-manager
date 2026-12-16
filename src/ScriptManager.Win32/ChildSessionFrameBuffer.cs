using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ScriptManager.Win32;

/// <summary>
/// Shared memory that carries Child Session desktop frames from the agent (writer, inside the session) to the
/// preview (reader, on the main desktop), plus an event the writer signals after each frame.
/// The host creates both in the Global namespace, because the two processes run in different sessions.
/// </summary>
/// <remarks>
/// Layout: a 4 KiB header, then <see cref="SlotCount"/> slots of <see cref="SlotCapacity"/> bytes of BGRA pixels.
/// Header: magic, version, slot capacity, then the newest published sequence number at <see cref="LatestOffset"/>,
/// and per slot a sequence number (-1 while it is being written), width, height and row stride.
/// The writer fills slot <c>sequence % SlotCount</c>; a reader checks the slot's sequence before and after copying.
/// </remarks>
public sealed unsafe class ChildSessionFrameBuffer : IDisposable
{
    public const int SlotCount = 3;
    private const int Magic = 0x5644_4B4F; // "OKDV"
    private const int Version = 1;
    private const int HeaderSize = 4096;
    private const int LatestOffset = 16;
    private const int SlotHeaderOffset = 64;
    private const int SlotHeaderSize = 64;

    private readonly SafeFileHandle _mapping;
    private readonly byte* _view;
    private readonly EventWaitHandle _frameEvent;
    private bool _disposed;

    public int SlotCapacity { get; }

    /// <summary>Signalled by the writer after each published frame.</summary>
    public WaitHandle FrameEvent => _frameEvent;

    private ChildSessionFrameBuffer(SafeFileHandle mapping, byte* view, EventWaitHandle frameEvent, int slotCapacity)
    {
        _mapping = mapping;
        _view = view;
        _frameEvent = frameEvent;
        SlotCapacity = slotCapacity;
        // A restarted agent capture reopens the same mapping. Its first frame must have a new sequence.
        _nextSequence = Volatile.Read(ref *Latest) + 1;
    }

    /// <summary>The host creates the buffer for frames up to <paramref name="maxWidth"/> x <paramref name="maxHeight"/>.</summary>
    public static ChildSessionFrameBuffer Create(string name, int maxWidth, int maxHeight)
    {
        var slotCapacity = checked(maxWidth * maxHeight * 4);
        var total = checked((long)HeaderSize + (long)slotCapacity * SlotCount);

        // SYSTEM, Administrators and the current user: the agent runs as the same user, elevated or not, or as SYSTEM.
        var user = WindowsIdentity.GetCurrent().User?.Value;
        var sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)" + (user is null ? "" : $"(A;;GA;;;{user})");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, out _))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
            var mapping = CreateFileMappingW(new IntPtr(-1), ref attributes, PAGE_READWRITE,
                (uint)(total >> 32), (uint)total, MappingName(name));
            if (mapping.IsInvalid)
                throw new System.ComponentModel.Win32Exception();
            var frameEvent = CreateEventW(ref attributes, false, false, EventName(name));
            if (frameEvent.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                mapping.Dispose();
                throw new System.ComponentModel.Win32Exception(error);
            }

            var view = Map(mapping, FILE_MAP_ALL_ACCESS);
            new Span<byte>(view, HeaderSize).Clear();
            *(int*)view = Magic;
            *(int*)(view + 4) = Version;
            *(int*)(view + 8) = slotCapacity;
            return new ChildSessionFrameBuffer(mapping, view, new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = frameEvent }, slotCapacity);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>The agent opens the buffer the host created.</summary>
    public static ChildSessionFrameBuffer Open(string name)
    {
        var mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, false, MappingName(name));
        if (mapping.IsInvalid)
            throw new System.ComponentModel.Win32Exception();
        var frameEvent = OpenEventW(EVENT_MODIFY_STATE | SYNCHRONIZE, false, EventName(name));
        if (frameEvent.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            mapping.Dispose();
            throw new System.ComponentModel.Win32Exception(error);
        }

        var view = Map(mapping, FILE_MAP_ALL_ACCESS);
        if (*(int*)view != Magic || *(int*)(view + 4) != Version)
        {
            UnmapViewOfFile(view);
            mapping.Dispose();
            frameEvent.Dispose();
            throw new InvalidDataException("The shared frame buffer has an unknown format.");
        }
        return new ChildSessionFrameBuffer(mapping, view, new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = frameEvent }, *(int*)(view + 8));
    }

    private static string MappingName(string name) => $@"Global\{name}_frames";
    private static string EventName(string name) => $@"Global\{name}_event";

    private static byte* Map(SafeFileHandle mapping, uint access)
    {
        var view = MapViewOfFile(mapping, access, 0, 0, 0);
        if (view == null)
        {
            var error = Marshal.GetLastWin32Error();
            mapping.Dispose();
            throw new System.ComponentModel.Win32Exception(error);
        }
        return view;
    }

    private long* Latest => (long*)(_view + LatestOffset);
    private byte* SlotHeader(int slot) => _view + SlotHeaderOffset + slot * SlotHeaderSize;
    private byte* SlotData(int slot) => _view + HeaderSize + (long)slot * SlotCapacity;

    // ---- writer (agent) ----

    private long _nextSequence;

    /// <summary>
    /// Writes one frame of <paramref name="height"/> rows from <paramref name="source"/> (row pitch
    /// <paramref name="sourcePitch"/>) and publishes it. False when the frame does not fit in a slot.
    /// </summary>
    public bool Write(byte* source, int width, int height, int sourcePitch)
    {
        var stride = width * 4;
        if ((long)stride * height > SlotCapacity)
            return false;

        var sequence = _nextSequence++;
        var slot = (int)(sequence % SlotCount);
        var header = SlotHeader(slot);
        Volatile.Write(ref *(long*)header, -1);
        Interlocked.MemoryBarrier();
        var dest = SlotData(slot);
        if (sourcePitch == stride)
        {
            Buffer.MemoryCopy(source, dest, SlotCapacity, (long)stride * height);
        }
        else
        {
            for (var y = 0; y < height; y++)
                Buffer.MemoryCopy(source + (long)y * sourcePitch, dest + (long)y * stride, stride, stride);
        }
        *(int*)(header + 8) = width;
        *(int*)(header + 12) = height;
        *(int*)(header + 16) = stride;
        Interlocked.MemoryBarrier();
        Volatile.Write(ref *(long*)header, sequence);
        Volatile.Write(ref *Latest, sequence);
        _frameEvent.Set();
        return true;
    }

    // ---- reader (host) ----

    /// <summary>The newest published frame: its sequence number (0 = none yet), slot and size.</summary>
    public bool TryGetLatest(out long sequence, out int slot, out int width, out int height, out int stride)
    {
        sequence = Volatile.Read(ref *Latest);
        slot = (int)(sequence % SlotCount);
        var header = SlotHeader(slot);
        width = *(int*)(header + 8);
        height = *(int*)(header + 12);
        stride = *(int*)(header + 16);
        return sequence > 0 && Volatile.Read(ref *(long*)header) == sequence && width > 0 && height > 0;
    }

    /// <summary>The pixels of <paramref name="slot"/>; only valid while <see cref="IsStillValid"/> is true.</summary>
    public byte* GetPixels(int slot) => SlotData(slot);

    /// <summary>Whether the writer has not started to overwrite the frame since <see cref="TryGetLatest"/>.</summary>
    public bool IsStillValid(int slot, long sequence)
    {
        Interlocked.MemoryBarrier();
        return Volatile.Read(ref *(long*)SlotHeader(slot)) == sequence;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnmapViewOfFile(_view);
        _mapping.Dispose();
        _frameEvent.Dispose();
    }

    private const uint PAGE_READWRITE = 0x04;
    private const uint FILE_MAP_ALL_ACCESS = 0xF001F;
    private const uint EVENT_MODIFY_STATE = 0x0002;
    private const uint SYNCHRONIZE = 0x00100000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileMappingW(IntPtr file, ref SecurityAttributes attributes, uint protect, uint sizeHigh, uint sizeLow, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFileMappingW(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern byte* MapViewOfFile(SafeFileHandle mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern bool UnmapViewOfFile(void* view);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateEventW(ref SecurityAttributes attributes, bool manualReset, bool initialState, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle OpenEventW(uint access, bool inherit, string name);
}
