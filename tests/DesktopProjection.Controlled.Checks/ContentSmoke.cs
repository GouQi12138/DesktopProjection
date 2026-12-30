using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection.Controlled.Checks;

internal enum ContentSmokeCase
{
    Earth, PowerSuspend, PowerResumeAutomatic, PowerResumeSuspend, SessionLock, SessionUnlock,
    DisplayChange, SettingsChange, ShellChange, NavigationBlocked, NavigationFailed, RendererFailed, HostExit,
    ParentGeometryChanged, ParentDetached, BackgroundPromoted, BackgroundEnabled,
}

internal sealed class ContentSmoke : ApplicationContext
{
    private readonly ContentSmokeCase _case;
    private readonly bool _parented;
    private readonly IconLayer _iconLayer;
    private readonly System.Windows.Forms.Timer _start = new() { Interval = 1 };
    private readonly string _runDirectory = Path.Combine(AppContext.BaseDirectory, "smoke", Guid.NewGuid().ToString("N"));
    public int ExitCode { get; private set; } = 1;

    public ContentSmoke(ContentSmokeCase scenario, bool parented = false, IconLayer iconLayer = IconLayer.AboveIcons)
    {
        _case = scenario;
        _parented = parented;
        _iconLayer = iconLayer;
        _start.Tick += async (_, _) =>
        {
            _start.Stop();
            await RunAsync();
        };
        _start.Start();
    }

    private async Task RunAsync()
    {
        ProjectionSession? session = null;
        SessionObserver? observer = null;
        var surfaces = new List<ProjectionSurface>();
        var signals = new List<RendererSmoke.SimulatedDesktopSignals>();
        var handles = new List<(IntPtr Surface, IntPtr Anchor)>();
        var transitions = new List<object>();
        var notices = new List<string>();
        var browserExited = false;
        var windowsReleased = false;
        var restarted = false;
        var pageRetained = false;
        var manualPausePrecedence = false;
        var observerReleased = false;
        string? failure = null;
        string? runtime = null;
        var operation = "InitializeContent";
        Task<string>? crashCommand = null;
        var followupNavigations = 0;
        object? pageProbe = null;
        IntPtr parent = IntPtr.Zero;
        int parentStyle = 0, parentExtendedStyle = 0;
        uint parentThread = 0, parentProcess = 0;
        var attachmentChecks = 0;
        var parentUnchanged = false;
        var initialForeground = NativeMethods.GetForegroundWindow();
        var profile = Path.Combine(_runDirectory, "profile");
        var earth = _case == ContentSmokeCase.Earth;
        try
        {
            if (_parented)
            {
                var actual = SessionProbe.Read();
                Check.True(actual.CanInteract && actual.Kind == SessionKind.Local, "Parent lifecycle probes require an unlocked Local session.");
                parent = DesktopParentAttachment.Probe();
                parentThread = NativeMethods.GetWindowThreadProcessId(parent, out parentProcess);
                parentStyle = NativeMethods.GetWindowLongW(parent, -16);
                parentExtendedStyle = NativeMethods.GetWindowLongW(parent, -20);
            }
            var wallpaper = _iconLayer == IconLayer.BehindIcons ? DesktopWallpaperLayer.Probe() : null;
            wallpaper?.Verify(IntPtr.Zero);
            var source = ContentSource.Create(earth ? "https://earth.google.com/web/" : null);
            Directory.CreateDirectory(_runDirectory);
            session = new ProjectionSession(plan =>
            {
                var desktop = new RendererSmoke.SimulatedDesktopSignals();
                var surface = new ProjectionSurface(plan, source, profile, offscreen: true, desktopSignals: desktop, wallpaper: wallpaper);
                surface.ContentNotice += notice => notices.Add(notice.Code);
                signals.Add(desktop);
                surfaces.Add(surface);
                return surface;
            });
            session.Changed += status => transitions.Add(new { status.State, status.Reason, status.Generation, status.Failure, status.ResumeOnUnlock });
            var request = new ProjectionRequest(_parented ? Backend.WorkerWExperimental : earth ? Backend.PreviewWindow : Backend.DesktopOverlay,
                _iconLayer == IconLayer.BehindIcons ? Interaction.Passive : Interaction.Focused, null, new(0, 0, 800, 600), true,
                _parented || earth ? WindowPolicy.Ordinary : WindowPolicy.DesktopAnchoredExperimental, IconLayer: _iconLayer);
            var environment = new SessionSnapshot(0, SessionKind.Local, true, true);
            DisplayArea[] displays = [new("test", true, new Rectangle(0, 0, 1280, 900), new Rectangle(0, 0, 1280, 900), 96)];
            await session.StartAsync(request, environment, displays, true);
            RequireActive(session);
            var first = surfaces[0];
            runtime = first.RuntimeVersion;
            RememberHandles(first);

            if (earth)
            {
                operation = "ProbeEarthDocument";
                first.WebView.NavigationStarting += (_, _) => followupNavigations++;
                var readiness = Stopwatch.StartNew();
                while (true)
                {
                    RequireActive(session);
                    var remaining = TimeSpan.FromSeconds(20) - readiness.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        throw new SurfaceException(new("EarthDocumentTimeout", "The Earth document did not settle within 20 seconds."));
                    var metadata = await first.WebView.ExecuteScriptAsync("""
                        (() => {
                            const documentReady = document.readyState === "complete";
                            let webGl2Available = null;
                            if (documentReady) {
                                const probe = document.createElement("canvas");
                                const context = probe.getContext("webgl2");
                                webGl2Available = context !== null;
                                context?.getExtension("WEBGL_lose_context")?.loseContext();
                            }
                            return {
                                documentReady,
                                documentReadyState: document.readyState,
                                selectedOrigin: location.origin === "https://earth.google.com",
                                webGl2Available
                            };
                        })()
                        """).WaitAsync(remaining);
                    using var data = JsonDocument.Parse(metadata);
                    pageProbe = data.RootElement.Clone();
                    RequireActive(session);
                    if (data.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        Check.True(data.RootElement.GetProperty("selectedOrigin").GetBoolean(), "Earth left its selected origin");
                        if (data.RootElement.GetProperty("documentReady").GetBoolean()) break;
                    }
                    else
                        Check.Equal(JsonValueKind.Null, data.RootElement.ValueKind, "Unexpected document probe response");
                    await Task.Delay(100);
                }
                session.Suspend("EarthProbeComplete");
            }
            else
            {
                if (!_parented && _case == ContentSmokeCase.HostExit)
                {
                    operation = "VerifyDeniedActions";
                    first.WebView.Profile.DefaultDownloadFolderPath = profile;
                    var name = $"fixture-{Guid.NewGuid():N}.zip";
                    var path = new Uri(source.Uri, name).LocalPath;
                    using (System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create)) { }
                    try
                    {
                        foreach (var (code, script) in new[]
                        {
                            ("PopupBlocked", "window.noticeProbe = true; window.open('about:blank'); true"),
                            ("PermissionDenied", "navigator.geolocation.getCurrentPosition(() => {}, () => {}); true"),
                            ("DownloadBlocked", $"const link = document.createElement('a'); link.href = '{name}'; link.click(); true"),
                        })
                        {
                            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            first.ContentNotice += notice => { if (notice.Code == code) received.TrySetResult(); };
                            await first.WebView.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5));
                            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        }
                        Check.Equal("true", await first.WebView.ExecuteScriptAsync("window.noticeProbe === true")
                            .WaitAsync(TimeSpan.FromSeconds(5)), "Denied actions replaced the active page");
                        Check.True(!File.Exists(Path.Combine(profile, name)), "A denied download wrote a file");
                        RequireActive(session);
                    }
                    finally { File.Delete(path); }
                }
                observer = new SessionObserver();
                if (observer.RegistrationFailure is { } registrationFailure) throw new SurfaceException(registrationFailure);
                Check.True(!observer.Ready, "The smoke observer unexpectedly registered a global hotkey");
                string? observedReason = null;
                observer.EnvironmentChanged += reason =>
                {
                    observedReason = reason;
                    session.ChangeEnvironment(reason, environment, displays, true);
                };
                await first.WebView.ExecuteScriptAsync("localStorage.setItem('lifecycle-probe', 'retained'); window.lockProbe = {retained: true}")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                var generation = session.Status.Generation;
                SendMessageW(observer.Handle, NativeMethods.WmPowerBroadcast, new IntPtr(10), IntPtr.Zero);
                Check.Equal(generation, session.Status.Generation, "A battery/status notification suspended the surface");
                if (_case == ContentSmokeCase.SessionUnlock)
                    session.Suspend("UserPause");
                var stopped = new TaskCompletionSource<ProjectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Changed += status =>
                {
                    if (status.State is ProjectionState.Suspended or ProjectionState.Degraded or ProjectionState.Stopped)
                        stopped.TrySetResult(status);
                };
                var expectedState = ProjectionState.Suspended;
                string expectedReason;
                (int Message, int Parameter, string Reason)? nativeMessage = _case switch
                {
                    ContentSmokeCase.PowerSuspend => (NativeMethods.WmPowerBroadcast, NativeMethods.PbtApmSuspend, "SystemSuspending"),
                    ContentSmokeCase.PowerResumeAutomatic => (NativeMethods.WmPowerBroadcast, NativeMethods.PbtApmResumeAutomatic, "SystemResumed"),
                    ContentSmokeCase.PowerResumeSuspend => (NativeMethods.WmPowerBroadcast, NativeMethods.PbtApmResumeSuspend, "SystemResumed"),
                    ContentSmokeCase.SessionLock => (NativeMethods.WmSessionChange, 7, "SessionLocked"),
                    ContentSmokeCase.SessionUnlock => (NativeMethods.WmSessionChange, 8, "UserPause"),
                    ContentSmokeCase.DisplayChange => (NativeMethods.WmDisplayChange, 0, "DisplayOrSettingsChanged"),
                    ContentSmokeCase.SettingsChange => (NativeMethods.WmSettingChange, 0, "DisplayOrSettingsChanged"),
                    ContentSmokeCase.ShellChange => (checked((int)NativeMethods.RegisterWindowMessage("TaskbarCreated")), 0, "ShellLifecycleChanged"),
                    _ => null,
                };
                if (nativeMessage is { } message)
                {
                    Check.True(message.Message != 0, "Lifecycle message registration failed");
                    var result = SendMessageW(observer.Handle, message.Message, new IntPtr(message.Parameter),
                        message.Message == NativeMethods.WmSessionChange ? new IntPtr(SessionProbe.Read().SessionId) : IntPtr.Zero);
                    if (message.Message == NativeMethods.WmPowerBroadcast)
                        Check.Equal(new IntPtr(1), result, "Power notification was not acknowledged");
                    Check.Equal(_case == ContentSmokeCase.SessionUnlock ? "SessionUnlocked" : message.Reason,
                        observedReason, "Observer did not deliver the expected notification");
                    expectedReason = message.Reason;
                }
                else
                {
                    expectedState = ProjectionState.Degraded;
                    switch (_case)
                    {
                        case ContentSmokeCase.NavigationBlocked:
                            expectedReason = "NavigationBlocked";
                            first.WebView.Navigate("https://example.invalid/");
                            break;
                        case ContentSmokeCase.NavigationFailed:
                            expectedReason = "NavigationFailed";
                            first.WebView.Navigate(new Uri(source.Uri, $"missing-{Guid.NewGuid():N}.html").AbsoluteUri);
                            break;
                        case ContentSmokeCase.RendererFailed:
                            expectedReason = "RendererProcessFailed";
                            crashCommand = first.WebView.CallDevToolsProtocolMethodAsync("Page.crash", "{}");
                            _ = crashCommand.ContinueWith(task =>
                                HostJson.WriteFailure(new("CrashProbeCommandDisconnected",
                                    "The test-only crash command lost its renderer.", task.Exception!.HResult)),
                                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                            break;
                        case ContentSmokeCase.HostExit:
                            expectedState = ProjectionState.Stopped;
                            expectedReason = "HostClosed";
                            session.Dispose();
                            break;
                        case ContentSmokeCase.ParentGeometryChanged:
                            expectedReason = "DesktopParentGeometryFailed";
                            Check.True(NativeMethods.SetWindowPos(first.Handle, IntPtr.Zero, 0, 0,
                                first.Width + 1, first.Height, 0x0002 | 0x0004 | 0x0010 | 0x0200),
                                "Could not resize the owned test child");
                            break;
                        case ContentSmokeCase.ParentDetached:
                            expectedReason = "DesktopParentChanged";
                            Check.Equal(parent, SetParent(first.Handle, IntPtr.Zero), "Could not detach the owned test child");
                            break;
                        case ContentSmokeCase.BackgroundPromoted:
                            expectedReason = "WallpaperSurfaceInvalid";
                            Check.True(NativeMethods.SetWindowPos(first.Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010),
                                "Could not raise the owned background child");
                            break;
                        case ContentSmokeCase.BackgroundEnabled:
                            expectedReason = "WallpaperSurfaceInvalid";
                            first.Enabled = true;
                            break;
                        default:
                            throw new CheckException("Unhandled content smoke case");
                    }
                }
                operation = "AwaitLifecycleStop";
                var stoppedStatus = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check.Equal(expectedState, stoppedStatus.State, "Lifecycle terminal state");
                Check.Equal(expectedReason, stoppedStatus.Reason, "Lifecycle terminal reason");
                if (_case == ContentSmokeCase.NavigationBlocked)
                    Check.True(!notices.Contains("NavigationInterrupted"), "Blocked navigation was reported as a harmless interruption");
                if (_case == ContentSmokeCase.SessionLock)
                {
                    Check.True(session.Status.ResumeOnUnlock && !first.IsDisposed && !first.Visible && !first.Enabled &&
                        !first.IsStateWatchdogRunning, "Lock did not retain a hidden input-disabled page");
                    Check.True(NativeMethods.IsWindow(handles[0].Surface), "Lock destroyed the original surface");
                    if (_parented) Check.Equal(parent, NativeMethods.GetParent(first.Handle), "Lock changed the retained parent");
                    var browserId = first.BrowserProcessId;
                    SendMessageW(observer.Handle, NativeMethods.WmSessionChange, new IntPtr(8),
                        new IntPtr(SessionProbe.Read().SessionId));
                    RequireActive(session);
                    Check.True(surfaces.Count == 1 && first.Visible && first.Enabled == (_iconLayer == IconLayer.AboveIcons) &&
                        !session.Status.ResumeOnUnlock,
                        "Unlock did not restore the same page");
                    Check.Equal(browserId, first.BrowserProcessId, "Unlock replaced the browser");
                    Check.Equal("true", await first.WebView.ExecuteScriptAsync("window.lockProbe?.retained === true")
                        .WaitAsync(TimeSpan.FromSeconds(5)), "Unlock reloaded or discarded the in-memory page");
                    pageRetained = true;
                    wallpaper?.Verify(first.Handle);
                    SendMessageW(observer.Handle, NativeMethods.WmSessionChange, new IntPtr(7),
                        new IntPtr(SessionProbe.Read().SessionId));
                    session.Suspend("UserPause");
                    SendMessageW(observer.Handle, NativeMethods.WmSessionChange, new IntPtr(8),
                        new IntPtr(SessionProbe.Read().SessionId));
                    Check.True(session.Status.State == ProjectionState.Suspended && surfaces.Count == 1 &&
                        !session.Status.ResumeOnUnlock, "Unlock overrode the manual pause");
                    manualPausePrecedence = true;
                }
                CheckReleased(first, handles[0], signals[0]);
                if (_parented)
                    Check.Equal(initialForeground, NativeMethods.GetForegroundWindow(), "Foreground changed during the parented lifecycle probe");
                operation = "WaitForStoppedBrowser";
                await WaitForBrowserExitAsync(first);
                Check.True(Directory.Exists(profile), "Suspension or failure removed the browser profile");
                if (_case != ContentSmokeCase.HostExit)
                {
                    SendMessageW(observer.Handle, NativeMethods.WmPowerBroadcast,
                        new IntPtr(NativeMethods.PbtApmResumeAutomatic), IntPtr.Zero);
                    SendMessageW(observer.Handle, NativeMethods.WmSessionChange, new IntPtr(8),
                        new IntPtr(SessionProbe.Read().SessionId));
                    Check.True(surfaces.Count == 1 && session.Status.State == ProjectionState.Suspended,
                        "Environment notifications automatically recreated content");
                    signals[0].Change(new(ForegroundKind.Desktop, true));
                    operation = "ExplicitRestart";
                    if (_parented)
                        Check.True(SessionProbe.Read() is { CanInteract: true, Kind: SessionKind.Local }, "Parented restart requires an unlocked Local session.");
                    await session.StartAsync(request, environment, displays, true);
                    RequireActive(session);
                    Check.Equal(2, surfaces.Count, "Explicit restart did not create exactly one new surface");
                    var second = surfaces[1];
                    RememberHandles(second);
                    Check.Equal("\"retained\"", await second.WebView.ExecuteScriptAsync("localStorage.getItem('lifecycle-probe')")
                        .WaitAsync(TimeSpan.FromSeconds(5)), "Explicit restart lost the existing profile data");
                    restarted = true;
                    session.Suspend("LifecycleProbeComplete");
                    CheckReleased(second, handles[1], signals[1]);
                    if (_parented)
                        Check.Equal(initialForeground, NativeMethods.GetForegroundWindow(), "Foreground changed during the parented restart");
                }
            }
            session.Dispose();
            ExitCode = 0;
        }
        catch (Exception exception) when (exception is CheckException or SurfaceException or TimeoutException or
            COMException or InvalidOperationException or IOException or UnauthorizedAccessException or ConfigurationException or ArgumentException)
        {
            failure = exception is SurfaceException surfaceFailure ? surfaceFailure.Failure.Code : exception.GetType().Name;
            Console.Error.WriteLine(exception is SurfaceException typed
                ? HostJson.Serialize(typed.Failure) : exception is CheckException
                    ? exception.Message : $"{exception.GetType().Name}: {operation} failed (0x{exception.HResult:X8}).");
        }
        finally
        {
            session?.Dispose();
            foreach (var surface in surfaces) surface.Dispose();
            if (observer is not null)
            {
                var observerHandle = observer.Handle;
                observer.Dispose();
                observerReleased = !NativeMethods.IsWindow(observerHandle);
            }
            try
            {
                foreach (var surface in surfaces) await WaitForBrowserExitAsync(surface);
                browserExited = surfaces.Count > 0 && surfaces.All(surface => surface.BrowserProcessId is not null);
            }
            catch (TimeoutException)
            {
                failure = "BrowserExitTimeout";
                ExitCode = 1;
            }
            windowsReleased = handles.All(value => !NativeMethods.IsWindow(value.Surface) &&
                !NativeMethods.IsWindow(value.Anchor)) &&
                surfaces.All(surface => surface.IsDisposed && !surface.IsStateWatchdogRunning && surface.DesktopParentHandle == IntPtr.Zero) &&
                signals.All(signal => !signal.Started || signal.Disposed);
            if (_parented && parent != IntPtr.Zero)
            {
                parentUnchanged = NativeMethods.GetShellWindow() == parent &&
                    NativeMethods.GetWindowThreadProcessId(parent, out var process) == parentThread && process == parentProcess &&
                    NativeMethods.GetWindowLongW(parent, -16) == parentStyle && NativeMethods.GetWindowLongW(parent, -20) == parentExtendedStyle;
            }
            if (!browserExited || !windowsReleased || (!earth && !observerReleased) || (_parented && !parentUnchanged))
            {
                failure ??= "SmokeCleanupIncomplete";
                ExitCode = 1;
            }
            var report = new
            {
                schemaVersion = 1,
                experiment = _parented ? "E05-lifecycle" : earth ? "EarthEntry" : "E03",
                scenario = _case,
                recordedAtUtc = DateTimeOffset.UtcNow,
                result = ExitCode == 0 ? "pass" : "fail",
                failure,
                lastOperation = operation,
                crashCommandState = crashCommand?.Status.ToString(),
                scope = earth ? "Off-screen HTTPS document and WebGL2 availability probe; no Earth scene or native-input qualification"
                    : _parented ? "Approved off-screen Progman child, owned-observer messages/faults, rollback and explicit restart"
                    : "Owned-observer message delivery and real off-screen renderer failure, disposal and explicit restart",
                osVersion = Environment.OSVersion.Version.ToString(),
                osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                hostRuntime = RuntimeInformation.FrameworkDescription,
                actualSession = SessionProbe.Read(),
                webViewRuntime = runtime,
                policyEnvironmentSimulated = true,
                desktopSignalsSimulated = !earth && (!_parented || _iconLayer == IconLayer.BehindIcons),
                foreignParentTested = _parented,
                iconLayer = _iconLayer,
                wallpaperPreparationSent = false,
                parentWindow = parent.ToInt64(),
                parentUnchanged,
                attachmentChecks,
                physicalSessionTransitionsTested = false,
                nativeInputAndImeQualified = false,
                earthFunctionalQualification = "not-run",
                pageProbe,
                notices,
                followupNavigations,
                transitions,
                explicitRestart = restarted,
                pageRetainedAcrossUnlock = pageRetained,
                manualPauseOverridesUnlock = manualPausePrecedence,
                browserProcessIds = surfaces.Select(surface => surface.BrowserProcessId).ToArray(),
                browserExited,
                windowsReleased,
                observerReleased,
                profileDirectory = profile,
            };
            var suffix = (_parented ? "-Parent" : "") + (_iconLayer == IconLayer.AboveIcons ? "" : "-BehindIcons");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, $"content-smoke-{_case}{suffix}.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true }));
            Console.WriteLine(HostJson.Serialize(report));
            ExitThread();
        }

        void RememberHandles(ProjectionSurface surface)
        {
            Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(surface.Bounds)), "Content smoke overlaps a monitor");
            Check.True(NativeMethods.GetForegroundWindow() != surface.Handle, "Content smoke acquired foreground focus");
            handles.Add((surface.Handle, surface.DesktopAnchorHandle));
            if (_parented)
            {
                Check.Equal(parent, NativeMethods.GetParent(surface.Handle), "The renderer did not use the approved parent");
                Check.Equal(parent.ToInt64(), session!.Status.Presentation!.ParentWindow, "Parent identity was lost from status");
                Check.True(!surface.IsStateWatchdogRunning, "Parented lifecycle started top-level ordering");
                Check.Equal(initialForeground, NativeMethods.GetForegroundWindow(), "Foreground changed during parented activation");
                attachmentChecks++;
            }
        }
    }

    private static void RequireActive(ProjectionSession session)
    {
        if (session.Status.Failure is { } failure) throw new SurfaceException(failure);
        Check.Equal(ProjectionState.Active, session.Status.State, "Content smoke activation");
    }

    private static void CheckReleased(ProjectionSurface surface, (IntPtr Surface, IntPtr Anchor) handles,
        RendererSmoke.SimulatedDesktopSignals signals)
    {
        Check.True(surface.IsDisposed && !surface.IsStateWatchdogRunning &&
            surface.DesktopParentHandle == IntPtr.Zero && (!signals.Started || signals.Disposed),
            "Lifecycle stop retained renderer observation");
        Check.True(!NativeMethods.IsWindow(handles.Surface) && !NativeMethods.IsWindow(handles.Anchor),
            "Lifecycle stop retained an owned window");
    }

    private static async Task WaitForBrowserExitAsync(ProjectionSurface surface)
    {
        if (surface.BrowserProcessId is not { } id) return;
        try
        {
            using var browser = Process.GetProcessById(checked((int)id));
            await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _start.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr window, IntPtr parent);
}
