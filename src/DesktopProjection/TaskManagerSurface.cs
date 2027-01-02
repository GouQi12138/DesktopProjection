using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DesktopProjection;

internal sealed class TaskManagerSurface(ProjectionPlan plan, Func<Process> launch, string settings) : DisplayWindows(plan)
{
    internal static readonly string Settings = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\TaskManager\settings.json");

    // While projected, Task Manager saves the display's bounds as the position of its ordinary window.
    private readonly string _position = SavedPosition(ReadSettings(settings)).Value;

    internal TaskManagerSurface(ProjectionPlan plan)
        : this(plan, () => Process.Start(Path.Combine(Environment.SystemDirectory, "Taskmgr.exe")), Settings) { }

    protected override TaskManagerWindow CreateWindow(ProjectionPlan target) => new(target, launch);

    public override void Dispose()
    {
        base.Dispose();
        var current = ReadSettings(settings);
        var position = SavedPosition(current);
        if (_position.Length == 0 || !position.Success || position.Value == _position) return;
        try { File.WriteAllText(settings, current.Remove(position.Index, position.Length).Insert(position.Index, _position)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            HostJson.WriteFailure(new("TaskManagerPositionNotRestored", "Task Manager's saved window position could not be restored.", exception.HResult));
        }
    }

    internal static Match SavedPosition(string text) => Regex.Match(text, "\"FullPosition\":\\{[^{}]*\\}");

    private static string ReadSettings(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ""; }
    }
}

internal sealed class TaskManagerWindow(ProjectionPlan plan, Func<Process> launch) : DesktopWindow(plan)
{
    private readonly System.Windows.Forms.Timer _upkeep = new() { Interval = 500 };
    private SafeFileHandle? _job;
    private Process? _process;
    private IntPtr _view;

    protected override async Task LoadViewAsync(CancellationToken cancellationToken)
    {
        if (FindWindow() != IntPtr.Zero)
            throw new SurfaceException(new("TaskManagerAlreadyOpen", "Close Windows Task Manager first, then press Start."));

        // Stop owns this instance, not programs opened with Task Manager's Run new task.
        _job = NativeMethods.CreateLifetimeJob(includeDescendants: false);
        var process = _process = launch();
        if (!NativeMethods.AssignProcessToJobObject(_job, process.Handle))
        {
            var error = Marshal.GetLastWin32Error();
            if (!process.HasExited) process.Kill();
            throw new SurfaceException(new("TaskManagerStartFailed", "Could not manage the new Task Manager process.", error));
        }
        while ((_view = FindWindow(process.Id)) == IntPtr.Zero || !NativeMethods.IsWindowVisible(_view))
        {
            if (process.HasExited)
                throw new SurfaceException(new("TaskManagerExited", "Windows Task Manager exited before opening a window.", process.ExitCode));
            await Task.Delay(30, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // The theme is available while Task Manager still has its top-level frame.
        const int useImmersiveDarkMode = 20;
        var theme = DwmGetWindowAttribute(_view, useImmersiveDarkMode, out var dark, sizeof(int));
        if (theme < 0) NotifyContent(new("TaskManagerThemeUnavailable", "Windows did not report the Task Manager theme.", theme));
        else BackColor = dark != 0 ? Color.FromArgb(32, 32, 32) : Color.FromArgb(243, 243, 243);
        DesktopParentAttachment.EmbedTaskManager(_view, process.Id, Handle);
        FitView(process);
        _upkeep.Tick += (_, _) =>
        {
            if (Releasing) return;
            if (process.HasExited) { Close(); return; }
            if (!Visible) return;
            try { FitView(process); }
            catch (SurfaceException exception) { ReportFailure(exception.Failure); }
        };
        _upkeep.Start();
        Navigation.TrySetResult();
    }

    private static IntPtr FindWindow(int? processId = null)
    {
        var window = IntPtr.Zero;
        while ((window = NativeMethods.FindWindowExW(IntPtr.Zero, window, "TaskManagerWindow", null)) != IntPtr.Zero)
            if (processId is null || NativeMethods.GetWindowThreadProcessId(window, out var owner) != 0 && owner == processId)
                return window;
        return IntPtr.Zero;
    }

    public override void ShowSurface()
    {
        base.ShowSurface();
        // Repaint the whole list after attachment, not just the cells whose values changed.
        const int invalidate = 1, erase = 4, allChildren = 0x80;
        if (!RedrawWindow(_view, IntPtr.Zero, IntPtr.Zero, invalidate | erase | allChildren))
            throw new SurfaceException(new("TaskManagerRedrawFailed", "Task Manager could not redraw its contents.", Marshal.GetLastWin32Error()));
    }

    // Task Manager restores its saved bounds at startup and can hide itself on Switch to.
    private void FitView(Process process)
    {
        if (NativeMethods.GetWindowThreadProcessId(_view, out var owner) == 0 || owner != process.Id ||
            NativeMethods.GetAncestor(_view, 1) != Handle)
            throw new SurfaceException(new("TaskManagerWindowLost", "The projected Task Manager window was lost."));
        const int visible = 0x10000000, minimized = 0x20000000, showWithoutActivating = 4;
        var style = NativeMethods.GetWindowLongW(_view, -16);
        if ((style & minimized) != 0) NativeMethods.ShowWindow(_view, showWithoutActivating);
        else if ((style & visible) != 0 && NativeMethods.GetWindowRect(_view, out var bounds) &&
            bounds.ToRectangle() == RectangleToScreen(ClientRectangle)) return;
        if (!NativeMethods.SetWindowPos(_view, IntPtr.Zero, 0, 0, ClientSize.Width, ClientSize.Height, 0x0074))
            throw new SurfaceException(new("TaskManagerPositionFailed", "Windows could not fit Task Manager in the projection.", Marshal.GetLastWin32Error()));
    }

    protected override void ReleaseView()
    {
        _upkeep.Dispose();
        _job?.Dispose();
        _process?.WaitForExit(2000); // Its settings are restored only after it can no longer save them.
        _process?.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr area, IntPtr region, int flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
