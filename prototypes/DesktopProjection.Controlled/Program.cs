using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace DesktopProjection.Controlled;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var output = NativeMethods.GetStdHandle(-11);
        if (output == IntPtr.Zero || output == new IntPtr(-1))
            NativeMethods.AttachConsole(-1);
        try
        {
            var options = HostOptions.Parse(args);
            if (options.Help)
            {
                Console.WriteLine("""
                    DesktopProjection Controlled (E01, x64)
                    Launch opens native controls only. A surface starts only after explicit consent and Start.
                    --backend Auto|PreviewWindow|DesktopOverlay|WorkerWExperimental
                    --interaction Passive|Focused  Pointer is not implemented and is refused.
                    --window-policy Ordinary|DesktopCompanion|DesktopAnchoredExperimental
                        Default: Ordinary. Companion policies require Auto/DesktopOverlay; anchored mode uses persistent desktop-band ordering.
                    --monitor <current display device name>
                    --layout SelectedDisplay|SpanDisplays  Default: SelectedDisplay. Span uses one viewport and all working areas.
                        SpanDisplays requires an overlay or explicit parented experiment; omit --monitor and --region.
                    --icon-layer AboveIcons|BehindIcons|PerDisplay  Default: AboveIcons. BehindIcons requires WorkerWExperimental/Passive/Ordinary.
                        PerDisplay requires WorkerWExperimental/Focused/Ordinary/SpanDisplays and --foreground-monitors.
                    --foreground-monitors <id,id>  PerDisplay only: displays above icons with native input; the others stay behind usable icons.
                        Secondary displays are covered fully; the primary keeps its working area. Browser-native pop-ups/tooltips are not visible.
                    --region <x,y,width,height>  Offsets within the selected working area, physical pixels.
                    --source <absolute local file URI or HTTPS URL>  Default: copied offline InputLab.
                    --hotkey Ctrl+Alt+[Shift+]A..Z  Default: Ctrl+Alt+Shift+P; pause only.
                    --describe  JSON configuration/session/runtime report; hidden DPI probes only, no visible windows or hotkey registration.
                    --help
                    WorkerWExperimental: Local/Ordinary with matching DPI. AboveIcons requires Focused; BehindIcons requires Passive.
                    BehindIcons prepares the wallpaper layer once if missing; Explorer may retain it after exit.
                    Pointer-only and other parented combinations are refused; never silently substituted.
                    """);
                return 0;
            }
            if (!Environment.Is64BitProcess || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
                throw new ConfigurationException(new("UnsupportedPlatform", "Use x64 Windows 11 build 22621 or newer; this is an experiment, not a compatibility certification."));
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
                throw new ConfigurationException(new("BrowserArgumentsOverride", "Remove the process-level WebView2 diagnostic-argument override before running the controlled reference."));

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            var content = ContentSource.Create(options.Source);
            if (options.Describe)
                return Describe(options, content);
            using var panel = new ControlPanel(options, content);
            Application.Run(panel);
            return 0;
        }
        catch (ConfigurationException exception)
        {
            HostJson.WriteFailure(exception.Failure);
            return 2;
        }
        catch (Win32Exception exception)
        {
            HostJson.WriteFailure(new("NativeHostFailure", "The native host could not complete an operation.", exception.NativeErrorCode));
            return 1;
        }
        catch (COMException exception)
        {
            HostJson.WriteFailure(new("InteropFailure", "A Windows or renderer interop operation failed.", exception.HResult));
            return 1;
        }
    }

    private static int Describe(HostOptions options, ContentSource content)
    {
        var session = SessionProbe.Read();
        var displays = ControlPanel.ReadDisplays();
        var request = new ProjectionRequest(options.Backend, options.Interaction, options.DisplayId, options.Region, true, options.WindowPolicy, options.Layout, options.IconLayer,
            options.ForegroundDisplays);
        var decision = ProjectionPolicy.Evaluate(request, session, displays, true);
        var desktop = DesktopPresentationPolicy.IsCompanion(options.WindowPolicy) ? DesktopProbe.Read() : null;
        var desktopFailure = desktop is { ShellAvailable: false }
            ? new Failure("DesktopShellUnavailable", "DesktopCompanion requires a detectable Shell desktop.") : null;
        long? proposedParent = null;
        DesktopWallpaperLayer? wallpaper = null;
        Failure? parentFailure = null;
        if (options.Backend == Backend.WorkerWExperimental && decision.Failure is null)
        {
            try
            {
                proposedParent = DesktopParentAttachment.Probe().ToInt64();
                if (options.IconLayer is IconLayer.BehindIcons or IconLayer.PerDisplay) wallpaper = DesktopWallpaperLayer.Probe();
            }
            catch (SurfaceException exception) { parentFailure = exception.Failure; }
        }
        string? runtime = null;
        Failure? runtimeFailure = null;
        try
        {
            runtime = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            runtimeFailure = new("WebViewRuntimeMissing", "The WebView2 Runtime is unavailable.", exception.HResult);
        }
        catch (COMException exception)
        {
            runtimeFailure = new("RuntimeProbeFailed", "The WebView2 Runtime probe failed.", exception.HResult);
        }
        Console.WriteLine(HostJson.Serialize(new
        {
            schemaVersion = 1,
            requestedBackend = options.Backend,
            requestedInteraction = options.Interaction,
            windowPolicy = options.WindowPolicy,
            layout = options.Layout,
            iconLayer = options.IconLayer,
            effectiveBackend = (Backend?)null,
            state = ProjectionState.Stopped,
            osVersion = Environment.OSVersion.Version.ToString(),
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            session,
            displays,
            proposedPlan = decision.Plan,
            failure = decision.Failure ?? parentFailure ?? desktopFailure ?? runtimeFailure,
            proposedParent,
            proposedWallpaperLayer = wallpaper is null ? null : new
            {
                icons = wallpaper.Icons.ToInt64(), wallpaper = wallpaper.Wallpaper.ToInt64(),
            },
            requiresWallpaperPreparation = wallpaper is not null && wallpaper.Wallpaper == IntPtr.Zero,
            proposedPerDisplayLayout = decision.Plan is { IconLayer: IconLayer.PerDisplay } perDisplayPlan &&
                PerDisplayLayout.Create(perDisplayPlan).Layout is { } perDisplay
                ? new
                {
                    coverage = PerDisplayLayout.Coverage,
                    displays = perDisplay.Plan.Displays.Select(display => new
                    {
                        id = display.Id,
                        layer = perDisplay.Plan.ForegroundDisplays!.Contains(display.Id) ? IconLayer.AboveIcons : IconLayer.BehindIcons,
                        contentInput = perDisplay.Plan.ForegroundDisplays!.Contains(display.Id),
                        physicalCoverage = PerDisplayLayout.DisplayRegion(display),
                    }).ToArray(),
                    rendererInputWindow = new Rectangle(PerDisplayLayout.RuntimeAnchor, perDisplay.Plan.Bounds.Size),
                } : null,
            desktop,
            contentKind = content.Kind,
            webViewRuntime = runtime,
            webViewSdkAssemblyVersion = typeof(CoreWebView2Environment).Assembly.GetName().Version?.ToString(),
            hotkey = options.Hotkey.Label,
            hotkeyRegistered = false,
            requiresExplicitStartAndQualificationConsent = true,
            capabilities = ProjectionPolicy.Capabilities(false),
        }));
        return decision.Failure is null && parentFailure is null && desktopFailure is null && runtimeFailure is null ? 0 : 3;
    }
}