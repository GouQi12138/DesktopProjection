using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace DesktopProjection.Controlled;

// One shared viewport. Displays in Plan.ForegroundDisplays are above icons with native input; the others stay
// behind usable icons. Secondary displays are covered fully, the primary keeps its working area (taskbar policy).
internal sealed record PerDisplayLayout(ProjectionPlan Plan, Rectangle[] Foreground, Rectangle[] Background)
{
    internal const string Coverage = "PrimaryWorkingAreaAndFullSecondaryDisplays";
    // The renderer's input window sits at ParentWindow + Bounds directly above the Shell desktop (H1),
    // so the public Bounds origin is moved here, off every display.
    internal static readonly Point RuntimeAnchor = new(-30000, -30000);

    public static Rectangle DisplayRegion(DisplayArea display) => display.Primary ? display.WorkingArea : display.Bounds;

    public static (PerDisplayLayout? Layout, Failure? Failure) Create(ProjectionPlan plan)
    {
        var selection = plan.ForegroundDisplays;
        var ids = selection is null ? new HashSet<string>(StringComparer.Ordinal) : selection.ToHashSet(StringComparer.Ordinal);
        if (plan.IconLayer != IconLayer.PerDisplay || plan.Layout != DisplayLayout.SpanDisplays || selection is null ||
            ids.Count != selection.Count || ids.Count == 0 || ids.Count >= plan.Displays.Count ||
            ids.Any(id => !plan.Displays.Any(display => display.Id == id)) ||
            plan.Displays.Select(display => display.Id).Distinct(StringComparer.Ordinal).Count() != plan.Displays.Count)
            return (null, new("PerDisplaySelectionInvalid", "Select at least one current display above icons and at least one behind icons. Uniform layers use AboveIcons or BehindIcons."));
        for (var index = 0; index < plan.Displays.Count; index++)
            if (plan.Displays.Skip(index + 1).Any(other => other.Bounds.IntersectsWith(plan.Displays[index].Bounds)))
                return (null, new("PerDisplayDisplaysOverlap", "Overlapping or duplicated displays cannot have independent icon layers."));
        if (plan.Bounds.Width > short.MaxValue || plan.Bounds.Height > short.MaxValue)
            return (null, new("PerDisplayViewportTooLarge", "Native mouse coordinates cannot address the shared viewport."));
        if (new Rectangle(RuntimeAnchor, plan.Bounds.Size).IntersectsWith(plan.Bounds))
            return (null, new("PerDisplayRuntimeAnchorUnavailable", "No off-display position is available for the renderer's input window."));
        Rectangle[] Areas(bool foreground) => plan.Displays.Where(display => ids.Contains(display.Id) == foreground)
            .Select(DisplayRegion)
            .Select(area => new Rectangle(area.X - plan.Bounds.X, area.Y - plan.Bounds.Y, area.Width, area.Height)).ToArray();
        var normalized = plan.Displays.Where(display => ids.Contains(display.Id)).Select(display => display.Id).ToArray();
        return (new(plan with { ForegroundDisplays = normalized }, Areas(true), Areas(false)), null);
    }

    public bool ContainsForeground(Point point) => Foreground.Any(area => area.Contains(point));
}

// The composition runtime's alpha-0, hit-testable top-level window; it always has the controller Bounds size (H1).
internal sealed record RendererInputWindow(long Window, int[] Bounds, bool IntersectsDisplay)
{
    [JsonIgnore]
    public Rectangle Rectangle => new(Bounds[0], Bounds[1], Bounds[2], Bounds[3]);

    // Smaller browser windows (IME candidates, tooltips, select lists) may legitimately appear on a display.
    internal static RendererInputWindow? FindOnDisplay(IEnumerable<RendererInputWindow> windows, Size boundsSize, Rectangle projection) =>
        windows.FirstOrDefault(window => window.Rectangle.Size == boundsSize &&
            (window.IntersectsDisplay || window.Rectangle.IntersectsWith(projection)));

    // Read-only: the browser process's visible top-level windows.
    internal static RendererInputWindow[] ReadVisible(uint processId)
    {
        var windows = new List<RendererInputWindow>();
        var screens = Screen.AllScreens.Select(screen => screen.Bounds).ToArray();
        var visited = 0;
        var rectangleError = 0;
        var completed = NativeMethods.EnumWindows((window, _) =>
        {
            if (++visited > 8192) return false;
            if (!NativeMethods.IsWindowVisible(window) ||
                NativeMethods.GetWindowThreadProcessId(window, out var process) == 0 || process != processId) return true;
            if (!GetWindowRect(window, out var rect))
            {
                rectangleError = Marshal.GetLastWin32Error();
                return false;
            }
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            windows.Add(new(window.ToInt64(), [bounds.X, bounds.Y, bounds.Width, bounds.Height],
                screens.Any(screen => screen.IntersectsWith(bounds))));
            return true;
        }, IntPtr.Zero);
        if (!completed || visited > 8192 || rectangleError != 0)
            throw new SurfaceException(new("PerDisplayRuntimeWindowQueryFailed", "The renderer's window placement could not be read.",
                rectangleError != 0 ? rectangleError : Marshal.GetLastWin32Error()));
        return windows.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
}
