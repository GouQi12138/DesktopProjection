using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DesktopProjection.Controlled;

internal sealed class DesktopOrderAnchor(IntPtr surface) : NativeWindow
{
    private const uint PositionFlags = 0x0001 | 0x0002 | 0x0010 | 0x0200;
    private IntPtr _shell;
    private uint _shellProcess;
    private uint _shellThread;
    private bool _started;

    internal bool HasWindows => Handle != IntPtr.Zero;

    public DesktopOrderSnapshot Place(IntPtr shell)
    {
        if (_started)
            throw new SurfaceException(new("DesktopAnchorAlreadyActive", "The desktop reference is already active."));
        ValidateSurface();
        if (shell == IntPtr.Zero || shell == surface || !NativeMethods.IsWindow(shell))
            throw new SurfaceException(new("DesktopShellUnavailable", "A live desktop ordering target is required."));
        _shell = shell;
        _shellThread = NativeMethods.GetWindowThreadProcessId(shell, out _shellProcess);
        if (_shellThread == 0 || _shellProcess == 0)
            throw new SurfaceException(new("DesktopShellUnavailable", "The desktop process identity is unavailable."));
        CreateHandle(new CreateParams
        {
            Caption = "DesktopProjection.Controlled.DesktopReference",
            Style = unchecked((int)0x88000000),
            ExStyle = NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
            X = -30000, Y = -30000, Width = 1, Height = 1,
            Parent = IntPtr.Zero,
        });
        _started = true;
        Move(Handle, new IntPtr(1));
        return Verify(shell);
    }

    public DesktopOrderSnapshot Verify(IntPtr shell) => Verify(shell, remainingTransitions: 2);

    internal void Demote() => Move(surface, new IntPtr(-2)); // HWND_NOTOPMOST

    private DesktopOrderSnapshot Verify(IntPtr shell, int remainingTransitions)
    {
        ValidateSurface();
        if (shell != _shell || !NativeMethods.IsWindow(shell) ||
            NativeMethods.GetWindowThreadProcessId(shell, out var process) != _shellThread || process != _shellProcess)
            throw new SurfaceException(new("DesktopShellChanged", "The desktop ordering target changed; reprobe before restarting."));
        ValidateMarker(Handle);
        var order = ReadOrder();
        var referenceIndex = Index(order, Handle);
        var shellIndex = Index(order, shell);
        var raised = shellIndex < referenceIndex;
        if (raised && IsTopmost(shell))
            throw new SurfaceException(new("DesktopShellTopmostUnsupported", "Non-topmost content cannot be placed above a topmost desktop."));
        if (IsTopmost(surface))
            throw new SurfaceException(new("DesktopSurfaceTopmost", "Desktop content must remain non-topmost."));
        var surfaceIndex = Index(order, surface);
        var aligned = surfaceIndex < shellIndex &&
            (raised ? surfaceIndex == shellIndex - 1 : surfaceIndex > referenceIndex);
        if (!aligned)
        {
            if (raised)
            {
                var predecessor = shellIndex == 0 ? IntPtr.Zero : order[shellIndex - 1];
                // Inserting after a topmost HWND can promote content; HWND_TOP keeps this band normal.
                if (predecessor != IntPtr.Zero && IsTopmost(predecessor)) predecessor = IntPtr.Zero;
                Move(surface, predecessor);
            }
            else
            {
                Demote();
                Move(surface, Handle);
            }
            order = ReadOrder();
            referenceIndex = Index(order, Handle);
            shellIndex = Index(order, shell);
        }
        if ((shellIndex < referenceIndex) != raised)
        {
            if (remainingTransitions == 0)
                throw new SurfaceException(new("DesktopOrderUnstable", "The desktop band kept changing during placement."));
            return Verify(shell, remainingTransitions - 1);
        }

        if (IsTopmost(surface))
            throw new SurfaceException(new("DesktopSurfaceTopmost", "Desktop content must remain non-topmost."));
        surfaceIndex = Index(order, surface);
        if (surfaceIndex >= shellIndex)
        {
            if (remainingTransitions == 0)
                throw new SurfaceException(new("DesktopSurfaceCovered", "The desktop still covers content after bounded reconciliation."));
            return Verify(shell, remainingTransitions - 1);
        }
        if (raised)
        {
            if (surfaceIndex != shellIndex - 1)
            {
                if (remainingTransitions == 0)
                    throw new SurfaceException(new("DesktopOrderInvalid", "Content could not stay immediately below applications and above the raised desktop."));
                return Verify(shell, remainingTransitions - 1);
            }
        }
        else if (surfaceIndex <= referenceIndex)
        {
            if (remainingTransitions == 0)
                throw new SurfaceException(new("DesktopSurfaceAboveApplications", "Content could not remain behind applications after bounded reconciliation."));
            return Verify(shell, remainingTransitions - 1);
        }

        return new(Handle.ToInt64(), shell.ToInt64(), false, true, raised);
    }

    public Failure? Release()
    {
        Failure? failure = null;
        try
        {
            if (_started && NativeMethods.IsWindow(surface))
            {
                ValidateSurface();
                Demote();
                if (IsTopmost(surface))
                    throw new SurfaceException(new("DesktopAnchorDemotionFailed", "Desktop content remained topmost on release."));
            }
        }
        catch (SurfaceException exception) { failure = exception.Failure; }
        finally
        {
            try { Destroy(this); }
            catch (Exception exception) when (exception is SurfaceException or Win32Exception)
            {
                var cleanup = exception is SurfaceException native ? native.Failure
                    : new Failure("DesktopAnchorCleanupFailed", "A desktop reference could not be destroyed.", ((Win32Exception)exception).NativeErrorCode);
                if (failure is not null) HostJson.WriteFailure(cleanup);
                failure ??= cleanup;
            }
        }
        if (!HasWindows && failure is null) _started = false;
        return failure;
    }

    private void ValidateSurface()
    {
        if (!NativeMethods.IsWindow(surface) ||
            NativeMethods.GetWindowThreadProcessId(surface, out var process) == 0 || process != (uint)Environment.ProcessId)
            throw new SurfaceException(new("DesktopSurfaceUnavailable", "The host no longer owns a live content window."));
        if (NativeMethods.GetWindow(surface, 4) != IntPtr.Zero)
            throw new SurfaceException(new("DesktopSurfaceOwnerInvalid", "Desktop-resident content must have no owner window."));
    }

    private static void ValidateMarker(IntPtr marker)
    {
        if (marker == IntPtr.Zero || !NativeMethods.IsWindow(marker) ||
            NativeMethods.IsWindowVisible(marker) || IsTopmost(marker) ||
            NativeMethods.GetWindow(marker, 4) != IntPtr.Zero)
            throw new SurfaceException(new("DesktopAnchorChanged", "A hidden desktop reference changed or disappeared."));
    }

    private static void Move(IntPtr hwnd, IntPtr after)
    {
        if (NativeMethods.GetWindowThreadProcessId(hwnd, out var process) == 0 || process != (uint)Environment.ProcessId)
            throw new SurfaceException(new("DesktopOrderOwnershipInvalid", "Only host-owned windows may be repositioned."));
        if (!NativeMethods.SetWindowPos(hwnd, after, 0, 0, 0, 0, PositionFlags))
            throw new SurfaceException(new("DesktopOrderOperationFailed", "Desktop placement failed.", Marshal.GetLastWin32Error()));
    }

    private static bool IsTopmost(IntPtr hwnd)
    {
        var style = NativeMethods.GetWindowLongW(hwnd, -20);
        var error = Marshal.GetLastWin32Error();
        if (style == 0 && error != 0)
            throw new SurfaceException(new("DesktopOrderQueryFailed", "Reading extended styles failed.", error));
        return (style & 8) != 0;
    }

    private static void Destroy(NativeWindow window)
    {
        var handle = window.Handle;
        if (handle == IntPtr.Zero) return;
        window.DestroyHandle();
        if (window.Handle != IntPtr.Zero || NativeMethods.IsWindow(handle))
            throw new SurfaceException(new("DesktopAnchorCleanupFailed", "A desktop reference survived destruction."));
    }

    private static int Index(List<IntPtr> order, IntPtr hwnd)
    {
        var index = order.IndexOf(hwnd);
        if (index < 0) throw new SurfaceException(new("DesktopOrderUnavailable", "A required window is missing from the ordering snapshot."));
        return index;
    }

    private static List<IntPtr> ReadOrder()
    {
        var order = new List<IntPtr>();
        var overflow = false;
        var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (order.Count >= 4096) { overflow = true; return false; }
            order.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        if (overflow)
            throw new SurfaceException(new("DesktopOrderUnstable", "The ordering snapshot exceeded its bounded window count."));
        if (!enumerated)
            throw new SurfaceException(new("DesktopOrderQueryFailed", "The window order could not be enumerated.", Marshal.GetLastWin32Error()));
        return order;
    }
}
