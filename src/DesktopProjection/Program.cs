using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection;

internal static class Program
{
    private const int StandardOutput = -11, StandardError = -12;
    private const string Help = $"""
        {ProjectionNames.App}
        Opens the controls. A page starts only after you press Start.
        --source <https URL or local file>    The page to show. It can also be chosen in the controls.
        --placement Preview|AboveIcons|BehindIcons|Mixed    Default: Preview.
            Preview      A regular window.
            AboveIcons   Attached to Explorer's desktop above the icons. The page receives input.
            BehindIcons  Attached behind the icons, without input. Explorer may keep its wallpaper window after exit.
            Mixed        One page across all displays: above the icons on --foreground-monitors, behind them elsewhere.
        --layout SelectedDisplay|SpanDisplays    AboveIcons and BehindIcons only. Default: SelectedDisplay.
        --foreground-monitors <id,id>    Mixed only. Display device names that show the page above the icons.
        --monitor <id>    Display device name. Default: the primary display.
        --region <x,y,width,height>    Physical pixels inside the display's working area. Default: the whole area, or a smaller preview.
        --hotkey Ctrl+Alt+[Shift+]A..Z    Stops the page. Default: Ctrl+Alt+Shift+P.
        --describe    Print the configuration, session and displays as JSON without opening anything. Exit code 3: cannot start.
        --help
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var options = HostOptions.Parse(args);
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
            using var panel = new ControlPanel(options);
            Application.Run(panel);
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
        var content = options.Source is null ? null : ContentSource.Create(options.Source);
        var session = SessionProbe.Read();
        var displays = ControlPanel.ReadDisplays();
        var (plan, failure) = ProjectionPolicy.Evaluate(new(options.Placement, options.Layout, options.DisplayId, options.Region,
            AttachmentApproved: true, options.ForegroundDisplays), session, displays, safetyReady: true);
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
        try { runtime = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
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
            placement = options.Placement,
            layout = options.Layout,
            failure,
            session,
            displays,
            plan,
            desktopWindow = desktop?.ToInt64(),
            iconWindow = wallpaper?.Icons.ToInt64(),
            wallpaperWindow = wallpaper?.Wallpaper.ToInt64(),
            contentKind = content?.Kind,
            hotkey = options.Hotkey.Label,
            osVersion = Environment.OSVersion.Version.ToString(),
            webViewRuntime = runtime,
        }));
        return failure is null ? 0 : 3;
    }
}
