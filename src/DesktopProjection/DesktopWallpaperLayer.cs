using System.Runtime.InteropServices;

namespace DesktopProjection;

internal sealed record DesktopWallpaperLayer(IntPtr Parent, IntPtr Icons, IntPtr Wallpaper, uint Process, uint Thread)
{
    public static DesktopWallpaperLayer Probe()
    {
        var parent = DesktopParentAttachment.Probe();
        var thread = NativeMethods.GetWindowThreadProcessId(parent, out var process);
        var icons = FindWindowExW(parent, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (thread == 0 || process == 0 || (ReadStyle(parent) & 0x00200000) == 0 ||
            icons == IntPtr.Zero || (ReadStyle(icons) & NativeMethods.WsExLayered) == 0 ||
            NativeMethods.GetWindowThreadProcessId(icons, out var iconProcess) == 0 || iconProcess != process)
            throw new SurfaceException(new("WallpaperLayoutUnsupported", "Showing a page behind the icons requires the Windows 11 desktop layout with a layered icon view."));
        return new(parent, icons, FindWindowExW(parent, IntPtr.Zero, "WorkerW", null), process, thread);
    }

    public static DesktopWallpaperLayer Prepare()
    {
        var layer = Probe();
        if (layer.Wallpaper == IntPtr.Zero)
        {
            Marshal.SetLastSystemError(0);
            if (NativeMethods.SendMessageTimeoutW(layer.Parent, 0x052C, new IntPtr(0xD), new IntPtr(1), 0x22, 1000, out _) == IntPtr.Zero)
                throw new SurfaceException(new("WallpaperPreparationFailed", "The wallpaper-layer request failed or timed out.", Marshal.GetLastWin32Error()));
            var prepared = Probe();
            if (prepared.Parent != layer.Parent || prepared.Icons != layer.Icons ||
                prepared.Process != layer.Process || prepared.Thread != layer.Thread)
                throw new SurfaceException(new("WallpaperIdentityChanged", "The desktop changed during wallpaper preparation."));
            layer = prepared;
        }
        layer.Verify(IntPtr.Zero);
        return layer;
    }

    public void Place(IntPtr surface)
    {
        Verify(IntPtr.Zero);
        if (NativeMethods.GetWindowThreadProcessId(surface, out var process) == 0 || process != (uint)Environment.ProcessId ||
            NativeMethods.GetAncestor(surface, 1) != Parent)
            throw new SurfaceException(new("WallpaperSurfaceInvalid", "Only this host's attached window may be placed."));
        if (!NativeMethods.SetWindowPos(surface, Icons, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200))
            throw new SurfaceException(new("WallpaperPlacementFailed", "The owned surface could not be placed above the wallpaper and below the icons.", Marshal.GetLastWin32Error()));
        Verify(surface);
    }

    // Returns the desktop window's direct children from top to bottom.
    public List<IntPtr> Verify(IntPtr surface)
    {
        if (NativeMethods.GetShellWindow() != Parent ||
            NativeMethods.GetWindowThreadProcessId(Parent, out var process) != Thread || process != Process ||
            FindWindowExW(Parent, IntPtr.Zero, "SHELLDLL_DefView", null) != Icons ||
            NativeMethods.GetWindowThreadProcessId(Icons, out var iconProcess) == 0 || iconProcess != Process ||
            Wallpaper == IntPtr.Zero || FindWindowExW(Parent, IntPtr.Zero, "WorkerW", null) != Wallpaper ||
            NativeMethods.GetWindowThreadProcessId(Wallpaper, out var wallpaperProcess) == 0 || wallpaperProcess != Process)
            throw new SurfaceException(new("WallpaperIdentityChanged", "The prepared desktop/icon/wallpaper identities changed or are unavailable."));
        if ((ReadStyle(Icons) & NativeMethods.WsExLayered) == 0 || !ReadBounds(Wallpaper).Contains(ReadBounds(Parent)))
            throw new SurfaceException(new("WallpaperGeometryInvalid", "The prepared wallpaper layer no longer covers the desktop beneath a layered icon view."));
        var order = new List<IntPtr>();
        var visited = 0;
        NativeMethods.EnumChildWindows(Parent, (window, _) =>
        {
            if (++visited > 4096) return false;
            if (NativeMethods.GetAncestor(window, 1) == Parent) order.Add(window);
            return true;
        }, IntPtr.Zero);
        var iconsIndex = order.IndexOf(Icons);
        var wallpaperIndex = order.IndexOf(Wallpaper);
        if (visited > 4096 || iconsIndex < 0 || wallpaperIndex <= iconsIndex)
            throw new SurfaceException(new("WallpaperOrderUnavailable", "The wallpaper is not below the icons; no Shell window will be reordered."));
        if (surface == IntPtr.Zero) return order;
        var surfaceIndex = order.IndexOf(surface);
        if (surfaceIndex <= iconsIndex || surfaceIndex >= wallpaperIndex ||
            (ReadStyle(surface, -16) & 0x08000000) == 0 ||
            (ReadStyle(surface) & NativeMethods.WsExPassive) != NativeMethods.WsExPassive)
            throw new SurfaceException(new("WallpaperSurfaceInvalid", "Background content left its icon/wallpaper slot or input-disabled state."));
        return order;
    }

    private static int ReadStyle(IntPtr window, int index = -20)
    {
        var style = NativeMethods.GetWindowLongW(window, index);
        if (style == 0 && Marshal.GetLastWin32Error() != 0)
            throw new SurfaceException(new("WallpaperQueryFailed", "Native wallpaper styles could not be read.", Marshal.GetLastWin32Error()));
        return style;
    }

    private static Rectangle ReadBounds(IntPtr window)
    {
        if (!NativeMethods.GetWindowRect(window, out var bounds))
            throw new SurfaceException(new("WallpaperQueryFailed", "Native wallpaper geometry could not be read.", Marshal.GetLastWin32Error()));
        return bounds.ToRectangle();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? title);
}
