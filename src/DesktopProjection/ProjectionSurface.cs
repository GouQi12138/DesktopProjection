using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DesktopProjection;

// Shows one page in its own window: a regular preview, or a window attached to the desktop above or behind the icons.
internal sealed class ProjectionSurface : WebViewSurface
{
    private readonly ProjectionPlan _plan;
    private readonly string _profile;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private DesktopParentAttachment? _attachment;
    private DesktopWallpaperLayer? _wallpaper;
    private DesktopObserver? _observer;
    private bool _shown;
    private bool _verificationQueued;
    private IntPtr _taskbarPolicyWindow;

    internal CoreWebView2 WebView => _webView.CoreWebView2
        ?? throw new InvalidOperationException("The renderer is not initialized.");

    public ProjectionSurface(ProjectionPlan plan, ContentSource content, string profile) : base(content)
    {
        _plan = plan;
        _profile = profile;
        Text = $"{ProjectionNames.App} · {ProjectionNames.Label(plan.Placement)}";
        FormBorderStyle = plan.Placement == Placement.Preview ? FormBorderStyle.FixedSingle : FormBorderStyle.None;
        BackColor = Color.White;
        Bounds = plan.Bounds;
        Controls.Add(_webView);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // WinForms reads this property before the derived constructor assigns the plan.
            if (_plan is null || _plan.Placement == Placement.Preview) return parameters;
            // A tool window has no taskbar button. ShowInTaskbar would hide the button by adding an owner window.
            parameters.ExStyle = (parameters.ExStyle & ~NativeMethods.WsExAppWindow) | NativeMethods.WsExToolWindow;
            if (_plan.Placement == Placement.BehindIcons) parameters.ExStyle |= NativeMethods.WsExPassive;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        if (_plan is not { Layout: DisplayLayout.SpanDisplays }) return;
        // Exclude this desktop-sized HWND from the Shell's fullscreen heuristic before showing it.
        if (!NativeMethods.SetPropW(Handle, NativeMethods.NonRudeProperty, new IntPtr(1)))
            throw new SurfaceException(new("TaskbarPolicyFailed", "The span window could not opt out of fullscreen detection.", Marshal.GetLastWin32Error()));
        _taskbarPolicyWindow = Handle;
        WindowMask.Apply(Handle, _plan.Displays.Select(display => display.WorkingArea with
        {
            X = display.WorkingArea.X - _plan.Bounds.X,
            Y = display.WorkingArea.Y - _plan.Bounds.Y,
        }));
    }

    protected override async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Handle;
            _ = _webView.Handle;
            if (_plan.Placement == Placement.BehindIcons)
            {
                Enabled = false;
                _wallpaper = DesktopWallpaperLayer.Prepare();
                if (!NativeMethods.SetLayeredWindowAttributes(Handle, 0, 255, 2))
                    throw new SurfaceException(new("PassiveStyleFailed", "The passive window style could not be initialized.", Marshal.GetLastWin32Error()));
            }

            var environment = await CoreWebView2Environment.CreateAsync(null, _profile);
            cancellationToken.ThrowIfCancellationRequested();
            await _webView.EnsureCoreWebView2Async(environment);
            cancellationToken.ThrowIfCancellationRequested();
            _webView.AllowExternalDrop = false;
            await LoadContentAsync(WebView, cancellationToken);
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested || Releasing)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            throw new SurfaceException(new("WebViewRuntimeMissing", "Install the WebView2 Runtime first.", exception.HResult));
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

    public override void ShowSurface()
    {
        CheckReady();
        try
        {
            if (_plan.Placement != Placement.Preview && _attachment is null)
            {
                _attachment = new DesktopParentAttachment(Handle);
                _attachment.Attach(_plan.Bounds);
                _wallpaper?.Place(Handle);
            }
            else VerifyAttachment();
            Enabled = _plan.Placement != Placement.BehindIcons;
            if (_wallpaper is not null) _observer ??= new DesktopObserver(QueueVerification);
            _shown = true;
            Show();
            VerifyAttachment();
            PublishWindowState();
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("WindowShowFailed", "The owned surface could not be shown.", exception.NativeErrorCode));
        }
    }

    public override void HideSurface()
    {
        Detach();
        if (!Releasing && IsHandleCreated) Hide();
    }

    public override void PauseSurface()
    {
        CheckReady();
        try
        {
            Enabled = false;
            StopObserving();
            Hide();
            PublishWindowState();
        }
        catch (Win32Exception exception)
        {
            throw new SurfaceException(new("WindowPauseFailed", "The retained surface could not be hidden.", exception.NativeErrorCode));
        }
    }

    private void VerifyAttachment()
    {
        _attachment?.Verify();
        _wallpaper?.Verify(Handle);
    }

    private void QueueVerification()
    {
        if (_attachment is null || _verificationQueued || Releasing || !IsHandleCreated) return;
        _verificationQueued = true;
        BeginInvoke(() =>
        {
            _verificationQueued = false;
            if (_attachment is null || Releasing) return;
            try
            {
                VerifyAttachment();
                PublishWindowState();
            }
            catch (SurfaceException exception)
            {
                ReportFailure(exception.Failure);
                Hide();
            }
        });
    }

    private void PublishWindowState() => PublishPresentation(new(
        !IsHandleCreated || !NativeMethods.IsWindowVisible(Handle) ? PresentationState.Hidden
            : NativeMethods.IsIconic(Handle) ? PresentationState.Minimized : PresentationState.Visible,
        _attachment?.Parent.ToInt64() ?? 0, _wallpaper?.Icons.ToInt64() ?? 0, _wallpaper?.Wallpaper.ToInt64() ?? 0));

    private void StopObserving()
    {
        _observer?.Dispose();
        _observer = null;
    }

    private void Detach()
    {
        StopObserving();
        _wallpaper = null;
        if (_attachment is not { } attachment) return;
        _attachment = null;
        if (attachment.Release() is { } failure) HostJson.WriteFailure(failure);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == NativeMethods.WmNcDestroy && _taskbarPolicyWindow == message.HWnd && _taskbarPolicyWindow != IntPtr.Zero)
        {
            _taskbarPolicyWindow = IntPtr.Zero;
            if (NativeMethods.RemovePropW(message.HWnd, NativeMethods.NonRudeProperty) != new IntPtr(1))
                HostJson.WriteFailure(new("TaskbarPolicyCleanupFailed", "The span fullscreen-detection opt-out could not be removed.", Marshal.GetLastWin32Error()));
        }
        base.WndProc(ref message);
        if (!_shown || Releasing) return;
        if (_attachment is null)
        {
            if (message.Msg is 0x0047 or 0x0005 or 0x0018) PublishWindowState();
        }
        else if (message.Msg is 0x0047 or 0x007D or 0x02E0 || _wallpaper is not null && message.Msg == 0x000A)
            QueueVerification();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !Releasing)
        {
            BeginRelease();
            Detach();
            try { _webView.Dispose(); }
            catch (InvalidOperationException) when (!_webView.IsHandleCreated) { } // The browser closed the page when its window was lost.
        }
        base.Dispose(disposing);
    }
}
