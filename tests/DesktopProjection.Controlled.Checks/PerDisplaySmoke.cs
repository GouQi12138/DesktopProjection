using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopProjection.Controlled.Checks;

// Off-screen checks of the controlled host's PerDisplay surface through ProjectionSession. Owned windows only:
// no Shell attachment, visible surface, hotkey registration, OS input injection or input-text logging.
internal sealed class PerDisplaySmoke : ApplicationContext
{
    private static readonly SessionSnapshot Unlocked = new(1, SessionKind.Local, true, true);
    private static readonly string[] Foreground = ["primary", "right"];
    private readonly string _profile = Path.Combine(AppContext.BaseDirectory, "smoke", Guid.NewGuid().ToString("N"), "profile");
    private readonly List<PerDisplaySurface> _surfaces = [];
    private readonly List<string> _checks = [];
    private readonly List<string> _notices = [];
    private readonly System.Windows.Forms.Timer _start = new() { Interval = 1 };
    private readonly ProjectionSession _session;
    private global::Windows.System.DispatcherQueueController? _queue;
    private string _phase = "NotStarted";
    private Failure? _failure;
    private long? _pauseMilliseconds;
    private bool _browserExited, _shutdownComplete;
    public int ExitCode { get; private set; }

    public PerDisplaySmoke()
    {
        var content = ContentSource.Create(null);
        _session = new ProjectionSession(plan =>
        {
            _queue ??= CompositionInterop.CreateQueue();
            var surface = new PerDisplaySurface(plan, content, _profile, offscreen: true);
            _surfaces.Add(surface);
            surface.ContentNotice += notice => _notices.Add(notice.Code);
            return surface;
        });
        _start.Tick += async (_, _) =>
        {
            _start.Stop();
            await RunAsync();
        };
        _start.Start();
    }

    private static ProjectionRequest Request() => PolicyChecks.PerDisplayRequest(Foreground);

    private async Task RunAsync()
    {
        try
        {
            _phase = "Session";
            Check.True(SessionProbe.Read() is { Kind: SessionKind.Local, CanInteract: true },
                "The per-display smoke needs an unlocked Local session for composition capture.");
            _phase = "Initialize";
            await _session.StartAsync(Request(), Unlocked, PolicyChecks.PerDisplayDisplays, true);
            Check.Equal(ProjectionState.Active, _session.Status.State, $"Per-display activation ({_session.Status.Failure?.Code})");
            var surface = _surfaces.Single();
            Check.True(_session.Status.Plan!.ForegroundDisplays!.SequenceEqual(Foreground), "Plan lost the foreground selection");
            Check.True(!surface.ShellAttached && surface.BackgroundWindow != IntPtr.Zero && surface.Presentation?.ParentWindow == 0,
                "The off-screen smoke attached to Explorer");
            Check.Equal(surface.CreatedWindow, surface.ControllerParent, "Controller parent");
            Check.Equal(surface.ClientSize, surface.ControllerBounds.Size, "Raw-pixel controller size");
            Check.True(!surface.WebHasFocus && !surface.OwnsCapture && NativeMethods.GetForegroundWindow() != surface.Handle,
                "The off-screen scene acquired input ownership");
            Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(surface.Bounds)), "The smoke scene overlaps a display");
            Check.Equal("true", await surface.WebView.ExecuteScriptAsync("!!document.getElementById('text-input')")
                .WaitAsync(TimeSpan.FromSeconds(5)), "The offline InputLab did not load");
            _checks.Add("OffscreenActivationWithoutShellAttachmentOrFocus");
            surface.VerifyLayers();
            _checks.Add("ComplementaryMasksAndDisabledPassiveBackground");
            await CheckPixelsAsync(surface);
            await CheckOffDisplayRuntimeInputAsync(surface);
            await CheckContentPolicyAsync(surface);
            await CheckLockRetentionAsync(surface);
            await CheckBusyPauseAsync(surface);

            _phase = "CancelInitialization";
            var pending = _session.StartAsync(Request(), Unlocked, PolicyChecks.PerDisplayDisplays, true);
            _session.Suspend("SmokeCancelledStart");
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Check.Equal(ProjectionState.Suspended, _session.Status.State, "A cancelled start became active");
            var cancelled = _surfaces[^1];
            Check.True(!ReferenceEquals(cancelled, surface) && !cancelled.Visible && !cancelled.WebHasFocus && !cancelled.OwnsCapture,
                "The cancelled scene retained visible input ownership");
            _checks.Add("CancelledInitializationCannotShow");
        }
        catch (Exception exception) when (exception is CheckException or SurfaceException or COMException or Win32Exception or
            InvalidOperationException or TimeoutException or OperationCanceledException or IOException or NotSupportedException)
        {
            Fail(exception);
        }
        finally
        {
            await ShutdownAsync();
            WriteReport();
            ExitThread();
        }
    }
    private async Task CheckPixelsAsync(PerDisplaySurface surface)
    {
        _phase = "SharedScenePixels";
        var layout = surface.SceneLayout;
        using var device = SharedSceneProbe.CreateDevice();
        using var foreground = new SharedSceneProbe.VisualCapture(device, surface.SourceVisual!,
            layout.Plan.Bounds.Width, layout.Plan.Bounds.Height) { SampleBounds = layout.Foreground[0] };
        using var background = new SharedSceneProbe.VisualCapture(device, surface.BackgroundVisual!,
            layout.Plan.Bounds.Width, layout.Plan.Bounds.Height) { SampleBounds = layout.Background[0] };
        var foregroundSamples = new List<Rectangle> { layout.Foreground[0] };
        var backgroundSamples = new List<Rectangle> { layout.Background[0] };
        foreach (var display in layout.Plan.Displays.Where(display => !display.Primary))
        {
            var strip = new Rectangle(display.Bounds.X - layout.Plan.Bounds.X,
                display.WorkingArea.Bottom - layout.Plan.Bounds.Y, display.Bounds.Width,
                display.Bounds.Bottom - display.WorkingArea.Bottom);
            Check.True(strip.Height > 0, "The coverage fixture must include a secondary taskbar strip");
            (layout.Plan.ForegroundDisplays!.Contains(display.Id) ? foregroundSamples : backgroundSamples).Add(strip);
        }
        var browserId = surface.BrowserProcessId;
        foreach (var color in new[] { Color.Black, Color.White })
        {
            Check.Equal("true", await surface.WebView.ExecuteScriptAsync(
                "(() => { let v = document.getElementById('per-display-pixel-control'); " +
                "if (!v) { v = document.createElement('div'); v.id = 'per-display-pixel-control'; document.body.append(v); } " +
                $"v.style.cssText = 'position:fixed;inset:0;z-index:2147483647;background:{color.Name}'; return true; }})()")
                .WaitAsync(TimeSpan.FromSeconds(5)), "Shared-scene pixel control initialization");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(foreground.ExpectAsync(color, deadline.Token, foregroundSamples),
                background.ExpectAsync(color, deadline.Token, backgroundSamples));
            surface.VerifyLayers();
            Check.Equal(browserId, surface.BrowserProcessId, "The background acquired a separate browser");
        }
        _checks.Add("OneControllerFeedsBothLayerVisuals");
        _checks.Add("SecondaryTaskbarStripsRenderTheScene");
    }

    private async Task CheckOffDisplayRuntimeInputAsync(PerDisplaySurface surface)
    {
        _phase = "OffDisplayRuntimeInput";
        surface.VerifyRuntimeWindowsOffDisplay();
        var viewport = new Rectangle(surface.PointToScreen(Point.Empty), surface.ClientSize);
        var bounds = surface.ControllerBounds;
        Check.True(bounds.Location != Point.Empty && bounds.Size == surface.ClientSize, "The renderer Bounds origin was not moved");
        var runtime = new Rectangle(viewport.X + bounds.X, viewport.Y + bounds.Y, bounds.Width, bounds.Height);
        Check.True(!runtime.IntersectsWith(viewport) && !Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(runtime)),
            "The renderer input rectangle overlaps the scene or a display");
        await UntilAsync(() => RendererInputWindow.ReadVisible(surface.BrowserProcessId!.Value).Any(window => window.Rectangle == runtime),
            "The renderer input window is not at ParentWindow + Bounds");
        Check.Equal("true", await surface.WebView.ExecuteScriptAsync(
            "window.__perDisplayMove = null; addEventListener('mousemove', e => window.__perDisplayMove = [e.clientX, e.clientY], true); true")
            .WaitAsync(TimeSpan.FromSeconds(5)), "Mouse mapping listener");
        void Send(int message, int x, bool pressed = false) =>
            surface.ForwardMouse(PerDisplaySurface.DecodeMouse(message, new IntPtr(pressed ? 1 : 0),
                new IntPtr((200 << 16) | x), point => point)!.Value);
        Send(0x0200, 940);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string observed;
        do
        {
            await Task.Delay(50, deadline.Token);
            observed = await surface.WebView.ExecuteScriptAsync("JSON.stringify(window.__perDisplayMove)").WaitAsync(deadline.Token);
        }
        while (observed == "\"null\"");
        Check.Equal("\"[940,200]\"", observed, "Forwarded mouse coordinates no longer match the shared scene");
        _checks.Add("RuntimeInputWindowOffDisplayAndMouseMappingPreserved");

        _phase = "CancelledDrag";
        await surface.WebView.ExecuteScriptAsync("""
            document.getElementById('per-display-pixel-control').remove();
            const pad = document.getElementById('drag-pad'), button = document.getElementById('click-target');
            pad.style.cssText = button.style.cssText = 'position:fixed;top:100px;left:700px;width:200px;height:200px;z-index:10';
            button.style.left = '920px';
            window.dragTrace = [];
            for (const type of ['gotpointercapture', 'lostpointercapture', 'pointerup', 'click'])
                document.addEventListener(type, e => dragTrace.push(type + ':' + e.target.id), true);
            """).WaitAsync(deadline.Token);
        Send(0x0201, 750, true);
        Send(0x0200, 800, true);
        async Task WaitForEvent(string type)
        {
            while (await surface.WebView.ExecuteScriptAsync($"dragTrace.includes('{type}')").WaitAsync(deadline.Token) != "true")
                await Task.Delay(20, deadline.Token);
        }
        await WaitForEvent("gotpointercapture:drag-pad");
        surface.CancelGesture();
        await WaitForEvent("lostpointercapture:drag-pad");
        Send(0x0202, 800);
        Send(0x0200, 1000);
        Send(0x0201, 1000, true);
        Send(0x0202, 1000);
        await WaitForEvent("click:click-target");
        Check.Equal("\"gotpointercapture:drag-pad,lostpointercapture:drag-pad,pointerup:click-target,click:click-target\"",
            await surface.WebView.ExecuteScriptAsync("dragTrace.join(',')").WaitAsync(deadline.Token),
            "Interrupted drag activated a target or disturbed the next click");
        Check.Equal(ProjectionState.Active, _session.Status.State, "Cancelled drag stopped the page");
        _checks.Add("CancelledDragReleasesPointerAndNextClickActsOnce");
    }

    private async Task CheckContentPolicyAsync(PerDisplaySurface surface)
    {
        _phase = "ContentPolicy";
        Check.True(!surface.WebView.Settings.AreDefaultContextMenusEnabled &&
            !surface.WebView.Settings.AreBrowserAcceleratorKeysEnabled && !surface.ExternalDropAllowed,
            "Browser-native menus, accelerators or page file drops are enabled");
        _checks.Add("BrowserMenusAndPageFileDropsDisabled");
        // S04 set a process AUMID defensively; the host does not. Record whether the renderer assigns one itself.
        Check.True(ReadWindowAppUserModelId(PerDisplayLayers.GetAncestor(surface.Handle, 2)) is null &&
            ReadWindowAppUserModelId(surface.BackgroundWindow) is null,
            "The renderer assigned a window application identity to the scene's root window");
        _checks.Add("RendererLeavesRootWindowIdentityUnset");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        surface.ContentNotice += notice => { if (notice.Code == "PopupBlocked") blocked.TrySetResult(); };
        await surface.WebView.ExecuteScriptAsync("window.open('about:blank'); true").WaitAsync(TimeSpan.FromSeconds(5));
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check.Equal(ProjectionState.Active, _session.Status.State, "A blocked pop-up stopped the scene");
        _checks.Add("PopupNoticeRetainsScene");
    }

    private async Task CheckLockRetentionAsync(PerDisplaySurface surface)
    {
        _phase = "LockRetention";
        var browser = surface.BrowserProcessId!.Value;
        var size = surface.ControllerBounds.Size;
        _session.ChangeEnvironment("SessionLocked", Unlocked with { Unlocked = false }, PolicyChecks.PerDisplayDisplays, true);
        Check.True(_session.Status is { State: ProjectionState.Suspended, ResumeOnUnlock: true }, "Lock did not retain the scene");
        Check.True(!NativeMethods.IsWindowVisible(surface.Handle) && !NativeMethods.IsWindowVisible(surface.BackgroundWindow) &&
            !surface.ControllerVisible, "A locked layer or the renderer stayed visible");
        await UntilAsync(() => RendererInputWindow.ReadVisible(browser).All(window => window.Rectangle.Size != size),
            "The renderer input window stayed visible while locked");
        _session.ChangeEnvironment("SessionUnlocked", Unlocked, PolicyChecks.PerDisplayDisplays, true);
        Check.Equal(ProjectionState.Active, _session.Status.State, $"Unlock did not resume the validated scene ({_session.Status.Failure?.Code})");
        Check.True(_surfaces.Count == 1 && surface.BrowserProcessId == browser, "Unlock re-created the renderer");
        Check.True(NativeMethods.IsWindowVisible(surface.Handle) && NativeMethods.IsWindowVisible(surface.BackgroundWindow) &&
            surface.ControllerVisible, "Resumed layers are hidden");
        surface.VerifyLayers();
        await UntilAsync(() => RendererInputWindow.ReadVisible(browser).Any(window => window.Rectangle.Size == size && !window.IntersectsDisplay),
            "The renderer input window did not return off-display");
        surface.VerifyRuntimeWindowsOffDisplay();
        _checks.Add("LockRetainsSceneAndUnlockRevalidates");
    }

    private async Task CheckBusyPauseAsync(PerDisplaySurface surface)
    {
        _phase = "BusyRendererPause";
        var busyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        surface.WebView.Settings.IsWebMessageEnabled = true;
        surface.WebView.WebMessageReceived += (_, args) =>
        {
            if (args.TryGetWebMessageAsString() == "PerDisplayBusy") busyStarted.TrySetResult();
            else busyStarted.TrySetException(new CheckException("Unexpected smoke handshake."));
        };
        var dispatch = Stopwatch.StartNew();
        var busy = surface.WebView.ExecuteScriptAsync(
            "(() => { const end = performance.now() + 2000; chrome.webview.postMessage('PerDisplayBusy'); while (performance.now() < end) {} return true; })()");
        await busyStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Check.True(dispatch.ElapsedMilliseconds < 1000 && !busy.IsCompleted, "The busy interval was not observed in time");
        var stopwatch = Stopwatch.StartNew();
        _session.Suspend("SmokeNativePause");
        stopwatch.Stop();
        _pauseMilliseconds = stopwatch.ElapsedMilliseconds;
        Check.Equal(ProjectionState.Suspended, _session.Status.State, "Native pause state");
        Check.True(!NativeMethods.IsWindow(surface.CreatedWindow) && !NativeMethods.IsWindow(surface.BackgroundWindow),
            "Native pause retained a scene window");
        Check.True(stopwatch.ElapsedMilliseconds < 1000, "Native pause waited for the busy content");
        try { await busy.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) when (!NativeMethods.IsWindow(surface.CreatedWindow) &&
            exception is COMException or InvalidOperationException or OperationCanceledException)
        { _checks.Add("OutstandingScriptCancelledByNativeClose"); }
        _checks.Add("NativePauseClosesBusyRenderer");
    }

    private static async Task UntilAsync(Func<bool> condition, string label)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5)) throw new CheckException(label + " (timed out).");
            await Task.Delay(50);
        }
    }

    private async Task ShutdownAsync()
    {
        _phase = "DisposeSession";
        _session.Dispose();
        foreach (var surface in _surfaces)
        {
            _phase = "DrainInitialization";
            try { await surface.Initialization.WaitAsync(TimeSpan.FromSeconds(25)); }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is SurfaceException or TimeoutException) { Fail(exception); }
            surface.Dispose();
            try { await surface.Disposal.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException exception) { Fail(exception); }
            if (surface.CleanupFailed || NativeMethods.IsWindow(surface.CreatedWindow) || NativeMethods.IsWindow(surface.BackgroundWindow))
                Fail(new CheckException("Per-display cleanup failed."));
        }
        _browserExited = true;
        _phase = "WaitForBrowsers";
        foreach (var id in _surfaces.Select(surface => surface.BrowserProcessId).OfType<uint>().Distinct())
        {
            try
            {
                using var browser = Process.GetProcessById(checked((int)id));
                await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (ArgumentException) { }
            catch (TimeoutException exception) { _browserExited = false; Fail(exception); }
        }
        if (_queue is not null)
        {
            _phase = "ShutdownDispatcher";
            try { await _queue.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException or TimeoutException) { Fail(exception); }
        }
        _shutdownComplete = true;
    }

    private void Fail(Exception exception)
    {
        var failure = exception is SurfaceException surface ? surface.Failure :
            exception is CheckException ? new Failure("PerDisplaySmokeCheckFailed", exception.Message) :
            PerDisplaySurface.ToFailure(exception, "PerDisplaySmokeFailed-" + _phase);
        _failure ??= failure;
        ExitCode = 1;
        HostJson.WriteFailure(failure);
    }

    private void WriteReport()
    {
        var report = new
        {
            schemaVersion = 1, experiment = "PerDisplay-host-smoke", recordedAtUtc = DateTimeOffset.UtcNow,
            result = ExitCode == 0 ? "pass" : "fail",
            scope = "Off-screen owned windows through the controlled host's PerDisplay surface and ProjectionSession; no Shell attachment, physical input or visible window",
            failure = _failure, phase = _phase, checks = _checks, contentNotices = _notices,
            osVersion = Environment.OSVersion.Version.ToString(),
            webViewRuntimes = _surfaces.Select(surface => surface.RuntimeVersion).OfType<string>().Distinct().ToArray(),
            initializationStages = _surfaces.Select(surface => surface.InitializationStage).ToArray(),
            pauseMilliseconds = _pauseMilliseconds,
            browserProcessIds = _surfaces.Select(surface => surface.BrowserProcessId).OfType<uint>().Distinct().ToArray(),
            browserExited = _browserExited,
            windowsDestroyed = _surfaces.All(surface => !NativeMethods.IsWindow(surface.CreatedWindow) && !NativeMethods.IsWindow(surface.BackgroundWindow)),
            shutdownComplete = _shutdownComplete, shellAttachmentTested = false, nativeInputQualified = false,
            rawPixelsExported = false, inputTextExported = false, profileDirectory = _profile,
        };
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "per-display-smoke.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true }));
        Console.WriteLine(HostJson.Serialize(report));
    }

    private static string? ReadWindowAppUserModelId(IntPtr window)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        try
        {
            var key = new PropertyKey { FormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 5 };
            Marshal.ThrowExceptionForHR(store.GetValue(ref key, out var value));
            try
            {
                return value.Type switch
                {
                    0 => null,
                    31 => Marshal.PtrToStringUni(value.Pointer) ?? "",
                    _ => throw new CheckException($"Unexpected AppUserModel ID value type {value.Type}."),
                };
            }
            finally { _ = PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _start.Dispose();
            _session.Dispose();
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FormatId; public uint PropertyId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort Type, Reserved1, Reserved2, Reserved3; public IntPtr Pointer, Extra; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
