using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection.Checks;

internal sealed class ExplorerSmoke() : Smoke("explorer")
{
    private ProjectionSession? _session;
    private readonly List<string> _transitions = [];
    private static readonly SessionSnapshot Unlocked = new(1, SessionKind.Local, true, true);
    protected override object Details => new { placement = Placement.Mixed, transitions = _transitions };

    protected override async Task RunAsync()
    {
        var child = Directory.CreateDirectory(Path.Combine(Profile, "Child")).FullName;
        File.WriteAllText(Path.Combine(child, "Nested.txt"), "Test");
        File.WriteAllText(Path.Combine(Profile, "Sample.txt"), "Test");
        var content = ContentSource.Create(Profile, ContentPreset.FileExplorer);
        var request = ProjectionRequest.Desktop([("left", DisplayMode.Background), ("primary", DisplayMode.Interactive),
            ("right", DisplayMode.Off)]) with
        { AttachmentApproved = true, Preset = ContentPreset.FileExplorer };
        var session = _session = new ProjectionSession(plan => new ExplorerSurface(plan, content.Uri.LocalPath));
        session.Changed += status => _transitions.Add($"{status.State}:{status.Reason}");
        await session.StartAsync(request, Unlocked, PolicyChecks.ThreeDisplays, true);
        if (session.Status.Failure is { } failure) throw new SurfaceException(failure);
        Check.Equal(ProjectionState.Active, session.Status.State, "Folder activation");
        var views = Application.OpenForms.OfType<ExplorerWindow>().ToArray();
        Check.Equal(2, views.Length, "Only selected displays should contain Explorer views");
        var desktop = NativeMethods.GetShellWindow();
        var icons = TestNatives.Child(desktop, "SHELLDLL_DefView");
        var order = TestNatives.Children(desktop);
        var handles = new List<IntPtr>();
        foreach (var window in views)
        {
            var interactive = window.Enabled;
            var expected = PolicyChecks.ThreeDisplays[interactive ? 0 : 1].WorkingArea;
            Check.True(NativeMethods.GetWindowRect(window.Handle, out var rect) && rect.ToRectangle() == expected,
                "The folder view does not fit its selected working area");
            Check.True(TestNatives.GetParent(window.Handle) == desktop && order.Contains(window.Handle) &&
                (order.IndexOf(window.Handle) < order.IndexOf(icons)) == interactive, "Incorrect layer or input owner");
            Check.Equal(!interactive, (TestNatives.Styles(window.Handle).ExtendedStyle & NativeMethods.WsExPassive) ==
                NativeMethods.WsExPassive, "Passive styles");
            Check.True(window.View!.GetWindow(out var view) == 0 && NativeMethods.IsWindowVisible(view) &&
                NativeMethods.GetWindowRect(view, out var viewBounds) && expected.Contains(viewBounds.ToRectangle()) &&
                viewBounds.Right > viewBounds.Left && viewBounds.Bottom > viewBounds.Top, "Native Shell view missing or outside its display");
            await Check.UntilAsync(() => HasItems(window, 2), "Native folder item count");
        }
        Check.True(views.Count(view => view.Enabled) == 1, "Expected one interactive folder view");
        Checks.Add("TwoNativeShellViewsEnumerateTheSelectedFolderOnOppositeLayers");
        var front = views.Single(window => window.Enabled);
        var back = views.Single(window => !window.Enabled);
        foreach (var window in views)
            await Check.UntilAsync(() => HasPaintedList(window), $"No painted folder rows on the {(window.Enabled ? "interactive" : "background")} display");
        Checks.Add("FolderRowsPaintOnBothLayers");
        front.Navigate(child);
        await Check.UntilAsync(() => HasItems(front, 1), "Navigation into a subfolder");
        Check.True(HasItems(back, 2), "Navigation also changed the background folder");
        Checks.Add("InteractiveViewNavigatesIndependently");
        const int appCommand = 0x0319;
        TestNatives.SendMessageW(front.Handle, appCommand, front.Handle, new IntPtr(1 << 16));
        await Check.UntilAsync(() => HasItems(front, 2), "Mouse Back did not return to the parent folder");
        TestNatives.SendMessageW(front.Handle, appCommand, front.Handle, new IntPtr(2 << 16));
        await Check.UntilAsync(() => HasItems(front, 1) && HasPaintedList(front), "Mouse Forward did not reopen the child folder");
        Check.Equal(0, front.View!.GetWindow(out var childView), "Folder view for Backspace");
        var list = TestNatives.Child(childView, "DirectUIHWND");
        Check.True(list != IntPtr.Zero, "Missing child folder list");
        SetFocus(list);
        Check.Equal(list, GetFocus(), "The test folder did not receive focus");
        var backspace = Message.Create(list, 0x0100, new IntPtr((int)Keys.Back), new IntPtr(1));
        Check.True(front.PreProcessMessage(ref backspace), "The focused Shell view did not handle Backspace");
        await Check.UntilAsync(() => HasItems(front, 2), "Backspace did not navigate the folder view");
        Checks.Add("MouseHistoryAndKeyboardReturnToParent");
        ((IExplorerBrowserEvents)front).OnNavigationFailed(IntPtr.Zero);
        await Task.Yield();
        Check.True(session.Status.State == ProjectionState.Active && HasItems(front, 2) && HasItems(back, 2),
            "A refused folder stopped the projection or changed a view");
        front.Navigate(child);
        await Check.UntilAsync(() => HasItems(front, 1), "Navigation after a refused folder");
        Checks.Add("FailedNavigationKeepsBothViewsUsable");
        foreach (var view in views)
        {
            Check.Equal(0, view.View!.GetWindow(out var childWindow), "Folder view window after navigation");
            handles.AddRange([view.Handle, childWindow]);
        }
        session.ChangeEnvironment("SessionLocked", Unlocked with { Unlocked = false }, PolicyChecks.ThreeDisplays, true);
        Check.True(session.Status.ResumeOnUnlock && views.All(window => !window.Visible && !window.Enabled),
            "Locking left an Explorer view visible or enabled");
        session.ChangeEnvironment("SessionUnlocked", Unlocked, PolicyChecks.ThreeDisplays, true);
        Check.True(session.Status.State == ProjectionState.Active && views.All(window => window.Visible) &&
            handles.All(NativeMethods.IsWindow) && front.Enabled && !back.Enabled && HasItems(front, 1) && HasItems(back, 2),
            "Unlock replaced a view, navigation state or input owner");
        Checks.Add("UnlockKeepsTheFolderViews");
        session.Suspend("UserPause");
        Check.True(!handles.Any(NativeMethods.IsWindow), "Stopping left a native folder window alive");
        Checks.Add("StopReleasesAllViews");
        foreach (var loseDesktop in new[] { false, true })
        {
            await session.StartAsync(request, Unlocked, PolicyChecks.ThreeDisplays, true);
            if (session.Status.Failure is { } restartFailure) throw new SurfaceException(restartFailure);
            var reopened = Application.OpenForms.OfType<ExplorerWindow>().ToArray();
            Check.Equal(2, reopened.Length, "Reopened windows");
            var hosts = reopened.Select(window => window.Handle).ToArray();
            if (loseDesktop) IsolatedDesktop.EndStandIn();
            else Check.True(TestNatives.DestroyWindow(hosts[0]), "Could not remove one reopened window");
            await Check.UntilAsync(() => session.Status.State != ProjectionState.Active, "Folder window loss");
            Check.Equal("SurfaceWindowLost", session.Status.Failure?.Code, "Reason for stopping the folder group");
            Check.True(reopened.All(window => window.IsDisposed) && !hosts.Any(NativeMethods.IsWindow),
                "The remaining folder projection survived a lost window");
            Checks.Add(loseDesktop ? "DesktopLossReleasesTheGroup" : "WindowLossReleasesTheGroup");
        }
        IsolatedDesktop.RestartStandIn();
        await session.StartAsync(request, Unlocked, PolicyChecks.ThreeDisplays, true);
        Check.Equal(ProjectionState.Active, session.Status.State, "Explicit folder restart after desktop loss");
        session.Dispose();
        Checks.Add("RestartsWithFreshViews");

        var settings = Path.ChangeExtension(Profile, ".dat");
        var secondary = Screen.AllScreens.FirstOrDefault(screen => !screen.Primary);
        using var controls = new PanelChecks.Controls(HostOptions.Parse(
            ["--preset", "FileExplorer", "--source", Profile, "--hotkey", "Ctrl+Alt+Shift+J"]), settings);
        if (secondary is not null) controls.Mode(secondary).SelectedItem = DisplayMode.Background;
        controls.Consent.Checked = true;
        await Check.UntilAsync(() => controls.Start.Enabled, "File Explorer controls not ready");
        controls.Start.PerformClick();
        await Check.UntilAsync(() => controls.Shows("Active · File Explorer"), "File Explorer did not start from the panel");
        var active = Application.OpenForms.OfType<ExplorerWindow>().Single(view => view.Enabled);
        await Check.UntilAsync(() => HasItems(active, 2), "Controls selected the wrong folder");
        await Check.UntilAsync(() => HasPaintedList(active), "The panel started a folder without a painted file list");
        controls.Panel.WindowState = FormWindowState.Minimized;
        Check.True(!controls.Panel.Visible && !controls.TrayAction("Start last projection").Enabled &&
            controls.TrayAction("Stop").Enabled && active.Visible && HasItems(active, 2), "Minimizing interrupted the projection");
        controls.TrayAction("Open controls").PerformClick();
        controls.Stop.PerformClick();
        Check.True(active.IsDisposed && !controls.Panel.IsDisposed && controls.Start.Enabled, "Stop did not return to the panel");
        Checks.Add("ControlsStartAndStopNativeView");
        controls.Folder.Text = child;
        controls.Panel.Close();

        using var reopenedPanel = new PanelChecks.Controls(HostOptions.Parse([]), settings, restoreLast: true);
        await Check.UntilAsync(() => reopenedPanel.Panel.Tray.Visible, "Tray unavailable after reopening");
        Check.True(reopenedPanel.Folder.Text == Profile && !reopenedPanel.Consent.Checked && !reopenedPanel.Stop.Enabled &&
            reopenedPanel.Shows("Registered: Ctrl+Alt+Shift+J") && reopenedPanel.Mode(Screen.PrimaryScreen!).SelectedItem is DisplayMode.Interactive &&
            (secondary is null || reopenedPanel.Mode(secondary).SelectedItem is DisplayMode.Background),
            "Reopening lost the successful selection, kept an edit, or started without a user action");
        var command = reopenedPanel.TrayAction("Start last projection");
        Check.True(command.Text!.Contains("File Explorer") && command.Text.Contains("interactive") &&
            (secondary is null || command.Text.Contains("background")) && !command.Text.Contains(Profile), "Unclear or private tray label");
        reopenedPanel.Folder.Text = child;
        reopenedPanel.Panel.WindowState = FormWindowState.Minimized;
        command.PerformClick();
        Check.True(reopenedPanel.Panel.Visible && !reopenedPanel.Consent.Checked && !reopenedPanel.Stop.Enabled &&
            reopenedPanel.Folder.Text == child, "Tray approved an edited selection or replaced it silently");
        reopenedPanel.Folder.Text = Profile;
        reopenedPanel.Panel.WindowState = FormWindowState.Minimized;
        command.PerformClick();
        await Check.UntilAsync(() => reopenedPanel.Shows("Active · File Explorer"), "Tray did not start the saved projection");
        var restartedViews = Application.OpenForms.OfType<ExplorerWindow>().ToArray();
        Check.Equal(secondary is null ? 1 : 2, restartedViews.Length, "Number of restored displays");
        var restarted = restartedViews.Single(view => view.Enabled);
        await Check.UntilAsync(() => HasItems(restarted, 2), "Tray opened the wrong folder");
        var tray = reopenedPanel.Panel.Tray;
        Check.True(!reopenedPanel.Panel.Visible && tray.Text.Contains("Active") && !tray.Text.Contains(Profile),
            "Tray start unexpectedly opened the controls or reported the wrong state");
        reopenedPanel.TrayAction("Stop").PerformClick();
        Check.True(restarted.IsDisposed && !reopenedPanel.Panel.Visible && command.Enabled &&
            tray.BalloonTipTitle == "Controls minimized" && tray.Text.Contains("Stopped"),
            "Tray Stop did not release the projection or offer a restart");
        command.PerformClick();
        await Check.UntilAsync(() => reopenedPanel.Stop.Enabled && !command.Enabled && reopenedPanel.Shows("Active · File Explorer"), "Second tray start");
        Check.True(TestNatives.DestroyWindow(Application.OpenForms.OfType<ExplorerWindow>().First().Handle), "Destroying a projected view");
        await Check.UntilAsync(() => tray.BalloonTipTitle == "Projection stopped", "No tray notice after unexpected window loss");
        Check.True(!tray.BalloonTipText.Contains(Profile), "Tray notice disclosed the folder");
        reopenedPanel.TrayAction("Exit").PerformClick();
        Check.True(reopenedPanel.Panel.IsDisposed, "Exiting from the tray kept the hidden panel alive");
        Checks.Add("TrayKeepsTheProjectionAndRestartsTheLastSuccessAfterReopening");

        using var explicitPanel = new PanelChecks.Controls(HostOptions.Parse(
            ["--preset", "GoogleEarth", "--hotkey", "Ctrl+Alt+Shift+J"]), settings);
        await Check.UntilAsync(() => explicitPanel.Panel.Tray.Visible, "Tray not ready");
        Check.True(explicitPanel.Preset.SelectedItem is ContentPreset.GoogleEarth, "Saved settings overrode explicit options");
        explicitPanel.Panel.Close();
        Directory.Move(Profile, Profile + "-moved");
        using var missing = new PanelChecks.Controls(HostOptions.Parse([]), settings, restoreLast: true);
        await Check.UntilAsync(() => missing.Panel.Tray.Visible, "Tray unavailable for missing folder");
        missing.Panel.WindowState = FormWindowState.Minimized;
        missing.TrayAction("Start last projection").PerformClick();
        Check.True(missing.Panel.Visible && !missing.Consent.Checked && missing.Shows("existing folder") &&
            !Application.OpenForms.OfType<ExplorerWindow>().Any(), "Tray did not explain the missing folder");
        Checks.Add("MissingFolderReopensControlsWithoutApprovingAnotherProjection");
    }

    private static bool HasItems(ExplorerWindow window, int expected) =>
        window.View is IFolderView files && files.ItemCount(2, out var count) == 0 && count == expected;

    private static bool HasPaintedList(ExplorerWindow window) =>
        window.View is not null && window.View.GetWindow(out var view) == 0 &&
        TestNatives.HasPaintedText(TestNatives.Child(view, "DirectUIHWND"), new(4, 32, 216, 108));

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    protected override Task CleanUpAsync()
    {
        _session?.Dispose();
        return Task.CompletedTask;
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        [PreserveSig] int GetFolder(in Guid id, out IntPtr folder);
        [PreserveSig] int Item(int index, out IntPtr item);
        [PreserveSig] int ItemCount(uint flags, out int count);
    }
}

internal sealed class TaskManagerSmoke(bool native) : Smoke(native ? "task-manager-native" : "task-manager")
{
    private ProjectionSession? _session;
    protected override object Details => new { native, placement = Placement.Mixed };

    protected override async Task RunAsync()
    {
        var unlocked = native ? SessionProbe.Read() : new SessionSnapshot(1, SessionKind.Local, true, true, Elevated: true);
        Check.True(unlocked.Elevated && unlocked.CanInteract && unlocked.Kind == SessionKind.Local,
            "The native check needs an unlocked local administrator session.");
        var displays = native ? ControlPanel.ReadDisplays() : PolicyChecks.ThreeDisplays;
        Check.True(displays.Count >= 2, "This check needs two displays.");
        var request = ProjectionRequest.Desktop([(displays[0].Id, DisplayMode.Interactive), (displays[1].Id, DisplayMode.Background)]) with
        { AttachmentApproved = true, Preset = ContentPreset.TaskManager };
        static string Saved(int left, int page) =>
            $$"""{"FullPosition":{"Left":{{left}},"Top":134,"Right":1676,"Bottom":724},"CurrentView":{{page}}}""";
        var settings = native ? TaskManagerSurface.Settings : Path.Combine(Directory.CreateDirectory(Profile).FullName, "settings.json");
        if (!native) File.WriteAllText(settings, Saved(left: 896, page: 1));
        var position = TaskManagerSurface.SavedPosition(File.ReadAllText(settings)).Value;
        var session = _session = new ProjectionSession(plan => native
            ? new TaskManagerSurface(plan) : new TaskManagerSurface(plan, () => Fixture(), settings));
        await session.StartAsync(request, unlocked, displays, true);
        if (session.Status.Failure is { } failure) throw new SurfaceException(failure);
        var views = Application.OpenForms.OfType<TaskManagerWindow>().ToArray();
        Check.Equal(2, views.Length, "Task Manager target count");
        var children = views.Select(view => TestNatives.Child(view.Handle, "TaskManagerWindow")).ToArray();
        var ids = new HashSet<uint>();
        var desktop = NativeMethods.GetShellWindow();
        var order = TestNatives.Children(desktop);
        var icons = order.IndexOf(TestNatives.Child(desktop, "SHELLDLL_DefView"));
        bool Fits(IntPtr child, TaskManagerWindow view) => NativeMethods.GetWindowRect(child, out var bounds) &&
            bounds.ToRectangle() == view.RectangleToScreen(view.ClientRectangle);
        foreach (var (view, child) in views.Zip(children))
        {
            Check.True(NativeMethods.GetWindowThreadProcessId(child, out var pid) != 0 && pid != Environment.ProcessId && ids.Add(pid),
                "Expected an independent process on each display");
            Check.True(TestNatives.GetParent(view.Handle) == desktop && (order.IndexOf(view.Handle) < icons) == view.Enabled &&
                view.RectangleToScreen(view.ClientRectangle) == displays[view.Enabled ? 0 : 1].WorkingArea, "Wrong layer or working area");
            await Check.UntilAsync(() => NativeMethods.IsWindowVisible(child) && Fits(child, view), "Embedded Task Manager bounds");
            if (!native)
            {
                var label = TestNatives.Children(child).Single();
                Check.True(NativeMethods.GetWindowRect(label, out var text) && view.RectangleToScreen(view.ClientRectangle).Contains(text.ToRectangle()),
                    $"The embedded label is outside the view: {text.ToRectangle()}");
                await Check.UntilAsync(() => TestNatives.HasPaintedText(label, new(0, 0, 150, 30)),
                    $"The embedded test control did not paint at {text.ToRectangle()}");
            }
        }
        Checks.Add("SeparateWindowsOnOppositeLayers");
        var front = Array.FindIndex(views, view => view.Enabled);
        Check.True(NativeMethods.SetWindowPos(children[front], IntPtr.Zero, 20, 30, 0, 0, 0x15), "Moving the child failed");
        await Check.UntilAsync(() => Fits(children[front], views[front]), "The child did not return after being moved");
        NativeMethods.ShowWindow(children[front], 0);
        await Check.UntilAsync(() => NativeMethods.IsWindowVisible(children[front]), "The hidden window was not restored");
        session.ChangeEnvironment("SessionLocked", unlocked with { Unlocked = false }, displays, true);
        Check.True(session.Status.ResumeOnUnlock && children.All(child => !NativeMethods.IsWindowVisible(child)), "Lock left a window visible");
        session.ChangeEnvironment("SessionUnlocked", unlocked, displays, true);
        Check.True(session.Status.State == ProjectionState.Active && children.All(NativeMethods.IsWindowVisible) &&
            views.Count(view => view.Enabled) == 1, "Unlock replaced the windows or changed input ownership");
        Checks.Add("MoveAndUnlockRetainBothWindows");
        if (!native) File.WriteAllText(settings, Saved(left: 0, page: 2)); // Task Manager does this while it fills a display.
        session.Suspend("UserPause");
        await Check.UntilAsync(() => ids.All(Exited) && !children.Any(NativeMethods.IsWindow), "Stop left a process or window behind");
        Checks.Add("StopReleasesBothProcesses");
        Check.True(TaskManagerSurface.SavedPosition(File.ReadAllText(settings)).Value == position &&
            (native || File.ReadAllText(settings) == Saved(left: 896, page: 2)), "Stop did not restore only the saved window position");
        Checks.Add("StopRestoresOnlyTheSavedWindowPosition");
        if (native) return;

        await session.StartAsync(new(Placement.Preview, DisplayLayout.SelectedDisplay, null, null, false, Preset: ContentPreset.TaskManager),
            unlocked, displays, true);
        var preview = Application.OpenForms.OfType<TaskManagerWindow>().Single();
        var embedded = TestNatives.Child(preview.Handle, "TaskManagerWindow");
        Check.True(NativeMethods.SendMessageTimeoutW(embedded, 0x0010, IntPtr.Zero, IntPtr.Zero, 2, 1000, out _) != IntPtr.Zero,
            "The test Task Manager did not close");
        await Check.UntilAsync(() => session.Status.Reason == "SurfaceClosed" && preview.IsDisposed, "Closing Task Manager left its host open");
        Checks.Add("ClosingTheChildClosesThePreview");

        using var startup = new ProjectionSession(plan => new TaskManagerSurface(plan, () => Fixture(" exit"), settings));
        await startup.StartAsync(request, unlocked, displays, true).WaitAsync(TimeSpan.FromSeconds(5));
        Check.Equal("TaskManagerExited", startup.Status.Failure?.Code, "Early exit while waiting for the first window");
        Checks.Add("EarlyExitDoesNotWaitForTimeout");
    }

    private static Process Fixture(string arguments = "") => Process.Start(
        new ProcessStartInfo(Environment.ProcessPath!, "--process-fixture" + arguments) { CreateNoWindow = true })
        ?? throw new CheckException("Could not start a test window");

    private static bool Exited(uint id)
    {
        try { using var process = Process.GetProcessById((int)id); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }

    protected override Task CleanUpAsync()
    {
        _session?.Dispose();
        return Task.CompletedTask;
    }
}

internal sealed class EarthSmoke(bool mixed) : Smoke(mixed ? "earth-mixed" : "earth")
{
    private ProjectionSession? _session;
    private ProjectionWindow? _surface;
    private global::Windows.System.DispatcherQueueController? _queue;
    private JsonElement? _scene;
    private int _colors;
    private double? _zoomRatio;
    protected override object Details => new
    {
        scene = _scene,
        webViewRuntime = _surface?.RuntimeVersion,
        colors = _colors,
        zoomRatio = _zoomRatio,
    };

    protected override async Task RunAsync()
    {
        var displays = ControlPanel.ReadDisplays();
        var display = displays.Single(area => area.Primary);
        var other = displays.FirstOrDefault(area => !area.Primary);
        if (mixed && other is null) throw new CheckException("The mixed Earth check needs two connected displays.");
        var options = HostOptions.Parse(mixed
            ? ["--preset", "GoogleEarth", "--placement", "Mixed", "--monitor", $"{display.Id},{other!.Id}", "--foreground-monitors", other.Id]
            : ["--preset", "GoogleEarth", "--monitor", display.Id]);
        var source = ContentSource.Create(options.Source, options.Preset);
        if (mixed) _queue = CompositionInterop.CreateQueue();
        var session = _session = new ProjectionSession(plan => _surface = mixed
            ? new PerDisplaySurface(plan, source, Profile) : new ProjectionSurface(plan, source, Profile));
        await session.StartAsync(options.Request(true), new(1, SessionKind.Local, true, true), displays, true);
        if (session.Status.Failure is { } failure) throw new SurfaceException(failure);
        var surface = _surface!;
        var bounds = session.Status.Plan!.Bounds;
        if (!mixed) Check.Equal(display.WorkingArea, bounds, "Earth did not use the primary working area");
        else if (display.WorkingArea.Top == other!.WorkingArea.Top && display.WorkingArea.Bottom == other.WorkingArea.Bottom)
            Check.Equal(Rectangle.Union(display.WorkingArea, other.WorkingArea), bounds, "Earth did not use the aligned working areas");
        foreach (var target in session.Status.Plan.Displays)
            Check.True(target.WorkingArea.Contains(session.Status.Plan.Coverage(target)), "Earth covers a taskbar");
        var web = surface is PerDisplaySurface layers ? layers.Controller!.CoreWebView2 : ((ProjectionSurface)surface).WebView;
        Check.True(NativeMethods.GetWindowRect(surface.Handle, out var rect) && rect.ToRectangle() == bounds &&
            TestNatives.GetParent(surface.Handle) == NativeMethods.GetShellWindow(), "Earth does not cover the selected desktop");
        Checks.Add("WorkingAreaOnStandInDesktop");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            if (session.Status.Failure is { } failed) throw new SurfaceException(failed);
            var json = await web.ExecuteScriptAsync("""
                (() => {
                    const root = document.querySelector('earth-app')?.shadowRoot ?? document;
                    const canvas = [...root.querySelectorAll('canvas'), ...document.querySelectorAll('canvas')]
                        .find(c => c.width > 0 && c.height > 0 && c.clientWidth >= innerWidth / 2 && c.clientHeight >= innerHeight / 2);
                    return { sameOrigin: location.origin === 'https://earth.google.com',
                        ready: document.readyState === 'complete',
                        width: Math.round(innerWidth * devicePixelRatio), height: Math.round(innerHeight * devicePixelRatio),
                        canvasWidth: canvas?.width ?? 0, canvasHeight: canvas?.height ?? 0 };
                })()
                """).WaitAsync(deadline.Token);
            _scene = JsonSerializer.Deserialize<JsonElement>(json);
            if (_scene is { ValueKind: JsonValueKind.Object } state && state.GetProperty("ready").GetBoolean() &&
                state.GetProperty("canvasWidth").GetInt32() > 0)
            {
                Check.True(state.GetProperty("sameOrigin").GetBoolean(), "Google Earth left the selected origin");
                Check.True(Math.Abs(state.GetProperty("width").GetInt32() - bounds.Width) <= 2 &&
                    Math.Abs(state.GetProperty("height").GetInt32() - bounds.Height) <= 2, "Earth viewport size");
                break;
            }
            await Task.Delay(250, deadline.Token);
        }
        Checks.Add("EarthPageHasLargeCanvasInFullSizeViewport");
        do
        {
            _colors = await SampleColorsAsync(web, deadline.Token);
            if (_colors < 40) await Task.Delay(500, deadline.Token);
        } while (_colors < 40);
        Checks.Add("RenderedNonuniformScene");
        if (surface is not PerDisplaySurface shared) return;

        shared.Layers!.Verify();
        var area = PerDisplayLayout.Create(session.Status.Plan!).Layout!.Foreground.Single();
        var point = new Point(Math.Clamp(bounds.Width / 2, area.Left + 20, area.Right - 20),
            Math.Clamp(bounds.Height / 2, area.Top + 20, area.Bottom - 20));
        double initialDistance = 0;
        await Check.UntilAsync(() => (initialDistance = CameraDistance(web) ?? 0) > 0, "Initial Earth camera");
        shared.Controller!.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        // A fresh Earth profile may show a feature announcement over the globe.
        // Send Escape only to the isolated test renderer, never to the desktop.
        foreach (var type in new[] { "keyDown", "keyUp" })
            await web.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                JsonSerializer.Serialize(new { type, key = "Escape", code = "Escape", windowsVirtualKeyCode = 27 })).WaitAsync(deadline.Token);
        shared.ForwardMouse(new(CoreWebView2MouseEventKind.Move, 0, 0, point, 0, false, false));
        // Earth rotates even without input. Compare camera distance, not differences between frames.
        shared.ForwardMouse(new(CoreWebView2MouseEventKind.Wheel, 0, 360, point, 0, false, false));
        await Check.UntilAsync(() => (_zoomRatio = CameraDistance(web) / initialDistance) is > 0 and < 0.98, "Zooming in on Earth");
        shared.Layers.Verify();
        Checks.Add("SharedSceneZoomsFromInteractiveDisplay");
    }

    private static double? CameraDistance(CoreWebView2 web)
    {
        var camera = new Uri(web.Source).AbsolutePath.Split('/').FirstOrDefault(part => part.StartsWith('@'));
        var distance = camera?.Split(',').FirstOrDefault(field => field.EndsWith('d'));
        return distance is not null && double.TryParse(distance.AsSpan(0, distance.Length - 1),
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    // Sample only the test WebView, never the desktop. Keep no frame or page content in the report.
    private static async Task<int> SampleColorsAsync(CoreWebView2 web, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream).WaitAsync(cancellationToken);
        stream.Position = 0;
        using var frame = new Bitmap(stream);
        var step = Math.Min(frame.Width, frame.Height) / 48;
        return (from row in Enumerable.Range(-16, 32)
                from col in Enumerable.Range(-16, 32)
                let color = frame.GetPixel(frame.Width / 2 + col * step, frame.Height / 2 + row * step)
                select (color.R / 16, color.G / 16, color.B / 16)).Distinct().Count();
    }

    protected override async Task CleanUpAsync()
    {
        _session?.Dispose();
        if (_surface is PerDisplaySurface shared)
        {
            await shared.Disposal.WaitAsync(TimeSpan.FromSeconds(25));
            await WaitForBrowserExitAsync(shared.BrowserProcessId);
        }
        else if (_surface is ProjectionSurface single) await WaitForBrowserExitAsync(single.BrowserProcessId);
        if (_queue is not null) await _queue.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
