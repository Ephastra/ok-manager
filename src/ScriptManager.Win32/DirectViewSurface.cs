using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScriptManager.Win32;

/// <summary>
/// Direct view: a child window laid over the Remote Desktop control that draws the frames the agent copies into a
/// <see cref="ChildSessionFrameBuffer"/>. It shows only once the first frame arrives, so the Remote Desktop picture
/// stays visible until then.
/// </summary>
/// <remarks>
/// The Remote Desktop control reads mouse input with its own invisible "Input Capture Window", which runs on another
/// thread, so <c>HTTRANSPARENT</c> cannot pass clicks to it. <see cref="AttachInside"/> therefore places the surface
/// inside the control, just below that window: the input window stays on top and gets every click, and the picture
/// shows through it over the control's own output.
/// </remarks>
/// <remarks>
/// Frames are uploaded into a flip-model swap chain the size of the frame; DXGI stretches it to the window,
/// so no shaders are needed. Rendering runs on its own thread, woken by the buffer's frame event.
/// </remarks>
internal sealed unsafe class DirectViewSurface : Control
{
    // A blocked Present may outlive Stop's join timeout. Keep the buffer and timestamps with their
    // render loop so a late frame cannot bring a stopped stream back on top of RDP.
    private sealed class RenderSession
    {
        public volatile bool Stopping;
        public long LastPresentedMs = -1;
    }

    private RenderSession? _session;
    private Thread? _thread;
    private readonly System.Windows.Forms.Timer _frameTimer = new() { Interval = 250 };
    private bool _showingFrames;

    /// <summary>Reports frame rate, rendering errors and fallback to Remote Desktop.</summary>
    public event Action<string>? DiagnosticLog;

    public DirectViewSurface()
    {
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        BackColor = System.Drawing.Color.Black;
        Visible = false;
        _frameTimer.Tick += (_, _) => UpdateFrameVisibility();
    }

    public bool IsRunning => _thread is not null;

    // The agent can hang while tearing down a lost capture. Never wait for it (or the render thread)
    // to tell us to uncover RDP. A quiet desktop can resume normally on its next frame.
    private void UpdateFrameVisibility()
    {
        if (_session is not { } session) return;
        var show = DirectViewWatchdog.ShouldShow(Interlocked.Read(ref session.LastPresentedMs), Environment.TickCount64);
        if (show == _showingFrames) return;
        _showingFrames = show;
        Visible = show;
        if (show)
        {
            if (IsAttachedInside) Reposition();
            else BringToFront();
        }
        else
        {
            DiagnosticLog?.Invoke("直连画面未更新，已切回远程桌面画面。");
        }
    }

    private nint _container;
    private nint _inputWindow;
    private System.Drawing.Size _lastTargetSize;

    /// <summary>Whether the surface sits inside the Remote Desktop control (see <see cref="AttachInside"/>).</summary>
    public bool IsAttachedInside => _container != 0 && IsHandleCreated && IsWindow(_container) && GetParent(Handle) == _container;

    /// <summary>
    /// Moves the surface inside the Remote Desktop control <paramref name="axHost"/>, just below its input window.
    /// False when the control's windows are not there (not connected yet).
    /// </summary>
    public bool AttachInside(Control axHost)
    {
        if (axHost.IsDisposed || !axHost.IsHandleCreated) return false;
        var container = FindDescendant(axHost.Handle, "UIContainerClass");
        var input = container == 0 ? 0 : FindDescendant(container, "IHWindowClass");
        if (container == 0 || input == 0) return false;
        if (GetParent(Handle) != container) SetParent(Handle, container);
        _container = container;
        _inputWindow = input;
        Reposition(axHost.ClientSize);
        return true;
    }

    /// <summary>
    /// Sizes the surface to match the visible viewport and keeps it just below the input window.
    /// Passing <paramref name="targetSize"/> avoids reading a stale or oversized <c>UIContainerClass</c> rect
    /// while mstscax is still processing a resize asynchronously on its worker thread.
    /// </summary>
    public void Reposition(System.Drawing.Size? targetSize = null)
    {
        if (targetSize is { Width: > 0, Height: > 0 } explicitSize)
            _lastTargetSize = explicitSize;

        if (!IsAttachedInside) return;

        int width;
        int height;
        if (_lastTargetSize is { Width: > 0, Height: > 0 })
        {
            width = _lastTargetSize.Width;
            height = _lastTargetSize.Height;
        }
        else if (GetClientRect(_container, out var r))
        {
            width = r.Right - r.Left;
            height = r.Bottom - r.Top;
        }
        else
        {
            return;
        }

        const uint SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
        SetWindowPos(Handle, _inputWindow, 0, 0, width, height, SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// Moves the surface back under <paramref name="parent"/>, before the Remote Desktop control's windows are destroyed
    /// (they would destroy it with them).
    /// </summary>
    public void Detach(Control parent)
    {
        if (_container == 0) return;
        _container = 0;
        _inputWindow = 0;
        if (IsHandleCreated && !parent.IsDisposed && parent.IsHandleCreated)
            SetParent(Handle, parent.Handle);
    }

    private static nint FindDescendant(nint parent, string className)
    {
        nint found = 0;
        var name = new char[64];
        EnumChildWindows(parent, (child, _) =>
        {
            fixed (char* p = name)
            {
                var length = GetClassNameW(child, p, name.Length);
                if (new ReadOnlySpan<char>(p, length).SequenceEqual(className))
                {
                    found = child;
                    return false;
                }
            }
            return true;
        }, 0);
        return found;
    }

    private delegate bool EnumChildProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumChildProc callback, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, char* name, int maxCount);
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetParent(nint child, nint parent);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>Starts drawing frames from <paramref name="buffer"/>, which this surface then owns.</summary>
    public void Start(ChildSessionFrameBuffer buffer)
    {
        Stop();
        var hwnd = Handle;
        var session = _session = new RenderSession();
        _thread = new Thread(() => RenderLoop(session, buffer, hwnd))
            { IsBackground = true, Name = "DirectView-Render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _frameTimer.Start();
    }

    public void Stop()
    {
        if (_session is null) return;
        _frameTimer.Stop();
        _session.Stopping = true;
        _session = null;
        _showingFrames = false;
        Visible = false;
        _thread?.Join(3000);
        _thread = null;
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = HTTRANSPARENT;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // The swap chain draws the content; nothing to paint here.
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop();
            _frameTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RenderLoop(RenderSession session, ChildSessionFrameBuffer buffer, nint hwnd)
    {
        nint device = 0, context = 0, swapChain = 0;
        int chainWidth = 0, chainHeight = 0;
        long lastSequence = 0, drawn = 0, lastDrawn = 0;
        var clock = Stopwatch.StartNew();
        var lastReport = clock.Elapsed;

        try
        {
            Check(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out device, out _, out context), "D3D11CreateDevice");

            while (!session.Stopping)
            {
                buffer.FrameEvent.WaitOne(100);
                if (session.Stopping) break;
                if (!buffer.TryGetLatest(out var sequence, out var slot, out var width, out var height, out var stride)
                    || sequence == lastSequence)
                    continue;

                if (swapChain == 0 || width != chainWidth || height != chainHeight)
                {
                    if (swapChain != 0)
                    {
                        Marshal.Release(swapChain);
                        swapChain = 0;
                    }
                    swapChain = CreateSwapChain(device, hwnd, width, height);
                    chainWidth = width;
                    chainHeight = height;
                }

                var iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                nint backBuffer;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Vtbl(swapChain)[9])(swapChain, 0, &iidTexture, &backBuffer), "GetBuffer");
                try
                {
                    // UpdateSubresource copies the pixels before it returns.
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)Vtbl(context)[48])(
                        context, backBuffer, 0, 0, buffer.GetPixels(slot), (uint)stride, 0);
                }
                finally
                {
                    Marshal.Release(backBuffer);
                }

                // The agent overwrote the slot while it was being copied: wait for the next frame.
                if (!buffer.IsStillValid(slot, sequence))
                    continue;

                lastSequence = sequence;
                // Interval 0: a newer frame replaces one not yet shown instead of waiting for the next refresh.
                Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtbl(swapChain)[8])(swapChain, 0, 0), "Present");
                Interlocked.Exchange(ref session.LastPresentedMs, Environment.TickCount64);
                drawn++;

                var now = clock.Elapsed;
                if (now - lastReport >= TimeSpan.FromSeconds(10))
                {
                    DiagnosticLog?.Invoke($"直连画面（预览）：{(drawn - lastDrawn) / (now - lastReport).TotalSeconds:F1} FPS，{width}×{height}。");
                    lastReport = now;
                    lastDrawn = drawn;
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog?.Invoke($"直连画面绘制失败：{ex.Message}");
            Interlocked.Exchange(ref session.LastPresentedMs, -1);
        }
        finally
        {
            buffer.Dispose();
            if (swapChain != 0) Marshal.Release(swapChain);
            if (context != 0) Marshal.Release(context);
            if (device != 0) Marshal.Release(device);
        }
    }

    private static nint CreateSwapChain(nint device, nint hwnd, int width, int height)
    {
        // The factory that created the device's adapter: device -> IDXGIDevice -> adapter -> IDXGIFactory2.
        var iidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        var iidFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        Check(Marshal.QueryInterface(device, in iidDxgiDevice, out var dxgiDevice), "QueryInterface(IDXGIDevice)");
        nint adapter = 0, factory = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(dxgiDevice)[7])(dxgiDevice, &adapter), "GetAdapter");
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(adapter)[6])(adapter, &iidFactory2, &factory), "GetParent");
            var desc = new SwapChainDesc1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = 87,        // DXGI_FORMAT_B8G8R8A8_UNORM
                SampleCount = 1,
                BufferUsage = 0x20, // DXGI_USAGE_RENDER_TARGET_OUTPUT
                BufferCount = 2,
                Scaling = 0,        // DXGI_SCALING_STRETCH
                SwapEffect = 4,     // DXGI_SWAP_EFFECT_FLIP_DISCARD
            };
            nint swapChain;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, SwapChainDesc1*, nint, nint, nint*, int>)Vtbl(factory)[15])(
                factory, device, hwnd, &desc, 0, 0, &swapChain), "CreateSwapChainForHwnd");
            return swapChain;
        }
        finally
        {
            if (factory != 0) Marshal.Release(factory);
            if (adapter != 0) Marshal.Release(adapter);
            Marshal.Release(dxgiDevice);
        }
    }

    private static void** Vtbl(nint com) => *(void***)com;

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed (0x{hr:X8}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc1
    {
        public uint Width, Height, Format, Stereo, SampleCount, SampleQuality, BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        nint featureLevels, uint numLevels, uint sdkVersion, out nint device, out int featureLevel, out nint context);
}
