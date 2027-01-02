using Microsoft.Web.WebView2.Core;

namespace DesktopProjection;

internal abstract class ProjectionWindow : Form, IProjectionSurface
{
    private readonly SynchronizationContext _ui;
    protected readonly TaskCompletionSource Navigation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Failure? _fault;

    public event Action<Failure>? Faulted;
    public event Action<Failure>? ContentNotice;
    public event Action? CloseRequested;
    public event Action<PresentationSnapshot>? PresentationChanged;
    public PresentationSnapshot? Presentation { get; private set; }
    public virtual string? RuntimeVersion => null;
    internal Task Initialization { get; private set; } = Task.CompletedTask;
    protected bool Releasing { get; private set; }

    protected ProjectionWindow()
    {
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Projection windows require a UI message loop.");
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        MaximizeBox = false;
        FormClosed += (_, _) => { if (!Releasing) CloseRequested?.Invoke(); };
    }

    protected override bool ShowWithoutActivation => true;
    public abstract void ShowSurface();
    public abstract void HideSurface();
    public abstract void PauseSurface();
    protected abstract Task InitializeCoreAsync(CancellationToken cancellationToken);

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        // When Explorer ends, Windows destroys the attached windows without WM_DESTROY, so HandleDestroyed is not raised.
        if (message.Msg == NativeMethods.WmNcDestroy) ReportWindowLost();
    }

    internal void ReportWindowLost() =>
        PostFault(new("SurfaceWindowLost", "A projection window was destroyed unexpectedly. Press Start to reopen the projection."));

    protected bool PostFault(Failure failure)
    {
        if (Releasing || _fault is not null) return false;
        _fault = failure;
        Navigation.TrySetException(new SurfaceException(failure));
        // Dispatch after native teardown, without relying on the lost window's BeginInvoke queue.
        _ui.Post(_ => { if (!Releasing) Faulted?.Invoke(failure); }, null);
        return true;
    }

    protected void CheckReady()
    {
        if (_fault is not null) throw new SurfaceException(_fault);
        if (Releasing || !Initialization.IsCompletedSuccessfully || !Navigation.Task.IsCompletedSuccessfully)
            throw new SurfaceException(new("RendererNotReady", "The renderer is not ready to show."));
    }

    protected void BeginRelease()
    {
        Releasing = true;
        Navigation.TrySetCanceled();
    }

    protected void PublishPresentation(PresentationSnapshot value)
    {
        if (Presentation == value) return;
        Presentation = value;
        PresentationChanged?.Invoke(value);
    }

    protected void NotifyContent(Failure notice)
    {
        if (!Releasing) ContentNotice?.Invoke(notice);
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

    private void ObserveLateInitialization() =>
        _ = Initialization.ContinueWith(task =>
        {
            if (task.Exception is { } exception)
                HostJson.WriteFailure(new("LateRendererCompletion", "An abandoned renderer initialization completed with an error.", exception.HResult));
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    protected virtual void ReportFailure(Failure failure) => PostFault(failure);
}

internal sealed class WebViewContent(ContentSource content)
{
    public string? RuntimeVersion { get; private set; }
    public uint? BrowserProcessId { get; private set; }

    public Task LoadAsync(CoreWebView2 web, TaskCompletionSource navigation, Action<Failure> notify, Action<Failure> fail,
        CancellationToken cancellationToken)
    {
        BrowserProcessId = web.BrowserProcessId;
        RuntimeVersion = web.Environment.BrowserVersionString;
        var settings = web.Settings;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        web.ProcessFailed += (_, args) => ReportProcessFailure(args.ProcessFailedKind, notify, fail);
        web.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            notify(new("PopupBlocked", "The page cannot open new windows."));
        };
        web.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
            notify(new("PermissionDenied", "The page's permission request was denied."));
        };
        web.DownloadStarting += (_, args) =>
        {
            args.Cancel = true;
            notify(new("DownloadBlocked", "The page cannot download files."));
        };

        ulong? loaded = null, blocked = null;
        web.NavigationStarting += (_, args) =>
        {
            if (content.AllowsNavigation(args.Uri)) return;
            blocked = args.NavigationId;
            args.Cancel = true;
            fail(new("NavigationBlocked", "Navigation outside the selected local folder or HTTPS origin was blocked."));
        };
        web.ContentLoading += (_, args) => loaded = args.NavigationId;
        web.NavigationCompleted += (_, args) =>
        {
            if (navigation.Task.IsCanceled || args.NavigationId == blocked) return;
            if (args.IsSuccess) navigation.TrySetResult();
            // A download can interrupt navigation without replacing the current page.
            else if (navigation.Task.IsCompletedSuccessfully && args.NavigationId != loaded)
                notify(new("NavigationInterrupted", "The current page stayed open.", (int)args.WebErrorStatus));
            else fail(new("NavigationFailed", "Content navigation failed.", (int)args.WebErrorStatus));
        };
        web.Navigate(content.Uri.AbsoluteUri);
        return navigation.Task.WaitAsync(cancellationToken);
    }

    internal static void ReportProcessFailure(CoreWebView2ProcessFailedKind kind, Action<Failure> notice, Action<Failure> fail)
    {
        if (kind is CoreWebView2ProcessFailedKind.GpuProcessExited or CoreWebView2ProcessFailedKind.UtilityProcessExited
            or CoreWebView2ProcessFailedKind.SandboxHelperProcessExited)
            notice(new("BrowserHelperExited", "A browser helper stopped. The projection remains open.", (int)kind));
        else
            fail(new("RendererProcessFailed", "The WebView2 process reported a failure.", (int)kind));
    }
}
