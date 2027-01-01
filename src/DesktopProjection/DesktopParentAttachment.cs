using System.Runtime.InteropServices;
using System.Text;

namespace DesktopProjection;

internal sealed class DesktopParentAttachment(IntPtr window)
{
    private const int ChildStyle = 0x40000000, PopupStyle = unchecked((int)0x80000000);
    private IntPtr _parent;
    private uint _parentProcess, _parentThread;
    private int _originalStyle;
    private Rectangle _originalBounds;
    private Rectangle _expectedBounds;
    private bool _saved;

    public IntPtr Parent => _parent;

    public static IntPtr Probe()
    {
        var parent = NativeMethods.GetShellWindow();
        var name = new StringBuilder(128);
        if (parent == IntPtr.Zero || NativeMethods.GetClassName(parent, name, name.Capacity) == 0 ||
            name.ToString() != "Progman")
            throw new SurfaceException(new("DesktopParentUnavailable", "Explorer's desktop window is unavailable."));
        if (!AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(parent), GetThreadDpiAwarenessContext()))
            throw new SurfaceException(new("DesktopParentDpiMismatch", "The host and desktop must have matching DPI awareness before attachment."));
        return parent;
    }

    public void Attach(Rectangle screenBounds)
    {
        CheckOwned();
        if (NativeMethods.GetWindow(window, 4) != IntPtr.Zero ||
            NativeMethods.GetAncestor(window, 1) != NativeMethods.GetDesktopWindow())
            throw new SurfaceException(new("DesktopParentSourceInvalid", "Attachment requires an ownerless, independent host window."));
        _parent = Probe();
        if (!AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(window), GetWindowDpiAwarenessContext(_parent)))
            throw new SurfaceException(new("DesktopParentDpiMismatch", "The source window and desktop must have matching DPI awareness before any change."));
        _parentThread = NativeMethods.GetWindowThreadProcessId(_parent, out _parentProcess);
        if (_parentThread == 0 || _parentProcess == 0)
            throw new SurfaceException(new("DesktopParentUnavailable", "The desktop process identity is unavailable."));
        _originalStyle = ReadStyle();
        _originalBounds = ReadBounds();
        _expectedBounds = screenBounds;
        _saved = true;
        if (NativeMethods.SendMessageTimeoutW(_parent, 0x0129, IntPtr.Zero, IntPtr.Zero, 0x22, 1000, out var uiState) == IntPtr.Zero)
            throw NativeFailure("DesktopUiStateUnavailable", "Read desktop UI state");
        SetStyle((_originalStyle & ~PopupStyle) | ChildStyle);
        Reparent(_parent);
        SendMessageW(window, 0x0128, new IntPtr(2 | (7 << 16)), IntPtr.Zero);
        SendMessageW(window, 0x0128, new IntPtr(1 | ((uiState.ToInt32() & 7) << 16)), IntPtr.Zero);
        var origin = new Point(screenBounds.X, screenBounds.Y);
        Marshal.SetLastSystemError(0);
        if (MapWindowPoints(IntPtr.Zero, _parent, ref origin, 1) == 0 && Marshal.GetLastWin32Error() != 0)
            throw NativeFailure("DesktopParentMappingFailed", "Map screen coordinates to parent client pixels");
        Position(origin.X, origin.Y, screenBounds.Width, screenBounds.Height, 0x0010 | 0x0020 | 0x0200);
        Verify();
    }

    public void Verify()
    {
        CheckOwned();
        if (_parent != NativeMethods.GetShellWindow() ||
            NativeMethods.GetWindowThreadProcessId(_parent, out var process) != _parentThread || process != _parentProcess ||
            NativeMethods.GetAncestor(window, 1) != _parent)
            throw new SurfaceException(new("DesktopParentChanged", "The desktop parent or attachment identity changed."));
        if ((ReadStyle() & (PopupStyle | ChildStyle)) != ChildStyle ||
            !AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(window), GetWindowDpiAwarenessContext(_parent)))
            throw new SurfaceException(new("DesktopParentStateInvalid", "The attached window's style or DPI awareness changed."));
        if (ReadBounds() != _expectedBounds)
            throw new SurfaceException(new("DesktopParentGeometryFailed", "The attached window does not match the approved physical region."));
    }

    public Failure? Release()
    {
        if (!_saved) return null;
        try
        {
            if (NativeMethods.IsWindow(window))
            {
                CheckOwned();
                NativeMethods.ShowWindow(window, 0);
                Reparent(IntPtr.Zero);
                SetStyle(_originalStyle);
                Position(_originalBounds.X, _originalBounds.Y, _originalBounds.Width, _originalBounds.Height,
                    0x0004 | 0x0010 | 0x0020 | 0x0200);
                if (NativeMethods.GetAncestor(window, 1) != NativeMethods.GetDesktopWindow() || ReadStyle() != _originalStyle ||
                    NativeMethods.GetWindow(window, 4) != IntPtr.Zero || ReadBounds() != _originalBounds)
                    throw new SurfaceException(new("DesktopParentRollbackFailed", "The original owned-window state was not restored."));
            }
            _saved = false;
            return null;
        }
        catch (SurfaceException exception) { return exception.Failure; }
    }

    private void CheckOwned()
    {
        if (!NativeMethods.IsWindow(window) ||
            NativeMethods.GetWindowThreadProcessId(window, out var process) == 0 || process != (uint)Environment.ProcessId)
            throw new SurfaceException(new("DesktopParentOwnershipInvalid", "Only a live window owned by this host may be attached."));
    }

    private int ReadStyle()
    {
        var style = NativeMethods.GetWindowLongW(window, -16);
        if (style == 0 && Marshal.GetLastWin32Error() != 0)
            throw NativeFailure("DesktopParentQueryFailed", "Read owned window style");
        return style;
    }

    private Rectangle ReadBounds()
    {
        if (!NativeMethods.GetWindowRect(window, out var rect)) throw NativeFailure("DesktopParentQueryFailed", "Read owned window bounds");
        return rect.ToRectangle();
    }

    private void SetStyle(int value)
    {
        CheckOwned();
        Marshal.SetLastSystemError(0);
        if (SetWindowLongPtrW(window, -16, new IntPtr(value)) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            throw NativeFailure("DesktopParentStyleFailed", "Set owned window style");
    }

    private void Reparent(IntPtr parent)
    {
        CheckOwned();
        Marshal.SetLastSystemError(0);
        if (SetParent(window, parent) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            throw NativeFailure("DesktopParentOperationFailed", "Set owned window parent");
    }

    private void Position(int x, int y, int width, int height, uint flags)
    {
        CheckOwned();
        if (!NativeMethods.SetWindowPos(window, IntPtr.Zero, x, y, width, height, flags))
            throw NativeFailure("DesktopParentPositionFailed", "Position owned window");
    }

    private static SurfaceException NativeFailure(string code, string operation) =>
        new(new(code, operation + " failed.", Marshal.GetLastWin32Error()));

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr window, IntPtr parent);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref Point point, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
