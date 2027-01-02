using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection;

internal static class Program
{
    private const int StandardOutput = -11, StandardError = -12;
    private const string Help = $"""
        {ProjectionNames.App}
        Opens the controls. With no arguments, recalls the last successful projection without starting it.
        --preset WebPage|GoogleEarth|FileExplorer|TaskManager    Default: WebPage. An administrator launch without arguments selects TaskManager.
        --source <https URL or local file>    For FileExplorer, use a local folder. Omit for GoogleEarth and TaskManager.
            TaskManager hosts Windows Task Manager and requires a manual administrator launch. Other presets require normal privileges.
        --placement Preview|AboveIcons|BehindIcons|Mixed    Default: Preview for WebPage, AboveIcons for the other presets.
            Preview      A regular window.
            AboveIcons   Attached to Explorer's desktop above the icons. The page receives input.
            BehindIcons  Attached behind the icons, without input. Explorer may keep its wallpaper window after exit.
            Mixed        Above the icons on --foreground-monitors, behind them on other selected displays.
        --layout SelectedDisplay|SpanDisplays    AboveIcons and BehindIcons only. Default: SelectedDisplay.
        --foreground-monitors <id,id>    Mixed only. Display device names that show the page above the icons.
        --monitor <id[,id...]>    Target displays. Default: primary for a single view, all for a span.
        --region <x,y,width,height>    WebPage only. Physical pixels inside one display's working area.
        --hotkey Ctrl+Alt+[Shift+]A..Z    Stops the page. Default: Ctrl+Alt+Shift+P.
        --describe    Print the configuration, session and displays as JSON without opening anything. Exit code 3: cannot start.
        --help
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var options = HostOptions.Parse(args.Length == 0 && Environment.IsPrivilegedProcess ? ["--preset", nameof(ContentPreset.TaskManager)] : args);
            if (options.Help || options.Describe) UseCallerConsole(StandardOutput);
            if (options.Help)
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
                throw new ConfigurationException(new("UnsupportedPlatform", "Use Windows 11 build 22621 or newer."));
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
                throw new ConfigurationException(new("BrowserArgumentsOverride", "Remove the WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS environment variable before starting."));

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            if (options.Describe) return Describe(options);
            using var reopen = new EventWaitHandle(false, EventResetMode.AutoReset,
                $"{ProjectionNames.App}.Show.{(Environment.IsPrivilegedProcess ? "Elevated" : "Standard")}",
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var first);
            if (!first && args.Length == 0)
            {
                reopen.Set();
                return 0;
            }

            using var panel = new ControlPanel(options, ControlPanel.SettingsPath, restoreLast: args.Length == 0);
            var ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Controls require a Windows message loop.");
            var listener = ThreadPool.RegisterWaitForSingleObject(reopen, (_, _) => ui.Post(_ => panel.ShowControls(reopen: true), null),
                null, Timeout.Infinite, executeOnlyOnce: false);
            try { Application.Run(panel); }
            finally { listener.Unregister(null); }
            return 0;
        }
        catch (ConfigurationException exception)
        {
            return Fail(exception.Failure, 2);
        }
        catch (Win32Exception exception)
        {
            return Fail(new("NativeHostFailure", "The native host could not complete an operation.", exception.NativeErrorCode), 1);
        }
        catch (COMException exception)
        {
            return Fail(new("InteropFailure", "A Windows or renderer interop operation failed.", exception.HResult), 1);
        }
    }

    private static int Fail(Failure failure, int exitCode)
    {
        UseCallerConsole(StandardError);
        HostJson.WriteFailure(failure);
        return exitCode;
    }

    // Only for text output before exiting. Windows ends every process attached to a console when that console closes,
    // so the open controls must not stay attached to the terminal they were started from.
    private static void UseCallerConsole(int stream)
    {
        var handle = NativeMethods.GetStdHandle(stream);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) NativeMethods.AttachConsole(-1);
    }

    private static int Describe(HostOptions options)
    {
        var session = SessionProbe.Read();
        var contentKind = options.Preset switch
        {
            ContentPreset.TaskManager => nameof(ContentPreset.TaskManager),
            _ when session.Elevated => null,
            ContentPreset.WebPage when options.Source is null => null,
            _ => ContentSource.Create(options.Source, options.Preset).Kind,
        };
        var displays = ControlPanel.ReadDisplays();
        var (plan, failure) = ProjectionPolicy.Evaluate(options.Request(approved: true), session, displays, safetyReady: true);
        IntPtr? desktop = null;
        DesktopWallpaperLayer? wallpaper = null;
        if (plan is not null && plan.Placement != Placement.Preview)
        {
            try
            {
                desktop = DesktopParentAttachment.Probe();
                if (plan.Placement != Placement.AboveIcons) wallpaper = DesktopWallpaperLayer.Probe();
            }
            catch (SurfaceException exception) { failure = exception.Failure; }
        }
        string? runtime = null;
        try
        {
            if (failure is null && options.Preset is ContentPreset.WebPage or ContentPreset.GoogleEarth)
                runtime = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            failure ??= new("WebViewRuntimeMissing", "The WebView2 Runtime is unavailable.", exception.HResult);
        }
        catch (COMException exception)
        {
            failure ??= new("RuntimeProbeFailed", "The WebView2 Runtime probe failed.", exception.HResult);
        }
        Console.WriteLine(HostJson.Serialize(new
        {
            schemaVersion = 2,
            preset = options.Preset,
            placement = options.Placement,
            layout = options.Layout,
            failure,
            session,
            displays,
            plan,
            targets = plan?.Displays.Select(display => new
            {
                display.Id, placement = plan.PlacementFor(display), bounds = plan.Coverage(display),
            }),
            desktopWindow = desktop?.ToInt64(),
            iconWindow = wallpaper?.Icons.ToInt64(),
            wallpaperWindow = wallpaper?.Wallpaper.ToInt64(),
            contentKind,
            hotkey = options.Hotkey.Label,
            osVersion = Environment.OSVersion.Version.ToString(),
            webViewRuntime = runtime,
        }));
        return failure is null ? 0 : 3;
    }
}
