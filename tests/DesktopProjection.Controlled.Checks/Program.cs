using DesktopProjection.Controlled;

namespace DesktopProjection.Controlled.Checks;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args.SequenceEqual(["--unit"]))
        {
            PolicyChecks.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
        {
            Console.Error.WriteLine("Remove WebView2 browser argument overrides before running renderer checks.");
            return 2;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.SequenceEqual(["--per-display-smoke"]))
        {
            using var context = new PerDisplaySmoke();
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.SequenceEqual(["--background-renderer-smoke", "--acknowledge-shell-attachment"]) ||
            args.SequenceEqual(["--background-renderer-smoke", "--span-displays", "--acknowledge-shell-attachment"]))
        {
            using var context = new RendererSmoke(Backend.WorkerWExperimental, Interaction.Passive, WindowPolicy.Ordinary,
                layout: args.Length == 3 ? DisplayLayout.SpanDisplays : DisplayLayout.SelectedDisplay, iconLayer: IconLayer.BehindIcons);
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.SequenceEqual(["--shell-renderer-smoke", "--acknowledge-shell-attachment"]) ||
            args.SequenceEqual(["--shell-renderer-smoke", "--span-displays", "--acknowledge-shell-attachment"]))
        {
            using var context = new RendererSmoke(Backend.WorkerWExperimental, Interaction.Focused, WindowPolicy.Ordinary,
                layout: args.Length == 3 ? DisplayLayout.SpanDisplays : DisplayLayout.SelectedDisplay);
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.Length == 2 && args[0] == "--span-smoke")
        {
            var interaction = HostOptions.Parse(["--interaction", args[1]]).Interaction;
            using var context = new RendererSmoke(Backend.DesktopOverlay, interaction,
                WindowPolicy.DesktopAnchoredExperimental, layout: DisplayLayout.SpanDisplays);
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.SequenceEqual(["--shared-scene-probe"]))
        {
            using var context = new SharedSceneProbe();
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.SequenceEqual(["--masked-scene-probe"]))
        {
            using var context = new SharedSceneProbe(masked: true);
            Application.Run(context);
            return context.ExitCode;
        }
        var shellLifecycle = args.Length == 3 && args[0] == "--shell-lifecycle-smoke" &&
            args[2] == "--acknowledge-shell-attachment";
        var backgroundLifecycle = args.Length == 3 && args[0] == "--background-lifecycle-smoke" &&
            args[2] == "--acknowledge-shell-attachment";
        if ((shellLifecycle || backgroundLifecycle || args.Length == 2 && args[0] == "--content-smoke") &&
            Enum.GetNames<ContentSmokeCase>().Contains(args[1]))
        {
            var scenario = Enum.Parse<ContentSmokeCase>(args[1]);
            if (((shellLifecycle || backgroundLifecycle) && scenario == ContentSmokeCase.Earth) ||
                (!shellLifecycle && !backgroundLifecycle && scenario is ContentSmokeCase.ParentGeometryChanged or ContentSmokeCase.ParentDetached) ||
                (!backgroundLifecycle && scenario is ContentSmokeCase.BackgroundPromoted or ContentSmokeCase.BackgroundEnabled))
            {
                Console.Error.WriteLine("Parent lifecycle faults require --shell-lifecycle-smoke <case> --acknowledge-shell-attachment; Earth is a separate probe.");
                return 2;
            }
            using var context = new ContentSmoke(scenario, parented: shellLifecycle || backgroundLifecycle,
                iconLayer: backgroundLifecycle ? IconLayer.BehindIcons : IconLayer.AboveIcons);
            Application.Run(context);
            return context.ExitCode;
        }
        if (args.Length is 1 or 3 or 4 or 5 && args[0] == "--renderer-smoke")
        {
            var options = args.Length >= 3
                ? HostOptions.Parse(["--backend", args[1], "--interaction", args[2], "--window-policy",
                    args.Length >= 4 ? args[3] : "Ordinary"])
                : HostOptions.Parse([]);
            var anchorFault = args.Length == 5 ? args[4] : null;
            if (options.Backend == Backend.WorkerWExperimental)
            {
                Console.Error.WriteLine("Use the separately approved --shell-renderer-smoke --acknowledge-shell-attachment.");
                return 2;
            }
            if (anchorFault is not null && (options.WindowPolicy != WindowPolicy.DesktopAnchoredExperimental ||
                anchorFault is not ("anchor-loss" or "shell-change")))
            {
                Console.Error.WriteLine("Fault cases require DesktopAnchoredExperimental and anchor-loss or shell-change.");
                return 2;
            }
            using var context = new RendererSmoke(options.Backend, options.Interaction, options.WindowPolicy, anchorFault);
            Application.Run(context);
            return context.ExitCode;
        }
        Console.Error.WriteLine("Use --unit, --span-smoke Focused|Passive, --shared-scene-probe, --masked-scene-probe, --content-smoke <named ContentSmokeCase>, or --renderer-smoke [PreviewWindow|DesktopOverlay Passive|Focused [Ordinary|DesktopCompanion|DesktopAnchoredExperimental [anchor-loss|shell-change]]].");
        Console.Error.WriteLine("Separately approved --shell-renderer-smoke and --shell-lifecycle-smoke <case> require --acknowledge-shell-attachment.");
        Console.Error.WriteLine("--background-renderer-smoke and --background-lifecycle-smoke <case> also require acknowledgement and an already-prepared wallpaper layer; they never send the setup message.");
        Console.Error.WriteLine("--per-display-smoke checks the controlled host's PerDisplay surface off-screen; it never attaches to Explorer.");
        return 2;
    }
}
