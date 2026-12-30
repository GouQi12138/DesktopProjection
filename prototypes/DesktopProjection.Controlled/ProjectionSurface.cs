using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DesktopProjection.Controlled;

internal sealed class ProjectionSurface : Form, IProjectionSurface
{
    private readonly ProjectionPlan _plan;
    private readonly ContentSource _source;
    private readonly string _profile;
    private readonly bool _offscreen;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly TaskCompletionSource _navigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposing;
    private bool _initializing = true;
    private readonly IDesktopSignals? _injectedDesktopSignals;
    private IDesktopSignals? _desktopSignals;
    private System.Windows.Forms.Timer? _presentationTimer;
    private System.Windows.Forms.Timer? _stateWatchdog;
    private bool _presentationArmed;
    private bool _applyingPresentation;
    private bool _raiseOnDesktop;
    private bool _shownOnce;
    private bool _desktopNotificationPending;
    private bool _residentReconcileQueued;
    private PresentationTrigger _scheduledTrigger;
    private ForegroundKind _lastObservedForeground = ForegroundKind.Unknown;
    private uint _cloakingFlags;
    private DesktopOrderAnchor? _desktopAnchor;
    private DesktopParentAttachment? _desktopParent;
    private DesktopWallpaperLayer? _wallpaper;
    private bool _parentVerificationQueued;
    private IntPtr _taskbarPolicyWindow;

    public event Action<Failure>? Faulted;
    public event Action<Failure>? ContentNotice;
    public event Action? CloseRequested;
    public event Action<PresentationSnapshot>? PresentationChanged;
    public PresentationSnapshot? Presentation { get; private set; }
    public string? RuntimeVersion { get; private set; }
    internal CoreWebView2 WebView => _webView.CoreWebView2
        ?? throw new InvalidOperationException("The renderer is not initialized.");
    internal uint? BrowserProcessId { get; private set; }
    internal bool ExternalDropAllowed => _webView.AllowExternalDrop;
    internal bool IsStateWatchdogRunning => _presentationArmed && _stateWatchdog?.Enabled == true;
    internal IntPtr DesktopAnchorHandle => _desktopAnchor?.Handle ?? IntPtr.Zero;
    internal IntPtr DesktopParentHandle => _desktopParent?.Parent ?? IntPtr.Zero;

    public ProjectionSurface(ProjectionPlan plan, ContentSource source, string profile, bool offscreen = false,
        IDesktopSignals? desktopSignals = null, DesktopWallpaperLayer? wallpaper = null)
    {
        _plan = plan;
        _source = source;
        _profile = profile;
        _offscreen = offscreen;
        _injectedDesktopSignals = desktopSignals;
        _wallpaper = wallpaper;
        Text = "DesktopProjection Controlled - " + plan.Backend;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = plan.Backend == Backend.PreviewWindow ? FormBorderStyle.FixedSingle : FormBorderStyle.None;
        MaximizeBox = false;
        // TOOLWINDOW hides resident content without WinForms' hidden taskbar owner.
        ShowInTaskbar = plan.Backend == Backend.WorkerWExperimental || plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental ||
            (!offscreen && plan.Backend == Backend.PreviewWindow);
        if (plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental) MinimizeBox = false;
        TopMost = false;
        BackColor = Color.White;
        Bounds = offscreen ? new Rectangle(-30000, -30000, plan.Bounds.Width, plan.Bounds.Height) : plan.Bounds;
        Controls.Add(_webView);
        FormClosed += (_, _) => { if (!_disposing) CloseRequested?.Invoke(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        if (_plan is not { Layout: DisplayLayout.SpanDisplays }) return;
        // Exclude this desktop-sized HWND from the Shell's fullscreen heuristic before showing it.
        if (!NativeMethods.SetPropW(Handle, NativeMethods.NonRudeProperty, new IntPtr(1)))
            throw new SurfaceException(new("TaskbarPolicyFailed", "The span window could not opt out of fullscreen detection.", Marshal.GetLastWin32Error()));
        _taskbarPolicyWindow = Handle;
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero) throw SpanRegionFailure("CreateRectRgn");
        try
        {
            foreach (var display in _plan.Displays)
            {
                var area = display.WorkingArea;
                var x = area.X - _plan.Bounds.X;
                var y = area.Y - _plan.Bounds.Y;
                var part = NativeMethods.CreateRectRgn(x, y, x + area.Width, y + area.Height);
                if (part == IntPtr.Zero) throw SpanRegionFailure("CreateRectRgn");
                try
                {
                    if (NativeMethods.CombineRgn(region, region, part, 2) == 0)
                        throw SpanRegionFailure("CombineRgn");
                }
                finally
                {
                    if (!NativeMethods.DeleteObject(part)) throw SpanRegionFailure("DeleteObject");
                }
            }
            if (NativeMethods.SetWindowRgn(Handle, region, false) == 0)
                throw SpanRegionFailure("SetWindowRgn");
            region = IntPtr.Zero; // Successful SetWindowRgn transfers ownership to Windows.
        }
        finally
        {
            if (region != IntPtr.Zero && !NativeMethods.DeleteObject(region))
                HostJson.WriteFailure(SpanRegionFailure("DeleteObject").Failure);
        }
    }

    private static SurfaceException SpanRegionFailure(string operation) =>
        new(new("SpanRegionFailed", $"The owned working-area mask failed at {operation}.", Marshal.GetLastWin32Error()));

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // WinForms reads this property before the derived constructor assigns the plan.
            if (_plan is not { } plan) return parameters;
            if (_offscreen || plan.Backend is Backend.DesktopOverlay or Backend.WorkerWExperimental || plan.Interaction == Interaction.Passive)
                parameters.ExStyle |= NativeMethods.WsExToolWindow;
            if (plan.Backend == Backend.WorkerWExperimental || plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental)
                parameters.ExStyle &= ~NativeMethods.WsExAppWindow;
            if (plan.Interaction == Interaction.Passive)
                parameters.ExStyle |= NativeMethods.WsExNoActivate | NativeMethods.WsExLayered | NativeMethods.WsExTransparent;
            return parameters;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var operation = InitializeCoreAsync(cancellationToken);
        try
        {
            await operation.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
        catch (TimeoutException)
        {
            ObserveLateFailure(operation);
            throw new SurfaceException(new("RendererTimeout", "The renderer did not become ready within 20 seconds."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveLateFailure(operation);
            throw;
        }
    }

    private static void ObserveLateFailure(Task operation)
    {
        _ = operation.ContinueWith(task =>
        {
            if (task.Exception is { } exception)
                HostJson.WriteFailure(new("LateRendererCompletion", "An abandoned renderer initialization completed with an error.", exception.HResult));
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Handle;
            _ = _webView.Handle;
            if (_plan.IconLayer == IconLayer.BehindIcons)
            {
                Enabled = false;
                _wallpaper ??= DesktopWallpaperLayer.Prepare();
                _wallpaper.Verify(IntPtr.Zero);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_plan.Interaction == Interaction.Passive &&
                !NativeMethods.SetLayeredWindowAttributes(Handle, 0, 255, 2))
                throw new SurfaceException(new("PassiveStyleFailed", "The passive window style could not be initialized.", Marshal.GetLastWin32Error()));

            var environment = await CoreWebView2Environment.CreateAsync(null, _profile);
            cancellationToken.ThrowIfCancellationRequested();
            await _webView.EnsureCoreWebView2Async(environment);
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeVersion = environment.BrowserVersionString;
            BrowserProcessId = WebView.BrowserProcessId;
            _webView.AllowExternalDrop = false;
            ConfigureContentPolicy(WebView, notice => { if (!_disposing) ContentNotice?.Invoke(notice); }, ReportFailure);

            ulong? loaded = null, blocked = null;
            WebView.NavigationStarting += (_, args) =>
            {
                if (_source.AllowsNavigation(args.Uri)) return;
                blocked = args.NavigationId;
                args.Cancel = true;
                ReportFailure(new("NavigationBlocked", "Navigation outside the selected local folder or HTTPS origin was blocked."));
            };
            WebView.ContentLoading += (_, args) => loaded = args.NavigationId;
            WebView.NavigationCompleted += (_, args) =>
            {
                if (_disposing || args.NavigationId == blocked) return;
                // A download can interrupt navigation without replacing the current page.
                if (!args.IsSuccess && !_initializing && args.NavigationId != loaded)
                    ContentNotice?.Invoke(new("NavigationInterrupted", "The current page stayed open.", (int)args.WebErrorStatus));
                else if (!args.IsSuccess)
                {
                    var failure = new Failure("NavigationFailed", "Content navigation failed.", (int)args.WebErrorStatus);
                    _navigation.TrySetException(new SurfaceException(failure));
                    if (!_initializing) ReportFailure(failure);
                }
                else
                    _navigation.TrySetResult();
            };
            WebView.Navigate(_source.Uri.AbsoluteUri);
            await _navigation.Task.WaitAsync(cancellationToken);
            _initializing = false;
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested || _disposing)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            throw new SurfaceException(new("WebViewRuntimeMissing", "Install the WebView2 Runtime before running this prototype.", exception.HResult));
        }
        catch (COMException exception)
        {
            throw new SurfaceException(new("RendererInitializationFailed", "WebView2 initialization failed.", exception.HResult));
        }
        catch (InvalidOperationException exception)
        {
            throw new SurfaceException(new("RendererOperationFailed", "The renderer rejected a lifecycle operation.", exception.HResult));
        }
        catch (IOException exception)
        {
            throw new SurfaceException(new("RendererStorageFailed", "The renderer profile or content could not be accessed.", exception.HResult));
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new SurfaceException(new("RendererStorageDenied", "Access to renderer storage was denied.", exception.HResult));
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("WindowCreationFailed", "The owned rendering window could not be created.", exception.NativeErrorCode));
        }
    }

    internal static void ReportProcessFailure(CoreWebView2ProcessFailedKind kind, Action<Failure> notice, Action<Failure> fail)
    {
        if (kind is CoreWebView2ProcessFailedKind.GpuProcessExited or CoreWebView2ProcessFailedKind.UtilityProcessExited
            or CoreWebView2ProcessFailedKind.SandboxHelperProcessExited)
            notice(new("BrowserHelperExited", "A browser helper stopped. The projection remains open.", (int)kind));
        else
            fail(new("RendererProcessFailed", "The WebView2 process reported a failure.", (int)kind));
    }

    internal static void ConfigureContentPolicy(CoreWebView2 web, Action<Failure> notice, Action<Failure> fail)
    {
        var settings = web.Settings;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        web.ProcessFailed += (_, args) => ReportProcessFailure(args.ProcessFailedKind, notice, fail);
        web.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            notice(new("PopupBlocked", "The page cannot open new windows."));
        };
        web.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
            notice(new("PermissionDenied", "The page's permission request was denied."));
        };
        web.DownloadStarting += (_, args) =>
        {
            args.Cancel = true;
            notice(new("DownloadBlocked", "The page cannot download files."));
        };
    }

    private void ReportFailure(Failure failure)
    {
        if (_disposing || IsDisposed || !IsHandleCreated) return;
        if (_initializing)
            _navigation.TrySetException(new SurfaceException(failure));
        BeginInvoke(() =>
        {
            if (!_disposing) Faulted?.Invoke(failure);
        });
    }

    public void ShowSurface()
    {
        ObjectDisposedException.ThrowIf(_disposing, this);
        if (_initializing) throw new SurfaceException(new("RendererNotReady", "The renderer is not ready to show."));
        try
        {
            if (_plan.Backend == Backend.WorkerWExperimental)
            {
                if (_desktopParent is null)
                {
                    _desktopParent = new DesktopParentAttachment(Handle);
                    _desktopParent.Attach(_offscreen ? Bounds : _plan.Bounds);
                    _wallpaper?.Place(Handle);
                }
                else
                {
                    _desktopParent.Verify();
                    _wallpaper?.Verify(Handle);
                }
            }
            Enabled = _plan.IconLayer != IconLayer.BehindIcons;
            if (_wallpaper is not null && _desktopSignals is null)
            {
                _desktopSignals = _injectedDesktopSignals ?? new NativeDesktopSignals(observeOrder: true);
                _desktopSignals.Start();
                _desktopSignals.Changed += OnDesktopChanged;
            }
            _shownOnce = true;
            if (DesktopPresentationPolicy.IsCompanion(_plan.WindowPolicy))
            {
                var resident = _plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental;
                _desktopSignals = _injectedDesktopSignals ?? new NativeDesktopSignals(observeOrder: resident);
                _desktopSignals.Start();
                _desktopSignals.Changed += OnDesktopChanged;
                if (!resident)
                {
                    var timer = new System.Windows.Forms.Timer { Interval = DesktopPresentationPolicy.EventDelayMilliseconds };
                    _presentationTimer = timer;
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        ReconcileSafely(_scheduledTrigger);
                    };
                }
                var watchdog = new System.Windows.Forms.Timer { Interval = DesktopPresentationPolicy.StateWatchdogMilliseconds };
                _stateWatchdog = watchdog;
                watchdog.Tick += (_, _) => ReconcileSafely(PresentationTrigger.StateWatchdog);
                _presentationArmed = true;
                _raiseOnDesktop = true;
                _lastObservedForeground = ForegroundKind.Unknown;
                ReconcilePresentation(PresentationTrigger.Initial);
                if (_presentationArmed && !_disposing) watchdog.Start();
            }
            else
            {
                Show();
                _desktopParent?.Verify();
                _wallpaper?.Verify(Handle);
                SetWindowPresentation();
            }
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("WindowShowFailed", "The owned surface could not be shown.", exception.NativeErrorCode));
        }
    }

    public void HideSurface()
    {
        DisarmPresentation();
        if (!_disposing && !IsDisposed) Hide();
    }

    public void PauseSurface()
    {
        ObjectDisposedException.ThrowIf(_disposing, this);
        try
        {
            Enabled = false;
            DisarmPresentation(releaseParent: false);
            Hide();
            SetPresentation(new(ReadPresentationState(false), "SessionLocked", ForegroundKind.Unknown,
                ParentWindow: DesktopParentHandle.ToInt64(), IconWindow: _wallpaper?.Icons.ToInt64() ?? 0,
                WallpaperWindow: _wallpaper?.Wallpaper.ToInt64() ?? 0));
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("WindowPauseFailed", "The retained surface could not be hidden.", exception.NativeErrorCode));
        }
    }

    private void QueueParentVerification()
    {
        if (_desktopParent is null || _parentVerificationQueued || _disposing) return;
        _parentVerificationQueued = true;
        BeginInvoke(() =>
        {
            _parentVerificationQueued = false;
            if (_desktopParent is not { } parent || _disposing) return;
            try
            {
                parent.Verify();
                _wallpaper?.Verify(Handle);
                SetWindowPresentation();
            }
            catch (SurfaceException exception)
            {
                ReportFailure(exception.Failure);
                Hide();
            }
        });
    }

    private void OnDesktopChanged()
    {
        if (_wallpaper is not null)
        {
            QueueParentVerification();
            return;
        }
        var trigger = _desktopSignals?.LastTrigger ?? PresentationTrigger.ForegroundEvent;
        if (_applyingPresentation && _presentationArmed)
        {
            _desktopNotificationPending = true;
            _scheduledTrigger = trigger;
        }
        else if (_plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental)
            QueueResidentReconcile(trigger);
        else
            SchedulePresentation(PresentationTrigger.ForegroundEvent);
    }

    private void QueueResidentReconcile(PresentationTrigger trigger)
    {
        if (!_presentationArmed || _disposing || !IsHandleCreated) return;
        _scheduledTrigger = trigger;
        if (_residentReconcileQueued) return;
        _residentReconcileQueued = true;
        BeginInvoke(() =>
        {
            _residentReconcileQueued = false;
            ReconcileSafely(_scheduledTrigger);
        });
    }

    private void SchedulePresentation(PresentationTrigger trigger)
    {
        if (!_presentationArmed || _disposing || _applyingPresentation) return;
        _raiseOnDesktop = true;
        if (_presentationTimer is { } timer)
        {
            if (!timer.Enabled || trigger == PresentationTrigger.ForegroundEvent)
                _scheduledTrigger = trigger;
            if (!timer.Enabled) timer.Start();
        }
    }

    private void ReconcileSafely(PresentationTrigger trigger)
    {
        if (!_presentationArmed || _disposing || _applyingPresentation) return;
        try { ReconcilePresentation(trigger); }
        catch (SurfaceException exception)
        {
            if (_plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental) Hide();
            DisarmPresentation();
            SetPresentation(new(PresentationState.Unavailable, exception.Failure.Code, ForegroundKind.Unknown,
                trigger, CloakingFlags: _cloakingFlags));
            ReportFailure(exception.Failure);
        }
    }

    private void ReconcilePresentation(PresentationTrigger trigger)
    {
        if (!_presentationArmed || _disposing || _desktopSignals is null) return;
        _applyingPresentation = true;
        try
        {
            var desktop = _desktopSignals.Read();
            var state = ReadPresentationState(true);
            var decision = DesktopPresentationPolicy.Decide(_plan.WindowPolicy, desktop, true, state == PresentationState.Cloaked);
            var shouldRaise = DesktopPresentationPolicy.ShouldRaise(desktop.Foreground, _lastObservedForeground, state, _raiseOnDesktop);
            _lastObservedForeground = desktop.Foreground;
            _raiseOnDesktop = false;
            DesktopOrderSnapshot? order = null;
            var anchored = _plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental;
            if (decision.Action == PresentationAction.Hide && (Visible || state == PresentationState.Minimized))
                Hide();
            if (anchored && decision.Action != PresentationAction.Show && ReleaseDesktopAnchor() is { } releaseFailure)
                throw new SurfaceException(releaseFailure);
            if (decision.Action == PresentationAction.Show)
            {
                if (state != PresentationState.Visible)
                {
                    Show();
                    // ShowWindow returns previous visibility, not success/failure.
                    NativeMethods.ShowWindow(Handle, 4);
                    // Windows can restore a minimized surface into the topmost band.
                    if (state == PresentationState.Minimized) _desktopAnchor?.Demote();
                }
                if (anchored)
                {
                    var shell = new IntPtr(desktop.ShellWindow);
                    if (_desktopAnchor is null)
                    {
                        _desktopAnchor = new DesktopOrderAnchor(Handle);
                        order = _desktopAnchor.Place(shell);
                    }
                    else
                        order = _desktopAnchor.Verify(shell);
                }
                // HWND_NOTOPMOST does not raise an already non-topmost window.
                else if (shouldRaise &&
                    !NativeMethods.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040))
                    throw new SurfaceException(new("PresentationOrderFailed", "The owned window could not return to the non-topmost desktop layer.", Marshal.GetLastWin32Error()));
                if (!NativeMethods.IsWindowVisible(Handle) || NativeMethods.IsIconic(Handle))
                    throw new SurfaceException(new("PresentationRestoreFailed", "The owned window did not become visible after a nonactivating restore."));
            }
            var finalState = ReadPresentationState(true);
            SetPresentation(new(finalState, decision.Reason, desktop.Foreground, trigger,
                desktop.ForegroundWindowClass, _cloakingFlags, DesktopPresentationPolicy.StateWatchdogMilliseconds, order));
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("PresentationOperationFailed", "An owned-window presentation operation failed.", exception.NativeErrorCode));
        }
        finally
        {
            _applyingPresentation = false;
            if (_desktopNotificationPending)
            {
                _desktopNotificationPending = false;
                if (_plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental)
                    QueueResidentReconcile(_scheduledTrigger);
                else
                    SchedulePresentation(PresentationTrigger.ForegroundEvent);
            }
        }
    }

    private PresentationState ReadPresentationState(bool inspectCloaking)
    {
        _cloakingFlags = 0;
        if (!IsHandleCreated) return PresentationState.NotShown;
        if (inspectCloaking)
        {
            var result = NativeMethods.DwmGetWindowAttribute(Handle, 14, out var cloaked, sizeof(uint));
            if (result < 0)
                throw new SurfaceException(new("PresentationQueryFailed", "The window's DWM visibility state could not be read.", result));
            _cloakingFlags = cloaked;
            if (cloaked != 0) return PresentationState.Cloaked;
        }
        if (NativeMethods.IsIconic(Handle)) return PresentationState.Minimized;
        return NativeMethods.IsWindowVisible(Handle) ? PresentationState.Visible : PresentationState.Hidden;
    }

    private void SetPresentation(PresentationSnapshot value)
    {
        // Keep the last meaningful transition rather than emitting one log per watchdog tick.
        if (Presentation?.HasSameState(value) == true) return;
        Presentation = value;
        PresentationChanged?.Invoke(value);
    }

    private void DisarmPresentation(bool releaseParent = true)
    {
        if (releaseParent) _wallpaper = null;
        if (releaseParent && _desktopParent is { } parent)
        {
            _desktopParent = null;
            if (parent.Release() is { } parentFailure) HostJson.WriteFailure(parentFailure);
        }
        _presentationArmed = false;
        _desktopNotificationPending = false;
        _residentReconcileQueued = false;
        _raiseOnDesktop = false;
        _lastObservedForeground = ForegroundKind.Unknown;
        _stateWatchdog?.Stop();
        _stateWatchdog?.Dispose();
        _stateWatchdog = null;
        _presentationTimer?.Stop();
        _presentationTimer?.Dispose();
        _presentationTimer = null;
        if (_desktopSignals is { } signals)
        {
            _desktopSignals = null;
            signals.Changed -= OnDesktopChanged;
            signals.Dispose();
        }
        if (ReleaseDesktopAnchor() is { } failure) HostJson.WriteFailure(failure);
    }

    private Failure? ReleaseDesktopAnchor()
    {
        if (_desktopAnchor is null) return null;
        var failure = _desktopAnchor.Release();
        if (!_desktopAnchor.HasWindows) _desktopAnchor = null;
        return failure;
    }

    private void SetWindowPresentation() =>
        SetPresentation(new(ReadPresentationState(false), _wallpaper is not null ? "DesktopWallpaperAttached" :
            _desktopParent is null ? "OrdinaryWindow" : "DesktopParentAttached",
            ForegroundKind.Unknown, ParentWindow: DesktopParentHandle.ToInt64(),
            IconWindow: _wallpaper?.Icons.ToInt64() ?? 0, WallpaperWindow: _wallpaper?.Wallpaper.ToInt64() ?? 0));

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0082 && _taskbarPolicyWindow == message.HWnd && _taskbarPolicyWindow != IntPtr.Zero)
        {
            _taskbarPolicyWindow = IntPtr.Zero;
            if (NativeMethods.RemovePropW(message.HWnd, NativeMethods.NonRudeProperty) != new IntPtr(1))
                HostJson.WriteFailure(new("TaskbarPolicyCleanupFailed", "The span fullscreen-detection opt-out could not be removed.", Marshal.GetLastWin32Error()));
        }
        if (message.Msg == 0x0046 && message.LParam != IntPtr.Zero && _presentationArmed &&
            !_applyingPresentation && !_disposing && _plan?.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental)
        {
            var position = Marshal.PtrToStructure<NativeMethods.WindowPosition>(message.LParam);
            position.Flags |= 0x0004;
            Marshal.StructureToPtr(position, message.LParam, false);
        }
        base.WndProc(ref message);
        if (!_shownOnce || _initializing || _disposing || _plan is null) return;
        if (_desktopParent is not null &&
            (message.Msg is 0x0047 or 0x007D or 0x02E0 || _wallpaper is not null && message.Msg == 0x000A))
            QueueParentVerification();
        else if (message.Msg is 0x0047 or 0x0005 or 0x0018)
        {
            if (_plan.WindowPolicy == WindowPolicy.DesktopAnchoredExperimental)
                QueueResidentReconcile(PresentationTrigger.WindowMessage);
            else if (DesktopPresentationPolicy.IsCompanion(_plan.WindowPolicy))
                SchedulePresentation(PresentationTrigger.WindowMessage);
            else
                SetWindowPresentation();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposing)
        {
            _disposing = true;
            DisarmPresentation();
            _navigation.TrySetCanceled();
            _webView.Dispose();
        }
        base.Dispose(disposing);
    }
}
