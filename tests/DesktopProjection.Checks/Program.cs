namespace DesktopProjection.Checks;

internal static class Program
{
    private const string Usage = """
        --unit       Policy, layout and session checks without windows. This is the default.
        --windows    Offline window checks. They run on a separate Windows desktop that is never shown, with a stand-in for
                     Explorer's desktop window. To run one of them:
        --panel-smoke
        --renderer-smoke Preview|AboveIcons|BehindIcons [SpanDisplays]
        --per-display-smoke
        --explorer-smoke
        --task-manager-smoke [Native]    Default: test windows. Native requires an administrator and opens Windows Task Manager.
        --earth-smoke [Mixed]   Separate online check: opens Google Earth in a fresh test profile.
        --lifecycle-smoke Preview|AboveIcons|BehindIcons <case>
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is [] or ["--unit"])
        {
            PolicyChecks.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        if (args is ["--windows"]) return RunAllWindowChecks();
        if (args is ["--process-fixture"] or ["--process-fixture", "exit"])
        {
            IsolatedDesktop.Require();
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            return args.Length == 1 ? IsolatedDesktop.RunTaskManagerFixture() : 0;
        }
        var standIn = args is ["--stand-in-desktop"];
        var isolated = args is ["--isolated", ..];
        var run = standIn ? IsolatedDesktop.RunStandIn : Parse(isolated ? args[1..] : args);
        if (run is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")))
        {
            Console.Error.WriteLine("Remove WebView2 browser argument overrides before running window checks.");
            return 2;
        }
        if (!standIn && !isolated) return IsolatedDesktop.Run(args);

        IsolatedDesktop.Require();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (isolated) IsolatedDesktop.WaitForStandIn();
        return run();
    }

    private static Func<int>? Parse(string[] args) => args switch
    {
        ["--panel-smoke"] => PanelChecks.Run,
        ["--per-display-smoke"] => () => RunSmoke(new PerDisplaySmoke()),
        ["--explorer-smoke"] => () => RunSmoke(new ExplorerSmoke()),
        ["--task-manager-smoke"] => () => RunSmoke(new TaskManagerSmoke(false)),
        ["--task-manager-smoke", "Native"] => () => RunSmoke(new TaskManagerSmoke(true)),
        ["--earth-smoke"] => () => RunSmoke(new EarthSmoke(false)),
        ["--earth-smoke", "Mixed"] => () => RunSmoke(new EarthSmoke(true)),
        ["--renderer-smoke", var name] when SinglePage(name) is { } placement =>
            () => RunSmoke(new RendererSmoke(placement, DisplayLayout.SelectedDisplay)),
        ["--renderer-smoke", var name, "SpanDisplays"] when SinglePage(name) is { } placement and not Placement.Preview =>
            () => RunSmoke(new RendererSmoke(placement, DisplayLayout.SpanDisplays)),
        ["--lifecycle-smoke", var name, var scenario] when SinglePage(name) is { } placement &&
            Enum.GetNames<LifecycleCase>().Contains(scenario) && LifecycleSmoke.Supports(placement, Enum.Parse<LifecycleCase>(scenario)) =>
            () => RunSmoke(new LifecycleSmoke(placement, Enum.Parse<LifecycleCase>(scenario))),
        _ => null,
    };

    private static Placement? SinglePage(string name) => name switch
    {
        nameof(Placement.Preview) => Placement.Preview,
        nameof(Placement.AboveIcons) => Placement.AboveIcons,
        nameof(Placement.BehindIcons) => Placement.BehindIcons,
        _ => null,
    };

    private static int RunAllWindowChecks()
    {
        Placement[] placements = [Placement.Preview, Placement.AboveIcons, Placement.BehindIcons];
        string[][] checks =
        [
            ["--panel-smoke"],
            .. placements.Select(placement => new[] { "--renderer-smoke", placement.ToString() }),
            .. placements[1..].Select(placement => new[] { "--renderer-smoke", placement.ToString(), "SpanDisplays" }),
            ["--per-display-smoke"],
            ["--explorer-smoke"],
            ["--task-manager-smoke"],
            .. placements.SelectMany(placement => Enum.GetValues<LifecycleCase>().Where(scenario => LifecycleSmoke.Supports(placement, scenario))
                .Select(scenario => new[] { "--lifecycle-smoke", placement.ToString(), scenario.ToString() })),
        ];
        var failed = checks.Where(check => IsolatedDesktop.Run(check) != 0).Select(check => string.Join(' ', check)).ToArray();
        Console.WriteLine($"{checks.Length - failed.Length} of {checks.Length} window checks passed.");
        foreach (var check in failed) Console.Error.WriteLine("FAILED: " + check);
        return failed.Length == 0 ? 0 : 1;
    }

    private static int RunSmoke(Smoke smoke)
    {
        using (smoke)
        {
            Application.Run(smoke);
            return smoke.ExitCode;
        }
    }
}
