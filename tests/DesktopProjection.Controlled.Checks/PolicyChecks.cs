using System.Text.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection.Controlled.Checks;

internal sealed class CheckException(string message) : Exception(message);

internal static class Check
{
    public static void True(bool value, string message)
    {
        if (!value) throw new CheckException(message);
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckException($"{message}: expected {expected}, actual {actual}");
    }

    public static void ConfigurationFailure(Action action, string code)
    {
        try { action(); }
        catch (ConfigurationException exception)
        {
            Equal(code, exception.Failure.Code, "Configuration failure code");
            return;
        }
        throw new CheckException("Expected configuration rejection: " + code);
    }
}

internal static class PolicyChecks
{
    private static readonly SessionSnapshot Local = new(1, SessionKind.Local, true, true);
    private static readonly DisplayArea[] Displays = [new("primary", true, new Rectangle(-1920, -100, 1920, 1040), new Rectangle(-1920, -100, 1920, 1040), 96)];
    private static readonly ProjectionRequest Request = new(Backend.PreviewWindow, Interaction.Focused, null, null, true);
    // Primary below two secondaries with a negative virtual-screen origin.
    internal static readonly DisplayArea[] PerDisplayDisplays =
    [
        new("primary", true, new(0, 240, 640, 480), new(0, 240, 640, 440), 144),
        new("left", false, new(-640, -240, 640, 480), new(-640, -240, 640, 440), 96),
        new("right", false, new(0, -240, 640, 480), new(0, -240, 640, 440), 96),
    ];

    internal static ProjectionRequest PerDisplayRequest(IReadOnlyList<string>? foreground) =>
        new(Backend.WorkerWExperimental, Interaction.Focused, null, null, true, WindowPolicy.Ordinary,
            DisplayLayout.SpanDisplays, IconLayer.PerDisplay, foreground);

    public static async Task RunAsync()
    {
        var cases = new Dictionary<string, Func<Task>>
        {
            ["Options have a non-projecting preview default"] = Sync(() =>
            {
                var options = HostOptions.Parse([]);
                Check.Equal(Backend.PreviewWindow, options.Backend, "Default backend");
                Check.Equal(Interaction.Focused, options.Interaction, "Default input");
                Check.Equal(WindowPolicy.Ordinary, options.WindowPolicy, "Default window policy");
                Check.Equal(DisplayLayout.SelectedDisplay, options.Layout, "Default display layout");
                Check.Equal(IconLayer.AboveIcons, options.IconLayer, "Default icon layer");
                Check.Equal("Ctrl+Alt+Shift+P", options.Hotkey.Label, "Default pause key");
                Check.True(!options.Describe && !options.Help && options.Source is null, "Unexpected startup flags");
            }),
            ["Options reject numeric, duplicate, unknown, and missing values"] = Sync(() =>
            {
                Check.ConfigurationFailure(() => HostOptions.Parse(["--backend", "0"]), "InvalidBackend");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--interaction", "PRIVATE_VALUE"]), "InvalidInteraction");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--help", "--help"]), "DuplicateOption");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--unknown"]), "UnknownOption");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--source"]), "MissingOptionValue");
            }),
            ["Options accept named modes and bounded regions"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--backend", "desktopoverlay", "--interaction", "passive", "--region", "0,10,320,240", "--describe"]);
                Check.Equal(Backend.DesktopOverlay, options.Backend, "Named backend");
                Check.Equal(new Region(0, 10, 320, 240), options.Region, "Parsed region");
                Check.True(options.Describe, "Describe was not parsed");
            }),
            ["Region parser rejects malformed and overflowing numbers"] = Sync(() =>
            {
                foreach (var value in new[] { "1,2,3", "-1,0,320,240", "0,0,319,240", "0,0,320,239", "0,0,2147483648,240", "0,0,NaN,240" })
                    Check.ConfigurationFailure(() => HostOptions.ParseRegion(value), "InvalidRegion");
            }),
            ["Span is explicit and rejects conflicting selections"] = Sync(() =>
            {
                Check.Equal(DisplayLayout.SpanDisplays, HostOptions.Parse(["--layout", "spandisplays"]).Layout, "Named layout");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--layout", "1"]), "InvalidLayout");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--layout", "SpanDisplays", "--monitor", "primary"]), "SpanSelectionConflict");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--layout", "SpanDisplays", "--region", "0,0,640,480"]), "SpanSelectionConflict");
                var span = Request with { Layout = DisplayLayout.SpanDisplays };
                Check.Equal("LayoutBackendMismatch", ProjectionPolicy.Evaluate(span, Local, Displays, true).Failure!.Code, "Span preview refusal");
                span = span with { Backend = Backend.Auto };
                Check.Equal("SpanSelectionConflict", ProjectionPolicy.Evaluate(span with { DisplayId = "primary" }, Local, Displays, true).Failure!.Code, "Span monitor conflict");
                Check.Equal("SpanSelectionConflict", ProjectionPolicy.Evaluate(span with { Region = new(0, 0, 640, 480) }, Local, Displays, true).Failure!.Code, "Span region conflict");
            }),
            ["One span retains full coordinates and separate working areas"] = Sync(() =>
            {
                DisplayArea[] displays =
                [
                    new("left", true, new(-640, -240, 640, 480), new(-640, -240, 640, 440), 96),
                    new("right", false, new(0, 0, 640, 480), new(0, 0, 640, 440), 144),
                ];
                var plan = ProjectionPolicy.Evaluate(Request with { Backend = Backend.Auto, Layout = DisplayLayout.SpanDisplays },
                    Local, displays, true).Plan!;
                Check.Equal(new Rectangle(-640, -240, 1280, 720), plan.Bounds, "Shared physical viewport");
                Check.True(plan.Displays.SequenceEqual(displays) && !ReferenceEquals(plan.Displays, displays), "Display snapshot lost or aliased");
                Check.True(plan.DisplayId is null && plan.Layout == DisplayLayout.SpanDisplays, "Span was mislabeled as one display");
                Check.Equal(Backend.DesktopOverlay, plan.Backend, "Span Auto backend");
                Check.True(plan.IconLayer == IconLayer.AboveIcons && plan.ForegroundDisplays is null,
                    "Span implicitly enabled independent icon layers");
                Check.True(ProjectionPolicy.Capabilities(true)["sharedSpan"].Reason.Contains("DesktopSurfaceCovered", StringComparison.Ordinal),
                    "Span diagnostics omitted the recorded residency failure");
            }),
            ["Span rejects invalid or overflowing geometry before rendering"] = Sync(() =>
            {
                var span = Request with { Backend = Backend.DesktopOverlay, Layout = DisplayLayout.SpanDisplays };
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
                Check.Equal("InvalidMode", ProjectionPolicy.Evaluate(span with { Layout = (DisplayLayout)99 }, Local, Displays, true).Failure!.Code, "Invalid layout enum");
            }),
            ["Span selection and activation report the requested layout"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                session.SelectModes(Backend.DesktopOverlay, Interaction.Focused, WindowPolicy.DesktopAnchoredExperimental, DisplayLayout.SpanDisplays);
                Check.Equal(DisplayLayout.SpanDisplays, session.Status.Layout, "Pending layout status");
                Check.True(session.Status.EffectiveBackend is null, "Layout selection activated content");
                await session.StartAsync(Request with { Backend = Backend.DesktopOverlay, Layout = DisplayLayout.SpanDisplays },
                    Local, Displays, true);
                Check.Equal(DisplayLayout.SpanDisplays, session.Status.Layout, "Active layout status");
                Check.Equal(DisplayLayout.SpanDisplays, session.Status.Plan!.Layout, "Active plan layout");
                session.Suspend("DisplayOrSettingsChanged");
                Check.True(session.Status.Layout == DisplayLayout.SpanDisplays && session.Status.Plan is null,
                    "Display invalidation retained an old span plan");
            },
            ["Window policy is an independent opt-in named option"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--backend", "Auto", "--window-policy", "desktopcompanion", "--interaction", "Passive"]);
                Check.Equal(WindowPolicy.DesktopCompanion, options.WindowPolicy, "Window policy option");
                Check.Equal(Interaction.Passive, options.Interaction, "Input mode changed with policy");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--window-policy", "1"]), "InvalidWindowPolicy");
            }),
            ["Companion rejects preview without silently changing its backend"] = Sync(() =>
            {
                var result = ProjectionPolicy.Evaluate(Request with { WindowPolicy = WindowPolicy.DesktopCompanion }, Local, Displays, true);
                Check.Equal("WindowPolicyBackendMismatch", result.Failure!.Code, "Preview mismatch");
                Check.True(result.Plan is null, "Preview was silently converted");
                var allowed = ProjectionPolicy.Evaluate(Request with { Backend = Backend.Auto, WindowPolicy = WindowPolicy.DesktopCompanion }, Local, Displays, true);
                Check.Equal(WindowPolicy.DesktopCompanion, allowed.Plan!.WindowPolicy, "Policy lost during Auto resolution");
            }),
            ["Ordinary presentation never performs automatic restore"] = Sync(() =>
            {
                foreach (var context in Enum.GetValues<ForegroundKind>())
                    Check.Equal(PresentationAction.Keep, DesktopPresentationPolicy.Decide(WindowPolicy.Ordinary,
                        new(context, true), true, false).Action, "Ordinary behavior changed");
            }),
            ["Anchored policy is explicit, overlay-only and unqualified"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--window-policy", "DesktopAnchoredExperimental"]);
                Check.Equal(WindowPolicy.DesktopAnchoredExperimental, options.WindowPolicy, "Anchored option");
                var request = Request with { WindowPolicy = options.WindowPolicy };
                Check.Equal("WindowPolicyBackendMismatch", ProjectionPolicy.Evaluate(request, Local, Displays, true).Failure!.Code,
                    "Anchored preview must be refused");
                request = request with { Backend = Backend.Auto };
                Check.Equal(options.WindowPolicy, ProjectionPolicy.Evaluate(request, Local, Displays, true).Plan!.WindowPolicy,
                    "Auto lost the explicit anchored policy");
                Check.Equal("QualificationConsentRequired", ProjectionPolicy.Evaluate(request with { AllowUnverified = false },
                    Local, Displays, true).Failure!.Code, "Anchored policy bypassed consent");
                Check.Equal(CapabilityState.Unverified, ProjectionPolicy.Capabilities(true)["desktopAnchoring"].State,
                    "Anchored mode was certified prematurely");
                foreach (var foreground in Enum.GetValues<ForegroundKind>())
                foreach (var armed in new[] { false, true })
                foreach (var cloaked in new[] { false, true })
                    Check.Equal(!armed || cloaked ? PresentationAction.Keep : PresentationAction.Show,
                        DesktopPresentationPolicy.Decide(options.WindowPolicy, new(foreground, true), armed, cloaked).Action,
                        "Resident visibility incorrectly depends on foreground");
                Check.Equal(PresentationAction.Hide, DesktopPresentationPolicy.Decide(options.WindowPolicy,
                    new(ForegroundKind.Desktop, false), true, false).Action, "Missing Shell did not hide resident content");
            }),
            ["Companion shows on desktop or host and hides for other apps"] = Sync(() =>
            {
                Check.Equal(PresentationAction.Show, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Desktop, true), true, false).Action, "Desktop visibility");
                Check.Equal(PresentationAction.Show, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Host, true), true, false).Action, "Host visibility");
                Check.Equal(PresentationAction.Hide, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.OtherApplication, true), true, false).Action, "Other-app visibility");
            }),
            ["Unknown foreground and unavailable Shell never cause a restore"] = Sync(() =>
            {
                Check.Equal(PresentationAction.Hide, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Unknown, true), true, false).Action, "Unknown foreground");
                Check.Equal(PresentationAction.Hide, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Desktop, false), true, false).Action, "Missing Shell");
            }),
            ["Disarmed presentation stays inert and Shell cloaking is respected"] = Sync(() =>
            {
                Check.Equal(PresentationAction.Keep, DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Desktop, true), false, false).Action, "Paused presentation resumed");
                var cloaked = DesktopPresentationPolicy.Decide(WindowPolicy.DesktopCompanion,
                    new(ForegroundKind.Desktop, true), true, true);
                Check.Equal(PresentationAction.Keep, cloaked.Action, "Cloaked window was forced visible");
                Check.Equal("ShellCloakingRespected", cloaked.Reason, "Missing cloaking reason");
            }),
            ["State checks raise only on a desktop transition or needed recovery"] = Sync(() =>
            {
                Check.True(DesktopPresentationPolicy.ShouldRaise(ForegroundKind.Desktop, ForegroundKind.OtherApplication,
                    PresentationState.Visible, false), "A silently observed desktop transition was ignored");
                Check.True(DesktopPresentationPolicy.ShouldRaise(ForegroundKind.Desktop, ForegroundKind.Desktop,
                    PresentationState.Minimized, false), "Minimized recovery depends on an event");
                Check.True(!DesktopPresentationPolicy.ShouldRaise(ForegroundKind.Desktop, ForegroundKind.Desktop,
                    PresentationState.Visible, false), "Stable visibility would continually reorder the window");
                Check.True(!DesktopPresentationPolicy.ShouldRaise(ForegroundKind.OtherApplication, ForegroundKind.Desktop,
                    PresentationState.Hidden, true), "Other application caused a raise");
                Check.True(!DesktopPresentationPolicy.ShouldRaise(ForegroundKind.Desktop, ForegroundKind.Desktop,
                    PresentationState.Cloaked, true), "A raise would bypass cloaking");
            }),
            ["Watchdog diagnostics do not turn stable checks into repeated transitions"] = Sync(() =>
            {
                var original = new PresentationSnapshot(PresentationState.Visible, "DesktopForeground",
                    ForegroundKind.Desktop, PresentationTrigger.ForegroundEvent, "WorkerW", 0, 250);
                Check.True(original.HasSameState(original with { Trigger = PresentationTrigger.StateWatchdog }),
                    "A trigger-only change would flood transition logs");
                Check.True(!original.HasSameState(original with { ForegroundWindowClass = "Progman" }),
                    "Changed native desktop evidence was lost");
                Check.True(!original.HasSameState(original with { CloakingFlags = 2 }),
                    "Changed DWM cloaking evidence was lost");
                Check.True(!original.HasSameState(original with { Order = new(12, 34, false, true) }),
                    "Changed ordering evidence was lost");
                using var order = JsonDocument.Parse(HostJson.Serialize(new DesktopOrderSnapshot(12, 34, false, true)));
                Check.True(!order.RootElement.TryGetProperty("raisedAnchorWindow", out _), "Obsolete raised-marker metadata remains");
            }),
            ["Presentation diagnostics distinguish cloak flags from visibility and foreground"] = Sync(() =>
            {
                var snapshot = new PresentationSnapshot(PresentationState.Cloaked, "ShellCloakingRespected",
                    ForegroundKind.Desktop, PresentationTrigger.StateWatchdog, "WorkerW", 2,
                    DesktopPresentationPolicy.StateWatchdogMilliseconds);
                using var json = JsonDocument.Parse(HostJson.Serialize(snapshot));
                Check.Equal("StateWatchdog", json.RootElement.GetProperty("trigger").GetString(), "Reconciliation source");
                Check.Equal(2u, json.RootElement.GetProperty("cloakingFlags").GetUInt32(), "Shell cloak bit");
                Check.Equal(250, json.RootElement.GetProperty("stateWatchdogIntervalMilliseconds").GetInt32(), "Watchdog cadence");
                Check.True(!json.RootElement.TryGetProperty("windowTitle", out _), "Window contents entered diagnostics");
            }),
            ["Desktop classification requires Shell ownership, not a class name alone"] = Sync(() =>
            {
                Check.Equal(ForegroundKind.Desktop, DesktopProbe.Classify(false, 2, 2, 1, "WorkerW"), "Shell WorkerW");
                Check.Equal(ForegroundKind.OtherApplication, DesktopProbe.Classify(false, 3, 2, 1, "WorkerW"), "Spoofed class name");
                Check.Equal(ForegroundKind.OtherApplication, DesktopProbe.Classify(false, 2, 2, 1, "CabinetWClass"), "File Explorer treated as desktop");
                Check.Equal(ForegroundKind.OtherApplication, DesktopProbe.Classify(false, 2, 2, 1, "Shell_TrayWnd"), "Taskbar treated as a confirmed desktop");
                Check.Equal(ForegroundKind.Host, DesktopProbe.Classify(false, 1, 2, 1, "Window"), "Host context");
                Check.Equal(ForegroundKind.Unknown, DesktopProbe.Classify(false, 0, 2, 1, ""), "Unknown process");
            }),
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
                    ProjectionSurface.ReportProcessFailure(kind, notices.Add, session.Fail);
                Check.True(notices.Count == 3 && !surface.Disposed && session.Status.State == ProjectionState.Active,
                    "A helper exit stopped the page or failed to notify the operator");
                ProjectionSurface.ReportProcessFailure(CoreWebView2ProcessFailedKind.RenderProcessExited, notices.Add, session.Fail);
                Check.True(surface.Disposed && session.Status.Failure?.Code == "RendererProcessFailed", "Renderer exit was ignored");
                ProjectionSurface.ReportProcessFailure((CoreWebView2ProcessFailedKind)(-1), notices.Add, session.Fail);
                Check.Equal(-1, session.Status.Failure?.NativeCode, "An unknown failure was treated as recoverable");
            },
            ["Local content stays in its selected directory"] = Sync(() =>
            {
                var content = ContentSource.Create(null);
                Check.Equal("LocalFile", content.Kind, "Default fixture kind");
                Check.Equal("index.html", content.DisplayName, "Local label exposed directory information");
                Check.True(content.AllowsNavigation(content.Uri.AbsoluteUri), "Default file blocked");
                Check.True(content.AllowsNavigation(new Uri(content.Uri, "next.html").AbsoluteUri), "Same-folder navigation blocked");
                Check.True(!content.AllowsNavigation(new Uri(content.Uri, "../outside.html").AbsoluteUri), "Directory escape accepted");
                Check.True(!content.AllowsNavigation("file://server/share/file.html"), "UNC navigation accepted");
                Check.True(!content.AllowsNavigation("javascript:alert(1)"), "Script navigation accepted");
            }),
            ["HTTPS content permits only the same origin"] = Sync(() =>
            {
                var source = ContentSource.Create("https://example.invalid/start?token=PRIVATE_VALUE");
                Check.Equal("https://example.invalid", source.DisplayName, "Source label exposed a path or query");
                Check.Equal("https://example.invalid:444", ContentSource.Create("https://example.invalid:444/secret#hidden").DisplayName,
                    "Source label lost a non-default port or exposed a fragment");
                Check.True(source.AllowsNavigation("https://EXAMPLE.invalid/next"), "Same origin blocked");
                Check.True(!source.AllowsNavigation("https://other.invalid/next"), "Foreign origin accepted");
                Check.True(!source.AllowsNavigation("https://example.invalid:444/next"), "Different port accepted");
                Check.True(!source.AllowsNavigation("http://example.invalid/next"), "Downgrade accepted");
                Check.ConfigurationFailure(() => ContentSource.Create("https://user:PRIVATE_VALUE@example.invalid/"), "InvalidSource");
                Check.ConfigurationFailure(() => ContentSource.Create("relative.html"), "InvalidSource");
            }),
            ["Earth uses the existing HTTPS entry without relaxing navigation"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--source", "https://earth.google.com/web/", "--describe"]);
                var source = ContentSource.Create(options.Source);
                Check.Equal("Https", source.Kind, "Earth content kind");
                Check.True(source.AllowsNavigation("https://earth.google.com/web/@0,0,0"), "Earth navigation blocked");
                Check.True(!source.AllowsNavigation("https://accounts.google.com/"), "Earth entry allowed another origin");
                Check.True(options.Describe && options.Backend == Backend.PreviewWindow, "Earth selection activated an overlay");
            }),
            ["Policy translates negative display origins correctly"] = Sync(() =>
            {
                var result = ProjectionPolicy.Evaluate(Request with { Region = new(10, 20, 320, 240) }, Local, Displays, true);
                Check.True(result.Failure is null && result.Plan is not null, "Valid plan refused");
                Check.Equal(new Rectangle(-1910, -80, 320, 240), result.Plan!.Bounds, "Physical region");
            }),
            ["Auto resolves without conflating local and remote sessions"] = Sync(() =>
            {
                foreach (var kind in new[] { SessionKind.Local, SessionKind.Remote })
                    Check.Equal(Backend.DesktopOverlay,
                        ProjectionPolicy.Evaluate(Request with { Backend = Backend.Auto }, Local with { Kind = kind }, Displays, true).Plan!.Backend,
                        "Auto backend");
            }),
            ["Unsupported modes are refused without fallback"] = Sync(() =>
            {
                Check.Equal("InteractionNotImplemented", ProjectionPolicy.Evaluate(Request with { Interaction = Interaction.Pointer }, Local, Displays, true).Failure!.Code, "Pointer-only refusal");
                Check.Equal("InvalidMode", ProjectionPolicy.Evaluate(Request with { Backend = (Backend)99 }, Local, Displays, true).Failure!.Code, "Invalid enum");
            }),
            ["Parented hosting is explicit, Local, Focused and Ordinary only"] = Sync(() =>
            {
                var request = Request with { Backend = Backend.WorkerWExperimental };
                Check.Equal(Backend.WorkerWExperimental, ProjectionPolicy.Evaluate(request, Local, Displays, true).Plan!.Backend,
                    "Explicit parented backend was replaced");
                Check.Equal("DesktopParentLocalOnly", ProjectionPolicy.Evaluate(request, Local with { Kind = SessionKind.Remote }, Displays, true).Failure!.Code,
                    "Remote session entered the parented experiment");
                Check.Equal("DesktopParentInteractionUnavailable", ProjectionPolicy.Evaluate(request with { Interaction = Interaction.Passive }, Local, Displays, true).Failure!.Code,
                    "Passive parented mode was silently substituted");
                Check.Equal("WindowPolicyBackendMismatch", ProjectionPolicy.Evaluate(request with { WindowPolicy = WindowPolicy.DesktopAnchoredExperimental }, Local, Displays, true).Failure!.Code,
                    "Parent attachment combined with top-level order correction");
                Check.Equal("QualificationConsentRequired", ProjectionPolicy.Evaluate(request with { AllowUnverified = false }, Local, Displays, true).Failure!.Code,
                    "Parent attachment bypassed consent");
                Check.Equal("SafetyControlUnavailable", ProjectionPolicy.Evaluate(request, Local, Displays, false).Failure!.Code,
                    "Parent attachment bypassed independent stop");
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
            ["Background requests are explicit, passive and Local only"] = Sync(() =>
            {
                Check.Equal(IconLayer.BehindIcons, HostOptions.Parse(["--icon-layer", "behindicons"]).IconLayer, "Named layer");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--icon-layer", "1"]), "InvalidIconLayer");
                var request = Request with { Backend = Backend.WorkerWExperimental, Interaction = Interaction.Passive, IconLayer = IconLayer.BehindIcons };
                foreach (var layout in Enum.GetValues<DisplayLayout>())
                    Check.Equal(IconLayer.BehindIcons, ProjectionPolicy.Evaluate(request with { Layout = layout }, Local, Displays, true).Plan!.IconLayer,
                        "Background layer was not preserved");
                foreach (var invalid in new[]
                {
                    request with { Backend = Backend.Auto }, request with { Backend = Backend.DesktopOverlay },
                    request with { Interaction = Interaction.Focused }, request with { Interaction = Interaction.Pointer },
                    request with { WindowPolicy = WindowPolicy.DesktopCompanion },
                })
                    Check.Equal("BackgroundModeMismatch", ProjectionPolicy.Evaluate(invalid, Local, Displays, true).Failure!.Code,
                        "Background request silently changed mode");
                Check.Equal("DesktopParentLocalOnly", ProjectionPolicy.Evaluate(request, Local with { Kind = SessionKind.Remote }, Displays, true).Failure!.Code,
                    "Background entered an unqualified remote session");
                Check.Equal("QualificationConsentRequired", ProjectionPolicy.Evaluate(request with { AllowUnverified = false }, Local, Displays, true).Failure!.Code,
                    "Background bypassed consent");
                Check.Equal("InvalidMode", ProjectionPolicy.Evaluate(request with { IconLayer = (IconLayer)99 }, Local, Displays, true).Failure!.Code,
                    "Unknown layer was accepted");
            }),
            ["Background layer and input survive validated lock resume"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                session.SelectModes(Backend.WorkerWExperimental, Interaction.Passive, iconLayer: IconLayer.BehindIcons);
                Check.True(session.Status.IconLayer == IconLayer.BehindIcons && session.Status.EffectiveBackend is null,
                    "Selecting a layer activated content or lost the selection");
                await session.StartAsync(Request with { Backend = Backend.WorkerWExperimental, Interaction = Interaction.Passive,
                    IconLayer = IconLayer.BehindIcons }, Local, Displays, true);
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, Displays, true);
                Check.True(session.Status.ResumeOnUnlock, "Background page was not retained");
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.True(session.Status.Plan!.IconLayer == IconLayer.BehindIcons && session.Status.Interaction == Interaction.Passive,
                    "Unlock changed layer or input");
                session.Suspend("UserPause");
                session.ChangeEnvironment("SessionUnlocked", Local, Displays, true);
                Check.Equal(ProjectionState.Suspended, session.Status.State, "Unlock overrode manual pause");
            },
            ["Safety readiness and explicit qualification consent are mandatory"] = Sync(() =>
            {
                Check.Equal("SafetyControlUnavailable", ProjectionPolicy.Evaluate(Request, Local, Displays, false).Failure!.Code, "Safety gate");
                Check.Equal("QualificationConsentRequired", ProjectionPolicy.Evaluate(Request with { AllowUnverified = false }, Local, Displays, true).Failure!.Code, "Consent gate");
            }),
            ["PerDisplay is explicit, Local, Focused, span-only and needs both layers"] = Sync(() =>
            {
                var options = HostOptions.Parse(["--backend", "WorkerWExperimental", "--layout", "SpanDisplays", "--icon-layer", "perdisplay",
                    "--foreground-monitors", "right, primary"]);
                Check.Equal(IconLayer.PerDisplay, options.IconLayer, "Named per-display layer");
                Check.True(options.ForegroundDisplays!.SequenceEqual(["right", "primary"]), "Foreground monitors were not parsed");
                Check.True(HostOptions.Parse([]).ForegroundDisplays is null, "Default options selected per-display layers");
                Check.ConfigurationFailure(() => HostOptions.Parse(["--foreground-monitors", "primary"]), "ForegroundDisplaysWithoutPerDisplay");
                foreach (var value in new[] { "", "primary,", "primary,primary" })
                    Check.ConfigurationFailure(() => HostOptions.Parse(["--icon-layer", "PerDisplay", "--foreground-monitors", value]), "InvalidForegroundMonitors");
                var request = PerDisplayRequest(["right"]);
                var plan = ProjectionPolicy.Evaluate(request, Local, PerDisplayDisplays, true).Plan!;
                Check.True(plan is { IconLayer: IconLayer.PerDisplay, Backend: Backend.WorkerWExperimental, Interaction: Interaction.Focused,
                    Layout: DisplayLayout.SpanDisplays }, "Per-display request changed mode");
                foreach (var invalid in new[]
                {
                    request with { Backend = Backend.Auto }, request with { Backend = Backend.DesktopOverlay },
                    request with { Interaction = Interaction.Passive }, request with { Interaction = Interaction.Pointer },
                    request with { WindowPolicy = WindowPolicy.DesktopAnchoredExperimental }, request with { Layout = DisplayLayout.SelectedDisplay },
                })
                    Check.Equal("PerDisplayModeMismatch", ProjectionPolicy.Evaluate(invalid, Local, PerDisplayDisplays, true).Failure!.Code,
                        "Per-display request silently changed mode");
                Check.Equal("ForegroundDisplaysWithoutPerDisplay", ProjectionPolicy.Evaluate(request with { IconLayer = IconLayer.AboveIcons },
                    Local, PerDisplayDisplays, true).Failure!.Code, "A uniform layer accepted a display selection");
                Check.Equal("DesktopParentLocalOnly", ProjectionPolicy.Evaluate(request, Local with { Kind = SessionKind.Remote }, PerDisplayDisplays, true).Failure!.Code,
                    "Per-display entered an unqualified remote session");
                Check.Equal("QualificationConsentRequired", ProjectionPolicy.Evaluate(request with { AllowUnverified = false }, Local, PerDisplayDisplays, true).Failure!.Code,
                    "Per-display bypassed consent");
                Check.Equal("SafetyControlUnavailable", ProjectionPolicy.Evaluate(request, Local, PerDisplayDisplays, false).Failure!.Code,
                    "Per-display bypassed the independent stop");
                foreach (var selection in new string[]?[] { null, [], ["missing"], ["primary", "primary"], ["primary", "left", "right"] })
                    Check.Equal("PerDisplaySelectionInvalid", ProjectionPolicy.Evaluate(request with { ForegroundDisplays = selection },
                        Local, PerDisplayDisplays, true).Failure!.Code, "An invalid per-display selection was accepted");
                Check.Equal(CapabilityState.Unverified, ProjectionPolicy.Capabilities(true)["perDisplayIconLayers"].State, "Per-display capability state");
            }),
            ["PerDisplay keeps the primary taskbar, fills secondaries and keeps the input window off-display"] = Sync(() =>
            {
                var plan = ProjectionPolicy.Evaluate(PerDisplayRequest(["right", "primary"]), Local, PerDisplayDisplays, true).Plan!;
                Check.True(plan.ForegroundDisplays!.SequenceEqual(["primary", "right"]), "Selection was not normalized to display order");
                Check.Equal(new Rectangle(-640, -240, 1280, 960), plan.Bounds, "Shared viewport with negative display origin");
                var layout = PerDisplayLayout.Create(plan).Layout!;
                Check.True(layout.Foreground.SequenceEqual([new Rectangle(640, 480, 640, 440), new Rectangle(640, 0, 640, 480)]) &&
                    layout.Background.SequenceEqual([new Rectangle(0, 0, 640, 480)]), "Full secondary versus primary working-area coverage");
                foreach (var point in new[] { new Point(640, 480), new Point(1279, 919), new Point(640, 0), new Point(1279, 479) })
                    Check.True(layout.ContainsForeground(point), "A foreground point was rejected");
                foreach (var point in new[] { new Point(10, 10), new Point(10, 450), new Point(100, 500), new Point(650, 930) })
                    Check.True(!layout.ContainsForeground(point), "Background, gap or primary taskbar accepted content input");
                var inset = plan with
                {
                    Displays = plan.Displays.Select(display => display.Primary ? display : display with
                    {
                        WorkingArea = new(display.Bounds.X + 20, display.Bounds.Y + 30, display.Bounds.Width - 20, display.Bounds.Height - 30),
                    }).ToArray(),
                };
                var insetLayout = PerDisplayLayout.Create(inset).Layout!;
                Check.True(insetLayout.Foreground.SequenceEqual(layout.Foreground) && insetLayout.Background.SequenceEqual(layout.Background),
                    "Secondary coverage followed taskbar placement");
                Check.Equal("PerDisplayDisplaysOverlap", PerDisplayLayout.Create(plan with
                    { Displays = [.. plan.Displays, plan.Displays[1] with { Id = "mirror" }] }).Failure!.Code, "Duplicated display accepted");
                DisplayArea[] wide =
                [
                    new("primary", true, new(0, 0, 20000, 1000), new(0, 0, 20000, 960), 96),
                    new("right", false, new(20000, 0, 20000, 1000), new(20000, 0, 20000, 1000), 96),
                ];
                Check.Equal("PerDisplayViewportTooLarge", ProjectionPolicy.Evaluate(PerDisplayRequest(["right"]), Local, wide, true).Failure!.Code,
                    "A viewport beyond 16-bit mouse coordinates was accepted");
                DisplayArea[] nearAnchor =
                [
                    new("primary", true, new(0, 0, 1000, 1000), new(0, 0, 1000, 960), 96),
                    new("far", false, new(-30500, -29500, 1000, 1000), new(-30500, -29500, 1000, 1000), 96),
                ];
                Check.Equal("PerDisplayRuntimeAnchorUnavailable", ProjectionPolicy.Evaluate(PerDisplayRequest(["far"]), Local, nearAnchor, true).Failure!.Code,
                    "The renderer input window could land on a display");
                Check.True(!new Rectangle(PerDisplayLayout.RuntimeAnchor, plan.Bounds.Size).IntersectsWith(plan.Bounds), "Anchor overlaps the viewport");
            }),
            ["PerDisplay stops only for the Bounds-sized renderer input window"] = Sync(() =>
            {
                var size = new Size(1280, 960);
                var projection = new Rectangle(-30000, -30000, 1280, 960);
                static RendererInputWindow Window(int x, int y, Size windowSize, bool onDisplay) =>
                    new(1, [x, y, windowSize.Width, windowSize.Height], onDisplay);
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
                var plan = ProjectionPolicy.Evaluate(PerDisplayRequest(["right", "primary"]), Local, PerDisplayDisplays, true).Plan!;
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
                await session.StartAsync(PerDisplayRequest(["right", "primary"]), Local, PerDisplayDisplays, true);
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, PerDisplayDisplays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, PerDisplayDisplays.Reverse().ToArray(), true);
                Check.True(session.Status.State == ProjectionState.Active &&
                    session.Status.Plan!.ForegroundDisplays!.SequenceEqual(["right", "primary"]), "Display enumeration order invalidated an unchanged selection");
            },
            ["PerDisplay selection survives validated lock resume and display loss stops it"] = async () =>
            {
                using (var rejected = new ProjectionSession(_ => throw new CheckException("Renderer factory ran for an invalid per-display request")))
                {
                    await rejected.StartAsync(PerDisplayRequest(["primary", "left", "right"]), Local, PerDisplayDisplays, true);
                    Check.Equal("PerDisplaySelectionInvalid", rejected.Status.Failure?.Code, "Invalid selection reached the renderer");
                }
                using var session = new ProjectionSession(_ => new FakeSurface());
                session.SelectModes(Backend.WorkerWExperimental, Interaction.Focused, layout: DisplayLayout.SpanDisplays, iconLayer: IconLayer.PerDisplay);
                await session.StartAsync(PerDisplayRequest(["right"]), Local, PerDisplayDisplays, true);
                Check.Equal(ProjectionState.Active, session.Status.State, "Per-display activation");
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, PerDisplayDisplays, true);
                Check.True(session.Status.ResumeOnUnlock, "The per-display page was not retained");
                session.ChangeEnvironment("SessionUnlocked", Local, PerDisplayDisplays, true);
                Check.True(session.Status is { State: ProjectionState.Active, IconLayer: IconLayer.PerDisplay } &&
                    session.Status.Plan!.ForegroundDisplays!.SequenceEqual(["right"]), "Unlock changed the per-display selection");
                session.ChangeEnvironment("SessionLocked", Local with { Unlocked = false }, PerDisplayDisplays, true);
                session.ChangeEnvironment("SessionUnlocked", Local, PerDisplayDisplays.Where(display => display.Id != "left").ToArray(), true);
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
            ["Default sizing fits the minimum working area"] = Sync(() =>
            {
                var area = new DisplayArea("small", true, new Rectangle(0, 0, 320, 240), new Rectangle(0, 0, 320, 240), 96);
                Check.Equal(area.WorkingArea, ProjectionPolicy.Evaluate(Request, Local, [area], true).Plan!.Bounds, "Minimum default region");
            }),
            ["Rejected requests never create a renderer"] = async () =>
            {
                using var session = new ProjectionSession(_ => throw new CheckException("Renderer factory ran for an invalid request"));
                await session.StartAsync(Request with { Interaction = Interaction.Pointer }, Local, Displays, true);
                Check.Equal(ProjectionState.Degraded, session.Status.State, "Rejected state");
                Check.True(session.Status.EffectiveBackend is null, "False effective backend");
            },
            ["Pending selections are reported without starting a surface"] = Sync(() =>
            {
                using var session = new ProjectionSession(_ => throw new CheckException("Selection created a renderer"));
                session.SelectModes(Backend.DesktopOverlay, Interaction.Passive);
                Check.Equal(Backend.DesktopOverlay, session.Status.RequestedBackend, "Pending backend");
                Check.Equal(Interaction.Passive, session.Status.Interaction, "Pending interaction");
                Check.True(session.Status.EffectiveBackend is null, "Selection claimed an active backend");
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
                    "Parenting escaped its experimental adapter");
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
                Check.True(session.Status.EffectiveBackend is null && surface.Hidden && surface.Disposed, "Pause cleanup");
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
                var second = new FakeSurface();
                var queue = new Queue<FakeSurface>([first, second]);
                using var session = new ProjectionSession(_ => queue.Dequeue());
                await session.StartAsync(Request, Local, Displays, true);
                var states = new List<ProjectionState>();
                session.Changed += status => states.Add(status.State);
                await session.StartAsync(Request, Local, Displays, true);
                Check.True(states.SequenceEqual([ProjectionState.Probing, ProjectionState.Attaching, ProjectionState.Active]),
                    "Retired surface callbacks changed the replacement state");
                Check.True(first.Disposed && second.Shown == 1, "Replacement ownership");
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
                await session.StartAsync(Request with { Backend = Backend.DesktopOverlay }, Local, Displays, true);
                var generation = session.Status.Generation;
                pending.SetResult();
                await initial;
                Check.Equal(0, first.Shown, "Old generation became visible");
                Check.Equal(generation, session.Status.Generation, "Old generation changed current status");
                Check.Equal(Backend.DesktopOverlay, session.Status.EffectiveBackend, "Replacement backend");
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
                    await session.StartAsync(Request with { Backend = Backend.DesktopOverlay, Layout = layout },
                        Local, Displays, true);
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
                    Check.Equal("DisplayDpiUnavailable", ProjectionPolicy.Evaluate(
                        Request with { Backend = Backend.DesktopOverlay, Layout = layout }, Local, invalid, true).Failure!.Code,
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
                    first.RaisePresentation(new(PresentationState.Visible, "Retired", ForegroundKind.Desktop));
                    Check.Equal(generation, session.Status.Generation, "Retired completion changed the new generation");
                    Check.True(first.Shown == 0 && second.Shown == 1 && session.Status.State == ProjectionState.Active,
                        "Late callbacks resurrected or interrupted content");
                }
            },
            ["Presentation changes keep renderer state and become inert after pause"] = async () =>
            {
                var surface = new FakeSurface();
                using var session = new ProjectionSession(_ => surface);
                await session.StartAsync(Request with { Backend = Backend.DesktopOverlay, WindowPolicy = WindowPolicy.DesktopCompanion }, Local, Displays, true);
                surface.RaisePresentation(new(PresentationState.Hidden, "OtherApplicationForeground", ForegroundKind.OtherApplication));
                Check.Equal(ProjectionState.Active, session.Status.State, "Policy hiding destroyed the session");
                Check.Equal(WindowPolicy.DesktopCompanion, session.Status.WindowPolicy, "Policy omitted from status");
                Check.Equal(PresentationState.Hidden, session.Status.Presentation!.State, "Hidden state not reported");
                session.Suspend("EmergencyHotkey");
                surface.RaisePresentation(new(PresentationState.Visible, "DesktopForeground", ForegroundKind.Desktop));
                Check.True(session.Status.Presentation is null && session.Status.State == ProjectionState.Suspended, "Paused session was resurrected by presentation");
            },
            ["Status schema is explicit and does not include content secrets"] = async () =>
            {
                using var session = new ProjectionSession(_ => new FakeSurface());
                await session.StartAsync(Request, Local, Displays, true);
                using var json = JsonDocument.Parse(HostJson.Serialize(session.Status));
                Check.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32(), "Schema version");
                Check.Equal("Active", json.RootElement.GetProperty("state").GetString(), "State representation");
                Check.True(json.RootElement.GetProperty("experimental").GetBoolean(), "Missing qualification boundary");
                Check.Equal("Unverified", json.RootElement.GetProperty("capabilities").GetProperty("ime").GetProperty("state").GetString(), "False IME qualification");
                Check.True(!json.RootElement.TryGetProperty("source", out _), "Content URI exposed in status");
                Check.True(!json.RootElement.GetProperty("plan").TryGetProperty("foregroundDisplays", out _),
                    "A uniform plan gained a per-display field");
            },
        };

        foreach (var (name, run) in cases)
        {
            await run();
            Console.WriteLine("PASS: " + name);
        }
        Console.WriteLine($"{cases.Count} controlled policy/lifecycle checks passed.");
    }

    private static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };

    private sealed class FakeSurface : IProjectionSurface
    {
        public event Action<Failure>? Faulted;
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
        public void RaiseClose() => CloseRequested?.Invoke();
        public void RaisePresentation(PresentationSnapshot value)
        {
            Presentation = value;
            PresentationChanged?.Invoke(value);
        }
    }
}
