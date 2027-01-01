using System.Runtime.InteropServices;

namespace DesktopProjection;

// Limits an owned window to the given rectangles, in its client pixels.
internal static class WindowMask
{
    public static void Apply(IntPtr window, IEnumerable<Rectangle> areas)
    {
        var region = Create(areas);
        try
        {
            if (NativeMethods.SetWindowRgn(window, region, false) == 0) throw NativeFailure("SetWindowRgn");
            region = IntPtr.Zero; // Windows owns a region after SetWindowRgn succeeds.
        }
        finally { Delete(region); }
    }

    public static void Verify(IntPtr window, IEnumerable<Rectangle> areas)
    {
        var expected = Create(areas);
        var actual = IntPtr.Zero;
        try
        {
            actual = NativeMethods.CreateRectRgn(0, 0, 0, 0);
            if (actual == IntPtr.Zero || NativeMethods.GetWindowRgn(window, actual) == 0) throw NativeFailure("GetWindowRgn");
            if (!NativeMethods.EqualRgn(actual, expected))
                throw new SurfaceException(new("WindowMaskChanged", "A projection window no longer covers exactly its selected displays."));
        }
        finally
        {
            try { Delete(actual); }
            finally { Delete(expected); }
        }
    }

    private static IntPtr Create(IEnumerable<Rectangle> areas)
    {
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero) throw NativeFailure("CreateRectRgn");
        var completed = false;
        try
        {
            foreach (var area in areas)
            {
                var part = NativeMethods.CreateRectRgn(area.Left, area.Top, area.Right, area.Bottom);
                if (part == IntPtr.Zero) throw NativeFailure("CreateRectRgn");
                try
                {
                    if (NativeMethods.CombineRgn(region, region, part, 2) == 0) throw NativeFailure("CombineRgn");
                }
                finally { Delete(part); }
            }
            completed = true;
            return region;
        }
        finally { if (!completed) Delete(region); }
    }

    private static void Delete(IntPtr region)
    {
        if (region != IntPtr.Zero && !NativeMethods.DeleteObject(region)) throw NativeFailure("DeleteObject");
    }

    private static SurfaceException NativeFailure(string operation) =>
        new(new("WindowMaskFailed", $"The projection window could not be limited to its displays ({operation}).", Marshal.GetLastWin32Error()));
}
