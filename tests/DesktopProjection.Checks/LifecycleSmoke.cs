using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace DesktopProjection.Checks;

internal enum LifecycleCase
{
    PowerSuspend, PowerResumeAutomatic, PowerResumeSuspend, SessionLock, SessionUnlock, DisplayChange, SettingsChange, ShellChange,
    NavigationBlocked, NavigationFailed, RendererFailed, HostExit, WindowDestroyed, WindowClosed,
    AttachmentResized, AttachmentDetached, DesktopRestart, BackgroundRaised, BackgroundEnabled,
}

// Interrupts a running page in one of the ways that can happen in use, then checks the reported reason, the cleanup and an
// explicit restart.
internal sealed class LifecycleSmoke(Placement placement, LifecycleCase scenario) : Smoke($"lifecycle-{placement}-{scenario}")
{
    private static readonly SessionSnapshot Unlocked = new(0, SessionKind.Local, true, true);
    private static readonly DisplayArea[] Displays = [new("test", true, new(0, 0, 1280, 900), new(0, 0, 1280, 860), 96)];
    private readonly List<ProjectionSurface> _surfaces = [];
    private readonly List<string> _notices = [];
    private readonly List<string> _transitions = [];
    private ProjectionSession? _session;
    private SessionObserver? _observer;
    protected override object Details => new { webViewRuntime = _surfaces.FirstOrDefault()?.RuntimeVersion, transitions = _transitions, notices = _notices };

    public static bool Supports(Placement placement, LifecycleCase scenario) => scenario switch
    {
        LifecycleCase.WindowClosed => placement == Placement.Preview,
        LifecycleCase.AttachmentResized or LifecycleCase.AttachmentDetached or LifecycleCase.DesktopRestart => placement != Placement.Preview,
        LifecycleCase.BackgroundRaised or LifecycleCase.BackgroundEnabled => placement == Placement.BehindIcons,
        _ => true,
    };

    protected override async Task RunAsync()
    {
        var desktop = NativeMethods.GetShellWindow();
        var desktopStyles = TestNatives.Styles(desktop);
        var session = _session = new ProjectionSession(plan =>
        {
            var created = new ProjectionSurface(plan, InputLab.Source, Profile);
            created.ContentNotice += notice => _notices.Add(notice.Code);
            _surfaces.Add(created);
            return created;
        });
        session.Changed += status => _transitions.Add($"{status.State}:{status.Reason}");
        var surface = await StartAsync();
        var window = surface.Handle;
        if (scenario == LifecycleCase.HostExit) await CheckDeniedActionsAsync(surface);

        var observer = _observer = new SessionObserver();
        if (observer.RegistrationFailure is { } registrationFailure) throw new SurfaceException(registrationFailure);
        string? observed = null;
        var current = Displays;
        observer.EnvironmentChanged += reason =>
        {
            observed = reason;
            session.ChangeEnvironment(reason, Unlocked, current, true);
        };
        await surface.WebView.ExecuteScriptAsync("localStorage.setItem('lifecycle-probe', 'retained'); window.lockProbe = { retained: true }")
            .WaitAsync(TimeSpan.FromSeconds(5));
        var generation = session.Status.Generation;
        Notify(NativeMethods.WmPowerBroadcast, 10);
        Check.Equal(generation, session.Status.Generation, "A battery notification stopped the page");
        if (scenario is LifecycleCase.DisplayChange or LifecycleCase.SettingsChange)
        {
            Notify(scenario == LifecycleCase.DisplayChange ? NativeMethods.WmDisplayChange : NativeMethods.WmSettingChange, 0);
            Check.True(observed == "DisplayOrSettingsChanged" && session.Status.Generation == generation &&
                session.Status.State == ProjectionState.Active && !surface.IsDisposed, "A notification without a display change stopped the page");
            Checks.Add("UnchangedDisplaysKeepTheSamePage");
            current = [scenario == LifecycleCase.SettingsChange
                ? Displays[0] with { WorkingArea = new(0, 0, 1280, 820) }
                : Displays[0] with { Bounds = new(0, 0, 1440, 900) }];
        }
        if (scenario == LifecycleCase.SessionUnlock) session.Suspend("UserPause");

        var stopped = new TaskCompletionSource<ProjectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Changed += status =>
        {
            if (status.State is ProjectionState.Suspended or ProjectionState.Degraded or ProjectionState.Stopped) stopped.TrySetResult(status);
        };
        var (expectedState, expectedReason) = Interrupt(surface, window, desktop);
        var result = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check.Equal($"{expectedState}:{expectedReason}", $"{result.State}:{result.Reason}", "Stopped state and reason");
        if (scenario is >= LifecycleCase.PowerSuspend and <= LifecycleCase.ShellChange)
            Check.Equal(scenario == LifecycleCase.SessionUnlock ? "SessionUnlocked" : expectedReason, observed, "Observed notification");
        if (scenario == LifecycleCase.NavigationBlocked)
            Check.True(!_notices.Contains("NavigationInterrupted"), "A blocked navigation was also reported as a harmless interruption");
        if (scenario == LifecycleCase.SessionLock) await CheckLockAsync(surface, window, desktop);
        Check.True(surface.IsDisposed && !NativeMethods.IsWindow(window), "The stopped page kept its window");
        await WaitForBrowserExitAsync(surface.BrowserProcessId);
        Checks.Add("StoppedWithReasonAndReleased");
        if (scenario == LifecycleCase.DesktopRestart)
            Check.True(!NativeMethods.IsWindow(desktop) && IsolatedDesktop.RestartStandIn() != desktop, "The desktop did not restart");
        else Check.True(NativeMethods.GetShellWindow() == desktop && TestNatives.Styles(desktop) == desktopStyles, "The desktop window was changed");
        if (scenario == LifecycleCase.HostExit) return;

        Notify(NativeMethods.WmPowerBroadcast, NativeMethods.PbtApmResumeAutomatic);
        Notify(NativeMethods.WmSessionChange, 8);
        Notify(checked((int)NativeMethods.RegisterWindowMessage("TaskbarCreated")), 0);
        Check.True(_surfaces.Count == 1 && session.Status.State == ProjectionState.Suspended, "A system notification reopened the page");
        var restarted = await StartAsync();
        Check.Equal(2, _surfaces.Count, "Pages created by one explicit restart");
        Check.Equal("\"retained\"", await restarted.WebView.ExecuteScriptAsync("localStorage.getItem('lifecycle-probe')")
            .WaitAsync(TimeSpan.FromSeconds(5)), "The restart lost the saved page data");
        session.Suspend("UserPause");
        Check.True(restarted.IsDisposed, "The restarted page was not released");
        Checks.Add("RestartsOnlyOnRequestWithSavedData");
    }

    private async Task<ProjectionSurface> StartAsync()
    {
        await _session!.StartAsync(new(placement, DisplayLayout.SelectedDisplay, null, null, AttachmentApproved: placement != Placement.Preview),
            Unlocked, Displays, true);
        if (_session.Status.Failure is { } failure) throw new SurfaceException(failure);
        Check.Equal(ProjectionState.Active, _session.Status.State, "Activation");
        return _surfaces[^1];
    }

    private IntPtr Notify(int message, int parameter)
    {
        var detail = message == NativeMethods.WmSessionChange ? new IntPtr(SessionProbe.Read().SessionId) : IntPtr.Zero;
        return TestNatives.SendMessageW(_observer!.Handle, message, new IntPtr(parameter), detail);
    }

    private (ProjectionState State, string Reason) Interrupt(ProjectionSurface surface, IntPtr window, IntPtr desktop)
    {
        switch (scenario)
        {
            case LifecycleCase.PowerSuspend: return Power(NativeMethods.PbtApmSuspend, "SystemSuspending");
            case LifecycleCase.PowerResumeAutomatic: return Power(NativeMethods.PbtApmResumeAutomatic, "SystemResumed");
            case LifecycleCase.PowerResumeSuspend: return Power(NativeMethods.PbtApmResumeSuspend, "SystemResumed");
            case LifecycleCase.SessionLock: return Notification(NativeMethods.WmSessionChange, 7, "SessionLocked");
            case LifecycleCase.SessionUnlock: return Notification(NativeMethods.WmSessionChange, 8, "UserPause");
            case LifecycleCase.DisplayChange: return Notification(NativeMethods.WmDisplayChange, 0, "DisplayOrSettingsChanged");
            case LifecycleCase.SettingsChange: return Notification(NativeMethods.WmSettingChange, 0, "DisplayOrSettingsChanged");
            case LifecycleCase.ShellChange:
                return Notification(checked((int)NativeMethods.RegisterWindowMessage("TaskbarCreated")), 0, "ShellLifecycleChanged");
            case LifecycleCase.NavigationBlocked:
                surface.WebView.Navigate("https://example.invalid/");
                return (ProjectionState.Degraded, "NavigationBlocked");
            case LifecycleCase.NavigationFailed:
                surface.WebView.Navigate(new Uri(InputLab.Source.Uri, $"missing-{Guid.NewGuid():N}.html").AbsoluteUri);
                return (ProjectionState.Degraded, "NavigationFailed");
            case LifecycleCase.RendererFailed:
                // The command fails because it ends its own renderer.
                _ = surface.WebView.CallDevToolsProtocolMethodAsync("Page.crash", "{}")
                    .ContinueWith(task => task.Exception, TaskScheduler.Default);
                return (ProjectionState.Degraded, "RendererProcessFailed");
            case LifecycleCase.HostExit:
                _session!.Dispose();
                return (ProjectionState.Stopped, "HostClosed");
            case LifecycleCase.WindowDestroyed:
                Check.True(TestNatives.DestroyWindow(window), "Could not destroy the page window");
                return (ProjectionState.Degraded, "SurfaceWindowLost");
            case LifecycleCase.WindowClosed:
                surface.Close();
                return (ProjectionState.Suspended, "SurfaceClosed");
            case LifecycleCase.AttachmentResized:
                Check.True(NativeMethods.SetWindowPos(window, IntPtr.Zero, 0, 0, surface.Width + 1, surface.Height, 0x0002 | 0x0004 | 0x0010 | 0x0200),
                    "Could not resize the page window");
                return (ProjectionState.Degraded, "DesktopParentGeometryFailed");
            case LifecycleCase.AttachmentDetached:
                Check.Equal(desktop, TestNatives.SetParent(window, IntPtr.Zero), "Detaching the page window");
                return (ProjectionState.Degraded, "DesktopParentChanged");
            case LifecycleCase.DesktopRestart:
                IsolatedDesktop.EndStandIn();
                return (ProjectionState.Degraded, "SurfaceWindowLost");
            case LifecycleCase.BackgroundRaised:
                Check.True(NativeMethods.SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010), "Could not raise the page window");
                return (ProjectionState.Degraded, "WallpaperSurfaceInvalid");
            case LifecycleCase.BackgroundEnabled:
                surface.Enabled = true;
                return (ProjectionState.Degraded, "WallpaperSurfaceInvalid");
            default:
                throw new CheckException("Unhandled lifecycle case");
        }

        (ProjectionState, string) Power(int parameter, string reason)
        {
            Check.Equal(new IntPtr(1), Notify(NativeMethods.WmPowerBroadcast, parameter), "Power notification reply");
            return (ProjectionState.Suspended, reason);
        }
        (ProjectionState, string) Notification(int message, int parameter, string reason)
        {
            Notify(message, parameter);
            return (ProjectionState.Suspended, reason);
        }
    }

    private async Task CheckLockAsync(ProjectionSurface surface, IntPtr window, IntPtr desktop)
    {
        var session = _session!;
        Check.True(session.Status.ResumeOnUnlock && !surface.IsDisposed && !surface.Visible && !surface.Enabled &&
            NativeMethods.IsWindow(window), "Locking did not keep the page hidden and without input");
        Check.Equal(placement == Placement.Preview ? IntPtr.Zero : desktop, TestNatives.GetParent(window), "Parent of the locked page");
        Notify(NativeMethods.WmSessionChange, 8);
        Check.Equal(ProjectionState.Active, session.Status.State, "Unlock");
        Check.True(_surfaces.Count == 1 && surface.Visible && surface.Enabled == (placement != Placement.BehindIcons) &&
            !session.Status.ResumeOnUnlock, "Unlocking did not restore the same page");
        Check.Equal("true", await surface.WebView.ExecuteScriptAsync("window.lockProbe?.retained === true")
            .WaitAsync(TimeSpan.FromSeconds(5)), "Unlocking reloaded the page");
        Notify(NativeMethods.WmSessionChange, 7);
        session.Suspend("UserPause");
        Notify(NativeMethods.WmSessionChange, 8);
        Check.True(session.Status.State == ProjectionState.Suspended && !session.Status.ResumeOnUnlock, "Unlocking overrode a manual stop");
        Checks.Add("UnlockRestoresSamePageUnlessStopped");
    }

    private async Task CheckDeniedActionsAsync(ProjectionSurface surface)
    {
        surface.WebView.Profile.DefaultDownloadFolderPath = Profile;
        var name = $"fixture-{Guid.NewGuid():N}.zip";
        var path = new Uri(InputLab.Source.Uri, name).LocalPath;
        using (ZipFile.Open(path, ZipArchiveMode.Create)) { }
        try
        {
            foreach (var (code, script) in new[]
            {
                ("PopupBlocked", "window.noticeProbe = true; window.open('about:blank'); true"),
                ("PermissionDenied", "navigator.geolocation.getCurrentPosition(() => {}, () => {}); true"),
                ("DownloadBlocked", $"const link = document.createElement('a'); link.href = '{name}'; link.click(); true"),
            })
            {
                await surface.WebView.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5));
                await Check.UntilAsync(() => _notices.Contains(code), "No notice for a denied action: " + code);
            }
            Check.Equal("true", await surface.WebView.ExecuteScriptAsync("window.noticeProbe === true").WaitAsync(TimeSpan.FromSeconds(5)),
                "Denied actions replaced the page");
            Check.True(!File.Exists(Path.Combine(Profile, name)), "A denied download wrote a file");
            Check.Equal(ProjectionState.Active, _session!.Status.State, "A denied action stopped the page");
        }
        finally { File.Delete(path); }
        Checks.Add("PopupsPermissionsAndDownloadsDenied");
    }

    protected override async Task CleanUpAsync()
    {
        _session?.Dispose();
        _observer?.Dispose();
        foreach (var surface in _surfaces)
        {
            surface.Dispose();
            await WaitForBrowserExitAsync(surface.BrowserProcessId);
        }
    }
}
