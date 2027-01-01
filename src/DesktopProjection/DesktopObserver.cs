using System.Runtime.InteropServices;

namespace DesktopProjection;

// Reports foreground changes and reordering of the desktop's windows, so an attached page can recheck its place.
internal sealed class DesktopObserver : IDisposable
{
    private const uint ForegroundEvent = 0x0003, ReorderEvent = 0x8004;
    private readonly NativeMethods.WinEventProc _callback;
    private readonly List<IntPtr> _hooks = [];
    private GCHandle _callbackRoot;
    private bool _disposed;

    public DesktopObserver(Action changed)
    {
        _callback = (_, eventId, window, _, _, _, _) =>
        {
            if (!_disposed && (eventId == ForegroundEvent ||
                window == NativeMethods.GetDesktopWindow() || window == NativeMethods.GetShellWindow()))
                changed();
        };
        _callbackRoot = GCHandle.Alloc(_callback);
        foreach (var eventId in new[] { ForegroundEvent, ReorderEvent })
        {
            var hook = NativeMethods.SetWinEventHook(eventId, eventId, IntPtr.Zero, _callback, 0, 0, 0);
            if (hook == IntPtr.Zero)
            {
                Dispose();
                throw new SurfaceException(new("DesktopObservationUnavailable", "Desktop window changes cannot be observed."));
            }
            _hooks.Add(hook);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hooks.RemoveAll(NativeMethods.UnhookWinEvent);
        // Windows may still call the callback while a hook remains, so it stays rooted.
        if (_hooks.Count == 0) _callbackRoot.Free();
        else HostJson.WriteFailure(new("DesktopObservationCleanupFailed", "Desktop observation could not be stopped."));
    }
}
