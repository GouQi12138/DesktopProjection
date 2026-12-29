using System.Runtime.InteropServices;
using System.Text;

namespace DesktopProjection.Controlled;

internal interface IDesktopSignals : IDisposable
{
    event Action? Changed;
    PresentationTrigger LastTrigger => PresentationTrigger.ForegroundEvent;
    void Start();
    DesktopSnapshot Read();
}

internal static class DesktopProbe
{
    public static DesktopSnapshot Read()
    {
        var shell = NativeMethods.GetShellWindow();
        if (shell == IntPtr.Zero || NativeMethods.GetWindowThreadProcessId(shell, out var shellProcess) == 0)
            return new(ForegroundKind.Unknown, false);
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero ||
            NativeMethods.GetWindowThreadProcessId(foreground, out var foregroundProcess) == 0)
            return new(ForegroundKind.Unknown, true, ShellWindow: shell.ToInt64());
        var className = new StringBuilder(256);
        if (NativeMethods.GetClassName(foreground, className, className.Capacity) == 0)
            return new(ForegroundKind.Unknown, true, ShellWindow: shell.ToInt64());
        var kind = Classify(foreground == shell, foregroundProcess, shellProcess,
            (uint)Environment.ProcessId, className.ToString());
        return new(kind, true, className.ToString(),
            (kind == ForegroundKind.Desktop ? foreground : shell).ToInt64());
    }

    internal static ForegroundKind Classify(bool isShellWindow, uint foregroundProcess, uint shellProcess,
        uint hostProcess, string className)
    {
        if (foregroundProcess == 0 || shellProcess == 0) return ForegroundKind.Unknown;
        if (foregroundProcess == hostProcess) return ForegroundKind.Host;
        if (foregroundProcess == shellProcess &&
            (isShellWindow || className is "Progman" or "WorkerW"))
            return ForegroundKind.Desktop;
        return ForegroundKind.OtherApplication;
    }
}

internal sealed class NativeDesktopSignals : IDesktopSignals
{
    private readonly NativeMethods.WinEventProc _callback;
    private GCHandle _callbackRoot;
    private IntPtr _hook;
    private IntPtr _orderHook;
    private readonly bool _observeOrder;
    private bool _disposed;
    public event Action? Changed;
    internal bool IsWatching => !_disposed && _hook != IntPtr.Zero && (!_observeOrder || _orderHook != IntPtr.Zero);
    internal bool IsOrderWatching => !_disposed && _orderHook != IntPtr.Zero;
    public PresentationTrigger LastTrigger { get; private set; } = PresentationTrigger.ForegroundEvent;
    internal bool ReleaseSucceeded { get; private set; } = true;

    public NativeDesktopSignals(bool observeOrder = false)
    {
        _observeOrder = observeOrder;
        _callback = (_, eventId, hwnd, _, _, _, _) =>
        {
            if (_disposed) return;
            if (eventId == 3)
                LastTrigger = PresentationTrigger.ForegroundEvent;
            else if (eventId == 0x8004 && (hwnd == NativeMethods.GetDesktopWindow() || hwnd == NativeMethods.GetShellWindow()))
                LastTrigger = PresentationTrigger.DesktopOrderEvent;
            else
                return;
            Changed?.Invoke();
        };
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hook != IntPtr.Zero) return;
        if (!Read().ShellAvailable)
            throw new SurfaceException(new("DesktopShellUnavailable", "DesktopCompanion requires a detectable Shell desktop."));
        _callbackRoot = GCHandle.Alloc(_callback);
        ReleaseSucceeded = false;
        _hook = NativeMethods.SetWinEventHook(3, 3, IntPtr.Zero, _callback, 0, 0, 0);
        if (_hook == IntPtr.Zero)
        {
            _callbackRoot.Free();
            ReleaseSucceeded = true;
            throw new SurfaceException(new("DesktopSignalsUnavailable", "Foreground event observation could not be registered."));
        }
        if (_observeOrder)
        {
            _orderHook = NativeMethods.SetWinEventHook(0x8004, 0x8004, IntPtr.Zero, _callback, 0, 0, 0);
            if (_orderHook == IntPtr.Zero)
            {
                Dispose();
                throw new SurfaceException(new("DesktopOrderSignalsUnavailable", "Desktop ordering observation could not be registered."));
            }
        }
    }

    public DesktopSnapshot Read() => DesktopProbe.Read();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Changed = null;
        var released = RemoveHook(ref _hook);
        released &= RemoveHook(ref _orderHook);
        // Keep the callback rooted if either native registration survives.
        if (!released) return;
        if (_callbackRoot.IsAllocated) _callbackRoot.Free();
        ReleaseSucceeded = true;
    }

    private static bool RemoveHook(ref IntPtr hook)
    {
        if (hook == IntPtr.Zero) return true;
        if (!NativeMethods.UnhookWinEvent(hook))
        {
            HostJson.WriteFailure(new("DesktopSignalsCleanupFailed", "Desktop observation could not be unregistered."));
            return false;
        }
        hook = IntPtr.Zero;
        return true;
    }
}
