using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace DesktopProjection.Checks;

// Shows InputLab in a preview window, or attached above or behind the icons, and checks the window, the page and the stop.
internal sealed class RendererSmoke(Placement placement, DisplayLayout layout)
    : Smoke($"renderer-{placement}{(layout == DisplayLayout.SpanDisplays ? "-SpanDisplays" : "")}")
{
    private ProjectionSession? _session;
    private ProjectionSurface? _surface;
    private long _stopMilliseconds = -1;
    private bool Span => layout == DisplayLayout.SpanDisplays;
    protected override object Details => new { webViewRuntime = _surface?.RuntimeVersion, stopMilliseconds = _stopMilliseconds };

    protected override async Task RunAsync()
    {
        var desktop = NativeMethods.GetShellWindow();
        var desktopStyles = TestNatives.Styles(desktop);
        _session = new ProjectionSession(plan =>
        {
            _surface = new ProjectionSurface(plan, InputLab.Source, Profile);
            Check.True(!NativeMethods.IsWindowVisible(_surface.Handle), "The window became visible during handle creation");
            Check.Equal(new IntPtr(Span ? 1 : 0), TestNatives.GetPropW(_surface.Handle, NativeMethods.NonRudeProperty),
                "Fullscreen-detection policy before showing");
            return _surface;
        });
        DisplayArea[] displays = Span
            ? [new("left", true, new(-640, -240, 640, 480), new(-640, -240, 640, 440), 96),
               new("right", false, new(0, 0, 640, 480), new(0, 0, 640, 440), 144)]
            : [new("test", true, new(0, 0, 1280, 900), new(0, 0, 1280, 860), 96)];
        await _session.StartAsync(new(placement, layout, null, null, AttachmentApproved: placement != Placement.Preview),
            new(0, SessionKind.Local, true, true), displays, true);
        if (_session.Status.Failure is { } failure) throw new SurfaceException(failure);
        var surface = _surface!;
        var window = surface.Handle;
        CheckPlacement(window, desktop);
        if (Span) await CheckSpanAsync(surface);
        await CheckPageAsync(surface);
        if (placement == Placement.Preview) CheckMinimize(window);
        await CheckStopAsync(surface, window);
        Check.True(NativeMethods.GetShellWindow() == desktop && TestNatives.Styles(desktop) == desktopStyles &&
            !TestNatives.Children(desktop).Contains(window), "The desktop window was changed or kept the page");
        Checks.Add("DesktopUnchangedAfterStop");
    }

    private void CheckPlacement(IntPtr window, IntPtr desktop)
    {
        var presentation = _session!.Status.Presentation!;
        var (style, extendedStyle) = TestNatives.Styles(window);
        Check.Equal(PresentationState.Visible, presentation.State, "Reported window state");
        Check.True(NativeMethods.IsWindowVisible(window) && (extendedStyle & 8) == 0, "The page is hidden or topmost");
        Check.True(NativeMethods.GetWindowRect(window, out var bounds), "Window bounds are unavailable");
        Check.Equal(_session.Status.Plan!.Bounds, bounds.ToRectangle(), "Window bounds");
        if (placement == Placement.Preview)
        {
            Check.True(TestNatives.GetParent(window) == IntPtr.Zero && presentation.ParentWindow == 0, "The preview was attached");
            Check.True((extendedStyle & NativeMethods.WsExToolWindow) == 0 && (style & 0x00C00000) == 0x00C00000,
                "The preview has no title bar or taskbar button");
            Checks.Add("RegularPreviewWindow");
            return;
        }
        var icons = TestNatives.Child(desktop, "SHELLDLL_DefView");
        var order = TestNatives.Children(desktop);
        Check.True(TestNatives.GetParent(window) == desktop && presentation.ParentWindow == desktop.ToInt64(), "The page is not attached to the desktop");
        Check.True((extendedStyle & NativeMethods.WsExToolWindow) != 0, "The attached page has a taskbar button");
        if (placement == Placement.AboveIcons)
        {
            Check.True(order.IndexOf(window) < order.IndexOf(icons) && (style & 0x08000000) == 0, "The page is not above the icons or is disabled");
            Checks.Add("AttachedAboveIconsWithInput");
            return;
        }
        var wallpaper = TestNatives.Child(desktop, "WorkerW");
        Check.True(wallpaper != IntPtr.Zero && presentation.IconWindow == icons.ToInt64() && presentation.WallpaperWindow == wallpaper.ToInt64(),
            "The wallpaper window was not prepared or reported");
        Check.True(order.IndexOf(icons) < order.IndexOf(window) && order.IndexOf(window) < order.IndexOf(wallpaper),
            "The page is not between the icons and the wallpaper");
        Check.True((style & 0x08000000) != 0 && (extendedStyle & NativeMethods.WsExPassive) == NativeMethods.WsExPassive,
            "The page behind the icons can receive input");
        Checks.Add("AttachedBehindIconsWithoutInput");
    }

    private async Task CheckSpanAsync(ProjectionSurface surface)
    {
        var viewport = await surface.WebView.ExecuteScriptAsync("[innerWidth * devicePixelRatio, innerHeight * devicePixelRatio]")
            .WaitAsync(TimeSpan.FromSeconds(5));
        using var size = JsonDocument.Parse(viewport);
        Check.True(Math.Abs(size.RootElement[0].GetDouble() - 1280) <= 2 && Math.Abs(size.RootElement[1].GetDouble() - 680) <= 2,
            "The browser does not have one viewport across the displays");
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        try
        {
            Check.Equal(3, NativeMethods.GetWindowRgn(surface.Handle, region), "The window is not limited to the working areas");
            foreach (var point in new[] { new Point(10, 10), new Point(630, 430), new Point(650, 250), new Point(1270, 670) })
                Check.True(PtInRegion(region, point.X, point.Y), "A display working area was clipped out");
            foreach (var point in new[] { new Point(650, 10), new Point(10, 450), new Point(650, 690), new Point(10, 700) })
                Check.True(!PtInRegion(region, point.X, point.Y), "The window covers a taskbar strip or a gap between displays");
        }
        finally { NativeMethods.DeleteObject(region); }
        Checks.Add("OneViewportLimitedToWorkingAreas");
    }

    private async Task CheckPageAsync(ProjectionSurface surface)
    {
        var result = await surface.WebView.ExecuteScriptAsync("""
            (() => {
                document.getElementById("reset").click();
                document.getElementById("trial-case").value = "click-count";
                document.getElementById("trial-case").dispatchEvent(new Event("change"));
                document.getElementById("trial-expected").value = "1000";
                document.getElementById("trial-context-device").value = "Synthetic";
                document.getElementById("trial-start").click();
                for (let i = 0; i < 1000; i++) document.getElementById("click-target").click();
                const input = document.getElementById("text-input");
                input.value = "PRIVATE_SENTINEL";
                input.dispatchEvent(new KeyboardEvent("keydown", { key: "PRIVATE_SENTINEL", bubbles: true }));
                input.dispatchEvent(new InputEvent("input", { data: "PRIVATE_SENTINEL", bubbles: true }));
                input.dispatchEvent(new CompositionEvent("compositionupdate", { data: "PRIVATE_SENTINEL", bubbles: true }));
                document.getElementById("trial-finish").click();
                document.getElementById("trial-case").value = "ime-commit";
                document.getElementById("trial-case").dispatchEvent(new Event("change"));
                document.getElementById("trial-start").click();
                input.dispatchEvent(new CompositionEvent("compositionstart", { data: "", bubbles: true }));
                input.value = InputLabQualification.samples.ime;
                input.dispatchEvent(new CompositionEvent("compositionupdate", { data: input.value, bubbles: true }));
                input.dispatchEvent(new CompositionEvent("compositionend", { data: input.value, bubbles: true }));
                document.getElementById("trial-finish").click();
                document.getElementById("export").click();
                const serialized = document.getElementById("report").value;
                const report = JSON.parse(serialized);
                return {
                    inlineChoices: [...document.querySelectorAll("select")].every(item => item.size > 1 && item.value),
                    activations: report.buttonActivations,
                    history: report.recentEvents.length,
                    redacted: !serialized.includes("PRIVATE_SENTINEL") && !serialized.includes(InputLabQualification.samples.ime),
                    comparisons: report.qualification.trials.map(trial => trial.comparison).join(),
                    syntheticClicks: report.qualification.trials[0]?.eventEvidence.syntheticEvents,
                    trialError: document.getElementById("trial-error").textContent
                };
            })()
            """).WaitAsync(TimeSpan.FromSeconds(10));
        using (var data = JsonDocument.Parse(result))
        {
            var page = data.RootElement;
            Check.True(page.GetProperty("inlineChoices").GetBoolean(), "InputLab choices must be inline and initialized");
            Check.Equal(1000, page.GetProperty("activations").GetInt32(), "Counted activations");
            Check.Equal(200, page.GetProperty("history").GetInt32(), "Bounded history");
            Check.True(page.GetProperty("redacted").GetBoolean(), "Input text escaped into the report");
            Check.Equal("match,match", page.GetProperty("comparisons").GetString(), "Guided count and IME trials");
            Check.Equal(1000, page.GetProperty("syntheticClicks").GetInt32(), "A trial lost its synthetic provenance");
            Check.Equal("", page.GetProperty("trialError").GetString(), "InputLab reported an error");
        }
        var settings = surface.WebView.Settings;
        Check.True(!settings.AreHostObjectsAllowed && !settings.IsWebMessageEnabled, "The page can reach the host");
        Check.True(!surface.Controls.OfType<WebView2>().Single().AllowExternalDrop, "The page accepts dropped files");
        Checks.Add("InputLabRunsWithoutHostAccess");
    }

    private void CheckMinimize(IntPtr window)
    {
        NativeMethods.ShowWindow(window, 7);
        Check.Equal(PresentationState.Minimized, _session!.Status.Presentation!.State, "Minimized state");
        NativeMethods.ShowWindow(window, 4);
        Check.Equal(PresentationState.Visible, _session.Status.Presentation!.State, "Restored state");
        Checks.Add("MinimizeAndRestoreReported");
    }

    private async Task CheckStopAsync(ProjectionSurface surface, IntPtr window)
    {
        var busy = surface.WebView.ExecuteScriptAsync("const until = performance.now() + 2000; while (performance.now() < until) {}");
        await Task.Delay(100);
        var watch = Stopwatch.StartNew();
        _session!.Suspend("UserPause");
        _stopMilliseconds = watch.ElapsedMilliseconds;
        Check.Equal(ProjectionState.Suspended, _session.Status.State, "Stopped state");
        Check.True(surface.IsDisposed && !NativeMethods.IsWindow(window), "Stopping kept the page window");
        Check.True(_stopMilliseconds < 1500, "Stopping waited for the busy page");
        try { await busy.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or OperationCanceledException) { }
        Checks.Add("StopClosesBusyPage");
    }

    protected override async Task CleanUpAsync()
    {
        _session?.Dispose();
        _surface?.Dispose();
        await WaitForBrowserExitAsync(_surface?.BrowserProcessId);
    }

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PtInRegion(IntPtr region, int x, int y);
}
