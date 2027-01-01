using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopProjection.Checks;

// Runs window checks on a separate Windows desktop that is never shown. A stand-in process supplies the windows that the
// product expects from Explorer, so the checks use the real attachment code without touching the user's desktop.
internal static class IsolatedDesktop
{
    private const string NamePrefix = "DesktopProjection.Checks.";

    public static int Run(string[] args)
    {
        var name = NamePrefix + Guid.NewGuid().ToString("N");
        var desktop = CreateDesktopW(name, null, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        try
        {
            // Closing the job ends the stand-in and any browser process that a failed check left behind.
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var limits = new JobLimits { Flags = 0x2000 };
                if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>())) throw new Win32Exception();
                CloseHandle(Start(name, job, "--stand-in-desktop"));
                var checks = Start(name, job, string.Join(' ', args.Prepend("--isolated")));
                try
                {
                    _ = WaitForSingleObject(checks, uint.MaxValue);
                    return GetExitCodeProcess(checks, out var exitCode) ? exitCode : throw new Win32Exception();
                }
                finally { CloseHandle(checks); }
            }
            finally { CloseHandle(job); }
        }
        finally { CloseDesktop(desktop); }
    }

    public static void Require()
    {
        var name = new StringBuilder(256);
        if (!GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _))
            throw new Win32Exception();
        Check.True(name.ToString().StartsWith(NamePrefix, StringComparison.Ordinal), "Window checks must not run on the user's desktop");
    }

    public static void WaitForStandIn() =>
        Check.True(SpinWait.SpinUntil(() => NativeMethods.GetShellWindow() != IntPtr.Zero, TimeSpan.FromSeconds(15)),
            "The stand-in desktop did not start");

    // Like an Explorer crash: the desktop window goes away together with the windows attached to it.
    public static void EndStandIn()
    {
        _ = NativeMethods.GetWindowThreadProcessId(NativeMethods.GetShellWindow(), out var owner);
        using var process = Process.GetProcessById(checked((int)owner));
        process.Kill();
    }

    public static IntPtr RestartStandIn()
    {
        using (Process.Start(Environment.ProcessPath!, "--stand-in-desktop")) { }
        WaitForStandIn();
        return NativeMethods.GetShellWindow();
    }

    private static IntPtr Start(string desktop, IntPtr job, string arguments)
    {
        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktop, Flags = 0x100,
            Input = InheritedHandle(-10), Output = InheritedHandle(-11), Error = InheritedHandle(-12),
        };
        // Suspended, so that nothing it starts can escape the job.
        if (!CreateProcessW(Environment.ProcessPath, new StringBuilder($"\"{Environment.ProcessPath}\" {arguments}"),
            IntPtr.Zero, IntPtr.Zero, true, 0x4, IntPtr.Zero, null, ref startup, out var process)) throw new Win32Exception();
        var assigned = AssignProcessToJobObject(job, process.Process);
        var error = Marshal.GetLastWin32Error();
        if (assigned) _ = ResumeThread(process.Thread);
        else TerminateProcess(process.Process, 1);
        CloseHandle(process.Thread);
        return assigned ? process.Process : throw new Win32Exception(error);

        static IntPtr InheritedHandle(int kind)
        {
            var handle = NativeMethods.GetStdHandle(kind);
            SetHandleInformation(handle, 1, 1);
            return handle;
        }
    }

    private static readonly WindowProcedure Procedure = HandleMessage;
    private static IntPtr _wallpaper;

    // Explorer's layout on Windows 11: Progman contains a layered icon view and, once requested, the wallpaper window.
    public static int RunStandIn()
    {
        foreach (var name in new[] { "Progman", "SHELLDLL_DefView", "WorkerW" })
        {
            var type = new WindowClass { Procedure = Marshal.GetFunctionPointerForDelegate(Procedure), Name = name };
            if (RegisterClassW(ref type) == 0) throw new Win32Exception();
        }
        var desktop = CreateWindow("Progman", 0x00200080, unchecked((int)0x86000000), IntPtr.Zero);
        var icons = CreateWindow("SHELLDLL_DefView", 0x00080000, 0x56000000, desktop);
        NativeMethods.SetLayeredWindowAttributes(icons, 0, 255, 2);
        NativeMethods.ShowWindow(desktop, 4);
        if (!SetShellWindow(desktop)) throw new Win32Exception();
        Application.Run();
        return 0;
    }

    private static IntPtr CreateWindow(string name, int extendedStyle, int style, IntPtr parent)
    {
        var screen = SystemInformation.VirtualScreen;
        var window = CreateWindowExW(extendedStyle, name, "", style, parent == IntPtr.Zero ? screen.X : 0, parent == IntPtr.Zero ? screen.Y : 0,
            screen.Width, screen.Height, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return window != IntPtr.Zero ? window : throw new Win32Exception();
    }

    private static IntPtr HandleMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message != 0x052C) return DefWindowProcW(window, message, wParam, lParam);
        if (_wallpaper == IntPtr.Zero)
        {
            _wallpaper = CreateWindow("WorkerW", 0, 0x56000000, window);
            NativeMethods.SetWindowPos(_wallpaper, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }
        return IntPtr.Zero;
    }

    private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? Menu;
        public string Name;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharactersX, CharactersY, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION; only the limit flags are set.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits { [FieldOffset(16)] public uint Flags; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, string? device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder value, int size, out int needed);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, int flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation process);
    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll")]
    private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int extendedStyle, string name, string title, int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetShellWindow(IntPtr window);
}
