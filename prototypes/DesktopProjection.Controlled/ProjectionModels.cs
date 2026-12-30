using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopProjection.Controlled;

internal enum Backend { Auto, PreviewWindow, DesktopOverlay, WorkerWExperimental }
internal enum Interaction { Passive, Pointer, Focused }
internal enum SessionKind { Unknown, Local, Remote }
internal enum ProjectionState { Stopped, Probing, Attaching, Active, Suspended, Degraded }
internal enum CapabilityState { Supported, Unsupported, Unverified }
internal enum WindowPolicy { Ordinary, DesktopCompanion, DesktopAnchoredExperimental }
internal enum DisplayLayout { SelectedDisplay, SpanDisplays }
internal enum IconLayer { AboveIcons, BehindIcons, PerDisplay }
internal enum ForegroundKind { Unknown, Desktop, Host, OtherApplication }
internal enum PresentationState { NotShown, Visible, Hidden, Minimized, Cloaked, Unavailable }
internal enum PresentationAction { Keep, Show, Hide }
internal enum PresentationTrigger { Initial, ForegroundEvent, WindowMessage, StateWatchdog, DesktopOrderEvent }

internal sealed record DesktopSnapshot(ForegroundKind Foreground, bool ShellAvailable, string? ForegroundWindowClass = null,
    long ShellWindow = 0);
internal sealed record DesktopOrderSnapshot(long AnchorWindow, long ShellWindow, bool SurfaceTopmost, bool AboveShell,
    bool DesktopRaised = false);
internal sealed record PresentationSnapshot(PresentationState State, string Reason, ForegroundKind Foreground,
    PresentationTrigger Trigger = PresentationTrigger.Initial, string? ForegroundWindowClass = null,
    uint CloakingFlags = 0, int StateWatchdogIntervalMilliseconds = 0, DesktopOrderSnapshot? Order = null,
    long ParentWindow = 0, long IconWindow = 0, long WallpaperWindow = 0)
{
    public bool HasSameState(PresentationSnapshot other) =>
        State == other.State && Reason == other.Reason && Foreground == other.Foreground &&
        ForegroundWindowClass == other.ForegroundWindowClass && CloakingFlags == other.CloakingFlags &&
        StateWatchdogIntervalMilliseconds == other.StateWatchdogIntervalMilliseconds && Order == other.Order &&
        ParentWindow == other.ParentWindow && IconWindow == other.IconWindow && WallpaperWindow == other.WallpaperWindow;
}
internal sealed record PresentationDecision(PresentationAction Action, string Reason);

internal static class DesktopPresentationPolicy
{
    internal const int EventDelayMilliseconds = 75;
    internal const int StateWatchdogMilliseconds = 250;

    public static bool IsCompanion(WindowPolicy policy) =>
        policy is WindowPolicy.DesktopCompanion or WindowPolicy.DesktopAnchoredExperimental;

    public static PresentationDecision Decide(WindowPolicy policy, DesktopSnapshot desktop, bool armed, bool cloaked)
    {
        if (!armed) return new(PresentationAction.Keep, "PresentationDisarmed");
        if (policy == WindowPolicy.Ordinary) return new(PresentationAction.Keep, "OrdinaryWindow");
        if (!Enum.IsDefined(policy)) return new(PresentationAction.Hide, "WindowPolicyUnknown");
        if (cloaked) return new(PresentationAction.Keep, "ShellCloakingRespected");
        if (!desktop.ShellAvailable) return new(PresentationAction.Hide, "DesktopShellUnavailable");
        if (policy == WindowPolicy.DesktopAnchoredExperimental)
            return new(PresentationAction.Show, "DesktopResident");
        return desktop.Foreground switch
        {
            ForegroundKind.Desktop => new(PresentationAction.Show, "DesktopForeground"),
            ForegroundKind.Host => new(PresentationAction.Show, "HostForeground"),
            ForegroundKind.OtherApplication => new(PresentationAction.Hide, "OtherApplicationForeground"),
            _ => new(PresentationAction.Hide, "ForegroundUnknown"),
        };
    }

    public static bool ShouldRaise(ForegroundKind foreground, ForegroundKind previousForeground,
        PresentationState state, bool requested) =>
        foreground == ForegroundKind.Desktop && state != PresentationState.Cloaked &&
        (requested || previousForeground != ForegroundKind.Desktop || state != PresentationState.Visible);
}

internal sealed record Failure(string Code, string Message, int? NativeCode = null);
internal sealed class ConfigurationException(Failure failure) : Exception(failure.Message)
{
    public Failure Failure { get; } = failure;
}
internal sealed class SurfaceException(Failure failure) : Exception(failure.Message)
{
    public Failure Failure { get; } = failure;
}

internal sealed record SessionSnapshot(int SessionId, SessionKind Kind, bool Connected, bool Unlocked, Failure? Failure = null)
{
    public bool CanInteract => Kind is SessionKind.Local or SessionKind.Remote && Connected && Unlocked && Failure is null;
}

internal sealed record DisplayArea(string Id, bool Primary, Rectangle Bounds, Rectangle WorkingArea, uint Dpi);
internal sealed record Region(int X, int Y, int Width, int Height);
internal sealed record ProjectionRequest(Backend Backend, Interaction Interaction, string? DisplayId, Region? Region, bool AllowUnverified,
    WindowPolicy WindowPolicy = WindowPolicy.Ordinary, DisplayLayout Layout = DisplayLayout.SelectedDisplay,
    IconLayer IconLayer = IconLayer.AboveIcons, IReadOnlyList<string>? ForegroundDisplays = null);
// ForegroundDisplays is set only for PerDisplay: those displays are above icons, the others behind them.
internal sealed record ProjectionPlan(Backend Backend, Interaction Interaction, string? DisplayId, Rectangle Bounds,
    IReadOnlyList<DisplayArea> Displays, WindowPolicy WindowPolicy = WindowPolicy.Ordinary,
    DisplayLayout Layout = DisplayLayout.SelectedDisplay, IconLayer IconLayer = IconLayer.AboveIcons,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ForegroundDisplays = null);
internal sealed record Capability(CapabilityState State, string Reason);

internal sealed record ProjectionStatus(
    int SchemaVersion,
    Backend RequestedBackend,
    Backend? EffectiveBackend,
    Interaction Interaction,
    ProjectionState State,
    SessionSnapshot Session,
    long Generation,
    string Reason,
    Failure? Failure,
    ProjectionPlan? Plan,
    string? WebViewRuntime,
    IReadOnlyDictionary<string, Capability> Capabilities,
    WindowPolicy WindowPolicy = WindowPolicy.Ordinary,
    PresentationSnapshot? Presentation = null,
    DisplayLayout Layout = DisplayLayout.SelectedDisplay,
    bool ResumeOnUnlock = false, IconLayer IconLayer = IconLayer.AboveIcons)
{
    public bool Experimental => true;
}

internal static class HostJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static void WriteFailure(Failure failure) =>
        Console.Error.WriteLine(Serialize(new { schemaVersion = 1, failure }));
}

internal static class ProjectionPolicy
{
    public static (ProjectionPlan? Plan, Failure? Failure) Evaluate(
        ProjectionRequest request, SessionSnapshot session, IReadOnlyList<DisplayArea> displays, bool safetyReady)
    {
        if (!Enum.IsDefined(request.Backend) || !Enum.IsDefined(request.Interaction) ||
            !Enum.IsDefined(request.WindowPolicy) || !Enum.IsDefined(request.Layout) || !Enum.IsDefined(request.IconLayer))
            return (null, new("InvalidMode", "Select a defined backend and interaction mode."));
        if (request.IconLayer == IconLayer.PerDisplay)
        {
            if (request.Backend != Backend.WorkerWExperimental || request.Interaction != Interaction.Focused ||
                request.WindowPolicy != WindowPolicy.Ordinary || request.Layout != DisplayLayout.SpanDisplays)
                return (null, new("PerDisplayModeMismatch", "PerDisplay requires WorkerWExperimental, Focused, Ordinary and SpanDisplays; gestures must start above icons."));
        }
        else if (request.ForegroundDisplays is not null)
            return (null, new("ForegroundDisplaysWithoutPerDisplay", "Foreground display selection applies only to the PerDisplay icon layer."));
        if (request.IconLayer == IconLayer.BehindIcons &&
            (request.Backend != Backend.WorkerWExperimental || request.Interaction != Interaction.Passive ||
             request.WindowPolicy != WindowPolicy.Ordinary))
            return (null, new("BackgroundModeMismatch", "BehindIcons requires the explicit Local parent backend, Passive interaction and Ordinary window policy."));
        if (request.Backend == Backend.WorkerWExperimental &&
            request.IconLayer == IconLayer.AboveIcons && request.Interaction != Interaction.Focused)
            return (null, new("DesktopParentInteractionUnavailable", "The parented experiment currently permits only unqualified native Focused input."));
        if (request.Interaction == Interaction.Pointer)
            return (null, new("InteractionNotImplemented", "Nonactivating pointer-only interaction is not implemented; select Passive or Focused."));
        if (DesktopPresentationPolicy.IsCompanion(request.WindowPolicy) &&
            request.Backend is not (Backend.Auto or Backend.DesktopOverlay))
            return (null, new("WindowPolicyBackendMismatch", "Companion policies require Auto or DesktopOverlay; other backends use Ordinary."));
        if (!session.CanInteract)
            return (null, session.Failure ?? new("SessionUnavailable", "The session must be known, connected, and unlocked before starting a surface."));
        if (request.Backend == Backend.WorkerWExperimental && session.Kind != SessionKind.Local)
            return (null, new("DesktopParentLocalOnly", "The existing-Progman attachment experiment is Local only."));
        if (!safetyReady)
            return (null, new("SafetyControlUnavailable", "Register the native stop hotkey and session observer before starting."));
        if (!request.AllowUnverified)
            return (null, new("QualificationConsentRequired", "Explicitly acknowledge that native input and desktop behavior remain unqualified."));

        var backend = request.Backend == Backend.Auto ? Backend.DesktopOverlay : request.Backend;
        if (request.Layout == DisplayLayout.SpanDisplays)
        {
            if (backend is not (Backend.DesktopOverlay or Backend.WorkerWExperimental))
                return (null, new("LayoutBackendMismatch", "SpanDisplays requires an overlay or the explicit parented experiment."));
            if (request.DisplayId is not null || request.Region is not null)
                return (null, new("SpanSelectionConflict", "SpanDisplays uses all current displays; do not supply a monitor or region."));
            if (displays.Count == 0)
                return (null, new("DisplayUnavailable", "No current displays are available."));
            if (displays.Any(display => display.Dpi == 0))
                return (null, new("DisplayDpiUnavailable", "Every selected display needs a known effective DPI."));
            if (displays.Any(display => display.Bounds.Width <= 0 || display.Bounds.Height <= 0 ||
                display.WorkingArea.Width <= 0 || display.WorkingArea.Height <= 0 ||
                (long)display.Bounds.X + display.Bounds.Width > int.MaxValue ||
                (long)display.Bounds.Y + display.Bounds.Height > int.MaxValue ||
                display.WorkingArea.X < display.Bounds.X || display.WorkingArea.Y < display.Bounds.Y ||
                (long)display.WorkingArea.X + display.WorkingArea.Width > (long)display.Bounds.X + display.Bounds.Width ||
                (long)display.WorkingArea.Y + display.WorkingArea.Height > (long)display.Bounds.Y + display.Bounds.Height))
                return (null, new("InvalidDisplayLayout", "Display working areas must be nonempty and inside valid physical display bounds."));
            var left = displays.Min(display => (long)display.Bounds.X);
            var top = displays.Min(display => (long)display.Bounds.Y);
            var width = displays.Max(display => (long)display.Bounds.X + display.Bounds.Width) - left;
            var height = displays.Max(display => (long)display.Bounds.Y + display.Bounds.Height) - top;
            if (width < 320 || height < 240 || width > int.MaxValue || height > int.MaxValue)
                return (null, new("InvalidDisplayLayout", "The shared viewport has an unsupported physical size."));
            var plan = new ProjectionPlan(backend, request.Interaction, null,
                new((int)left, (int)top, (int)width, (int)height), displays.ToArray(),
                request.WindowPolicy, request.Layout, request.IconLayer);
            if (request.IconLayer != IconLayer.PerDisplay) return (plan, null);
            var perDisplay = PerDisplayLayout.Create(plan with { ForegroundDisplays = request.ForegroundDisplays });
            return (perDisplay.Layout?.Plan, perDisplay.Failure);
        }

        var display = displays.FirstOrDefault(d => request.DisplayId is null ? d.Primary : d.Id == request.DisplayId);
        if (display is null)
            return (null, new("DisplayUnavailable", $"Requested display: {request.DisplayId ?? "primary"}. Available: {string.Join(", ", displays.Select(d => d.Id).DefaultIfEmpty("none"))}."));
        if (display.Dpi == 0)
            return (null, new("DisplayDpiUnavailable", "The selected display needs a known effective DPI."));
        var area = display.WorkingArea;
        if (area.Width < 320 || area.Height < 240)
            return (null, new("DisplayTooSmall", "The display working area must be at least 320 by 240 physical pixels."));

        var paddingX = Math.Min(24, (area.Width - 320) / 2);
        var paddingY = Math.Min(24, (area.Height - 240) / 2);
        var region = request.Region ?? new Region(paddingX, paddingY,
            Math.Min(900, area.Width - 2 * paddingX), Math.Min(600, area.Height - 2 * paddingY));
        if (region.X < 0 || region.Y < 0 || region.Width < 320 || region.Height < 240 ||
            (long)region.X + region.Width > area.Width || (long)region.Y + region.Height > area.Height ||
            (long)area.X + region.X + region.Width > int.MaxValue ||
            (long)area.Y + region.Y + region.Height > int.MaxValue)
            return (null, new("InvalidRegion", "The region must be at least 320 by 240 pixels and entirely inside the selected working area."));

        return (new(backend, request.Interaction, display.Id,
            new Rectangle(area.X + region.X, area.Y + region.Y, region.Width, region.Height),
            [display], request.WindowPolicy, IconLayer: request.IconLayer), null);
    }

    public static IReadOnlyDictionary<string, Capability> Capabilities(bool safetyReady) =>
        new Dictionary<string, Capability>
        {
            ["render"] = new(CapabilityState.Unverified, "Owned windowed WebView2 path; environment-specific qualification is pending."),
            ["mouse"] = new(CapabilityState.Unverified, "Native window input; PerDisplay uses WebView2 mouse routing and retains foreground capture through release or cancellation."),
            ["wheel"] = new(CapabilityState.Unverified, "Native window input or PerDisplay WebView2 routing; physical-input cases are pending."),
            ["keyboard"] = new(CapabilityState.Unverified, "Normal focused WebView2 path; exact native counts are pending."),
            ["ime"] = new(CapabilityState.Unverified, "Native focus path; CJK composition qualification is pending."),
            ["touch"] = new(CapabilityState.Unverified, "Device and remote-redirection qualification is pending."),
            ["pen"] = new(CapabilityState.Unverified, "Device and remote-redirection qualification is pending."),
            ["passiveHitTesting"] = new(CapabilityState.Unverified, "Layered-window pass-through is configured; native desktop cases remain pending."),
            ["shellAttachment"] = new(CapabilityState.Unverified, "Explicit Local existing-Progman attachment; matching DPI and rollback required. No Shell styles/order or raw-input forwarding."),
            ["pointerOnly"] = new(CapabilityState.Unsupported, "Nonactivating pointer-only mode is deferred."),
            ["desktopCompanion"] = new(CapabilityState.Unverified, "Optional foreground-driven visibility; not Shell attachment or certified Win+D behavior."),
            ["desktopAnchoring"] = new(CapabilityState.Unverified, "Explicit persistent desktop-band experiment; ownerless content, verified placement or visible failure, not native-input certification."),
            ["sharedSpan"] = new(CapabilityState.Unverified, "One working-area-masked viewport; the recorded anchored Win+D run fails with DesktopSurfaceCovered."),
            ["backgroundLayer"] = new(CapabilityState.Unverified, "Explicit wallpaper preparation and disabled Passive content below icons; scoped Local evidence only."),
            ["perDisplayIconLayers"] = new(CapabilityState.Unverified, "Explicit PerDisplay mode: one composition scene, selected displays above icons with native input, the rest behind usable icons; scoped Local evidence only. Browser-native pop-ups, tooltips and select lists are not visible."),
            ["emergencyControl"] = new(safetyReady ? CapabilityState.Supported : CapabilityState.Unsupported,
                safetyReady ? "Native control and pause hotkey are available independently of content." : "Native safety controls are not ready."),
        };
}
