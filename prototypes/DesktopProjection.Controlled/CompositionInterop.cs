using System.Runtime.InteropServices;
using Windows.System;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace DesktopProjection.Controlled;

internal static class CompositionInterop
{
    // A Compositor needs a DispatcherQueue on the creating (STA UI) thread.
    internal static DispatcherQueueController CreateQueue()
    {
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(
            new() { Size = Marshal.SizeOf<QueueOptions>(), ThreadType = 2, ApartmentType = 2 }, out var pointer));
        try { return MarshalInterface<DispatcherQueueController>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    internal static DesktopWindowTarget CreateTarget(Compositor compositor, IntPtr window)
    {
        compositor.As<ICompositorDesktopInterop>().CreateDesktopWindowTarget(window, false, out var pointer);
        try { return MarshalInterface<DesktopWindowTarget>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }
    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out IntPtr controller);
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IntPtr target);
        void EnsureOnThread(uint threadId);
    }
}
