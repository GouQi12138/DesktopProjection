using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection.Checks;

internal static class PolicyChecks
{
    private static readonly SessionSnapshot Local = new(1, SessionKind.Local, true, true);
    private static readonly DisplayArea[] Displays = [new("primary", true, new Rectangle(-1920, -100, 1920, 1040), new Rectangle(-1920, -100, 1920, 1040), 96)];
    private static readonly ProjectionRequest Request = new(Placement.Preview, DisplayLayout.SelectedDisplay, null, null, false);
    private static readonly ProjectionRequest Attached = Request with { Placement = Placement.AboveIcons, AttachmentApproved = true };
    // Primary below two secondaries with a negative virtual-screen origin.
    internal static readonly DisplayArea[] ThreeDisplays =
    [
        new("primary", true, new(0, 240, 640, 480), new(0, 240, 640, 440), 144),
        new("left", false, new(-640, -240, 640, 480), new(-640, -240, 640, 440), 96),
        new("right", false, new(0, -240, 640, 480), new(0, -240, 640, 440), 96),
    ];

    internal static ProjectionRequest MixedRequest(IReadOnlyList<string>? foreground) =>
        new(Placement.Mixed, DisplayLayout.SpanDisplays, null, null, true, foreground);

    public static async Task RunAsync()
    {
        var cases = new Dictionary<string, Func<Task>>
        {
            ["Options open a preview without a page by default"] = Sync(() =>
            {
                var options = HostOptions.Parse([]);
                Check.Equal(Placement.Preview, options.Placement, "Default placement");
                Check.Equal(DisplayLayout.SelectedDisplay, options.Layout, "Default display layout");
                Check.Equal("Ctrl+Alt+Shift+P", options.Hotkey.Label, "Default stop hotkey");
                Check.True(!options.Describe && !options.Help && options.Source is null, "Unexpected startup flags");
            }),
            ["Options reject numeric, duplicate, unknown, and missing values"] = Sync(() =>
            {
                Check.ConfigurationFailure(() => HostOptions.Parse(["--placement", "0"]), "InvalidPlacement");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--layout", "PRIVATE_VALUE"]), "InvalidLayout");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--help", "--help"]), "DuplicateOption");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--unknown"]), "UnknownOption");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--source"]), "MissingOptionValue");
            }),
            ["Options accept named placements and bounded regions"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--placement", "aboveicons", "--region", "0,10,320,240", "--describe"]);
                Check.Equal(Placement.AboveIcons, options.Placement, "Named placement");
                Check.Equal(new Region(0, 10, 320, 240), options.Region, "Parsed region");
                Check.True(options.Describe, "Describe was not parsed");
            }),
            ["Region parser rejects malformed and overflowing numbers"] = Sync(() =>
            {
                foreach (var value in new[] { "1,2,3", "-1,0,320,240", "0,0,319,240", "0,0,320,239", "0,0,2147483648,240", "0,0,NaN,240" })
                    Check.ConfigurationFailure(() => HostOptions.ParseRegion(value), "InvalidRegion");
            }),
            ["Each placement accepts only the display layouts it can show"] = Sync(() =>
            {
                Check.Equal(DisplayLayout.SpanDisplays, HostOptions.Parse(["--placement", "Mixed", "--foreground-monitors", "right"]).Layout, "Mixed layout");
                Check.Equal(DisplayLayout.SpanDisplays, HostOptions.Parse(["--placement", "BehindIcons", "--layout", "spandisplays"]).Layout, "Named layout");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--layout", "SpanDisplays"]), "LayoutUnavailable");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--placement", "Mixed", "--layout", "SelectedDisplay"]), "LayoutUnavailable");
                string[] spanned = ["--placement", "AboveIcons", "--layout", "SpanDisplays"];
                Check.ConfigurationFailure(() => HostOptions.Parse([.. spanned, "--monitor", "primary"]), "SpanSelectionConflict");
                Check.ConfigurationFailure(() => HostOptions.Parse([.. spanned, "--region", "0,0,640,480"]), "SpanSelectionConflict");
                Check.Equal("LayoutUnavailable", ProjectionPolicy.Evaluate(Request with { Layout = DisplayLayout.SpanDisplays },
                    Local, Displays, true).Failure!.Code, "Spanned preview");
                var span = Attached with { Layout = DisplayLayout.SpanDisplays };
                Check.Equal("SpanSelectionConflict", ProjectionPolicy.Evaluate(span with { DisplayId = "primary" }, Local, Displays, true).Failure!.Code, "Span monitor conflict");
                Check.Equal("SpanSelectionConflict", ProjectionPolicy.Evaluate(span with { Region = new(0, 0, 640, 480) }, Local, Displays, true).Failure!.Code, "Span region conflict");
            }),
            ["An irregular span retains gaps but excludes taskbars from the outer edges"] = Sync(() =>
            {
                DisplayArea[] displays =
                [
                    new("left", true, new(-640, -160, 640, 480), new(-640, -160, 640, 440), 96),
                    new("right", false, new(0, 0, 640, 480), new(0, 0, 640, 440), 144),
                ];
                var plan = ProjectionPolicy.Evaluate(Attached with { Layout = DisplayLayout.SpanDisplays }, Local, displays, true).Plan!;
                Check.Equal(new Rectangle(-640, -160, 1280, 600), plan.Bounds, "Shared working-area viewport");
                Check.True(plan.Displays.SequenceEqual(displays) && !ReferenceEquals(plan.Displays, displays), "Display snapshot lost or aliased");
                Check.True(plan is { DisplayId: null, Layout: DisplayLayout.SpanDisplays, Placement: Placement.AboveIcons, ForegroundDisplays: null },
                    "A span was mislabeled as one display or mixed placement");
            }),
            ["The shared page fits opposing taskbar edges before layout; native views keep their own work areas"] = Sync(() =>
            {
                DisplayArea[] row =
                [
                    new("left", true, new(-2560, 0, 2560, 1440), new(-2560, 0, 2560, 1392), 96),
                    new("right", false, new(0, 0, 2560, 1440), new(0, 60, 2560, 1380), 120),
                ];
                var request = MixedRequest(["right"]) with { Preset = ContentPreset.GoogleEarth };
                var plan = ProjectionPolicy.Evaluate(request, Local, row, true).Plan!;
                Check.Equal(new Rectangle(-2560, 60, 5120, 1332), plan.Bounds, "A toolbar would be under a taskbar");
                var layout = PerDisplayLayout.Create(plan).Layout!;
                Check.Equal(new Rectangle(2560, 0, 2560, 1332), layout.Foreground.Single(), "Interactive coordinates after top inset");
                Check.Equal(new Rectangle(0, 0, 2560, 1332), layout.Background.Single(), "Background coordinates after bottom inset");
                foreach (var preset in new[] { ContentPreset.FileExplorer, ContentPreset.TaskManager })
                {
                    var session = Local with { Elevated = preset == ContentPreset.TaskManager };
                    var native = ProjectionPolicy.Evaluate(request with { Preset = preset }, session, row, true).Plan!;
                    foreach (var display in row) Check.Equal(display.WorkingArea, native.Coverage(display), "Native view was unnecessarily cropped");
                }
                DisplayArea[] column =
                [
                    new("top", true, new(0, -900, 1600, 900), new(56, -900, 1544, 900), 96),
                    new("bottom", false, new(0, 0, 1600, 900), new(0, 0, 1560, 900), 96),
                ];
                var stacked = ProjectionPolicy.Evaluate(Attached with { Layout = DisplayLayout.SpanDisplays }, Local, column, true).Plan!;
                Check.Equal(new Rectangle(56, -900, 1504, 1800), stacked.Bounds, "Left and right insets for stacked displays");
            }),
            ["Span rejects invalid or overflowing geometry before rendering"] = Sync(() =>
            {
                var span = Attached with { Layout = DisplayLayout.SpanDisplays };
                Check.Equal("DisplayUnavailable", ProjectionPolicy.Evaluate(span, Local, [], true).Failure!.Code, "Empty span");
                foreach (var displays in new DisplayArea[][]
                {
                    [new("empty", true, new(0, 0, 640, 480), Rectangle.Empty, 96)],
                    [new("outside", true, new(0, 0, 640, 480), new(0, 0, 641, 440), 96)],
                    [new("overflow", true, new(int.MaxValue, 0, 640, 480), new(int.MaxValue, 0, 640, 440), 96)],
                    [new("left", true, new(int.MinValue, 0, 640, 480), new(int.MinValue, 0, 640, 440), 96),
                     new("right", false, new(0, 0, 640, 480), new(0, 0, 640, 440), 96)],
                })
                    Check.Equal("InvalidDisplayLayout", ProjectionPolicy.Evaluate(span, Local, displays, true).Failure!.Code, "Invalid span geometry");
            }),
            ["Selecting and starting report the requested placement and layout"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                session.Select(Placement.BehindIcons, DisplayLayout.SpanDisplays);
                Check.True(session.Status is { State: ProjectionState.Stopped, Placement: Placement.BehindIcons, Layout: DisplayLayout.SpanDisplays, Plan: null },
                    "Selecting a placement was not reported or started content");
                await session.StartAsync(Attached with { Placement = Placement.BehindIcons, Layout = DisplayLayout.SpanDisplays }, Local, Displays, true);
                Check.True(session.Status.Plan is { Placement: Placement.BehindIcons, Layout: DisplayLayout.SpanDisplays }, "Active plan");
                session.Suspend("DisplayOrSettingsChanged");
                Check.True(session.Status is { Layout: DisplayLayout.SpanDisplays, Plan: null }, "Display invalidation retained an old plan");
                var failure = new Failure("HotkeyUnavailable", "");
                session.Fail(failure);
                session.Select(Placement.Preview, DisplayLayout.SelectedDisplay);
                Check.Equal(failure, session.Status.Failure, "Choosing another placement hid the reported failure");
            },
            ["Hotkeys require unique Ctrl and Alt plus a letter"] = Sync(() =>
            {
                Check.Equal(0x4003u, Hotkey.Parse("alt+ctrl+p").Modifiers, "No-repeat modifiers");
                foreach (var value in new[] { "Ctrl+P", "Win+Alt+P", "Ctrl+Alt+F12", "Ctrl+Ctrl+Alt+P", "Ctrl+Alt+9" })
                    Check.ConfigurationFailure(() => Hotkey.Parse(value), "InvalidHotkey");
            }),
            ["Helper exits preserve the page but renderer and unknown failures stop it"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                var notices = new List<Failure>();
                foreach (var kind in new[] { CoreWebView2ProcessFailedKind.GpuProcessExited,
                    CoreWebView2ProcessFailedKind.UtilityProcessExited, CoreWebView2ProcessFailedKind.SandboxHelperProcessExited })
                    WebViewContent.ReportProcessFailure(kind, notices.Add, session.Fail);
                Check.True(notices.Count == 3 && !surface.Disposed && session.Status.State == ProjectionState.Active,
                    "A helper exit stopped the page or failed to notify the operator");
                WebViewContent.ReportProcessFailure(CoreWebView2ProcessFailedKind.RenderProcessExited, notices.Add, session.Fail);
                Check.True(surface.Disposed && session.Status.Failure?.Code == "RendererProcessFailed", "Renderer exit was ignored");
                WebViewContent.ReportProcessFailure((CoreWebView2ProcessFailedKind)(-1), notices.Add, session.Fail);
                Check.Equal(-1, session.Status.Failure?.NativeCode, "An unknown failure was treated as recoverable");
            },
            ["Local content stays in its selected directory"] = Sync(() =>
            {
                var content = InputLab.Source;
                Check.Equal("LocalFile", content.Kind, "Local page kind");
                Check.Equal(content, ContentSource.Create($" \"{content.Uri.LocalPath}\" "), "A path copied from Explorer");
                Check.True(content.AllowsNavigation(content.Uri.AbsoluteUri), "The selected file was blocked");
                Check.True(content.AllowsNavigation(new Uri(content.Uri, "next.html").AbsoluteUri), "Same-folder navigation blocked");
                Check.True(!content.AllowsNavigation(new Uri(content.Uri, "../outside.html").AbsoluteUri), "Directory escape accepted");
                Check.True(!content.AllowsNavigation("file://server/share/file.html"), "UNC navigation accepted");
                Check.True(!content.AllowsNavigation("javascript:alert(1)"), "Script navigation accepted");
                Check.ConfigurationFailure(() => ContentSource.Create(" "), "PageRequired");
                Check.ConfigurationFailure(() => ContentSource.Create(content.Uri.LocalPath + ".missing"), "ContentFileMissing");
            }),
            ["HTTPS content permits only the same origin"] = Sync(() =>
            {
                var source = ContentSource.Create("https://example.invalid/start");
                Check.True(source.AllowsNavigation("https://EXAMPLE.invalid/next"), "Same origin blocked");
                Check.True(!source.AllowsNavigation("https://other.invalid/next"), "Foreign origin accepted");
                Check.True(!source.AllowsNavigation("https://example.invalid:444/next"), "Different port accepted");
                Check.True(!source.AllowsNavigation("http://example.invalid/next"), "Downgrade accepted");
                foreach (var address in new[] { "https://user:PRIVATE_VALUE@example.invalid/", "http://example.invalid/", "example.invalid", "relative.html" })
                    Check.ConfigurationFailure(() => ContentSource.Create(address), "InvalidSource");
            }),
            ["Earth uses the existing HTTPS entry without relaxing navigation"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--source", "https://earth.google.com/web/", "--describe"]);
                var source = ContentSource.Create(options.Source!);
                Check.Equal("Https", source.Kind, "Earth content kind");
                Check.True(source.AllowsNavigation("https://earth.google.com/web/@0,0,0"), "Earth navigation blocked");
                Check.True(!source.AllowsNavigation("https://accounts.google.com/"), "Earth entry allowed another origin");
                Check.True(options.Describe && options.Placement == Placement.Preview, "Choosing a page also chose the desktop");
            }),
            ["Presets fill the working area without exposing custom sizes"] = Sync(() =>
            {
                var earth = HostOptions.Parse(["--preset", "GoogleEarth", "--monitor", "left"]);
                Check.Equal("https://earth.google.com/web/", ContentSource.Create(earth.Source, earth.Preset).Uri.AbsoluteUri, "Earth address");
                Check.Equal(ThreeDisplays[1].WorkingArea, ProjectionPolicy.Evaluate(earth.Request(true), Local, ThreeDisplays, true).Plan!.Bounds,
                    "Earth does not fill the selected display at a negative origin");
                var folder = Path.GetDirectoryName(InputLab.Source.Uri.LocalPath)!;
                var files = HostOptions.Parse(["--preset", "FileExplorer", "--source", folder, "--monitor", "left"]);
                Check.Equal("Folder", ContentSource.Create(files.Source, files.Preset).Kind, "File Explorer content");
                Check.Equal(ThreeDisplays[1].WorkingArea, ProjectionPolicy.Evaluate(files.Request(true), Local, ThreeDisplays, true).Plan!.Bounds,
                    "File Explorer covers the taskbar");
                Check.ConfigurationFailure(() => ContentSource.Create(InputLab.Source.Uri.LocalPath, files.Preset), "FolderRequired");
                Check.ConfigurationFailure(() => ContentSource.Create("https://example.invalid/", files.Preset), "FolderRequired");
                foreach (var preset in new[] { "GoogleEarth", "TaskManager" })
                {
                    Check.ConfigurationFailure(() => HostOptions.Parse(["--preset", preset, "--source", folder]), "PresetSourceConflict");
                    Check.ConfigurationFailure(() => HostOptions.Parse(["--preset", preset, "--region", "0,0,800,600"]), "PresetRegionConflict");
                }
            }),
            ["Omitted displays stay out of both layers and cannot replace a missing target on unlock"] = async () =>
            {
                var request = ProjectionRequest.Desktop([("left", DisplayMode.Background), ("primary", DisplayMode.Off),
                    ("right", DisplayMode.Interactive)]) with { Preset = ContentPreset.GoogleEarth, AttachmentApproved = true };
                var options = HostOptions.Parse(["--preset", "GoogleEarth", "--placement", "Mixed", "--monitor", "left,right",
                    "--foreground-monitors", "right"]);
                foreach (var selection in new[] { request, options.Request(true) })
                {
                    var plan = ProjectionPolicy.Evaluate(selection, Local, ThreeDisplays, true).Plan!;
                    Check.True(plan.Displays.Select(d => d.Id).SequenceEqual(["left", "right"]), "Incorrect selected displays");
                    var layers = PerDisplayLayout.Create(plan).Layout!;
                    Check.True(layers.Background.SequenceEqual([new Rectangle(0, 0, 640, 440)]) &&
                        layers.Foreground.SequenceEqual([new Rectangle(640, 0, 640, 440)]), "Layer bounds include a taskbar or an off display");
                }
                Check.True(ProjectionPolicy.Evaluate(ProjectionRequest.Desktop([("left", DisplayMode.Off)]), Local, ThreeDisplays, true).Plan is null,
                    "An empty selection projected onto another display");
                using var session = new ProjectionSession(_ => new FakeSurface());
                await session.StartAsync(request, Local, ThreeDisplays, true);
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, ThreeDisplays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, ThreeDisplays[..2], true);
                Check.Equal("DisplayUnavailable", session.Status.Failure?.Code, "A disconnected target was silently replaced");
            },
            ["Tray approval follows the selection and physical screens, not the taskbar"] = Sync(() =>
            {
                var request = MixedRequest(["primary"]) with { Preset = ContentPreset.GoogleEarth };
                LastProjection Capture(ProjectionRequest choice, DisplayArea[] displays) =>
                    LastProjection.Capture(choice, null, "Ctrl+Alt+Shift+P", displays);
                var display = ThreeDisplays[0];
                var saved = Capture(request, ThreeDisplays);
                var inset = display with { WorkingArea = display.Bounds };
                Check.True(saved.Matches(Capture(request, [ThreeDisplays[2], inset, ThreeDisplays[1]])),
                    "Changing only the work area or display order required new approval");
                foreach (var changed in new[] { display with { Id = "other" }, display with { Primary = false },
                    display with { Bounds = new(1, 240, 640, 480) }, display with { Bounds = new(0, 240, 800, 480) } })
                    Check.True(!saved.Matches(Capture(request, [changed, .. ThreeDisplays[1..]])), "A different display was approved");
                Check.True(!saved.Matches(Capture(request with { ForegroundDisplays = ["left"] }, ThreeDisplays)),
                    "Tray approved different input ownership");
            }),
            ["Policy translates negative display origins correctly"] = Sync(() =>
            {
                var result = ProjectionPolicy.Evaluate(Request with { Region = new(10, 20, 320, 240) }, Local, Displays, true);
                Check.True(result.Failure is null && result.Plan is not null, "Valid plan refused");
                Check.Equal(new Rectangle(-1910, -80, 320, 240), result.Plan!.Bounds, "Physical region");
            }),
            ["Unknown placements and layouts are refused"] = Sync(() =>
            {
                Check.Equal("InvalidMode", ProjectionPolicy.Evaluate(Request with { Placement = (Placement)99 }, Local, Displays, true).Failure!.Code, "Unknown placement");
                Check.Equal("InvalidMode", ProjectionPolicy.Evaluate(Attached with { Layout = (DisplayLayout)99 }, Local, Displays, true).Failure!.Code, "Unknown layout");
            }),
            ["Desktop placement is local and needs approval; a preview needs neither"] = Sync(() =>
            {
                foreach (var placement in new[] { Placement.AboveIcons, Placement.BehindIcons })
                foreach (var layout in Enum.GetValues<DisplayLayout>())
                {
                    var request = Attached with { Placement = placement, Layout = layout };
                    Check.Equal(placement, ProjectionPolicy.Evaluate(request, Local, Displays, true).Plan!.Placement, "Planned placement");
                    Check.Equal("LocalSessionRequired", ProjectionPolicy.Evaluate(request, Local with { Kind = SessionKind.Remote }, Displays, true).Failure!.Code,
                        "Desktop placement in a remote session");
                    Check.Equal("AttachmentApprovalRequired", ProjectionPolicy.Evaluate(request with { AttachmentApproved = false }, Local, Displays, true).Failure!.Code,
                        "Desktop placement without approval");
                }
                foreach (var kind in new[] { SessionKind.Local, SessionKind.Remote })
                    Check.True(ProjectionPolicy.Evaluate(Request, Local with { Kind = kind }, Displays, true).Plan is not null, "A preview was refused");
            }),
            ["Unknown, locked, disconnected, and failed sessions cannot activate"] = Sync(() =>
            {
                foreach (var session in new[]
                {
                    Local with { Kind = SessionKind.Unknown }, Local with { Kind = (SessionKind)99 },
                    Local with { Connected = false }, Local with { Unlocked = false },
                    Local with { Failure = new("SessionQueryFailed", "Expected") },
                })
                    Check.True(ProjectionPolicy.Evaluate(Request, session, Displays, true).Plan is null, "Unsafe session accepted");
            }),
            ["Placement survives a validated unlock, and a manual stop overrides it"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                await session.StartAsync(Attached with { Placement = Placement.BehindIcons }, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, Displays, true);
                Check.True(session.Status.ResumeOnUnlock, "The page was not retained");
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.Equal(Placement.BehindIcons, session.Status.Plan!.Placement, "Placement after unlock");
                session.Suspend("UserPause");
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Unlock overrode a manual stop");
            },
            ["Every placement needs the stop hotkey"] = Sync(() =>
            {
                foreach (var request in new[] { Request, Attached, Attached with { Placement = Placement.BehindIcons } })
                    Check.Equal("SafetyControlUnavailable", ProjectionPolicy.Evaluate(request, Local, Displays, false).Failure!.Code, "Start without the stop hotkey");
            }),
            ["Mixed placement needs a local session, approval and both layers"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--placement", "mixed", "--foreground-monitors", "right, primary"]);
                Check.Equal(Placement.Mixed, options.Placement, "Named placement");
                Check.True(options.ForegroundDisplays!.SequenceEqual(["right", "primary"]), "Foreground monitors were not parsed");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--foreground-monitors", "primary"]), "ForegroundDisplaysWithoutMixed");
                foreach (var value in new[] { "", "primary,", "primary,primary" })
                    Check.ConfigurationFailure(() => HostOptions.Parse(["--placement", "Mixed", "--foreground-monitors", value]), "InvalidForegroundMonitors");
                var request = MixedRequest(["right"]);
                Check.Equal(Placement.Mixed, ProjectionPolicy.Evaluate(request, Local, ThreeDisplays, true).Plan!.Placement, "Planned placement");
                Check.Equal("LayoutUnavailable", ProjectionPolicy.Evaluate(request with { Layout = DisplayLayout.SelectedDisplay }, Local, ThreeDisplays, true).Failure!.Code,
                    "Mixed placement on one display");
                Check.Equal("ForegroundDisplaysWithoutMixed", ProjectionPolicy.Evaluate(request with { Placement = Placement.AboveIcons },
                    Local, ThreeDisplays, true).Failure!.Code, "Another placement with a display selection");
                Check.Equal("LocalSessionRequired", ProjectionPolicy.Evaluate(request, Local with { Kind = SessionKind.Remote }, ThreeDisplays, true).Failure!.Code,
                    "Mixed placement in a remote session");
                Check.Equal("AttachmentApprovalRequired", ProjectionPolicy.Evaluate(request with { AttachmentApproved = false }, Local, ThreeDisplays, true).Failure!.Code,
                    "Mixed placement without approval");
                Check.Equal("SafetyControlUnavailable", ProjectionPolicy.Evaluate(request, Local, ThreeDisplays, false).Failure!.Code,
                    "Mixed placement without the stop hotkey");
                foreach (var selection in new string[]?[] { null, [], ["missing"], ["primary", "primary"], ["primary", "left", "right"] })
                    Check.Equal("PerDisplaySelectionInvalid", ProjectionPolicy.Evaluate(request with { ForegroundDisplays = selection },
                        Local, ThreeDisplays, true).Failure!.Code, "An invalid display selection was accepted");
            }),
            ["Mixed placement excludes every taskbar and keeps the input window off-display"] = Sync(() =>
            {
                var plan = ProjectionPolicy.Evaluate(MixedRequest(["right", "primary"]), Local, ThreeDisplays, true).Plan!;
                Check.True(plan.ForegroundDisplays!.SequenceEqual(["primary", "right"]), "Selection was not normalized to display order");
                Check.Equal(new Rectangle(-640, -240, 1280, 920), plan.Bounds, "Shared viewport with negative display origin");
                var layout = PerDisplayLayout.Create(plan).Layout!;
                Check.True(layout.Foreground.SequenceEqual([new Rectangle(640, 480, 640, 440), new Rectangle(640, 0, 640, 440)]) &&
                    layout.Background.SequenceEqual([new Rectangle(0, 0, 640, 440)]), "Selected working-area coverage");
                foreach (var point in new[] { new Point(640, 480), new Point(1279, 919), new Point(640, 0), new Point(1279, 439) })
                    Check.True(layout.ContainsForeground(point), "A foreground point was rejected");
                foreach (var point in new[] { new Point(10, 10), new Point(10, 450), new Point(100, 500), new Point(650, 930), new Point(1279, 440) })
                    Check.True(!layout.ContainsForeground(point), "Background, gap or taskbar accepted content input");
                Check.Equal("PerDisplayDisplaysOverlap", PerDisplayLayout.Create(plan with
                    { Displays = [.. plan.Displays, plan.Displays[1] with { Id = "mirror" }] }).Failure!.Code, "Duplicated display accepted");
                DisplayArea[] wide =
                [
                    new("primary", true, new(0, 0, 20000, 1000), new(0, 0, 20000, 960), 96),
                    new("right", false, new(20000, 0, 20000, 1000), new(20000, 0, 20000, 1000), 96),
                ];
                Check.Equal("PerDisplayViewportTooLarge", ProjectionPolicy.Evaluate(MixedRequest(["right"]), Local, wide, true).Failure!.Code,
                    "A viewport beyond 16-bit mouse coordinates was accepted");
                DisplayArea[] nearAnchor =
                [
                    new("primary", true, new(0, 0, 1000, 1000), new(0, 0, 1000, 960), 96),
                    new("far", false, new(-30500, -29500, 1000, 1000), new(-30500, -29500, 1000, 1000), 96),
                ];
                Check.Equal("PerDisplayRuntimeAnchorUnavailable", ProjectionPolicy.Evaluate(MixedRequest(["far"]), Local, nearAnchor, true).Failure!.Code,
                    "The renderer input window could land on a display");
                Check.True(!new Rectangle(PerDisplayLayout.RuntimeAnchor, plan.Bounds.Size).IntersectsWith(plan.Bounds), "Anchor overlaps the viewport");
            }),
            ["PerDisplay stops only for the Bounds-sized renderer input window"] = Sync(() =>
            {
                var size = new Size(1280, 960);
                var projection = new Rectangle(-30000, -30000, 1280, 960);
                static RendererInputWindow Window(int x, int y, Size windowSize, bool onDisplay) =>
                    new(new(x, y, windowSize.Width, windowSize.Height), onDisplay);
                Check.True(RendererInputWindow.FindOnDisplay([Window(-640, -240, size, true)], size, projection) is not null,
                    "An on-display input window was not detected");
                Check.True(RendererInputWindow.FindOnDisplay([Window(-29500, -29500, size, false)], size, projection) is not null,
                    "An input window over the scene was not detected");
                Check.True(RendererInputWindow.FindOnDisplay([Window(-20000, -20000, size, false)], size, projection) is null,
                    "An off-display input window was reported");
                Check.True(RendererInputWindow.FindOnDisplay([Window(100, 100, new Size(320, 180), true)], size, projection) is null,
                    "An IME/tooltip-sized browser window would stop the scene");
            }),
            ["PerDisplay mouse packets keep signed coordinates and never forward keyboard"] = Sync(() =>
            {
                static IntPtr Position(int x, int y) => new(unchecked((int)((uint)(ushort)x | (uint)(ushort)y << 16)));
                for (var message = 0x0200; message <= 0x020E; message++)
                {
                    var packet = PerDisplaySurface.DecodeMouse(message, new IntPtr(1 << 16), Position(-23, 77), point => point)!.Value;
                    Check.Equal((Microsoft.Web.WebView2.Core.CoreWebView2MouseEventKind)message, packet.Kind, "Mouse event kind");
                    Check.Equal(new Point(-23, 77), packet.Point, "Signed client coordinates were clamped or wrapped");
                }
                foreach (var message in new[] { 0x020A, 0x020E })
                {
                    var packet = PerDisplaySurface.DecodeMouse(message, new IntPtr((-120 << 16) | 8),
                        Position(-900, -700), point => new(point.X + 1000, point.Y + 800))!.Value;
                    Check.Equal(new Point(100, 100), packet.Point, "Screen-to-client wheel mapping");
                    Check.Equal(unchecked((uint)-120), packet.Data, "Negative wheel delta");
                }
                var leftDown = PerDisplaySurface.DecodeMouse(0x0201, new IntPtr(1), Position(20, 30), point => point)!.Value;
                var leftUp = PerDisplaySurface.DecodeMouse(0x0202, IntPtr.Zero, Position(-40, 950), point => point)!.Value;
                Check.True(leftDown is { IsDown: true, IsUp: false, Button: 1 } && leftUp is { IsUp: true, IsDown: false, Button: 1 },
                    "Button ownership transitions");
                var xButton = PerDisplaySurface.DecodeMouse(0x020B, new IntPtr((2 << 16) | 64), Position(20, 30), point => point)!.Value;
                Check.True(xButton is { IsDown: true, Button: 64, Data: 2 }, "Second X-button mapping");
                var plan = ProjectionPolicy.Evaluate(MixedRequest(["right", "primary"]), Local, ThreeDisplays, true).Plan!;
                var layout = PerDisplayLayout.Create(plan).Layout!;
                foreach (var message in new[] { 0x0200, 0x0201, 0x0202, 0x0205, 0x020A, 0x020E })
                {
                    var packet = PerDisplaySurface.DecodeMouse(message, IntPtr.Zero, Position(300, 200), point => point)!.Value;
                    Check.True(!packet.CanRoute(layout, 0) && (packet with { Point = new(940, 200) }).CanRoute(layout, 0),
                        "Uncaptured input ignored the foreground mask");
                    Check.Equal(message is 0x0200 or 0x0202, packet.CanRoute(layout, 1),
                        "Background capture must retain movement and the matching button release only");
                }
                Check.True(PerDisplaySurface.DecodeMouse(0x0100, IntPtr.Zero, IntPtr.Zero, point => point) is null,
                    "Keyboard messages were forwarded");
            }),
            ["Reordering unchanged displays does not invalidate the retained foreground selection"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                await session.StartAsync(MixedRequest(["right", "primary"]), Local, ThreeDisplays, true);
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, ThreeDisplays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, ThreeDisplays.Reverse().ToArray(), true);
                Check.True(session.Status.State == ProjectionState.Active &&
                    session.Status.Plan!.ForegroundDisplays!.SequenceEqual(["right", "primary"]), "Display enumeration order invalidated an unchanged selection");
            },
            ["PerDisplay selection survives validated lock resume and display loss stops it"] = async () =>
            {
                using (var rejected = new ProjectionSession(_ => throw new CheckException("Renderer factory ran for an invalid per-display request")))
                {
                    await rejected.StartAsync(MixedRequest(["primary", "left", "right"]), Local, ThreeDisplays, true);
                    Check.Equal("PerDisplaySelectionInvalid", rejected.Status.Failure?.Code, "Invalid selection reached the renderer");
                }
                using var session = new ProjectionSession(_ => new FakeSurface());
                session.Select(Placement.Mixed, DisplayLayout.SpanDisplays);
                await session.StartAsync(MixedRequest(["right"]), Local, ThreeDisplays, true);
                Check.Equal(ProjectionState.Active, session.Status.State, "Per-display activation");
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, ThreeDisplays, true);
                Check.True(session.Status.ResumeOnUnlock, "The per-display page was not retained");
                session.ChangeEnvironment("SessionUnlocked", Local, ThreeDisplays, true);
                Check.True(session.Status is { State: ProjectionState.Active, Placement: Placement.Mixed } &&
                    session.Status.Plan!.ForegroundDisplays!.SequenceEqual(["right"]), "Unlock changed the per-display selection");
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, ThreeDisplays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, ThreeDisplays.Where(display => display.Id != "left").ToArray(), true);
                Check.Equal("ResumeDisplayChanged", session.Status.Failure?.Code, "A changed display layout resumed old layer coverage");
            },
            ["Missing display and out-of-bounds regions are not silently clamped"] = Sync(() =>
            {
                var missing = ProjectionPolicy.Evaluate(Request with { DisplayId = "missing" }, Local, Displays, true).Failure!;
                Check.Equal("DisplayUnavailable", missing.Code, "Missing monitor");
                Check.True(missing.Message.Contains("missing") && missing.Message.Contains("primary"), "Display error omitted requested or current ID");
                foreach (var region in new[] { new Region(1900, 0, 320, 240), new Region(int.MaxValue, 0, 320, 240), new Region(0, 0, int.MaxValue, 240) })
                    Check.Equal("InvalidRegion", ProjectionPolicy.Evaluate(Request with { Region = region }, Local, Displays, true).Failure!.Code, "Bounds rejection");
            }),
            ["By default a page fills the desktop's working area and a preview opens smaller"] = Sync(() =>
            {
                DisplayArea[] display = [new("large", true, new(0, 0, 1920, 1080), new(0, 40, 1920, 1040), 96)];
                Check.Equal(display[0].WorkingArea, ProjectionPolicy.Evaluate(Attached, Local, display, true).Plan!.Bounds, "Default desktop size");
                Check.Equal(new Rectangle(24, 64, 900, 600), ProjectionPolicy.Evaluate(Request, Local, display, true).Plan!.Bounds, "Default preview size");
                DisplayArea[] small = [new("small", true, new(0, 0, 320, 240), new(0, 0, 320, 240), 96)];
                Check.Equal(small[0].WorkingArea, ProjectionPolicy.Evaluate(Request, Local, small, true).Plan!.Bounds, "Smallest preview");
            }),
            ["Rejected requests never create a renderer"] = async () =>
            {
                using var session = new ProjectionSession(_ => throw new CheckException("Renderer factory ran for an invalid request"));
                await session.StartAsync(Request with { Placement = (Placement)99 }, Local, Displays, true);
                Check.Equal(ProjectionState.Degraded, session.Status.State, "Rejected state");
            },
            ["Only Task Manager requires and permits administrator rights"] = Sync(() =>
            {
                foreach (var request in new[] { Request, Attached })
                {
                    var admin = Local with { Elevated = true };
                    var manager = request with { Preset = ContentPreset.TaskManager };
                    Check.Equal("AdministratorRequired", ProjectionPolicy.Evaluate(manager, Local, Displays, true).Failure?.Code,
                        "Task Manager without administrator rights");
                    Check.True(ProjectionPolicy.Evaluate(manager, admin, Displays, true).Plan is not null, "Elevated Task Manager rejected");
                    foreach (var preset in new[] { ContentPreset.WebPage, ContentPreset.GoogleEarth, ContentPreset.FileExplorer })
                        Check.Equal("StandardUserRequired", ProjectionPolicy.Evaluate(request with { Preset = preset }, admin, Displays, true).Failure?.Code,
                            "Allowed elevated " + preset);
                }
            }),
            ["Native input injection stays absent and parenting is isolated"] = Sync(() =>
            {
                var methods = typeof(NativeMethods).Assembly.GetTypes()
                    .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    .Where(method => method.GetCustomAttribute<DllImportAttribute>() is not null)
                    .ToArray();
                var imports = methods.Select(method => method.Name).ToHashSet();
                foreach (var forbidden in new[] { "RegisterRawInputDevices", "SendInput", "PostMessage", "PostMessageW", "AttachThreadInput", "SetWindowsHookEx" })
                    Check.True(!imports.Contains(forbidden), "Unexpected native input/Shell import: " + forbidden);
                Check.Equal(typeof(DesktopParentAttachment), methods.Single(method => method.Name == "SetParent").DeclaringType,
                    "Parenting escaped its adapter");
            }),
            ["Start, native pause, and dispose have explicit states"] = async () =>
            {
                var surface = new FakeSurface();
                var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                Check.Equal(ProjectionState.Active, session.Status.State, "Active state");
                Check.Equal(1, surface.Shown, "Show count");
                session.Suspend("EmergencyHotkey");
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Pause state");
                Check.True(surface.Hidden && surface.Disposed, "Pause cleanup");
                session.Dispose();
                Check.Equal(ProjectionState.Stopped, session.Status.State, "Exit state");
            },
            ["Hide failure still releases the retired renderer"] = async () =>
            {
                var surface = new FakeSurface { OnHide = () => throw new SurfaceException(new("HideFailed", "Expected")) };
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                try { session.Suspend("UserPause"); }
                catch (SurfaceException exception) when (exception.Failure.Code == "HideFailed")
                {
                    Check.True(surface.Disposed, "A failed hide skipped renderer disposal");
                    return;
                }
                throw new CheckException("Hide failure was not reported");
            },
            ["A fault during show cannot be overwritten by Active"] = async () =>
            {
                var surface = new FakeSurface();
                surface.OnShow = surface.RaiseFault;
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                Check.Equal(ProjectionState.Degraded, session.Status.State, "Show failure was overwritten");
                Check.Equal("ExpectedAsyncFailure", session.Status.Failure!.Code, "Show failure reason");
                Check.True(surface.Hidden && surface.Disposed, "Failed show retained its renderer");
            },
            ["Replacement invalidates callbacks before releasing the old surface"] = async () =>
            {
                var first = new FakeSurface();
                first.OnHide = first.RaiseFault;
                first.OnHide += first.RaiseNotice;
                var second = new FakeSurface();
                var queue = new Queue<FakeSurface>([first, second]);
                using var session = new ProjectionSession(_ => queue.Dequeue());
                var notices = 0;
                session.ContentNotice += _ => notices++;
                await session.StartAsync(Request, Local, Displays, true);
                var states = new List<ProjectionState>();
                session.Changed += status => states.Add(status.State);
                await session.StartAsync(Request, Local, Displays, true);
                Check.True(states.SequenceEqual([ProjectionState.Probing, ProjectionState.Attaching, ProjectionState.Active]),
                    "Retired surface callbacks changed the replacement state");
                Check.True(first.Disposed && second.Shown == 1, "Replacement ownership");
                second.RaiseNotice();
                Check.Equal(1, notices, "Only the current view may report a content notice");
            },
            ["A pause during window creation disposes the abandoned surface"] = async () =>
            {
                var surface = new FakeSurface();
                ProjectionSession? current = null;
                using var session = current = new ProjectionSession(_ =>
                {
                    current!.Suspend("DisplayOrSettingsChanged");
                    return surface;
                });
                await session.StartAsync(Request, Local, Displays, true);
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Window-creation pause state");
                Check.True(surface.Disposed && surface.Initialized == 0 && surface.Shown == 0,
                    "A retired window was initialized or retained");
            },
            ["A pause at Attaching does not initialize a disposed renderer"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                session.Changed += status =>
                {
                    if (status.State == ProjectionState.Attaching) session.Suspend("SystemSuspending");
                };
                await session.StartAsync(Request, Local, Displays, true);
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Attach pause state");
                Check.True(surface.Disposed && surface.Initialized == 0 && surface.Shown == 0,
                    "Initialization continued after the attachment was cancelled");
            },
            ["A late initialization cannot resurrect a replaced surface"] = async () =>
            {
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var first = new FakeSurface { Initialization = pending.Task };
                var second = new FakeSurface();
                var queue = new Queue<FakeSurface>([first, second]);
                using var session = new ProjectionSession(_ => queue.Dequeue());
                var initial = session.StartAsync(Request, Local, Displays, true);
                session.Suspend("UserPause");
                await session.StartAsync(Attached, Local, Displays, true);
                var generation = session.Status.Generation;
                pending.SetResult();
                await initial;
                Check.Equal(0, first.Shown, "Old generation became visible");
                Check.Equal(generation, session.Status.Generation, "Old generation changed current status");
                Check.Equal(Placement.AboveIcons, session.Status.Plan!.Placement, "Replacement placement");
            },
            ["Renderer initialization and asynchronous faults degrade visibly"] = async () =>
            {
                var first = new FakeSurface { Initialization = Task.FromException(new SurfaceException(new("ExpectedFailure", "Expected"))) };
                using (var session = new ProjectionSession(_ => first))
                {
                    await session.StartAsync(Request, Local, Displays, true);
                    Check.Equal("ExpectedFailure", session.Status.Failure!.Code, "Initialization failure");
                    Check.True(first.Disposed, "Failed renderer leaked");
                }
                var second = new FakeSurface();
                using var active = new ProjectionSession(_ => second);
                await active.StartAsync(Request, Local, Displays, true);
                second.RaiseFault();
                Check.Equal(ProjectionState.Degraded, active.Status.State, "Asynchronous failure state");
                Check.True(second.Hidden && second.Disposed, "Fault cleanup");
            },
            ["Session loss cancels an active surface and late events stay inert"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                session.UpdateEnvironment(Local with { Unlocked = false }, true);
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Lock state");
                surface.RaiseFault();
                surface.RaiseClose();
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Stale event modified state");
            },
            ["Lock retains the renderer and unlock resumes it without initializing again"] = async () =>
            {
                var surface = new FakeSurface();
                var creations = 0;
                using var session = new ProjectionSession(_ => { creations++; return surface; });
                await session.StartAsync(Request, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                Check.True(session.Status.ResumeOnUnlock && !session.Status.Session.Unlocked &&
                    session.Status.State == ProjectionState.Suspended && surface.Hidden && !surface.Disposed,
                    "Lock did not retain a hidden renderer");
                session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.True(session.Status.State == ProjectionState.Active && !session.Status.ResumeOnUnlock,
                    "Unlock did not resume");
                Check.Equal(1, creations, "Unlock created another renderer");
                Check.Equal(1, surface.Initialized, "Unlock reinitialized the page");
                Check.Equal(2, surface.Shown, "Retained page was not shown exactly once on unlock");
                var generation = session.Status.Generation;
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.Equal(generation, session.Status.Generation, "Duplicate unlock changed the generation");
                Check.Equal(2, surface.Shown, "Duplicate unlock showed the page twice");
                surface.RaiseFault();
                Check.Equal(ProjectionState.Degraded, session.Status.State, "Resumed renderer faults became stale");
            },
            ["Manual pause and invalidation cancel retained-page resume"] = async () =>
            {
                foreach (var reason in new[] { "UserPause", "EmergencyHotkey", "TrayPause", "SessionChanged",
                    "DisplayOrSettingsChanged", "ShellLifecycleChanged", "SystemSuspending", "SystemResumed" })
                {
                    var surface = new FakeSurface();
                    using var session = new ProjectionSession(_ => surface);
                    await session.StartAsync(Request, Local, Displays, true);
                    session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                    session.Suspend(reason);
                    session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                    Check.True(surface.Disposed && surface.Shown == 1 && !session.Status.ResumeOnUnlock &&
                        session.Status.State == ProjectionState.Suspended && session.Status.Reason == reason,
                        "Unlock overrode explicit pause or environment invalidation");
                }
            },
            ["Unlock rejects changed sessions, displays and unavailable safety"] = async () =>
            {
                var moved = Displays.Select(display => display with
                {
                    Bounds = new(display.Bounds.X + 1, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height),
                    WorkingArea = new(display.WorkingArea.X + 1, display.WorkingArea.Y, display.WorkingArea.Width, display.WorkingArea.Height),
                }).ToArray();
                foreach (var (environment, displays, safety, code) in new[]
                {
                    (Local with { SessionId = 2 }, Displays, true, "ResumeSessionChanged"),
                    (Local with { Kind = SessionKind.Remote }, Displays, true, "ResumeSessionChanged"),
                    (Local with { Unlocked = false }, Displays, true, "SessionUnavailable"),
                    (Local with { Connected = false }, Displays, true, "SessionUnavailable"),
                    (Local, Displays, false, "SafetyControlUnavailable"),
                    (Local, Array.Empty<DisplayArea>(), true, "DisplayUnavailable"),
                    (Local, moved, true, "ResumeDisplayChanged"),
                })
                {
                    var surface = new FakeSurface();
                    using var session = new ProjectionSession(_ => surface);
                    await session.StartAsync(Request, Local, Displays, true);
                    session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                    session.ChangeEnvironment("SessionUnlocked", environment, displays, safety);
                    Check.Equal(code, session.Status.Failure!.Code, "Resume refusal reason");
                    Check.True(surface.Disposed && surface.Shown == 1 && !session.Status.ResumeOnUnlock,
                        "Invalid resume retained or showed content");
                }
            },
            ["A locked renderer fault or host exit cannot be revived"] = async () =>
            {
                foreach (var close in new[] { false, true })
                {
                    var surface = new FakeSurface();
                    using var session = new ProjectionSession(_ => surface);
                    await session.StartAsync(Request, Local, Displays, true);
                    session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                    if (close) session.Dispose(); else surface.RaiseFault();
                    session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                    Check.Equal(close ? ProjectionState.Stopped : ProjectionState.Degraded, session.Status.State, "Locked terminal state");
                    Check.True(surface.Disposed && surface.Shown == 1 && !session.Status.ResumeOnUnlock, "Terminal page resumed");
                }
            },
            ["DPI-only display changes prevent retained-page resume"] = async () =>
            {
                foreach (var layout in Enum.GetValues<DisplayLayout>())
                {
                    var surface = new FakeSurface();
                    using var session = new ProjectionSession(_ => surface);
                    await session.StartAsync(Attached with { Layout = layout }, Local, Displays, true);
                    session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                    var scaled = Displays.Select(display => display with { Dpi = 144 }).ToArray();
                    session.ChangeEnvironment("SessionUnlocked", Local, scaled, true);
                    Check.Equal("ResumeDisplayChanged", session.Status.Failure!.Code, "Scale-only resume refusal");
                    Check.True(surface.Disposed && surface.Shown == 1 && !session.Status.ResumeOnUnlock,
                        "Changed scaling reused the old page mapping");
                }
            },
            ["Unknown display DPI is not substituted with 96"] = Sync(() =>
            {
                foreach (var layout in Enum.GetValues<DisplayLayout>())
                {
                    var invalid = Displays.Select(display => display with { Dpi = 0 }).ToArray();
                    Check.Equal("DisplayDpiUnavailable", ProjectionPolicy.Evaluate(Attached with { Layout = layout }, Local, invalid, true).Failure!.Code,
                        "Unknown scaling was accepted");
                }
            }),
            ["Lock during initialization cancels instead of retaining an incomplete page"] = async () =>
            {
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var surface = new FakeSurface { Initialization = pending.Task };
                using var session = new ProjectionSession(_ => surface);
                var start = session.StartAsync(Request, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                pending.SetResult();
                await start;
                Check.True(surface.Disposed && surface.Shown == 0 && !session.Status.ResumeOnUnlock &&
                    session.Status.State == ProjectionState.Suspended, "Incomplete renderer resumed");
            },
            ["A reentrant lock or manual pause wins over resume"] = async () =>
            {
                foreach (var lockAgain in new[] { false, true })
                {
                    var surface = new FakeSurface();
                    using var session = new ProjectionSession(_ => surface);
                    await session.StartAsync(Request, Local, Displays, true);
                    session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                    surface.OnShow = () =>
                    {
                        if (lockAgain) session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                        else session.Suspend("UserPause");
                    };
                    session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                    Check.Equal(ProjectionState.Suspended, session.Status.State, "Resume overwrote the newer pause");
                    Check.Equal(lockAgain, session.Status.ResumeOnUnlock, "Wrong retained resume intent");
                    Check.Equal(!lockAgain, surface.Disposed, "Wrong paused lifetime");
                }
            },
            ["Attachment validation failure on resume is explicit"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                surface.OnShow = () => throw new SurfaceException(new("DesktopParentChanged", "Expected stale attachment."));
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.Equal("DesktopParentChanged", session.Status.Failure!.Code, "Resume attachment failure was lost");
                Check.True(surface.Disposed && !session.Status.ResumeOnUnlock, "Failed resume kept a stale page");
            },
            ["Safety loss clears a locked retained page"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local, Displays, true);
                session.UpdateEnvironment(Local with { Unlocked = false }, false);
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.True(surface.Disposed && surface.Shown == 1 && !session.Status.ResumeOnUnlock,
                    "Safety loss left automatic resume armed");
            },
            ["Lifecycle invalidation cancels initialization and requires explicit restart"] = async () =>
            {
                foreach (var reason in new[] { "SessionChanged", "SystemSuspending", "SystemResumed", "DisplayOrSettingsChanged", "ShellLifecycleChanged", "UserPause" })
                {
                    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var first = new FakeSurface { Initialization = pending.Task };
                    var second = new FakeSurface();
                    var queue = new Queue<FakeSurface>([first, second]);
                    using var session = new ProjectionSession(_ => queue.Dequeue());
                    var initial = session.StartAsync(Request, Local, Displays, true);
                    session.Suspend(reason);
                    Check.True(first.InitializationToken.IsCancellationRequested && first.Disposed, "Pending attachment was not cancelled");
                    session.UpdateEnvironment(Local, true);
                    Check.Equal(ProjectionState.Suspended, session.Status.State, "Environment availability automatically restarted content");
                    await session.StartAsync(Request, Local, Displays, true);
                    var generation = session.Status.Generation;
                    pending.SetException(new SurfaceException(new("RetiredFailure", "Expected late initialization failure.")));
                    await initial;
                    first.RaiseFault();
                    first.RaiseClose();
                    first.RaisePresentation(new(PresentationState.Visible));
                    Check.Equal(generation, session.Status.Generation, "Retired completion changed the new generation");
                    Check.True(first.Shown == 0 && second.Shown == 1 && session.Status.State == ProjectionState.Active,
                        "Late callbacks resurrected or interrupted content");
                }
            },
            ["Window state changes keep the page and become inert after a stop"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request, Local, Displays, true);
                surface.RaisePresentation(new(PresentationState.Minimized));
                Check.Equal(ProjectionState.Active, session.Status.State, "Minimizing stopped the page");
                Check.Equal(PresentationState.Minimized, session.Status.Presentation!.State, "Minimized state was not reported");
                session.Suspend("EmergencyHotkey");
                surface.RaisePresentation(new(PresentationState.Visible));
                Check.True(session.Status is { Presentation: null, State: ProjectionState.Suspended }, "A window state change revived a stopped page");
            },
            ["Status reports the placement and never the page address"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                await session.StartAsync(Request, Local, Displays, true);
                using var json = JsonDocument.Parse(HostJson.Serialize(session.Status));
                Check.Equal(2, json.RootElement.GetProperty("schemaVersion").GetInt32(), "Schema version");
                Check.Equal("Active", json.RootElement.GetProperty("state").GetString(), "State representation");
                Check.Equal("Preview", json.RootElement.GetProperty("placement").GetString(), "Placement representation");
                Check.True(!json.RootElement.TryGetProperty("source", out _), "Page address exposed in status");
                Check.True(!json.RootElement.GetProperty("plan").TryGetProperty("foregroundDisplays", out _), "A preview plan lists displays above the icons");
            },
        };

        foreach (var (name, run) in cases)
        {
            await run();
            Console.WriteLine("PASS: " + name);
        }
        Console.WriteLine($"{cases.Count} policy and session checks passed.");
    }

    private static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };

    private sealed class FakeSurface : IProjectionSurface
    {
        public event Action<Failure>? Faulted;
        public event Action<Failure>? ContentNotice;
        public event Action? CloseRequested;
        public event Action<PresentationSnapshot>? PresentationChanged;
        public PresentationSnapshot? Presentation { get; private set; }
        public Task Initialization { get; init; } = Task.CompletedTask;
        public string RuntimeVersion => "test-runtime";
        public bool Disposed { get; private set; }
        public bool Hidden { get; private set; }
        public int Initialized { get; private set; }
        public int Shown { get; private set; }
        public CancellationToken InitializationToken { get; private set; }
        public Action? OnShow { get; set; }
        public Action? OnHide { get; set; }
        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            Initialized++;
            InitializationToken = cancellationToken;
            return Initialization;
        }
        public void ShowSurface()
        {
            Shown++;
            OnShow?.Invoke();
        }
        public void HideSurface()
        {
            Hidden = true;
            OnHide?.Invoke();
        }
        public void PauseSurface() => HideSurface();
        public void Dispose() => Disposed = true;
        public void RaiseFault() => Faulted?.Invoke(new("ExpectedAsyncFailure", "Expected"));
        public void RaiseNotice() => ContentNotice?.Invoke(new("ContentNotice", "Expected"));
        public void RaiseClose() => CloseRequested?.Invoke();
        public void RaisePresentation(PresentationSnapshot value)
        {
            Presentation = value;
            PresentationChanged?.Invoke(value);
        }
    }
}
