using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopProjection.Checks;

// Checks mixed placement: one page across three displays, above the icons on two of them and behind them on the third.
internal sealed class PerDisplaySmoke() : Smoke("per-display")
{
    private static readonly SessionSnapshot Unlocked = new(1, SessionKind.Local, true, true);
    private static readonly string[] Foreground = ["primary", "right"];
    private readonly List<PerDisplaySurface> _surfaces = [];
    private readonly List<IntPtr> _windows = [];
    private readonly List<string> _notices = [];
    private ProjectionSession? _session;
    private global::Windows.System.DispatcherQueueController? _queue;
    private long _stopMilliseconds = -1;
    protected override object Details => new { webViewRuntime = _surfaces.FirstOrDefault()?.RuntimeVersion, stopMilliseconds = _stopMilliseconds, notices = _notices };

    protected override async Task RunAsync()
    {
        _queue = CompositionInterop.CreateQueue();
        _session = new ProjectionSession(plan =>
        {
            var created = new PerDisplaySurface(plan, InputLab.Source, Profile);
            created.ContentNotice += notice => _notices.Add(notice.Code);
            _surfaces.Add(created);
            return created;
        });
        var desktop = NativeMethods.GetShellWindow();
        var desktopStyles = TestNatives.Styles(desktop);
        var surface = await StartAsync();
        CheckLayers(surface, desktop);
        await CheckPixelsAsync(surface);
        await CheckMouseAsync(surface);
        await CheckContentPolicyAsync(surface);
        await CheckLockAsync(surface);
        await CheckStopAsync(surface);
        await CheckWindowLossAsync("LosingInputWindowStopsBoth", lost => Destroy(lost.Handle));
        await CheckWindowLossAsync("LosingBackgroundWhileLockedStopsBoth", lost => Destroy(lost.Layers!.BackgroundHandle), locked: true);
        await CheckCancelledStartAsync();
        Check.True(NativeMethods.GetShellWindow() == desktop && TestNatives.Styles(desktop) == desktopStyles &&
            !TestNatives.Children(desktop).Intersect(_windows).Any(), "The desktop window was changed or kept a layer");
        Checks.Add("DesktopUnchangedAfterStop");
        await CheckWindowLossAsync("EndingDesktopStopsBoth", _ => IsolatedDesktop.EndStandIn());
        IsolatedDesktop.RestartStandIn();
        await StartAsync();
        Checks.Add("StartsAgainOnNewDesktop");
    }

    private async Task<PerDisplaySurface> StartAsync()
    {
        await _session!.StartAsync(PolicyChecks.MixedRequest(Foreground), Unlocked, PolicyChecks.ThreeDisplays, true);
        if (_session.Status.Failure is { } failure) throw new SurfaceException(failure);
        Check.Equal(ProjectionState.Active, _session.Status.State, "Activation");
        var surface = _surfaces[^1];
        _windows.AddRange([surface.Handle, surface.Layers!.BackgroundHandle]);
        return surface;
    }

    private void CheckLayers(PerDisplaySurface surface, IntPtr desktop)
    {
        var background = surface.Layers!.BackgroundHandle;
        var icons = TestNatives.Child(desktop, "SHELLDLL_DefView");
        var wallpaper = TestNatives.Child(desktop, "WorkerW");
        var order = TestNatives.Children(desktop);
        Check.True(order.Contains(surface.Handle) && order.IndexOf(surface.Handle) < order.IndexOf(icons) &&
            order.IndexOf(icons) < order.IndexOf(background) && order.IndexOf(background) < order.IndexOf(wallpaper),
            "The two layers are not above the icons and between the icons and the wallpaper");
        var presentation = _session!.Status.Presentation!;
        Check.True(presentation.ParentWindow == desktop.ToInt64() && presentation.IconWindow == icons.ToInt64() &&
            presentation.WallpaperWindow == wallpaper.ToInt64(), "The desktop windows were not reported");
        Check.True(_session.Status.Plan!.ForegroundDisplays!.SequenceEqual(Foreground), "The plan lost the displays above the icons");
        Check.Equal(surface.Handle, surface.Controller!.ParentWindow, "Renderer parent");
        Check.Equal(surface.ClientSize, surface.Controller.Bounds.Size, "Renderer size in physical pixels");
        foreach (var point in new[] { new Point(700, 500), new Point(700, 10) })
            Check.True(Covers(surface.Handle, point) && !Covers(background, point), "A display above the icons is not shown by the input window only");
        Check.True(Covers(background, new Point(10, 10)) && !Covers(surface.Handle, new Point(10, 10)),
            "The display behind the icons is not shown by the background window only");
        Checks.Add("TwoLayersWithSeparateDisplays");
    }

    private static bool Covers(IntPtr window, Point point)
    {
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        try { return NativeMethods.GetWindowRgn(window, region) != 0 && PtInRegion(region, point.X, point.Y); }
        finally { NativeMethods.DeleteObject(region); }
    }

    private async Task CheckPixelsAsync(PerDisplaySurface surface)
    {
        var plan = _session!.Status.Plan!;
        var layout = PerDisplayLayout.Create(plan).Layout!;
        using var device = VisualCapture.CreateDevice();
        using var foreground = new VisualCapture(device, surface.Scene!, plan.Bounds.Size);
        using var background = new VisualCapture(device, surface.Layers!.BackgroundTarget!.Root, plan.Bounds.Size);
        var browser = surface.BrowserProcessId;
        foreach (var color in new[] { Color.Black, Color.White })
        {
            Check.Equal("true", await surface.Controller!.CoreWebView2.ExecuteScriptAsync(
                "(() => { let v = document.getElementById('pixel-control'); " +
                "if (!v) { v = document.createElement('div'); v.id = 'pixel-control'; document.body.append(v); } " +
                $"v.style.cssText = 'position:fixed;inset:0;z-index:2147483647;background:{color.Name}'; return true; }})()")
                .WaitAsync(TimeSpan.FromSeconds(5)), "Pixel control");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(foreground.ExpectAsync(color, layout.Foreground, deadline.Token),
                background.ExpectAsync(color, layout.Background, deadline.Token));
        }
        Check.Equal(browser, surface.BrowserProcessId, "The background acquired its own browser");
        surface.Layers!.Verify();
        Checks.Add("OnePageFeedsBothLayers");
    }

    private async Task CheckMouseAsync(PerDisplaySurface surface)
    {
        var page = surface.Controller!.CoreWebView2;
        surface.VerifyRuntimeWindowsOffDisplay();
        var bounds = surface.Controller.Bounds;
        var input = new Rectangle(surface.PointToScreen(bounds.Location), bounds.Size);
        Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(input)), "The renderer's input window covers a display");
        await Check.UntilAsync(() => RendererInputWindow.ReadVisible(surface.BrowserProcessId!.Value).Any(window => window.Bounds == input),
            "The renderer's input window is not at its expected place");

        void Send(int message, int x, bool pressed = false) =>
            surface.ForwardMouse(PerDisplaySurface.DecodeMouse(message, new IntPtr(pressed ? 1 : 0), new IntPtr((200 << 16) | x), point => point)!.Value);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task WaitForAsync(string expression)
        {
            while (await page.ExecuteScriptAsync(expression).WaitAsync(deadline.Token) != "true") await Task.Delay(20, deadline.Token);
        }
        await page.ExecuteScriptAsync("""
            document.getElementById('pixel-control').remove();
            const pad = document.getElementById('drag-pad'), button = document.getElementById('click-target');
            pad.style.cssText = button.style.cssText = 'position:fixed;top:100px;left:700px;width:200px;height:200px;z-index:10';
            button.style.left = '920px';
            window.lastMove = '';
            addEventListener('mousemove', e => window.lastMove = `${e.clientX},${e.clientY}`, true);
            window.trace = [];
            for (const type of ['gotpointercapture', 'lostpointercapture', 'pointerup', 'click'])
                document.addEventListener(type, e => trace.push(type + ':' + e.target.id), true);
            """).WaitAsync(deadline.Token);
        Send(0x0200, 940);
        await WaitForAsync("lastMove === '940,200'");
        Checks.Add("MouseReachesPageAtScenePosition");

        Send(0x0201, 750, true);
        Send(0x0200, 800, true);
        await WaitForAsync("trace.includes('gotpointercapture:drag-pad')");
        surface.CancelGesture();
        await WaitForAsync("trace.includes('lostpointercapture:drag-pad')");
        Send(0x0202, 800);
        Send(0x0200, 1000);
        Send(0x0201, 1000, true);
        Send(0x0202, 1000);
        await WaitForAsync("trace.includes('click:click-target')");
        Check.Equal("\"gotpointercapture:drag-pad,lostpointercapture:drag-pad,pointerup:click-target,click:click-target\"",
            await page.ExecuteScriptAsync("trace.join()").WaitAsync(deadline.Token), "A cancelled drag clicked something or disturbed the next click");
        Check.Equal(ProjectionState.Active, _session!.Status.State, "A cancelled drag stopped the page");
        Checks.Add("CancelledDragThenOneClick");
    }

    private async Task CheckContentPolicyAsync(PerDisplaySurface surface)
    {
        var page = surface.Controller!.CoreWebView2;
        Check.True(!page.Settings.AreDefaultContextMenusEnabled && !page.Settings.AreBrowserAcceleratorKeysEnabled &&
            !page.Settings.IsWebMessageEnabled && !surface.Controller.AllowExternalDrop, "Browser menus, shortcuts, host access or file drops are enabled");
        await page.ExecuteScriptAsync("window.open('about:blank'); true").WaitAsync(TimeSpan.FromSeconds(5));
        await Check.UntilAsync(() => _notices.Contains("PopupBlocked"), "No notice for a blocked pop-up");
        Check.Equal(ProjectionState.Active, _session!.Status.State, "A blocked pop-up stopped the page");
        Checks.Add("MenusDropsAndPopupsUnavailable");
    }

    private async Task CheckLockAsync(PerDisplaySurface surface)
    {
        var background = surface.Layers!.BackgroundHandle;
        var browser = surface.BrowserProcessId!.Value;
        var size = surface.Controller!.Bounds.Size;
        _session!.ChangeEnvironment("SessionLocked", Unlocked with { Unlocked = false }, PolicyChecks.ThreeDisplays, true);
        Check.True(_session.Status is { State: ProjectionState.Suspended, ResumeOnUnlock: true }, "Locking did not keep the page");
        Check.True(!NativeMethods.IsWindowVisible(surface.Handle) && !NativeMethods.IsWindowVisible(background), "A locked layer stayed visible");
        await Check.UntilAsync(() => RendererInputWindow.ReadVisible(browser).All(window => window.Bounds.Size != size),
            "The renderer's input window stayed visible while locked");
        _session.ChangeEnvironment("SessionUnlocked", Unlocked, PolicyChecks.ThreeDisplays, true);
        Check.Equal(ProjectionState.Active, _session.Status.State, $"Unlock ({_session.Status.Failure?.Code})");
        Check.True(_surfaces.Count == 1 && surface.BrowserProcessId == browser, "Unlocking reloaded the page");
        Check.True(NativeMethods.IsWindowVisible(surface.Handle) && NativeMethods.IsWindowVisible(background), "A layer is hidden after unlock");
        await Check.UntilAsync(() => RendererInputWindow.ReadVisible(browser).Any(window => window.Bounds.Size == size && !window.OnDisplay),
            "The renderer's input window did not return");
        surface.VerifyRuntimeWindowsOffDisplay();
        Checks.Add("UnlockRestoresSamePage");
    }

    private async Task CheckStopAsync(PerDisplaySurface surface)
    {
        var busy = surface.Controller!.CoreWebView2.ExecuteScriptAsync("const until = performance.now() + 2000; while (performance.now() < until) {}");
        await Task.Delay(100);
        var watch = Stopwatch.StartNew();
        _session!.Suspend("UserPause");
        _stopMilliseconds = watch.ElapsedMilliseconds;
        Check.Equal(ProjectionState.Suspended, _session.Status.State, "Stopped state");
        Check.True(!_windows.Any(NativeMethods.IsWindow), "Stopping kept a layer window");
        Check.True(_stopMilliseconds < 1500, "Stopping waited for the busy page");
        try { await busy.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or OperationCanceledException) { }
        Checks.Add("StopClosesBusyPage");
    }

    private static void Destroy(IntPtr window) => Check.True(TestNatives.DestroyWindow(window), "Could not destroy a layer window");

    private async Task CheckWindowLossAsync(string check, Action<PerDisplaySurface> lose, bool locked = false)
    {
        var surface = await StartAsync();
        if (locked)
        {
            _session!.ChangeEnvironment("SessionLocked", Unlocked with { Unlocked = false }, PolicyChecks.ThreeDisplays, true);
            Check.True(_session.Status.ResumeOnUnlock, "Locking did not keep the page");
        }
        lose(surface);
        await Check.UntilAsync(() => _session!.Status.State == ProjectionState.Degraded, "Losing a layer did not stop the page");
        Check.Equal("SurfaceWindowLost", _session!.Status.Failure?.Code, "Reason after losing a layer");
        Check.True(!_session.Status.ResumeOnUnlock && surface.IsDisposed && !_windows.Any(NativeMethods.IsWindow),
            "The other layer or an unlock request survived");
        Checks.Add(check);
    }

    private async Task CheckCancelledStartAsync()
    {
        var pending = _session!.StartAsync(PolicyChecks.MixedRequest(Foreground), Unlocked, PolicyChecks.ThreeDisplays, true);
        _session.Suspend("UserPause");
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Check.True(_session.Status.State == ProjectionState.Suspended && !_surfaces[^1].Visible, "A cancelled start became active");
        Checks.Add("CancelledStartStaysStopped");
    }

    protected override async Task CleanUpAsync()
    {
        _session?.Dispose();
        foreach (var surface in _surfaces)
        {
            try { await surface.Initialization.WaitAsync(TimeSpan.FromSeconds(25)); }
            catch (OperationCanceledException) { }
            surface.Dispose();
            await surface.Disposal.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForBrowserExitAsync(surface.BrowserProcessId);
        }
        if (_queue is not null) await _queue.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PtInRegion(IntPtr region, int x, int y);
}
