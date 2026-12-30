using System.Runtime.InteropServices;
using Windows.UI.Composition;

namespace DesktopProjection.Controlled;

// Two owned windows show one composition scene: the source window above the icons (native input) and a
// disabled, passive copy in Explorer's wallpaper slot. Native window regions assign each display to one layer.
internal sealed class PerDisplayLayers(Form source, PerDisplayLayout layout, bool offscreen) : IDisposable
{
    private readonly Stack<IDisposable> _resources = new();
    private BackgroundWindow? _background;
    private DesktopParentAttachment? _sourceAttachment, _backgroundAttachment;
    private DesktopWallpaperLayer? _wallpaper;
    private NativeDesktopSignals? _signals;
    private IntPtr _sourceWindow;
    private Rectangle _bounds;
    private bool _disposed;
    public event Action? Changed;
    public IntPtr BackgroundHandle { get; private set; }
    public bool Attached { get; private set; }
    public bool CleanupFailed { get; private set; }
    public IntPtr Parent => _wallpaper?.Parent ?? IntPtr.Zero;
    public IntPtr Icons => _wallpaper?.Icons ?? IntPtr.Zero;
    public IntPtr Wallpaper => _wallpaper?.Wallpaper ?? IntPtr.Zero;
    internal SpriteVisual? OutputVisual { get; private set; }

    public void Initialize(Compositor compositor, ContainerVisual visual)
    {
        _sourceWindow = source.Handle;
        _bounds = offscreen ? source.Bounds : layout.Plan.Bounds;
        _background = new BackgroundWindow(_bounds);
        _background.Changed += () => Changed?.Invoke();
        BackgroundHandle = _background.Handle;
        // After handle creation, so WinForms applies WS_DISABLED.
        _background.Enabled = false;
        if (!NativeMethods.SetLayeredWindowAttributes(BackgroundHandle, 0, 255, 2))
            throw NativeFailure("SetLayeredWindowAttributes");
        ApplyMask(_sourceWindow, layout.Foreground);
        ApplyMask(BackgroundHandle, layout.Background);
        var shared = Own(compositor.CreateVisualSurface());
        shared.SourceVisual = visual;
        shared.SourceSize = new(layout.Plan.Bounds.Width, layout.Plan.Bounds.Height);
        var brush = Own(compositor.CreateSurfaceBrush(shared));
        brush.Stretch = CompositionStretch.None;
        brush.HorizontalAlignmentRatio = 0;
        brush.VerticalAlignmentRatio = 0;
        var output = Own(compositor.CreateSpriteVisual());
        OutputVisual = output;
        output.Size = shared.SourceSize;
        output.Brush = brush;
        Own(CompositionInterop.CreateTarget(compositor, BackgroundHandle)).Root = output;
        Verify();
    }

    public void Attach()
    {
        if (_background is null) throw new InvalidOperationException("The background target is not initialized.");
        if (!offscreen)
        {
            _wallpaper = DesktopWallpaperLayer.Prepare();
            _backgroundAttachment = new DesktopParentAttachment(BackgroundHandle);
            _backgroundAttachment.Attach(_bounds);
            _wallpaper.Place(BackgroundHandle);
            // Attached last, so it is the top child of the desktop, above the icon view.
            _sourceAttachment = new DesktopParentAttachment(_sourceWindow);
            _sourceAttachment.Attach(_bounds);
            Attached = true;
            _signals = new NativeDesktopSignals(observeOrder: true);
            _signals.Changed += () => Changed?.Invoke();
            _signals.Start();
        }
        Verify();
    }

    public void ShowBackground()
    {
        if (_background is null) throw new InvalidOperationException("The background target is not initialized.");
        _background.Show();
        _background.Enabled = false;
        Verify();
    }

    public void Hide()
    {
        if (_background is { IsDisposed: false, IsHandleCreated: true } background) background.Hide();
        else if (NativeMethods.IsWindow(BackgroundHandle)) NativeMethods.ShowWindow(BackgroundHandle, 0);
    }

    public void Verify()
    {
        if (_disposed || _background is null) throw new SurfaceException(new("PerDisplayLayerUnavailable", "A scene layer is unavailable."));
        if (source.ClientSize != layout.Plan.Bounds.Size || _background.ClientSize != layout.Plan.Bounds.Size)
            throw new SurfaceException(new("PerDisplayViewportChanged", "Both scene layers must keep the full physical viewport."));
        VerifyMask(_sourceWindow, layout.Foreground);
        VerifyMask(BackgroundHandle, layout.Background);
        foreach (var window in new[] { _sourceWindow, BackgroundHandle })
        {
            if (!NativeMethods.IsWindow(window) ||
                NativeMethods.GetWindowThreadProcessId(window, out var process) == 0 || process != (uint)Environment.ProcessId ||
                !GetWindowRect(window, out var rect))
                throw NativeFailure("Read owned layer identity/geometry");
            if (Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) != _bounds ||
                (NativeMethods.GetWindowLongW(window, -20) & 8) != 0)
                throw new SurfaceException(new("PerDisplayLayerGeometryChanged", "A scene layer changed geometry or became topmost."));
        }
        var passive = NativeMethods.WsExLayered | NativeMethods.WsExNoActivate | NativeMethods.WsExTransparent;
        if ((NativeMethods.GetWindowLongW(BackgroundHandle, -16) & 0x08000000) == 0 ||
            (NativeMethods.GetWindowLongW(BackgroundHandle, -20) & passive) != passive)
            throw new SurfaceException(new("PerDisplayBackgroundEnabled", "The behind-icon layer lost its disabled/passive state."));
        if (!Attached) return;
        _sourceAttachment!.Verify();
        _backgroundAttachment!.Verify();
        _wallpaper!.Verify(BackgroundHandle);
        var children = new List<IntPtr>();
        var visited = 0;
        EnumChildWindows(_wallpaper.Parent, (window, _) =>
        {
            if (++visited > 4096) return false;
            if (GetAncestor(window, 1) == _wallpaper.Parent) children.Add(window);
            return true;
        }, IntPtr.Zero);
        var foregroundIndex = children.IndexOf(_sourceWindow);
        if (visited > 4096 || foregroundIndex < 0 || children.IndexOf(_wallpaper.Icons) <= foregroundIndex)
            throw new SurfaceException(new("PerDisplayForegroundCovered", "The foreground layer is no longer above the icon view. No Shell window will be reordered."));
    }
    private T Own<T>(T resource) where T : IDisposable { _resources.Push(resource); return resource; }

    internal static void ApplyMask(IntPtr window, IReadOnlyList<Rectangle> areas)
    {
        var region = CreateMask(areas);
        try
        {
            if (NativeMethods.SetWindowRgn(window, region, false) == 0) throw NativeFailure("SetWindowRgn");
            region = IntPtr.Zero; // Windows owns a region after SetWindowRgn succeeds.
        }
        finally { DeleteRegion(region); }
    }

    internal static void VerifyMask(IntPtr window, IReadOnlyList<Rectangle> areas)
    {
        var expected = CreateMask(areas);
        var actual = IntPtr.Zero;
        try
        {
            actual = NativeMethods.CreateRectRgn(0, 0, 0, 0);
            if (actual == IntPtr.Zero || GetWindowRgn(window, actual) == 0) throw NativeFailure("GetWindowRgn");
            if (!EqualRgn(actual, expected))
                throw new SurfaceException(new("PerDisplayMaskChanged", "A layer's native display mask differs from the approved coverage."));
        }
        finally
        {
            try { DeleteRegion(actual); }
            finally { DeleteRegion(expected); }
        }
    }

    private static IntPtr CreateMask(IReadOnlyList<Rectangle> areas)
    {
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero) throw NativeFailure("CreateRectRgn");
        var completed = false;
        try
        {
            foreach (var area in areas)
            {
                var part = NativeMethods.CreateRectRgn(area.Left, area.Top, area.Right, area.Bottom);
                if (part == IntPtr.Zero) throw NativeFailure("CreateRectRgn");
                try
                {
                    if (NativeMethods.CombineRgn(region, region, part, 2) == 0) throw NativeFailure("CombineRgn");
                }
                finally { DeleteRegion(part); }
            }
            completed = true;
            return region;
        }
        finally { if (!completed) DeleteRegion(region); }
    }

    private static void DeleteRegion(IntPtr region)
    {
        if (region != IntPtr.Zero && !NativeMethods.DeleteObject(region)) throw NativeFailure("DeleteObject(region)");
    }

    private static SurfaceException NativeFailure(string operation) =>
        new(new("PerDisplayLayerNativeFailed", operation + " failed.", Marshal.GetLastWin32Error()));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Changed = null;
        try { Hide(); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        { RecordFailure(new("PerDisplayHideFailed", "The background window could not be hidden before cleanup.", exception.HResult)); }
        _signals?.Dispose();
        if (_signals is { ReleaseSucceeded: false })
            RecordFailure(new("PerDisplayObserverCleanupFailed", "The desktop order observer was not released."));
        foreach (var attachment in new[] { _sourceAttachment, _backgroundAttachment })
            if (attachment?.Release() is { } failure) RecordFailure(failure);
        Attached = false;
        while (_resources.TryPop(out var resource))
        {
            try { resource.Dispose(); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException)
            { RecordFailure(new("PerDisplayVisualCleanupFailed", "A composition resource could not be released.", exception.HResult)); }
        }
        _background?.Dispose();
        if (NativeMethods.IsWindow(BackgroundHandle))
            RecordFailure(new("PerDisplayWindowCleanupFailed", "The behind-icon layer window was not destroyed."));
    }

    private void RecordFailure(Failure failure) { CleanupFailed = true; HostJson.WriteFailure(failure); }

    private sealed class BackgroundWindow : Form
    {
        public event Action? Changed;
        public BackgroundWindow(Rectangle bounds)
        {
            Text = "DesktopProjection Controlled - PerDisplay background";
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            // TOOLWINDOW hides the button; ShowInTaskbar avoids WinForms' hidden owner, so attachment sees an ownerless window.
            ShowInTaskbar = true;
            Bounds = bounds;
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var value = base.CreateParams;
                value.ExStyle = (value.ExStyle & ~NativeMethods.WsExAppWindow) | NativeMethods.WsExToolWindow |
                    NativeMethods.WsExLayered | NativeMethods.WsExNoActivate | NativeMethods.WsExTransparent;
                return value;
            }
        }
        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg is 0x0047 or 0x007D or 0x02E0 or 0x000A) Changed?.Invoke();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("user32.dll")]
    internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, NativeMethods.EnumWindowProc callback, IntPtr state);
    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EqualRgn(IntPtr first, IntPtr second);
}
