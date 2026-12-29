using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace DesktopProjection.Controlled;

// Explicit PerDisplay mode: one WebView2 composition controller renders one scene into our visual tree, and
// PerDisplayLayers shows it above the icons on foreground displays and behind them elsewhere. Mouse input is
// forwarded from the masked source window; keyboard and IME stay native through controller focus.
internal sealed class PerDisplaySurface : Form, IProjectionSurface
{
    private readonly ProjectionPlan _plan;
    private readonly PerDisplayLayout _layout;
    private readonly ContentSource _content;
    private readonly string _profile;
    private readonly bool _offscreen;
    private readonly TaskCompletionSource _navigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PerDisplayLayers? _layers;
    private CoreWebView2CompositionController? _controller;
    private Compositor? _compositor;
    private ContainerVisual? _visual;
    private DesktopWindowTarget? _target;
    private bool _disposing, _resourcesReleased, _deferredDispose, _acceptInput, _trackingMouse, _releasingCapture,
        _layerVerificationQueued;
    private Failure? _fault;
    private uint _buttons;

    public event Action<Failure>? Faulted;
    public event Action? CloseRequested;
    public event Action<PresentationSnapshot>? PresentationChanged;
    public event Action<Failure>? ContentNotice;
    public string? RuntimeVersion { get; private set; }
    public PresentationSnapshot? Presentation { get; private set; }
    internal Task Initialization { get; private set; } = Task.CompletedTask;
    internal Task Disposal { get; private set; } = Task.CompletedTask;
    internal string InitializationStage { get; private set; } = "NotStarted";
    internal uint? BrowserProcessId { get; private set; }
    internal IntPtr CreatedWindow { get; private set; }
    internal bool WebHasFocus { get; private set; }
    internal bool OwnsCapture => IsHandleCreated && GetCapture() == Handle;
    internal bool CleanupFailed { get; private set; }
    internal PerDisplayLayout SceneLayout => _layout;
    internal CoreWebView2 WebView => _controller?.CoreWebView2 ?? throw new InvalidOperationException("The renderer is not initialized.");
    internal Rectangle ControllerBounds => _controller?.Bounds ?? Rectangle.Empty;
    internal bool ControllerVisible => _controller?.IsVisible == true;
    internal IntPtr ControllerParent => _controller?.ParentWindow ?? IntPtr.Zero;
    internal bool ExternalDropAllowed => _controller?.AllowExternalDrop == true;
    internal IntPtr BackgroundWindow => _layers?.BackgroundHandle ?? IntPtr.Zero;
    internal bool ShellAttached => _layers?.Attached == true;
    internal ContainerVisual? SourceVisual => _visual;
    internal SpriteVisual? BackgroundVisual => _layers?.OutputVisual;
    internal void VerifyLayers() => _layers?.Verify();

    public PerDisplaySurface(ProjectionPlan plan, ContentSource content, string profile, bool offscreen = false)
    {
        var (layout, failure) = PerDisplayLayout.Create(plan);
        _layout = layout ?? throw new SurfaceException(failure ?? new("PerDisplaySelectionInvalid", "The per-display layout is invalid."));
        _plan = _layout.Plan;
        _content = content;
        _profile = profile;
        _offscreen = offscreen;
        Text = "DesktopProjection Controlled - PerDisplay";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        // TOOLWINDOW hides the button; ShowInTaskbar avoids WinForms' hidden owner, so attachment sees an ownerless window.
        ShowInTaskbar = true;
        Bounds = offscreen ? new(-30000, -30000, plan.Bounds.Width, plan.Bounds.Height) : plan.Bounds;
        FormClosed += (_, _) => { if (!_disposing) CloseRequested?.Invoke(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle = (parameters.ExStyle & ~NativeMethods.WsExAppWindow) | NativeMethods.WsExToolWindow;
            if (_offscreen) parameters.ExStyle |= NativeMethods.WsExNoActivate;
            return parameters;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Initialization = InitializeCoreAsync(cancellationToken);
        try { await Initialization.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken); }
        catch (TimeoutException)
        {
            ObserveLateInitialization();
            throw new SurfaceException(new("RendererTimeout", "The renderer did not become ready within 20 seconds."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveLateInitialization();
            throw;
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreatedWindow = Handle;
            VerifyGeometry();
            _compositor = new Compositor();
            _visual = _compositor.CreateContainerVisual();
            _visual.Size = new(ClientSize.Width, ClientSize.Height);
            _target = CompositionInterop.CreateTarget(_compositor, Handle);
            _target.Root = _visual;
            _layers = new PerDisplayLayers(this, _layout, _offscreen);
            _layers.Changed += QueueLayerVerification;
            _layers.Initialize(_compositor, _visual);
            // As in the verified S04 run, the controller is created after attachment, with its final parent tree.
            _layers.Attach();
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_profile);
            InitializationStage = "Environment";
            var environment = await CoreWebView2Environment.CreateAsync(null, _profile);
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeVersion = environment.BrowserVersionString;
            InitializationStage = "Controller";
            var controller = await environment.CreateCoreWebView2CompositionControllerAsync(Handle);
            if (_disposing || cancellationToken.IsCancellationRequested)
            {
                controller.Close();
                throw new OperationCanceledException(cancellationToken);
            }
            _controller = controller;
            BrowserProcessId = controller.CoreWebView2.BrowserProcessId;
            // The page never receives files; no OLE target is registered for the scene.
            controller.AllowExternalDrop = false;
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1;
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            controller.Bounds = new(OffDisplayRuntimeOffset(), ClientSize);
            controller.RootVisualTarget = _visual;
            controller.IsVisible = true;
            controller.GotFocus += (_, _) => { if (!_disposing) WebHasFocus = true; };
            controller.LostFocus += (_, _) =>
            {
                if (_disposing) return;
                WebHasFocus = false;
                if (_buttons != 0) CancelGesture("PerDisplayFocusLost");
            };
            controller.CursorChanged += (_, _) =>
            {
                try
                {
                    if (!_disposing && _acceptInput && WindowFromPoint(Cursor.Position) == Handle)
                        SetCursor(controller.Cursor);
                }
                catch (Exception exception) when (exception is COMException or InvalidOperationException)
                { ReportFailure(ToFailure(exception, "PerDisplayCursorFailed")); }
            };
            ConfigureContent(controller.CoreWebView2);
            InitializationStage = "Navigation";
            controller.CoreWebView2.Navigate(_content.Uri.AbsoluteUri);
            await _navigation.Task.WaitAsync(cancellationToken);
            InitializationStage = "Ready";
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested || _disposing)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            throw new SurfaceException(new("WebViewRuntimeMissing", "Install the WebView2 Runtime before running this prototype.", exception.HResult));
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException or
            IOException or UnauthorizedAccessException)
        {
            throw new SurfaceException(ToFailure(exception, "RendererInitializationFailed"));
        }
    }

    private void ConfigureContent(CoreWebView2 web)
    {
        var settings = web.Settings;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        // Browser-native menus would be positioned from the off-display Bounds origin and stay invisible.
        settings.AreDefaultContextMenusEnabled = false;
        web.NavigationStarting += (_, args) =>
        {
            if (_content.AllowsNavigation(args.Uri)) return;
            args.Cancel = true;
            ReportFailure(new("NavigationBlocked", "Navigation outside the selected local folder or HTTPS origin was blocked."));
        };
        web.NavigationCompleted += (_, args) =>
        {
            if (args.IsSuccess) _navigation.TrySetResult();
            else ReportFailure(new("NavigationFailed", "Content navigation failed.", (int)args.WebErrorStatus));
        };
        web.ProcessFailed += (_, args) =>
            ReportFailure(new("RendererProcessFailed", "The WebView2 process reported a failure.", (int)args.ProcessFailedKind));
        web.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            // A blocked pop-up is reported but does not stop the shared scene.
            if (!_disposing) ContentNotice?.Invoke(new("PopupBlocked", "A browser pop-up was blocked; the scene continues."));
        };
        web.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
            ReportFailure(new("PermissionDenied", "Content permission requests are denied in this experiment."));
        };
        web.DownloadStarting += (_, args) =>
        {
            args.Cancel = true;
            ReportFailure(new("DownloadBlocked", "Downloads are disabled in the controlled prototype."));
        };
    }
    private void ObserveLateInitialization() =>
        _ = Initialization.ContinueWith(task =>
        {
            if (task.Exception is { } exception)
                HostJson.WriteFailure(ToFailure(exception.GetBaseException(), "LateRendererCompletion"));
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // The runtime keeps a hit-testable window at ParentWindow + Bounds directly above the Shell desktop.
    // Desktop-hosted layers are below it, so its rectangle must stay off every display and the scene.
    private Point OffDisplayRuntimeOffset()
    {
        var origin = PointToScreen(Point.Empty);
        var runtime = new Rectangle(_offscreen ? new Point(-20000, -20000) : PerDisplayLayout.RuntimeAnchor, ClientSize);
        if (Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(runtime)) ||
            runtime.IntersectsWith(new Rectangle(origin, ClientSize)))
            throw new SurfaceException(new("PerDisplayRuntimeAnchorUnavailable", "No off-display position is available for the renderer's input window."));
        return new(runtime.X - origin.X, runtime.Y - origin.Y);
    }

    internal void VerifyRuntimeWindowsOffDisplay()
    {
        if (BrowserProcessId is not { } id || _controller is not { } controller) return;
        var projection = new Rectangle(PointToScreen(Point.Empty), ClientSize);
        if (RendererInputWindow.FindOnDisplay(RendererInputWindow.ReadVisible(id), controller.Bounds.Size, projection) is not null)
            throw new SurfaceException(new("PerDisplayRuntimeWindowOnDisplay", "The renderer's input window covers a display or the scene; desktop input would be intercepted."));
    }

    // SendMouseInput uses WebView-client coordinates, so the off-display Bounds origin needs no input offset.
    internal void SendTestMove(Point client) =>
        (_controller ?? throw new InvalidOperationException("The renderer is not initialized."))
            .SendMouseInput(CoreWebView2MouseEventKind.Move, CoreWebView2MouseEventVirtualKeys.None, 0, client);

    public void ShowSurface()
    {
        if (_fault is { } failure) throw new SurfaceException(failure);
        if (_disposing || _controller is not { } controller || !Initialization.IsCompletedSuccessfully)
            throw new SurfaceException(new("RendererNotReady", "The renderer is not ready to show."));
        try
        {
            VerifyGeometry();
            _layers!.ShowBackground();
            controller.IsVisible = true;
            Enabled = true;
            Show();
            _layers.Verify();
            VerifyRuntimeWindowsOffDisplay();
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        { throw new SurfaceException(ToFailure(exception, "WindowShowFailed")); }
        _acceptInput = !_offscreen;
        SetPresentation(PresentationState.Visible, "PerDisplaySceneVisible");
    }

    private void VerifyGeometry()
    {
        if (_layers?.Attached == true) { _layers.Verify(); return; }
        var expected = _offscreen ? new Rectangle(-30000, -30000, _plan.Bounds.Width, _plan.Bounds.Height) : _plan.Bounds;
        if (Bounds != expected)
            throw new SurfaceException(new("PerDisplayGeometryChanged", "The scene window no longer matches the approved viewport."));
    }

    public void HideSurface()
    {
        StopInput();
        _layers?.Hide();
        if (IsHandleCreated && !IsDisposed)
        {
            Enabled = false;
            Hide();
        }
        SetPresentation(PresentationState.Hidden, "PerDisplaySceneStopped");
    }

    // Lock retention: keep the page and attachments, hide both layers and the runtime window; ShowSurface revalidates.
    public void PauseSurface()
    {
        ObjectDisposedException.ThrowIf(_disposing, this);
        if (_fault is { } failure) throw new SurfaceException(failure);
        try
        {
            StopInput();
            _layers?.Hide();
            Enabled = false;
            Hide();
            if (_controller is { } controller) controller.IsVisible = false;
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        { throw new SurfaceException(ToFailure(exception, "WindowPauseFailed")); }
        SetPresentation(PresentationState.Hidden, "SessionLocked");
    }

    private void StopInput()
    {
        _acceptInput = false;
        WebHasFocus = false;
        _buttons = 0;
        _trackingMouse = false;
        if (!OwnsCapture) return;
        _releasingCapture = true;
        try { if (!ReleaseCapture()) RecordCleanupFailure(new Win32Exception(Marshal.GetLastWin32Error())); }
        finally { _releasingCapture = false; }
    }

    private void SetPresentation(PresentationState state, string reason)
    {
        Presentation = new(state, reason, ForegroundKind.Unknown, ParentWindow: _layers?.Parent.ToInt64() ?? 0,
            IconWindow: _layers?.Icons.ToInt64() ?? 0, WallpaperWindow: _layers?.Wallpaper.ToInt64() ?? 0);
        PresentationChanged?.Invoke(Presentation);
    }

    private void CancelGesture(string reason)
    {
        if (_disposing || !_acceptInput || _buttons == 0) return;
        // No synthetic button-up conceals an unqualified cancellation path.
        ReportFailure(new(reason, "Focus or capture ended a pressed gesture. The scene stopped; native cancellation remains unqualified."));
    }

    private void ReportFailure(Failure failure)
    {
        if (_disposing || _fault is not null) return;
        _fault = failure;
        _navigation.TrySetException(new SurfaceException(failure));
        HideSurface();
        if (IsHandleCreated)
            BeginInvoke(() => { if (!_disposing) Faulted?.Invoke(failure); });
    }

    private void QueueLayerVerification()
    {
        if (!_acceptInput || _layers is null || _disposing || _layerVerificationQueued || !IsHandleCreated) return;
        _layerVerificationQueued = true;
        BeginInvoke(() =>
        {
            _layerVerificationQueued = false;
            if (!_acceptInput || _disposing) return;
            try
            {
                _layers.Verify();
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
        if (_acceptInput && _controller is not null && OwnsForeground())
        {
            try { _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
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
        if (_disposing || _controller is null) return;
        try { _controller.NotifyParentWindowPositionChanged(); }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        { ReportFailure(ToFailure(exception, "PerDisplayPositionFailed")); }
    }

    protected override void WndProc(ref Message message)
    {
        if (!_disposing && _acceptInput && _controller is not null)
        {
            try
            {
                if (message.Msg == 0x001F || message.Msg == 0x0215 && !_releasingCapture && message.LParam != Handle)
                    CancelGesture("PerDisplayCaptureCancelled");
                else if (message.Msg == 0x0020 && (message.LParam.ToInt64() & 0xffff) == 1)
                {
                    SetCursor(_controller.Cursor);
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

    // Attached layers are children of the Shell desktop, so the desktop root is the foreground owner.
    private bool OwnsForeground() => NativeMethods.GetForegroundWindow() ==
        (_layers?.Attached == true ? PerDisplayLayers.GetAncestor(Handle, 2) : Handle);

    private void RouteMouse(MousePacket input)
    {
        if (_controller is not { } controller) return;
        if (input.Kind == CoreWebView2MouseEventKind.Leave)
        {
            _trackingMouse = false;
            controller.SendMouseInput(input.Kind, CoreWebView2MouseEventVirtualKeys.None, 0, Point.Empty);
            return;
        }
        if (!_layout.ContainsForeground(input.Point) && !OwnsCapture) return;
        if (input.IsDown)
        {
            if (!ClientRectangle.Contains(input.Point) || !OwnsForeground() || !_layout.ContainsForeground(input.Point))
                throw new SurfaceException(new("PerDisplayInputOwnerUnavailable", "A button press requires the foreground desktop and a foreground display."));
            _layers!.Verify();
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            if (GetCapture() != IntPtr.Zero && GetCapture() != Handle)
                throw new SurfaceException(new("PerDisplayCaptureUnavailable", "Another window owns capture; no capture will be stolen."));
            Capture = true;
            if (!OwnsCapture)
                throw new SurfaceException(new("PerDisplayCaptureUnavailable", "The scene window did not acquire native capture."));
            _buttons |= input.Button;
        }
        if (!_trackingMouse && input.Kind == CoreWebView2MouseEventKind.Move && ClientRectangle.Contains(input.Point))
        {
            var tracking = new TrackMouse { Size = (uint)Marshal.SizeOf<TrackMouse>(), Flags = 2, Window = Handle };
            if (!TrackMouseEvent(ref tracking)) throw new Win32Exception(Marshal.GetLastWin32Error(), "TrackMouseEvent failed.");
            _trackingMouse = true;
        }
        if (input.IsUp) _buttons &= ~input.Button;
        controller.SendMouseInput(input.Kind, input.Keys, input.Data, input.Point);
        if (!input.IsUp || _buttons != 0 || !OwnsCapture) return;
        _releasingCapture = true;
        try
        {
            if (!ReleaseCapture()) throw new Win32Exception(Marshal.GetLastWin32Error(), "ReleaseCapture failed.");
        }
        finally { _releasingCapture = false; }
    }

    internal readonly record struct MousePacket(CoreWebView2MouseEventKind Kind,
        CoreWebView2MouseEventVirtualKeys Keys, uint Data, Point Point, uint Button, bool IsDown, bool IsUp);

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

    private void RecordCleanupFailure(Exception exception)
    {
        CleanupFailed = true;
        HostJson.WriteFailure(ToFailure(exception, "PerDisplayCleanupFailed"));
    }

    internal static Failure ToFailure(Exception exception, string code) =>
        exception is SurfaceException surface ? surface.Failure :
        new(code, "A per-display renderer operation failed.", exception is Win32Exception native ? native.NativeErrorCode : exception.HResult);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_resourcesReleased) return;
            if (!_disposing)
            {
                _disposing = true;
                HideSurface();
                _navigation.TrySetCanceled();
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
            var controller = _controller;
            _controller = null;
            try { controller?.Close(); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException) { RecordCleanupFailure(exception); }
            _layers?.Dispose();
            CleanupFailed |= _layers?.CleanupFailed == true;
            foreach (var resource in new IDisposable?[] { _target, _visual, _compositor })
            {
                try { resource?.Dispose(); }
                catch (Exception exception) when (exception is COMException or InvalidOperationException) { RecordCleanupFailure(exception); }
            }
        }
        base.Dispose(disposing);
    }

    private async Task DisposeAfterInitializationAsync()
    {
        try { await Initialization; }
        catch (OperationCanceledException) when (_disposing) { }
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
