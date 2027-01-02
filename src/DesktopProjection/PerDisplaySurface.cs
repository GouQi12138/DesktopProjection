using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace DesktopProjection;

// Mixed placement: one WebView2 composition controller renders one scene into our visual tree, and PerDisplayLayers
// shows it above the icons on the selected displays and behind them elsewhere. Mouse input is forwarded from the
// masked source window; keyboard and IME stay native through controller focus.
internal sealed class PerDisplaySurface : ProjectionWindow
{
    private readonly ProjectionPlan _plan;
    private readonly PerDisplayLayout _layout;
    private readonly WebViewContent _page;
    private readonly string _profile;
    private Compositor? _compositor;
    private DesktopWindowTarget? _target;
    private bool _resourcesReleased, _deferredDispose, _acceptInput, _trackingMouse,
        _layerVerificationQueued;
    private uint _buttons;

    internal Task Disposal { get; private set; } = Task.CompletedTask;
    public override string? RuntimeVersion => _page.RuntimeVersion;
    internal uint? BrowserProcessId => _page.BrowserProcessId;
    internal PerDisplayLayers? Layers { get; private set; }
    internal CoreWebView2CompositionController? Controller { get; private set; }
    internal ContainerVisual? Scene { get; private set; }
    private bool OwnsCapture => IsHandleCreated && GetCapture() == Handle;

    public PerDisplaySurface(ProjectionPlan plan, ContentSource content, string profile)
    {
        _page = new(content);
        var (layout, failure) = PerDisplayLayout.Create(plan);
        _layout = layout ?? throw new SurfaceException(failure ?? new("PerDisplaySelectionInvalid", "The per-display layout is invalid."));
        _plan = _layout.Plan;
        _profile = profile;
        Text = $"{ProjectionNames.App} · Mixed (above icons)";
        FormBorderStyle = FormBorderStyle.None;
        Bounds = plan.Bounds;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            // A tool window has no taskbar button. ShowInTaskbar would hide the button by adding an owner window.
            var parameters = base.CreateParams;
            parameters.ExStyle = (parameters.ExStyle & ~NativeMethods.WsExAppWindow) | NativeMethods.WsExToolWindow;
            return parameters;
        }
    }

    protected override async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Handle;
            if (Bounds != _plan.Bounds)
                throw new SurfaceException(new("PerDisplayGeometryChanged", "The scene window no longer matches the approved viewport."));
            _compositor = new Compositor();
            Scene = _compositor.CreateContainerVisual();
            Scene.Size = new(ClientSize.Width, ClientSize.Height);
            _target = CompositionInterop.CreateTarget(_compositor, Handle);
            _target.Root = Scene;
            Layers = new PerDisplayLayers(this, _layout);
            Layers.Changed += QueueLayerVerification;
            Layers.Initialize(_compositor, Scene);
            // Attach before creating the controller, so that it starts with its final parent window.
            Layers.Attach();
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_profile);
            var environment = await CoreWebView2Environment.CreateAsync(null, _profile);
            cancellationToken.ThrowIfCancellationRequested();
            var controller = await environment.CreateCoreWebView2CompositionControllerAsync(Handle);
            if (Releasing || cancellationToken.IsCancellationRequested)
            {
                controller.Close();
                throw new OperationCanceledException(cancellationToken);
            }
            Controller = controller;
            // The page never receives files; no OLE target is registered for the scene.
            controller.AllowExternalDrop = false;
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1;
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            controller.Bounds = new(OffDisplayRuntimeOffset(), ClientSize);
            controller.RootVisualTarget = Scene;
            controller.IsVisible = true;
            controller.CursorChanged += (_, _) =>
            {
                try
                {
                    if (!Releasing && _acceptInput && IsHandleCreated && WindowFromPoint(Cursor.Position) == Handle)
                        SetCursor(controller.Cursor);
                }
                catch (Exception exception) when (exception is COMException or InvalidOperationException)
                { ReportFailure(ToFailure(exception, "PerDisplayCursorFailed")); }
            };
            // Browser-native menus would follow the off-display controller origin.
            controller.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            controller.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            await _page.LoadAsync(controller.CoreWebView2, Navigation, NotifyContent, ReportFailure, cancellationToken);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested || Releasing)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            throw new SurfaceException(new("WebViewRuntimeMissing", "Install the WebView2 Runtime first.", exception.HResult));
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException or
            IOException or UnauthorizedAccessException)
        {
            throw new SurfaceException(ToFailure(exception, "RendererInitializationFailed"));
        }
    }

    // The runtime keeps a hit-testable window at ParentWindow + Bounds directly above the Shell desktop.
    // Desktop-hosted layers are below it, so its rectangle must stay off every display and the scene.
    private Point OffDisplayRuntimeOffset()
    {
        var origin = PointToScreen(Point.Empty);
        var runtime = new Rectangle(PerDisplayLayout.RuntimeAnchor, ClientSize);
        if (Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(runtime)) ||
            runtime.IntersectsWith(new Rectangle(origin, ClientSize)))
            throw new SurfaceException(new("PerDisplayRuntimeAnchorUnavailable", "No off-display position is available for the renderer's input window."));
        return new(runtime.X - origin.X, runtime.Y - origin.Y);
    }

    internal void VerifyRuntimeWindowsOffDisplay()
    {
        if (BrowserProcessId is not { } id || Controller is not { } controller) return;
        var projection = new Rectangle(PointToScreen(Point.Empty), ClientSize);
        if (RendererInputWindow.FindOnDisplay(RendererInputWindow.ReadVisible(id), controller.Bounds.Size, projection) is not null)
            throw new SurfaceException(new("PerDisplayRuntimeWindowOnDisplay", "The renderer's input window covers a display or the scene; desktop input would be intercepted."));
    }

    public override void ShowSurface()
    {
        CheckReady();
        try
        {
            Layers!.ShowBackground();
            Controller!.IsVisible = true;
            Enabled = true;
            Show();
            Layers.Verify();
            VerifyRuntimeWindowsOffDisplay();
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        { throw new SurfaceException(ToFailure(exception, "WindowShowFailed")); }
        _acceptInput = true;
        SetPresentation(PresentationState.Visible);
    }

    public override void HideSurface()
    {
        StopInput();
        Layers?.Hide();
        if (IsHandleCreated && !IsDisposed)
        {
            Enabled = false;
            Hide();
        }
        SetPresentation(PresentationState.Hidden);
    }

    // Lock retention: keep the page and attachments, hide both layers and the runtime window; ShowSurface revalidates.
    public override void PauseSurface()
    {
        CheckReady();
        try
        {
            StopInput();
            Layers!.Hide();
            Enabled = false;
            Hide();
            Controller!.IsVisible = false;
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        { throw new SurfaceException(ToFailure(exception, "WindowPauseFailed")); }
        SetPresentation(PresentationState.Hidden);
    }

    private void StopInput()
    {
        _acceptInput = false;
        _buttons = 0;
        _trackingMouse = false;
        if (!OwnsCapture) return;
        if (!ReleaseCapture()) LogCleanupFailure(new Win32Exception(Marshal.GetLastWin32Error()));
    }

    private void SetPresentation(PresentationState state) => PublishPresentation(new(state,
        Layers?.Parent.ToInt64() ?? 0, Layers?.Icons.ToInt64() ?? 0, Layers?.Wallpaper.ToInt64() ?? 0));

    internal void CancelGesture()
    {
        if (_buttons == 0) return;
        _buttons = 0;
        _trackingMouse = false;
        // Leave ends WebView2 pointer capture without synthesizing a click on the pressed target.
        Controller?.SendMouseInput(CoreWebView2MouseEventKind.Leave, 0, 0, Point.Empty);
        if (OwnsCapture && !ReleaseCapture())
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ReleaseCapture failed.");
        NotifyContent(new("PerDisplayCaptureCancelled", "The mouse gesture was cancelled. The page remains open."));
    }

    protected override void ReportFailure(Failure failure)
    {
        if (PostFault(failure)) HideSurface();
    }

    private void QueueLayerVerification()
    {
        if (!_acceptInput || Releasing || _layerVerificationQueued || !IsHandleCreated) return;
        _layerVerificationQueued = true;
        BeginInvoke(() =>
        {
            _layerVerificationQueued = false;
            if (!_acceptInput || Releasing) return;
            try
            {
                Layers!.Verify();
                VerifyRuntimeWindowsOffDisplay();
            }
            catch (SurfaceException exception) { ReportFailure(exception.Failure); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException)
            { ReportFailure(ToFailure(exception, "PerDisplayVerificationFailed")); }
        });
    }
    protected override void OnActivated(EventArgs args)
    {
        base.OnActivated(args);
        if (_acceptInput && Controller is not null && OwnsForeground())
        {
            try { Controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException)
            { ReportFailure(ToFailure(exception, "PerDisplayFocusFailed")); }
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs args)
    {
        base.OnDpiChanged(args);
        if (_acceptInput) ReportFailure(new("PerDisplayDpiChanged", "Display scale changed; start the scene again explicitly."));
    }

    protected override void OnLocationChanged(EventArgs args)
    {
        base.OnLocationChanged(args);
        if (Releasing || Controller is null) return;
        try { Controller.NotifyParentWindowPositionChanged(); }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        { ReportFailure(ToFailure(exception, "PerDisplayPositionFailed")); }
    }

    protected override void WndProc(ref Message message)
    {
        if (!Releasing && _acceptInput && Controller is not null)
        {
            try
            {
                if (message.Msg == 0x001F || message.Msg == 0x0215 && message.LParam != Handle)
                    CancelGesture();
                else if (message.Msg == 0x0020 && (message.LParam.ToInt64() & 0xffff) == 1)
                {
                    SetCursor(Controller.Cursor);
                    message.Result = new IntPtr(1);
                    return;
                }
                else if (DecodeMouse(message.Msg, message.WParam, message.LParam, PointToClient) is { } input)
                {
                    RouteMouse(input);
                    message.Result = input.Kind is CoreWebView2MouseEventKind.XButtonDown or
                        CoreWebView2MouseEventKind.XButtonUp or CoreWebView2MouseEventKind.XButtonDoubleClick
                        ? new IntPtr(1) : IntPtr.Zero;
                    return;
                }
            }
            catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException or SurfaceException)
            {
                ReportFailure(exception is SurfaceException surface ? surface.Failure : ToFailure(exception, "PerDisplayInputFailed"));
                return;
            }
        }
        base.WndProc(ref message);
        if (message.Msg is 0x0047 or 0x007D or 0x02E0) QueueLayerVerification();
    }

    // The attached window is a child of the desktop, so the desktop window is in the foreground when the page is in use.
    private bool OwnsForeground() => NativeMethods.GetForegroundWindow() == NativeMethods.GetAncestor(Handle, 2);

    private void RouteMouse(MousePacket input)
    {
        if (Controller is not { } controller) return;
        if (input.Kind == CoreWebView2MouseEventKind.Leave)
        {
            _trackingMouse = false;
            if (_buttons == 0) controller.SendMouseInput(input.Kind, 0, 0, Point.Empty);
            return;
        }
        if (!input.CanRoute(_layout, _buttons != 0 && OwnsCapture ? _buttons : 0)) return;
        if (input.IsDown)
        {
            if (!ClientRectangle.Contains(input.Point) || !OwnsForeground() || !_layout.ContainsForeground(input.Point))
                throw new SurfaceException(new("PerDisplayInputOwnerUnavailable", "A button press requires the foreground desktop and a foreground display."));
            Layers!.Verify();
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            if (GetCapture() != IntPtr.Zero && GetCapture() != Handle)
                throw new SurfaceException(new("PerDisplayCaptureUnavailable", "Another window owns capture; no capture will be stolen."));
            Capture = true;
            if (!OwnsCapture)
                throw new SurfaceException(new("PerDisplayCaptureUnavailable", "The scene window did not acquire native capture."));
        }
        if (!_trackingMouse && input.Kind == CoreWebView2MouseEventKind.Move && ClientRectangle.Contains(input.Point))
        {
            var tracking = new TrackMouse { Size = (uint)Marshal.SizeOf<TrackMouse>(), Flags = 2, Window = Handle };
            if (!TrackMouseEvent(ref tracking)) throw new Win32Exception(Marshal.GetLastWin32Error(), "TrackMouseEvent failed.");
            _trackingMouse = true;
        }
        ForwardMouse(input);
        if (input.IsUp && _buttons == 0 && OwnsCapture && !ReleaseCapture())
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ReleaseCapture failed.");
    }

    internal void ForwardMouse(MousePacket input)
    {
        if (Controller is not { } controller || Releasing) return;
        if (input.IsDown) _buttons |= input.Button;
        if (input.IsUp)
        {
            if ((_buttons & input.Button) == 0) return;
            _buttons &= ~input.Button;
        }
        // WebView-client coordinates are independent of the controller's off-display origin.
        controller.SendMouseInput(input.Kind, input.Keys, input.Data, input.Point);
    }

    internal readonly record struct MousePacket(CoreWebView2MouseEventKind Kind,
        CoreWebView2MouseEventVirtualKeys Keys, uint Data, Point Point, uint Button, bool IsDown, bool IsUp)
    {
        public bool CanRoute(PerDisplayLayout layout, uint capturedButtons) =>
            layout.ContainsForeground(Point) || capturedButtons != 0 &&
            (Kind == CoreWebView2MouseEventKind.Move || IsUp && (capturedButtons & Button) != 0);
    }

    internal static MousePacket? DecodeMouse(int message, IntPtr wParam, IntPtr lParam, Func<Point, Point> screenToClient)
    {
        if (message == 0x02A3) return new(CoreWebView2MouseEventKind.Leave, 0, 0, Point.Empty, 0, false, false);
        if (message is < 0x0200 or > 0x020E) return null;
        var point = new Point(unchecked((short)lParam.ToInt64()), unchecked((short)(lParam.ToInt64() >> 16)));
        var wheel = message is 0x020A or 0x020E;
        if (wheel) point = screenToClient(point);
        var xButton = message is 0x020B or 0x020C or 0x020D;
        var data = wheel ? unchecked((uint)(short)(wParam.ToInt64() >> 16)) :
            xButton ? (uint)((wParam.ToInt64() >> 16) & 0xffff) : 0;
        if (xButton && data is not (1 or 2))
            throw new SurfaceException(new("PerDisplayMouseDataInvalid", "An X-button message has an invalid button identifier."));
        uint button = message switch
        {
            0x0201 or 0x0202 or 0x0203 => 1,
            0x0204 or 0x0205 or 0x0206 => 2,
            0x0207 or 0x0208 or 0x0209 => 16,
            0x020B or 0x020C or 0x020D => data == 1 ? 32u : 64u,
            _ => 0,
        };
        return new((CoreWebView2MouseEventKind)message,
            (CoreWebView2MouseEventVirtualKeys)(wParam.ToInt64() & 0x7f), data, point, button,
            message is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020B or 0x020D,
            message is 0x0202 or 0x0205 or 0x0208 or 0x020C);
    }

    private static void LogCleanupFailure(Exception exception) =>
        HostJson.WriteFailure(ToFailure(exception, "PerDisplayCleanupFailed"));

    private static Failure ToFailure(Exception exception, string code) =>
        exception is SurfaceException surface ? surface.Failure :
        new(code, "A per-display renderer operation failed.", exception is Win32Exception native ? native.NativeErrorCode : exception.HResult);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_resourcesReleased) return;
            if (!Releasing)
            {
                BeginRelease();
                try { HideSurface(); }
                catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
                { LogCleanupFailure(exception); }
            }
            if (!Initialization.IsCompleted)
            {
                // Keep the hidden parent alive until the SDK's creation callback completes.
                if (!_deferredDispose)
                {
                    _deferredDispose = true;
                    Disposal = DisposeAfterInitializationAsync();
                }
                return;
            }
            _resourcesReleased = true;
            var controller = Controller;
            Controller = null;
            try { controller?.Close(); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException) { LogCleanupFailure(exception); }
            Layers?.Dispose();
            foreach (var resource in new IDisposable?[] { _target, Scene, _compositor })
            {
                try { resource?.Dispose(); }
                catch (Exception exception) when (exception is COMException or InvalidOperationException) { LogCleanupFailure(exception); }
            }
        }
        base.Dispose(disposing);
    }

    private async Task DisposeAfterInitializationAsync()
    {
        try { await Initialization; }
        catch (OperationCanceledException) when (Releasing) { }
        catch (Exception exception) { HostJson.WriteFailure(ToFailure(exception, "LateRendererCompletion")); }
        finally { Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouse { public uint Size, Flags; public IntPtr Window; public uint HoverTime; }
    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TrackMouse tracking);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
}
