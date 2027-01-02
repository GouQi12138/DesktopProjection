using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopProjection;

internal enum Placement { Preview, AboveIcons, BehindIcons, Mixed }
internal enum DisplayLayout { SelectedDisplay, SpanDisplays }
internal enum ContentPreset { WebPage, GoogleEarth, FileExplorer, TaskManager }
internal enum DisplayMode { Off, Interactive, Background }
internal enum SessionKind { Unknown, Local, Remote }
internal enum ProjectionState { Stopped, Probing, Attaching, Active, Suspended, Degraded }
internal enum PresentationState { Hidden, Visible, Minimized }

internal static class ProjectionNames
{
    public const string App = "DesktopProjection";

    public static string Label(Placement placement) => placement switch
    {
        Placement.Preview => "Preview window",
        Placement.AboveIcons => "Desktop, above icons",
        Placement.BehindIcons => "Desktop, behind icons",
        Placement.Mixed => "Desktop, mixed by display",
        _ => throw new ArgumentOutOfRangeException(nameof(placement)),
    };

    public static string Label(ContentPreset preset) => preset switch
    {
        ContentPreset.WebPage => "Web page or local file",
        ContentPreset.GoogleEarth => "Google Earth",
        ContentPreset.FileExplorer => "File Explorer",
        ContentPreset.TaskManager => "Task Manager",
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };

    public static string Label(DisplayMode mode) => mode switch
    {
        DisplayMode.Off => "Off",
        DisplayMode.Interactive => "Above icons · interactive",
        DisplayMode.Background => "Behind icons · background only",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}

// The window handles are Explorer's, for a page attached to the desktop.
internal sealed record PresentationSnapshot(PresentationState State, long ParentWindow = 0, long IconWindow = 0, long WallpaperWindow = 0);

internal sealed record Failure(string Code, string Message, int? NativeCode = null);
internal sealed class ConfigurationException(Failure failure) : Exception(failure.Message)
{
    public Failure Failure { get; } = failure;
}
internal sealed class SurfaceException(Failure failure) : Exception(failure.Message)
{
    public Failure Failure { get; } = failure;
}

internal sealed record SessionSnapshot(int SessionId, SessionKind Kind, bool Connected, bool Unlocked, Failure? Failure = null, bool Elevated = false)
{
    public bool CanInteract => Kind is SessionKind.Local or SessionKind.Remote && Connected && Unlocked && Failure is null;
}

internal sealed record DisplayArea(string Id, bool Primary, Rectangle Bounds, Rectangle WorkingArea, uint Dpi);
internal sealed record Region(int X, int Y, int Width, int Height);

// ForegroundDisplays is set only for Mixed: those displays show the page above the icons, the others behind them.
internal sealed record ProjectionRequest(Placement Placement, DisplayLayout Layout, string? DisplayId, Region? Region,
    bool AttachmentApproved, IReadOnlyList<string>? ForegroundDisplays = null,
    IReadOnlyList<string>? TargetDisplays = null, ContentPreset Preset = ContentPreset.WebPage)
{
    public static ProjectionRequest Desktop(IEnumerable<(string Id, DisplayMode Mode)> choices)
    {
        var selected = choices.Where(choice => choice.Mode != DisplayMode.Off).ToArray();
        var interactive = selected.Where(choice => choice.Mode == DisplayMode.Interactive).Select(choice => choice.Id).ToArray();
        var placement = interactive.Length == selected.Length ? Placement.AboveIcons
            : interactive.Length == 0 ? Placement.BehindIcons : Placement.Mixed;
        if (selected.Length == 1)
            return new(placement, DisplayLayout.SelectedDisplay, selected[0].Id, null, false);
        return new(placement, DisplayLayout.SpanDisplays, null, null, false,
            placement == Placement.Mixed ? interactive : null, selected.Select(choice => choice.Id).ToArray());
    }

    public DisplayMode ModeFor(DisplayArea display)
    {
        var selected = Layout == DisplayLayout.SelectedDisplay
            ? (DisplayId is null ? display.Primary : display.Id == DisplayId)
            : TargetDisplays is null || TargetDisplays.Contains(display.Id);
        if (!selected) return DisplayMode.Off;
        return Placement == Placement.BehindIcons || Placement == Placement.Mixed && ForegroundDisplays?.Contains(display.Id) != true
            ? DisplayMode.Background : DisplayMode.Interactive;
    }
}

internal sealed record ProjectionPlan(Placement Placement, DisplayLayout Layout, string? DisplayId, Rectangle Bounds,
    IReadOnlyList<DisplayArea> Displays,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ForegroundDisplays = null,
    ContentPreset Preset = ContentPreset.WebPage)
{
    public Rectangle Coverage(DisplayArea display) => Rectangle.Intersect(Bounds, display.WorkingArea);

    public Placement PlacementFor(DisplayArea display) => Placement != Placement.Mixed ? Placement :
        ForegroundDisplays!.Contains(display.Id) ? Placement.AboveIcons : Placement.BehindIcons;
}

internal sealed record ProjectionStatus(
    int SchemaVersion,
    Placement Placement,
    DisplayLayout Layout,
    ProjectionState State,
    string Reason,
    Failure? Failure,
    SessionSnapshot Session,
    long Generation,
    ProjectionPlan? Plan,
    string? WebViewRuntime,
    PresentationSnapshot? Presentation,
    bool ResumeOnUnlock);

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
    // Null leaves the choice to the user.
    public static DisplayLayout? RequiredLayout(Placement placement) => placement switch
    {
        Placement.Preview => DisplayLayout.SelectedDisplay,
        Placement.Mixed => DisplayLayout.SpanDisplays,
        _ => null,
    };

    public static Failure LayoutUnavailable(Placement placement) => new("LayoutUnavailable",
        placement == Placement.Preview ? "The preview window uses one display." : "Mixed placement spans the selected displays.");

    public static (ProjectionPlan? Plan, Failure? Failure) Evaluate(
        ProjectionRequest request, SessionSnapshot session, IReadOnlyList<DisplayArea> displays, bool safetyReady)
    {
        if (!Enum.IsDefined(request.Placement) || !Enum.IsDefined(request.Layout) || !Enum.IsDefined(request.Preset))
            return (null, new("InvalidMode", "Select a listed placement and display layout."));
        if (request.Preset == ContentPreset.TaskManager && !session.Elevated)
            return (null, new("AdministratorRequired", "Exit and run DesktopProjection as administrator to project Windows Task Manager."));
        if (request.Preset != ContentPreset.TaskManager && session.Elevated)
            return (null, new("StandardUserRequired", "Only Task Manager can run here. Reopen DesktopProjection without administrator rights for other content."));
        if (request.Preset != ContentPreset.WebPage && request.Region is not null)
            return (null, new("PresetRegionConflict", "Only a custom web page accepts a region."));
        if (RequiredLayout(request.Placement) is { } required && request.Layout != required)
            return (null, LayoutUnavailable(request.Placement));
        if (request.ForegroundDisplays is not null && request.Placement != Placement.Mixed)
            return (null, new("ForegroundDisplaysWithoutMixed", "Displays above the icons can be selected only for mixed placement."));
        if (request.TargetDisplays is { } targets)
        {
            if (request.Layout != DisplayLayout.SpanDisplays || targets.Count == 0)
                return (null, new("DisplayUnavailable", "Choose at least one display for the projection."));
            var chosen = displays.Where(display => targets.Contains(display.Id)).ToArray();
            if (chosen.Length != targets.Count || targets.Distinct(StringComparer.Ordinal).Count() != targets.Count)
                return (null, new("DisplayUnavailable", "A selected display is not connected. Choose the displays again."));
            displays = chosen;
        }
        if (!session.CanInteract)
            return (null, session.Failure ?? new("SessionUnavailable", "The Windows session must be connected and unlocked."));
        if (request.Placement != Placement.Preview && session.Kind != SessionKind.Local)
            return (null, new("LocalSessionRequired", "Desktop placement works only in a local session. Use the preview window instead."));
        if (!safetyReady)
            return (null, new("SafetyControlUnavailable", "Register the stop hotkey before starting."));
        if (request.Placement != Placement.Preview && !request.AttachmentApproved)
            return (null, new("AttachmentApprovalRequired", "Approve attaching to Explorer before starting."));

        if (request.Layout == DisplayLayout.SpanDisplays)
        {
            if (request.DisplayId is not null || request.Region is not null)
                return (null, new("SpanSelectionConflict", "A span cannot also specify a single display or region."));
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
            var left = displays.Min(display => display.WorkingArea.Left);
            var top = displays.Min(display => display.WorkingArea.Top);
            var right = displays.Max(display => display.WorkingArea.Right);
            var bottom = displays.Max(display => display.WorkingArea.Bottom);
            // Align the page before Chromium lays it out. Staggered displays keep
            // their offsets instead of shrinking the page to a narrow overlap.
            if (request.Preset is ContentPreset.WebPage or ContentPreset.GoogleEarth)
            {
                var first = displays[0].Bounds;
                if (displays.All(d => d.Bounds.Top == first.Top && d.Bounds.Bottom == first.Bottom))
                {
                    top = displays.Max(d => d.WorkingArea.Top);
                    bottom = displays.Min(d => d.WorkingArea.Bottom);
                }
                else if (displays.All(d => d.Bounds.Left == first.Left && d.Bounds.Right == first.Right))
                {
                    left = displays.Max(d => d.WorkingArea.Left);
                    right = displays.Min(d => d.WorkingArea.Right);
                }
            }
            var width = (long)right - left;
            var height = (long)bottom - top;
            if (width < 320 || height < 240 || width > int.MaxValue || height > int.MaxValue)
                return (null, new("InvalidDisplayLayout", "The shared viewport has an unsupported physical size."));
            var plan = new ProjectionPlan(request.Placement, request.Layout, null,
                new(left, top, (int)width, (int)height), displays.ToArray(), request.ForegroundDisplays, request.Preset);
            if (request.Placement != Placement.Mixed) return (plan, null);
            var perDisplay = PerDisplayLayout.Create(plan);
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

        // By default a page fills the working area on the desktop, and a preview opens smaller.
        var paddingX = Math.Min(24, (area.Width - 320) / 2);
        var paddingY = Math.Min(24, (area.Height - 240) / 2);
        var region = request.Region ?? (request.Placement != Placement.Preview ? new Region(0, 0, area.Width, area.Height)
            : new Region(paddingX, paddingY, Math.Min(900, area.Width - 2 * paddingX), Math.Min(600, area.Height - 2 * paddingY)));
        if (region.X < 0 || region.Y < 0 || region.Width < 320 || region.Height < 240 ||
            (long)region.X + region.Width > area.Width || (long)region.Y + region.Height > area.Height ||
            (long)area.X + region.X + region.Width > int.MaxValue ||
            (long)area.Y + region.Y + region.Height > int.MaxValue)
            return (null, new("InvalidRegion", "The region must be at least 320 by 240 pixels and entirely inside the selected working area."));

        return (new(request.Placement, request.Layout, display.Id,
            new Rectangle(area.X + region.X, area.Y + region.Y, region.Width, region.Height), [display], Preset: request.Preset), null);
    }
}
