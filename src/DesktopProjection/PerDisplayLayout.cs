using System.Runtime.InteropServices;

namespace DesktopProjection;

// One shared viewport. Displays in Plan.ForegroundDisplays are above icons with native input; the others stay
// behind usable icons. Secondary displays are covered fully, the primary keeps its working area (taskbar policy).
internal sealed record PerDisplayLayout(ProjectionPlan Plan, Rectangle[] Foreground, Rectangle[] Background)
{
    // WebView2 keeps an input window at ParentWindow + Bounds, directly above the desktop, so that origin is moved
    // here, off every display.
    internal static readonly Point RuntimeAnchor = new(-30000, -30000);

    public static (PerDisplayLayout? Layout, Failure? Failure) Create(ProjectionPlan plan)
    {
        var selection = plan.ForegroundDisplays;
        var ids = selection is null ? new HashSet<string>(StringComparer.Ordinal) : selection.ToHashSet(StringComparer.Ordinal);
        if (plan.Placement != Placement.Mixed || plan.Layout != DisplayLayout.SpanDisplays || selection is null ||
            ids.Count != selection.Count || ids.Count == 0 || ids.Count >= plan.Displays.Count ||
            ids.Any(id => !plan.Displays.Any(display => display.Id == id)) ||
            plan.Displays.Select(display => display.Id).Distinct(StringComparer.Ordinal).Count() != plan.Displays.Count)
            return (null, new("PerDisplaySelectionInvalid", "Select at least one display above the icons and leave at least one behind them. To treat all displays alike, use the placement above or behind the icons."));
        for (var index = 0; index < plan.Displays.Count; index++)
            if (plan.Displays.Skip(index + 1).Any(other => other.Bounds.IntersectsWith(plan.Displays[index].Bounds)))
                return (null, new("PerDisplayDisplaysOverlap", "Overlapping or duplicated displays cannot have independent icon layers."));
        if (plan.Bounds.Width > short.MaxValue || plan.Bounds.Height > short.MaxValue)
            return (null, new("PerDisplayViewportTooLarge", "Native mouse coordinates cannot address the shared viewport."));
        if (new Rectangle(RuntimeAnchor, plan.Bounds.Size).IntersectsWith(plan.Bounds))
            return (null, new("PerDisplayRuntimeAnchorUnavailable", "No off-display position is available for the renderer's input window."));
        Rectangle[] Areas(bool foreground) => plan.Displays.Where(display => ids.Contains(display.Id) == foreground)
            .Select(display => display.Primary ? display.WorkingArea : display.Bounds)
            .Select(area => new Rectangle(area.X - plan.Bounds.X, area.Y - plan.Bounds.Y, area.Width, area.Height)).ToArray();
        var normalized = plan.Displays.Where(display => ids.Contains(display.Id)).Select(display => display.Id).ToArray();
        return (new(plan with { ForegroundDisplays = normalized }, Areas(true), Areas(false)), null);
    }

    public bool ContainsForeground(Point point) => Foreground.Any(area => area.Contains(point));
}

// WebView2's transparent top-level window that receives mouse input; it has the size of the controller's Bounds.
internal sealed record RendererInputWindow(Rectangle Bounds, bool OnDisplay)
{
    // Smaller browser windows (IME candidates, tooltips, select lists) may legitimately appear on a display.
    internal static RendererInputWindow? FindOnDisplay(IEnumerable<RendererInputWindow> windows, Size boundsSize, Rectangle projection) =>
        windows.FirstOrDefault(window => window.Bounds.Size == boundsSize &&
            (window.OnDisplay || window.Bounds.IntersectsWith(projection)));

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
            if (!NativeMethods.GetWindowRect(window, out var rect))
            {
                rectangleError = Marshal.GetLastWin32Error();
                return false;
            }
            var bounds = rect.ToRectangle();
            windows.Add(new(bounds, screens.Any(screen => screen.IntersectsWith(bounds))));
            return true;
        }, IntPtr.Zero);
        if (!completed || visited > 8192 || rectangleError != 0)
            throw new SurfaceException(new("PerDisplayRuntimeWindowQueryFailed", "The renderer's window placement could not be read.",
                rectangleError != 0 ? rectangleError : Marshal.GetLastWin32Error()));
        return windows.ToArray();
    }
}
