using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DesktopProjection.Checks;

internal sealed class CheckException(string message) : Exception(message);

internal static class Check
{
    public static void True(bool value, string message)
    {
        if (!value) throw new CheckException(message);
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckException($"{message}: expected {expected}, actual {actual}");
    }

    public static void ConfigurationFailure(Action action, string code)
    {
        try { action(); }
        catch (ConfigurationException exception)
        {
            Equal(code, exception.Failure.Code, "Configuration failure code");
            return;
        }
        throw new CheckException("Expected configuration rejection: " + code);
    }

    public static async Task UntilAsync(Func<bool> condition, string label)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5)) throw new CheckException(label + " (timed out)");
            await Task.Delay(20);
        }
    }
}

internal static class InputLab
{
    public static ContentSource Source => ContentSource.Create(Path.Combine(AppContext.BaseDirectory, "Content", "InputLab", "index.html"));
}

internal static class TestNatives
{
    // Direct children of a window, from top to bottom.
    public static List<IntPtr> Children(IntPtr parent)
    {
        var children = new List<IntPtr>();
        NativeMethods.EnumChildWindows(parent, (window, _) =>
        {
            if (NativeMethods.GetAncestor(window, 1) == parent) children.Add(window);
            return true;
        }, IntPtr.Zero);
        return children;
    }

    public static IntPtr Child(IntPtr parent, string className) => NativeMethods.FindWindowExW(parent, IntPtr.Zero, className, null);
    public static (int Style, int ExtendedStyle) Styles(IntPtr window) =>
        (NativeMethods.GetWindowLongW(window, -16), NativeMethods.GetWindowLongW(window, -20));

    // A populated child can be visible with an empty GDI clip. Read the control's
    // own drawing surface, without forcing a repaint or capturing a desktop.
    public static bool HasPaintedText(IntPtr window, Rectangle sample)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindowVisible(window)) return false;
        var dc = GetDC(window);
        Check.True(dc != IntPtr.Zero, "List drawing surface unavailable");
        try
        {
            Check.True(GetClipBox(dc, out var rect) != 0, "Could not query the list drawing area");
            var area = Rectangle.Intersect(rect.ToRectangle(), sample);
            uint? first = null;
            for (var y = area.Top; y < area.Bottom; y += 2)
            for (var x = area.Left; x < area.Right; x += 3)
            {
                var pixel = GetPixel(dc, x, y);
                if (pixel == uint.MaxValue) continue;
                first ??= pixel;
                if (first != pixel) return true;
            }
            return false;
        }
        finally { ReleaseDC(window, dc); }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern int GetClipBox(IntPtr dc, out NativeMethods.NativeRect rect);
    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")]
    internal static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetPropW(IntPtr window, string name);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetParent(IntPtr window, IntPtr parent);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}

// A window check with its own message loop, browser profile and JSON report. The profile of a failed check stays for review.
internal abstract class Smoke : ApplicationContext
{
    private readonly System.Windows.Forms.Timer _start = new() { Interval = 1 };
    private readonly string _name;
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "smoke", Guid.NewGuid().ToString("N"));
    private readonly FailureLog _log = new(Console.Error);
    private Failure? _failure;
    protected string Profile => Path.Combine(_directory, "profile");
    protected List<string> Checks { get; } = [];
    public int ExitCode { get; private set; } = 1;

    protected Smoke(string name)
    {
        _name = name;
        Console.SetError(_log);
        _start.Tick += async (_, _) =>
        {
            _start.Stop();
            try { await RunAsync(); }
            catch (Exception exception) { Fail(exception); }
            try { await CleanUpAsync(); }
            catch (Exception exception) { Fail(exception); }
            if (_failure is null && _log.Failures.Count > 0 && !AllowsReportedFailures)
                Fail(new CheckException("The product reported: " + string.Join(" ", _log.Failures)));
            Finish();
        };
        _start.Start();
    }

    protected virtual bool AllowsReportedFailures => false;
    protected abstract Task RunAsync();
    protected abstract Task CleanUpAsync();
    protected abstract object Details { get; }

    private void Fail(Exception exception)
    {
        _failure ??= exception is SurfaceException surface ? surface.Failure : new(exception.GetType().Name, exception.Message, exception.HResult);
        Console.Error.WriteLine(exception);
    }

    private void Finish()
    {
        if (_failure is null)
        {
            ExitCode = 0;
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        var report = new
        {
            result = ExitCode == 0 ? "pass" : "fail", name = _name, failure = _failure, checks = Checks, details = Details,
            recordedAtUtc = DateTimeOffset.UtcNow, osVersion = Environment.OSVersion.Version.ToString(),
            profileDirectory = ExitCode == 0 ? null : Profile,
        };
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, _name + ".json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true }));
        Console.WriteLine($"{(ExitCode == 0 ? "PASS" : "FAIL")}: {_name}{(_failure is { } failure ? $" ({failure.Code}: {failure.Message})" : "")}");
        ExitThread();
    }

    protected static async Task WaitForBrowserExitAsync(uint? id)
    {
        if (id is null) return;
        try
        {
            using var browser = Process.GetProcessById(checked((int)id));
            await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException) { } // It has already exited.
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _start.Dispose();
        base.Dispose(disposing);
    }

    // The product reports incomplete cleanup as JSON lines on standard error.
    private sealed class FailureLog(TextWriter output) : TextWriter
    {
        public List<string> Failures { get; } = [];
        public override Encoding Encoding => output.Encoding;
        public override void Write(char value) => output.Write(value);
        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("{\"schemaVersion\"", StringComparison.Ordinal) == true) Failures.Add(value);
            output.WriteLine(value);
        }
    }
}
