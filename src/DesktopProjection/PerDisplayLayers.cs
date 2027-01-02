using System.Runtime.InteropServices;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace DesktopProjection;

// Two windows attached to the desktop show one composition scene: the source window above the icons receives input, and a
// disabled copy lies between the icons and the wallpaper. Window masks give each display to one of them.
internal sealed class PerDisplayLayers(ProjectionWindow source, PerDisplayLayout layout) : IDisposable
{
    private readonly Stack<IDisposable> _visuals = new();
    private BackgroundWindow? _background;
    private DesktopParentAttachment? _sourceAttachment, _backgroundAttachment;
    private DesktopWallpaperLayer? _wallpaper;
    private DesktopObserver? _observer;
    private IntPtr _sourceWindow;
    private bool _disposed;
    public event Action? Changed;
    public IntPtr BackgroundHandle { get; private set; }
    public DesktopWindowTarget? BackgroundTarget { get; private set; }
    public IntPtr Parent => _wallpaper?.Parent ?? IntPtr.Zero;
    public IntPtr Icons => _wallpaper?.Icons ?? IntPtr.Zero;
    public IntPtr Wallpaper => _wallpaper?.Wallpaper ?? IntPtr.Zero;

    public void Initialize(Compositor compositor, ContainerVisual scene)
    {
        _sourceWindow = source.Handle;
        _background = new BackgroundWindow(layout.Plan.Bounds);
        _background.Destroyed += source.ReportWindowLost;
        _background.Changed += () => Changed?.Invoke();
        BackgroundHandle = _background.Handle;
        // After handle creation, so WinForms applies WS_DISABLED.
        _background.Enabled = false;
        if (!NativeMethods.SetLayeredWindowAttributes(BackgroundHandle, 0, 255, 2))
            throw new SurfaceException(new("PassiveStyleFailed", "The passive window style could not be initialized.", Marshal.GetLastWin32Error()));
        WindowMask.Apply(_sourceWindow, layout.Foreground);
        WindowMask.Apply(BackgroundHandle, layout.Background);
        var shared = Own(compositor.CreateVisualSurface());
        shared.SourceVisual = scene;
        shared.SourceSize = new(layout.Plan.Bounds.Width, layout.Plan.Bounds.Height);
        var brush = Own(compositor.CreateSurfaceBrush(shared));
        brush.Stretch = CompositionStretch.None;
        brush.HorizontalAlignmentRatio = 0;
        brush.VerticalAlignmentRatio = 0;
        var output = Own(compositor.CreateSpriteVisual());
        output.Size = shared.SourceSize;
        output.Brush = brush;
        BackgroundTarget = CompositionInterop.CreateTarget(compositor, BackgroundHandle);
        BackgroundTarget.Root = output;
    }

    public void Attach()
    {
        _wallpaper = DesktopWallpaperLayer.Prepare();
        _backgroundAttachment = new DesktopParentAttachment(BackgroundHandle);
        _backgroundAttachment.Attach(layout.Plan.Bounds);
        _wallpaper.Place(BackgroundHandle);
        // Attached last, so it is the top child of the desktop, above the icon view.
        _sourceAttachment = new DesktopParentAttachment(_sourceWindow);
        _sourceAttachment.Attach(layout.Plan.Bounds);
        _observer = new DesktopObserver(() => Changed?.Invoke());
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
    }

    public void Verify()
    {
        if (_disposed || _background is null || _wallpaper is null || _sourceAttachment is null || _backgroundAttachment is null)
            throw new SurfaceException(new("PerDisplayLayerUnavailable", "A scene layer is unavailable."));
        if (source.ClientSize != layout.Plan.Bounds.Size || _background.ClientSize != layout.Plan.Bounds.Size)
            throw new SurfaceException(new("PerDisplayViewportChanged", "Both scene layers must keep the full physical viewport."));
        WindowMask.Verify(_sourceWindow, layout.Foreground);
        WindowMask.Verify(BackgroundHandle, layout.Background);
        _sourceAttachment.Verify();
        _backgroundAttachment.Verify();
        var order = _wallpaper.Verify(BackgroundHandle);
        var foreground = order.IndexOf(_sourceWindow);
        if (foreground < 0 || order.IndexOf(_wallpaper.Icons) <= foreground)
            throw new SurfaceException(new("PerDisplayForegroundCovered", "The foreground layer is no longer above the icon view. No Shell window will be reordered."));
    }

    private T Own<T>(T visual) where T : IDisposable { _visuals.Push(visual); return visual; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Changed = null;
        try { Hide(); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        { HostJson.WriteFailure(new("PerDisplayHideFailed", "The background window could not be hidden before cleanup.", exception.HResult)); }
        _observer?.Dispose();
        foreach (var attachment in new[] { _sourceAttachment, _backgroundAttachment })
            if (attachment?.Release() is { } failure) HostJson.WriteFailure(failure);
        Release(BackgroundTarget);
        while (_visuals.TryPop(out var visual)) Release(visual);
        _background?.Dispose();
        if (NativeMethods.IsWindow(BackgroundHandle))
            HostJson.WriteFailure(new("PerDisplayWindowCleanupFailed", "The behind-icon layer window was not destroyed."));

        static void Release(IDisposable? visual)
        {
            try { visual?.Dispose(); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException)
            { HostJson.WriteFailure(new("PerDisplayVisualCleanupFailed", "A composition resource could not be released.", exception.HResult)); }
        }
    }

    private sealed class BackgroundWindow : Form
    {
        public event Action? Changed;
        public event Action? Destroyed;
        public BackgroundWindow(Rectangle bounds)
        {
            Text = $"{ProjectionNames.App} · Mixed (behind icons)";
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = bounds;
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                // A tool window has no taskbar button. ShowInTaskbar would hide the button by adding an owner window.
                var parameters = base.CreateParams;
                parameters.ExStyle = (parameters.ExStyle & ~NativeMethods.WsExAppWindow) |
                    NativeMethods.WsExToolWindow | NativeMethods.WsExPassive;
                return parameters;
            }
        }
        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == NativeMethods.WmNcDestroy) Destroyed?.Invoke();
            else if (message.Msg is 0x0047 or 0x007D or 0x02E0 or 0x000A) Changed?.Invoke();
        }
    }
}
